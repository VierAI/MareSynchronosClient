using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.WebAPI.SignalR;
using PlayerSync.Validation;

// 1.15.6.444: Audit Bot NO-GO blockers for public release:
//  - Blocker 2: framework-thread dispatch before TryActOnFramework in ReapplyScaleAndHeelsAfterRedrawCoreAsync
//  - Blocker 3: SSRF guard (AllowAutoRedirect = false, ConnectCallback DNS IP validation, SafeRedirectHandler)
//  - Blocker 4: PairDataApplicationManager finally cleanup ordering + safe post-apply delay + per-run ownership
//  - Blocker 5: FileSwapPath validation (rooted/UNC/.. rejected) and ExpansionNames negative/OOB index bounds
//  - Blocker 6: Discord OAuth link validation before Util.OpenLink (absolute https with host required)
internal static class Build444Tests
{
    public static void Run(Action<bool, string> expect, Func<string[], string?> findSource)
    {
        TestFrameworkThreadReapply(expect, findSource);
        TestSsrfGuard(expect, findSource);
        TestApplyTaskCleanup(expect, findSource);
        TestFileSwapValidationAndExpansionBounds(expect, findSource);
        TestDiscordOAuthLinkValidation(expect, findSource);
    }

    private static void TestFrameworkThreadReapply(Action<bool, string> expect, Func<string[], string?> findSource)
    {
        var handlerPath = findSource(["PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs"]);
        expect(handlerPath != null && File.Exists(handlerPath), "444 B2: PairDataApplicationHandler.cs located");
        if (handlerPath == null) return;

        var src = File.ReadAllText(handlerPath);
        var startIdx = src.IndexOf("ReapplyScaleAndHeelsAfterRedrawCoreAsync(", StringComparison.Ordinal);
        var endIdx = startIdx >= 0 ? src.IndexOf("WaitForCharacterToDrawAsync(", startIdx, StringComparison.Ordinal) : -1;
        expect(startIdx >= 0 && endIdx > startIdx, "444 B2: ReapplyScaleAndHeelsAfterRedrawCoreAsync method found");
        if (startIdx < 0 || endIdx <= startIdx) return;

        var body = src[startIdx..endIdx];
        var waitIdx = body.IndexOf("ForkWaitForSkeletonReadyAsync(", StringComparison.Ordinal);
        var runFwIdx = body.IndexOf("RunOnFrameworkThread(", StringComparison.Ordinal);
        var tryActIdx = body.IndexOf("TryActOnFramework(", StringComparison.Ordinal);

        expect(waitIdx >= 0 && runFwIdx > waitIdx && tryActIdx > runFwIdx,
            "444 B2: post-redraw reapply dispatches via RunOnFrameworkThread after skeleton wait and before TryActOnFramework");
        expect(body.Contains("cancellationToken.IsCancellationRequested", StringComparison.Ordinal)
            && body.Contains("cancellationToken.ThrowIfCancellationRequested()", StringComparison.Ordinal),
            "444 B2: post-redraw reapply preserves cancellation checks around framework dispatch");
        expect(body.Contains(".ConfigureAwait(false)", StringComparison.Ordinal),
            "444 B2: post-redraw reapply keeps ConfigureAwait(false)");

        // Also check PairDataApplicationHandler.Reapply.cs has TryActOnFramework inside RunOnFrameworkThread.
        var reapplyPath = findSource(["PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Reapply.cs"]);
        if (reapplyPath != null)
        {
            var reapplySrc = File.ReadAllText(reapplyPath);
            var rFw = reapplySrc.IndexOf("RunOnFrameworkThread(", StringComparison.Ordinal);
            var rAct = reapplySrc.IndexOf("TryActOnFramework(", StringComparison.Ordinal);
            expect(rFw >= 0 && rAct > rFw, "444 B2: Reapply.cs TryActOnFramework is wrapped in RunOnFrameworkThread");
        }
    }

    private static void TestSsrfGuard(Action<bool, string> expect, Func<string[], string?> findSource)
    {
        var publicServer = new Uri("https://sync.playersync.io");
        var loopbackServer = new Uri("http://127.0.0.1:5000");
        var localhostServer = new Uri("http://localhost:5000");
        var privateServer = new Uri("https://192.168.1.50:5000");

        // 1. Public server: public IPs allowed, all non-public IPs rejected.
        expect(NetworkUrlValidation.IsIpAllowed(IPAddress.Parse("93.184.216.34"), publicServer, out _),
            "444 B3: public IPv4 allowed for public configured server");
        expect(NetworkUrlValidation.IsIpAllowed(IPAddress.Parse("2606:4700:4700::1111"), publicServer, out _),
            "444 B3: public IPv6 allowed for public configured server");

        string[] disallowedForPublic =
        [
            "127.0.0.1",
            "127.1.2.3",
            "::1",
            "10.0.0.1",
            "172.16.0.1",
            "172.31.255.254",
            "192.168.1.1",
            "100.64.0.1",
            "169.254.169.254",
            "fe80::1",
            "fc00::1",
            "fd12:3456:789a::1",
            "::ffff:127.0.0.1",
            "::ffff:10.0.0.5",
            "::ffff:192.168.1.10",
            "::ffff:169.254.169.254",
            "::127.0.0.1",
            "::10.0.0.1",
            "0.0.0.0",
            "::",
            "224.0.0.1",
            "ff02::1",
            "240.0.0.1",
        ];
        foreach (var addr in disallowedForPublic)
        {
            var ip = IPAddress.Parse(addr);
            expect(!NetworkUrlValidation.IsIpAllowed(ip, publicServer, out _),
                $"444 B3: non-public IP {addr} rejected for public configured server");
            expect(!NetworkUrlValidation.IsIpAllowed(ip, null, out _),
                $"444 B3: non-public IP {addr} rejected when configured server is null");
        }

        // 2. Mixed DNS resolution (one public + one private) must be rejected; empty/null rejected.
        expect(!NetworkUrlValidation.AreResolvedAddressesAllowed(
                [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("10.0.0.1")], publicServer, out _),
            "444 B3: mixed public+private DNS result rejected");
        expect(!NetworkUrlValidation.AreResolvedAddressesAllowed(
                [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("127.0.0.1")], publicServer, out _),
            "444 B3: mixed public+loopback DNS result rejected");
        expect(!NetworkUrlValidation.AreResolvedAddressesAllowed([], publicServer, out _),
            "444 B3: empty DNS result fails closed");
        expect(!NetworkUrlValidation.AreResolvedAddressesAllowed(null, publicServer, out _),
            "444 B3: null DNS result fails closed");
        expect(NetworkUrlValidation.AreResolvedAddressesAllowed(
                [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("104.18.1.1")], publicServer, out _),
            "444 B3: all-public DNS result allowed");

        // 3. Local-server exception matches existing policy strictly by HostFamily.
        expect(NetworkUrlValidation.IsIpAllowed(IPAddress.Parse("127.0.0.1"), loopbackServer, out _),
            "444 B3: loopback IPv4 allowed when configured server is 127.0.0.1");
        expect(NetworkUrlValidation.IsIpAllowed(IPAddress.Parse("::1"), localhostServer, out _),
            "444 B3: loopback IPv6 allowed when configured server is localhost");
        expect(NetworkUrlValidation.IsIpAllowed(IPAddress.Parse("93.184.216.34"), localhostServer, out _),
            "444 B3: public IP still allowed when configured server is localhost");
        expect(!NetworkUrlValidation.IsIpAllowed(IPAddress.Parse("10.0.0.1"), localhostServer, out _),
            "444 B3: RFC1918 still rejected when configured server is localhost");
        expect(!NetworkUrlValidation.IsIpAllowed(IPAddress.Parse("169.254.169.254"), localhostServer, out _),
            "444 B3: link-local still rejected when configured server is localhost");

        expect(NetworkUrlValidation.IsIpAllowed(IPAddress.Parse("192.168.1.50"), privateServer, out _),
            "444 B3: private IPv4 allowed when configured server is RFC1918");
        expect(NetworkUrlValidation.IsIpAllowed(IPAddress.Parse("fc00::1"), privateServer, out _),
            "444 B3: ULA IPv6 (Private family) allowed when configured server is RFC1918");
        expect(!NetworkUrlValidation.IsIpAllowed(IPAddress.Parse("127.0.0.1"), privateServer, out _),
            "444 B3: loopback still rejected when configured server is RFC1918");
        expect(!NetworkUrlValidation.IsIpAllowed(IPAddress.Parse("169.254.169.254"), privateServer, out _),
            "444 B3: link-local still rejected when configured server is RFC1918");

        // 4. ConnectWithIpValidationAsync fails closed on disallowed DNS IP, DNS error, empty DNS, and cancellation.
        {
            var threwPrivate = false;
            try
            {
                NetworkUrlValidation.ConnectWithIpValidationAsync(
                    "evil.example", 443, publicServer, CancellationToken.None,
                    (_, _) => Task.FromResult(new[] { IPAddress.Parse("10.0.0.9") }))
                    .AsTask().GetAwaiter().GetResult();
            }
            catch (HttpRequestException) { threwPrivate = true; }
            expect(threwPrivate, "444 B3: ConnectWithIpValidationAsync rejects host resolving to RFC1918");

            var threwDnsErr = false;
            try
            {
                NetworkUrlValidation.ConnectWithIpValidationAsync(
                    "nxdomain.example", 443, publicServer, CancellationToken.None,
                    (_, _) => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)))
                    .AsTask().GetAwaiter().GetResult();
            }
            catch (HttpRequestException) { threwDnsErr = true; }
            expect(threwDnsErr, "444 B3: ConnectWithIpValidationAsync fails closed on DNS error");

            var threwEmpty = false;
            try
            {
                NetworkUrlValidation.ConnectWithIpValidationAsync(
                    "empty.example", 443, publicServer, CancellationToken.None,
                    (_, _) => Task.FromResult(Array.Empty<IPAddress>()))
                    .AsTask().GetAwaiter().GetResult();
            }
            catch (HttpRequestException) { threwEmpty = true; }
            expect(threwEmpty, "444 B3: ConnectWithIpValidationAsync fails closed on empty DNS answer");

            using var cancelledCts = new CancellationTokenSource();
            cancelledCts.Cancel();
            var dnsCalled = false;
            var threwCanceled = false;
            try
            {
                NetworkUrlValidation.ConnectWithIpValidationAsync(
                    "cdn.example", 443, publicServer, cancelledCts.Token,
                    (_, _) => { dnsCalled = true; return Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }); })
                    .AsTask().GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) { threwCanceled = true; }
            expect(threwCanceled && !dnsCalled, "444 B3: ConnectWithIpValidationAsync honors CancellationToken before DNS");
        }

        // 5. TryValidateRedirectTarget tests.
        var originUri = new Uri("https://cdn.playersync.io/files/abc");
        expect(NetworkUrlValidation.TryValidateRedirectTarget(originUri, new Uri("https://r2.cloudflarestorage.com/obj"), publicServer, 0, out var next1, out _)
            && next1?.Host == "r2.cloudflarestorage.com",
            "444 B3: valid public HTTPS redirect target allowed");
        expect(NetworkUrlValidation.TryValidateRedirectTarget(originUri, new Uri("/files/def", UriKind.Relative), publicServer, 0, out var nextRel, out _)
            && nextRel?.AbsoluteUri == "https://cdn.playersync.io/files/def",
            "444 B3: relative redirect target resolves and passes");
        expect(!NetworkUrlValidation.TryValidateRedirectTarget(originUri, new Uri("http://cdn.playersync.io/files/abc"), publicServer, 0, out _, out _),
            "444 B3: HTTP downgrade redirect rejected for TLS configured server");
        expect(!NetworkUrlValidation.TryValidateRedirectTarget(originUri, new Uri("https://127.0.0.1/admin"), publicServer, 0, out _, out _),
            "444 B3: redirect to loopback rejected");
        expect(!NetworkUrlValidation.TryValidateRedirectTarget(originUri, new Uri("https://169.254.169.254/latest/meta-data"), publicServer, 0, out _, out _),
            "444 B3: redirect to link-local metadata IP rejected");
        expect(!NetworkUrlValidation.TryValidateRedirectTarget(originUri, new Uri("https://192.168.1.1/router"), publicServer, 0, out _, out _),
            "444 B3: redirect to RFC1918 rejected");
        expect(!NetworkUrlValidation.TryValidateRedirectTarget(originUri, new Uri("file:///etc/passwd"), publicServer, 0, out _, out _),
            "444 B3: redirect to file:// rejected");
        expect(!NetworkUrlValidation.TryValidateRedirectTarget(originUri, null, publicServer, 0, out _, out _),
            "444 B3: redirect missing Location rejected");
        expect(!NetworkUrlValidation.TryValidateRedirectTarget(originUri, new Uri("https://cdn.playersync.io/next"), publicServer, NetworkUrlValidation.MaxRedirectHops, out _, out _),
            "444 B3: redirect at MaxRedirectHops limit rejected");
        expect(NetworkUrlValidation.TryValidateRedirectTarget(new Uri("http://127.0.0.1:5000/a"), new Uri("http://localhost:5000/b"), loopbackServer, 0, out _, out _),
            "444 B3: configured local loopback server allows loopback redirect");
        expect(!NetworkUrlValidation.TryValidateRedirectTarget(new Uri("http://127.0.0.1:5000/a"), new Uri("http://169.254.169.254/meta"), loopbackServer, 0, out _, out _),
            "444 B3: configured local loopback server still rejects link-local redirect");

        // 6. SafeRedirectHandler end-to-end with stub inner handler.
        {
            // Cross-origin redirect follows valid HTTPS hop and strips Authorization/Cookie.
            var seenRequests = new List<(Uri? Uri, string? Auth, string? Cookie)>();
            using var stub = new StubHttpHandler(req =>
            {
                seenRequests.Add((
                    req.RequestUri,
                    req.Headers.Authorization?.ToString(),
                    req.Headers.TryGetValues("Cookie", out var c) ? string.Join(";", c) : null));
                if (req.RequestUri?.Host == "cdn.playersync.io")
                {
                    var r = new HttpResponseMessage(HttpStatusCode.Found);
                    r.Headers.Location = new Uri("https://r2.example.com/blob");
                    return r;
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
            });
            using var handler = new SafeRedirectHandler(stub, () => publicServer);
            using var client = new HttpClient(handler);
            using var reqMsg = new HttpRequestMessage(HttpMethod.Get, "https://cdn.playersync.io/start");
            reqMsg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "secret-token");
            reqMsg.Headers.Add("Cookie", "sid=123");
            using var resp = client.SendAsync(reqMsg).GetAwaiter().GetResult();
            expect(resp.StatusCode == HttpStatusCode.OK && seenRequests.Count == 2
                && seenRequests[0].Auth == "Bearer secret-token"
                && seenRequests[1].Uri?.Host == "r2.example.com"
                && seenRequests[1].Auth == null
                && seenRequests[1].Cookie == null,
                "444 B3: SafeRedirectHandler follows valid HTTPS redirect and strips Authorization/Cookie cross-origin");
        }
        {
            // Same-origin redirect preserves Authorization.
            string? hop2Auth = null;
            using var stub = new StubHttpHandler(req =>
            {
                if (req.RequestUri?.AbsolutePath == "/old")
                {
                    var r = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                    r.Headers.Location = new Uri("/new", UriKind.Relative);
                    return r;
                }
                hop2Auth = req.Headers.Authorization?.ToString();
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
            using var handler = new SafeRedirectHandler(stub, () => publicServer);
            using var client = new HttpClient(handler);
            using var reqMsg = new HttpRequestMessage(HttpMethod.Get, "https://cdn.playersync.io/old");
            reqMsg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "tok");
            using var resp = client.SendAsync(reqMsg).GetAwaiter().GetResult();
            expect(resp.StatusCode == HttpStatusCode.OK && hop2Auth == "Bearer tok",
                "444 B3: SafeRedirectHandler preserves Authorization on same-origin redirect");
        }
        {
            // 302 to private/loopback IP is blocked before sending hop 2.
            var calls = 0;
            using var stub = new StubHttpHandler(_ =>
            {
                calls++;
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("http://169.254.169.254/latest/meta-data");
                return r;
            });
            using var handler = new SafeRedirectHandler(stub, () => publicServer);
            using var client = new HttpClient(handler);
            var blocked = false;
            try
            {
                client.GetAsync("https://cdn.playersync.io/evil").GetAwaiter().GetResult();
            }
            catch (HttpRequestException) { blocked = true; }
            expect(blocked && calls == 1, "444 B3: SafeRedirectHandler blocks SSRF 302 redirect without contacting target");
        }
        {
            // Redirect loop hits MaxRedirectHops and fails closed.
            var calls = 0;
            using var stub = new StubHttpHandler(req =>
            {
                calls++;
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri($"https://cdn.playersync.io/hop/{calls}");
                return r;
            });
            using var handler = new SafeRedirectHandler(stub, () => publicServer);
            using var client = new HttpClient(handler);
            var blocked = false;
            try
            {
                client.GetAsync("https://cdn.playersync.io/hop/0").GetAwaiter().GetResult();
            }
            catch (HttpRequestException) { blocked = true; }
            expect(blocked && calls == NetworkUrlValidation.MaxRedirectHops + 1,
                "444 B3: SafeRedirectHandler enforces MaxRedirectHops limit");
        }
        {
            // POST 302 is not automatically followed.
            var calls = 0;
            using var stub = new StubHttpHandler(_ =>
            {
                calls++;
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("https://cdn.playersync.io/other");
                return r;
            });
            using var handler = new SafeRedirectHandler(stub, () => publicServer);
            using var client = new HttpClient(handler);
            using var resp = client.PostAsync("https://cdn.playersync.io/upload", new StringContent("x")).GetAwaiter().GetResult();
            expect(resp.StatusCode == HttpStatusCode.Found && calls == 1,
                "444 B3: SafeRedirectHandler does not auto-follow POST redirects");
        }

        // 7. Source-level verification of HttpClientProvider and GatewayUtils.
        var providerPath = findSource(["PlayerSync", "WebAPI", "HttpClientProvider.cs"]);
        if (providerPath != null)
        {
            var providerSrc = File.ReadAllText(providerPath);
            expect(providerSrc.Contains("AllowAutoRedirect = false", StringComparison.Ordinal)
                && providerSrc.Contains("ConnectCallback", StringComparison.Ordinal)
                && providerSrc.Contains("ConnectWithIpValidationAsync", StringComparison.Ordinal)
                && providerSrc.Contains("SafeRedirectHandler", StringComparison.Ordinal),
                "444 B3: HttpClientProvider configures AllowAutoRedirect=false, ConnectCallback, and SafeRedirectHandler");
        }

        var gatewayPath = findSource(["PlayerSync", "WebAPI", "SignalR", "GatewayUtils.cs"]);
        if (gatewayPath != null)
        {
            var gatewaySrc = File.ReadAllText(gatewayPath);
            expect(gatewaySrc.Contains("AllowAutoRedirect = false", StringComparison.Ordinal)
                && gatewaySrc.Contains("ConnectWithIpValidationAsync", StringComparison.Ordinal)
                && !gatewaySrc.Contains("new HttpClient\n", StringComparison.Ordinal)
                && !gatewaySrc.Contains("new HttpClient\r\n", StringComparison.Ordinal),
                "444 B3: GatewayUtils uses SocketsHttpHandler with AllowAutoRedirect=false and ConnectWithIpValidationAsync");
        }
    }

    private static void TestApplyTaskCleanup(Action<bool, string> expect, Func<string[], string?> findSource)
    {
        // 1. Per-run ownership removal: only removes matching runId.
        var running = new Dictionary<string, long> { ["pairA"] = 10 };
        expect(!ApplyTaskCleanup.TryRemoveRun(running, "pairA", 9) && running.ContainsKey("pairA"),
            "444 B4: TryRemoveRun does not remove a newer run with a different runId");
        expect(ApplyTaskCleanup.TryRemoveRun(running, "pairA", 10) && !running.ContainsKey("pairA"),
            "444 B4: TryRemoveRun removes the entry when runId matches");
        expect(!ApplyTaskCleanup.TryRemoveRun(running, "pairA", 10),
            "444 B4: TryRemoveRun is a safe no-op when entry is already absent");

        // 2. SafePostApplyDelayAsync tolerates null, cancelled, mid-cancelled, and disposed CTS without throwing.
        {
            var threw = false;
            try
            {
                ApplyTaskCleanup.SafePostApplyDelayAsync(50, null).GetAwaiter().GetResult();
            }
            catch { threw = true; }
            expect(!threw, "444 B4: SafePostApplyDelayAsync tolerates null CTS");
        }
        {
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var threw = false;
            try
            {
                ApplyTaskCleanup.SafePostApplyDelayAsync(5000, cancelled).GetAwaiter().GetResult();
            }
            catch { threw = true; }
            expect(!threw, "444 B4: SafePostApplyDelayAsync tolerates pre-cancelled CTS");
        }
        {
            var disposed = new CancellationTokenSource();
            disposed.Dispose();
            var threw = false;
            try
            {
                ApplyTaskCleanup.SafePostApplyDelayAsync(5000, disposed).GetAwaiter().GetResult();
            }
            catch { threw = true; }
            expect(!threw, "444 B4: SafePostApplyDelayAsync tolerates disposed CTS (ObjectDisposedException)");
        }
        {
            using var midCancel = new CancellationTokenSource();
            var task = ApplyTaskCleanup.SafePostApplyDelayAsync(5000, midCancel);
            midCancel.Cancel();
            var threw = false;
            try
            {
                task.GetAwaiter().GetResult();
            }
            catch { threw = true; }
            expect(!threw, "444 B4: SafePostApplyDelayAsync swallows mid-delay cancellation");
        }
        {
            // Simulated finally ordering: removal happens BEFORE the delay even if CTS cancels.
            var map = new Dictionary<string, long> { ["pairB"] = 1 };
            var order = new List<string>();
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            static async Task RunSimulated(Dictionary<string, long> dict, string key, long id, List<string> events, CancellationTokenSource? delayCts)
            {
                try
                {
                    await Task.Yield();
                    throw new OperationCanceledException();
                }
                catch (OperationCanceledException) { }
                finally
                {
                    if (ApplyTaskCleanup.TryRemoveRun(dict, key, id))
                        events.Add("removed");
                    await ApplyTaskCleanup.SafePostApplyDelayAsync(25, delayCts).ConfigureAwait(false);
                    events.Add("after-delay");
                }
            }

            RunSimulated(map, "pairB", 1, order, cts).GetAwaiter().GetResult();
            expect(!map.ContainsKey("pairB") && order.Count == 2 && order[0] == "removed" && order[1] == "after-delay",
                "444 B4: removal happens before delay and never wedges on cancelled CTS");
        }

        // 3. Source-level check on PairDataApplicationManager.cs.
        var mgrPath = findSource(["PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationManager.cs"]);
        expect(mgrPath != null && File.Exists(mgrPath), "444 B4: PairDataApplicationManager.cs located");
        if (mgrPath != null)
        {
            var src = File.ReadAllText(mgrPath);
            var methodStart = src.IndexOf("private async Task ApplyPairDataAsync(", StringComparison.Ordinal);
            var methodEnd = methodStart >= 0 ? src.IndexOf("private async Task CheckForDeferredPairDataApplication(", methodStart, StringComparison.Ordinal) : -1;
            expect(methodStart >= 0 && methodEnd > methodStart, "444 B4: ApplyPairDataAsync located");
            if (methodStart >= 0 && methodEnd > methodStart)
            {
                var body = src[methodStart..methodEnd];
                var finallyIdx = body.LastIndexOf("finally", StringComparison.Ordinal);
                var finallyBody = finallyIdx >= 0 ? body[finallyIdx..] : string.Empty;
                var removeIdx = finallyBody.IndexOf("TryRemoveRun(", StringComparison.Ordinal);
                var delayIdx = finallyBody.IndexOf("SafePostApplyDelayAsync(", StringComparison.Ordinal);
                expect(removeIdx >= 0 && delayIdx > removeIdx,
                    "444 B4: ApplyPairDataAsync finally removes running task before SafePostApplyDelayAsync");
                expect(!finallyBody.Contains("Task.Delay(", StringComparison.Ordinal),
                    "444 B4: ApplyPairDataAsync finally no longer has raw Task.Delay");
            }
        }
    }

    private static void TestFileSwapValidationAndExpansionBounds(Action<bool, string> expect, Func<string[], string?> findSource)
    {
        // 1. Valid game paths / swap paths pass.
        expect(ValidationUtils.IsPathParseable("chara/equipment/e0001/model/c0101e0001_top.mdl", validateExtension: true),
            "444 B5: valid equipment .mdl path parseable");
        expect(ValidationUtils.IsValidFileSwapPath("chara/equipment/e0001/model/c0101e0001_top.mdl"),
            "444 B5: valid equipment .mdl swap path accepted");
        expect(ValidationUtils.IsValidFileSwapPath("chara/ex1/equipment/e0001/vfx/eff.avfx"),
            "444 B5: valid expansion .avfx swap path accepted");
        expect(ValidationUtils.IsValidFileSwapPath("sound/psync/muted_by_playersync.scd"),
            "444 B5: mute target .scd swap path accepted");
        expect(ValidationUtils.IsValidFileSwapPath("bgcommon/world/common/texture/white.tex"),
            "444 B5: bgcommon .tex swap path accepted");
        expect(ValidationUtils.IsValidSwapGamePath("chara/human/c0101/obj/body/b0001/material/v0001/mt_c0101b0001_a.mtrl"),
            "444 B5: valid swap source game path accepted");

        // 2. Rooted, UNC, traversal, malformed, and bad-extension paths are rejected.
        string?[] badSwapPaths =
        [
            null,
            "",
            "   ",
            @"C:\Windows\System32\evil.tex",
            "C:/Windows/System32/evil.tex",
            @"F:\Secret\file.mdl",
            @"\\attacker\share\evil.tex",
            "//attacker/share/evil.tex",
            "/etc/passwd",
            "/chara/equipment/e0001/a.tex",
            "chara/../../Windows/System32/evil.tex",
            "chara/a/../b/file.tex",
            "../chara/a.tex",
            "chara/a/..",
            "chara/foo..bar/a.tex",
            "chara/./a.tex",
            "chara/a/.",
            "chara//a.tex",
            "chara/a/",
            @"chara\equipment\a.tex",
            "chara/equipment/a:stream.tex",
            "chara.tex",
            "chara/equipment/e0001/payload.exe",
            "chara/equipment/e0001/payload.dll",
            "unknown/folder/file.tex",
        ];
        foreach (var bad in badSwapPaths)
        {
            expect(!ValidationUtils.IsValidFileSwapPath(bad),
                $"444 B5: invalid swap path rejected: {bad ?? "<null>"}");
        }

        // Also check IsPathParseable directly rejects rooted/UNC/traversal even with validateExtension: false.
        expect(!ValidationUtils.IsPathParseable("chara/../../evil", validateExtension: false),
            "444 B5: IsPathParseable rejects '..' traversal even without extension validation");
        expect(!ValidationUtils.IsPathParseable(@"\\server\share\x", validateExtension: false),
            "444 B5: IsPathParseable rejects UNC path");
        expect(!ValidationUtils.IsPathParseable(@"C:\Windows\x", validateExtension: false),
            "444 B5: IsPathParseable rejects Windows rooted drive path");
        expect(!ValidationUtils.IsPathParseable("/etc/passwd", validateExtension: false),
            "444 B5: IsPathParseable rejects Unix rooted path");
        expect(!ValidationUtils.IsPathParseable("chara/./a", validateExtension: false),
            "444 B5: IsPathParseable rejects single-dot segment");

        // 3. Expansion ID parsing and bounds safety (chara/ex-1/... must not crash!).
        var expNames = new[]
        {
            "A Realm Reborn", "Heavensward", "Stormblood", "Shadowbringers", "Endwalker", "Dawntrail", "Evercold"
        };
        var negId = ValidationUtils.ParseExpansionId("chara/ex-1/model/a.mdl");
        expect(negId == -1, "444 B5: ParseExpansionId parses chara/ex-1/... as -1");
        expect(!ValidationUtils.IsExpansionInstalled(ulong.MaxValue, -1),
            "444 B5: IsExpansionInstalled(-1) returns false (no bit-shift wrap)");
        expect(!ValidationUtils.IsExpansionInstalled(ulong.MaxValue, 64),
            "444 B5: IsExpansionInstalled(64) returns false (no modulo-64 wrap to base game)");
        expect(!ValidationUtils.IsExpansionInstalled(ulong.MaxValue, int.MinValue),
            "444 B5: IsExpansionInstalled(int.MinValue) returns false");
        expect(ValidationUtils.IsExpansionInstalled(0b11UL, 0) && ValidationUtils.IsExpansionInstalled(0b11UL, 1) && !ValidationUtils.IsExpansionInstalled(0b11UL, 2),
            "444 B5: IsExpansionInstalled accepts installed valid expansion bits and rejects uninstalled");
        expect(ValidationUtils.FormatExpansionName(-1, expNames) == "-1",
            "444 B5: FormatExpansionName(-1) returns '-1' without IndexOutOfRangeException");
        expect(ValidationUtils.FormatExpansionName(int.MinValue, expNames) == int.MinValue.ToString(),
            "444 B5: FormatExpansionName(int.MinValue) does not throw");
        expect(ValidationUtils.FormatExpansionName(0, expNames) == "A Realm Reborn",
            "444 B5: FormatExpansionName(0) returns 'A Realm Reborn'");
        expect(ValidationUtils.FormatExpansionName(expNames.Length, expNames) == expNames.Length.ToString(),
            "444 B5: FormatExpansionName(Length) returns numeric string without IndexOutOfRangeException");
        expect(ValidationUtils.ParseExpansionId(string.Empty) == 0,
            "444 B5: ParseExpansionId handles empty string safely");

        // 4. Source-level check across all FileSwap entry points.
        foreach (var rel in new[]
        {
            new[] { "PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs" },
            new[] { "PlayerSync", "Services", "CharaData", "CharaDataFileHandler.cs" },
            new[] { "PlayerSync", "Services", "CharaData", "CharaDataManager.cs" },
        })
        {
            var path = findSource(rel);
            expect(path != null && File.ReadAllText(path).Contains("IsValidFileSwapPath(", StringComparison.Ordinal),
                $"444 B5: {rel[^1]} enforces ValidationUtils.IsValidFileSwapPath on file swaps");
        }
    }

    private static void TestDiscordOAuthLinkValidation(Action<bool, string> expect, Func<string[], string?> findSource)
    {
        // Valid absolute https URIs with host.
        expect(NetworkUrlValidation.TryValidateOAuthLinkUri(new Uri("https://discord.com/api/oauth2/authorize"), out _),
            "444 B6: valid https Discord OAuth URI allowed");
        expect(NetworkUrlValidation.TryValidateOAuthLinkUrl("https://auth.playersync.io/oauth/start?foo=bar", out var okUri, out _)
            && okUri?.Host == "auth.playersync.io",
            "444 B6: valid https OAuth URL with query allowed");

        // Disallowed schemes, relative, null, userinfo, and malformed URIs.
        expect(!NetworkUrlValidation.TryValidateOAuthLinkUri(null, out _),
            "444 B6: null URI rejected");
        expect(!NetworkUrlValidation.TryValidateOAuthLinkUri(new Uri("http://discord.com/api/oauth2/authorize"), out _),
            "444 B6: http:// URI rejected");
        expect(!NetworkUrlValidation.TryValidateOAuthLinkUri(new Uri("file:///C:/Windows/System32/calc.exe"), out _),
            "444 B6: file:/// URI rejected");
        expect(!NetworkUrlValidation.TryValidateOAuthLinkUri(new Uri("file://attacker/share/run.exe"), out _),
            "444 B6: file:// UNC URI rejected");
        expect(!NetworkUrlValidation.TryValidateOAuthLinkUri(new Uri("javascript:alert(1)"), out _),
            "444 B6: javascript: URI rejected");
        expect(!NetworkUrlValidation.TryValidateOAuthLinkUri(new Uri("ftp://example.com/file"), out _),
            "444 B6: ftp:// URI rejected");
        expect(!NetworkUrlValidation.TryValidateOAuthLinkUri(new Uri("mailto:test@example.com"), out _),
            "444 B6: mailto: URI rejected");
        expect(!NetworkUrlValidation.TryValidateOAuthLinkUri(new Uri("/oauth/start", UriKind.Relative), out _),
            "444 B6: relative URI starting with / rejected");
        expect(!NetworkUrlValidation.TryValidateOAuthLinkUri(new Uri("calc.exe", UriKind.Relative), out _),
            "444 B6: relative executable name rejected");
        expect(!NetworkUrlValidation.TryValidateOAuthLinkUri(new Uri("https://user:pass@discord.com/oauth"), out _),
            "444 B6: https URI with userinfo rejected");

        foreach (var raw in new[] { "", "   ", "not a uri", "https://", "https://discord.com/a\r\nb", "https://discord.com/a b", "ms-msdt:/id" })
        {
            expect(!NetworkUrlValidation.TryValidateOAuthLinkUrl(raw, out _, out _),
                $"444 B6: malformed/unsafe raw OAuth URL rejected: {raw.Replace("\r", "\\r").Replace("\n", "\\n")}");
        }

        // Source-level check on ServerConfigurationManager.cs.
        var scmPath = findSource(["PlayerSync", "Services", "ServerConfiguration", "ServerConfigurationManager.cs"]);
        expect(scmPath != null && File.Exists(scmPath), "444 B6: ServerConfigurationManager.cs located");
        if (scmPath != null)
        {
            var src = File.ReadAllText(scmPath);
            var oauthIdx = src.IndexOf("GetDiscordOAuthToken(", StringComparison.Ordinal);
            var openIdx = oauthIdx >= 0 ? src.IndexOf("Util.OpenLink(", oauthIdx, StringComparison.Ordinal) : -1;
            var validateIdx = oauthIdx >= 0 ? src.IndexOf("TryValidateOAuthLinkUri(", oauthIdx, StringComparison.Ordinal) : -1;
            expect(oauthIdx >= 0 && validateIdx > oauthIdx && openIdx > validateIdx,
                "444 B6: GetDiscordOAuthToken validates discordAuthUri via TryValidateOAuthLinkUri before Util.OpenLink");
            var checkIdx = src.IndexOf("CheckDiscordOAuth(", StringComparison.Ordinal);
            var checkValidateIdx = checkIdx >= 0 ? src.IndexOf("TryValidateOAuthLinkUri(", checkIdx, StringComparison.Ordinal) : -1;
            expect(checkIdx >= 0 && checkValidateIdx > checkIdx && checkValidateIdx < oauthIdx,
                "444 B6: CheckDiscordOAuth validates server-supplied URI via TryValidateOAuthLinkUri");
        }
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_responder(request));
        }
    }
}
