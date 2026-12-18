using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace MareSynchronos.WebAPI.SignalR;

/// <summary>
/// 1.15.6.440 (P2 + P4): DNS TXT gateway label validation and server-supplied download URL validation.
/// Pure (no game or service types) so it is unit-tested in the harness.
/// </summary>
public static class NetworkUrlValidation
{
    public enum HostFamily
    {
        Public,
        Loopback,
        Private,
        LinkLocal,
        Unspecified,
        Multicast,
        Reserved,
    }

    /// <summary>
    /// 1.15.6.440 (P2): a gateway host label from DNS TXT / CSV must be a single valid DNS label:
    /// 1-63 ASCII letters, digits, or hyphen, not starting or ending with a hyphen, no dots/slashes/ports.
    /// </summary>
    public static bool IsValidDnsLabel(string? label)
    {
        if (string.IsNullOrEmpty(label) || label.Length > 63)
            return false;

        if (label[0] == '-' || label[^1] == '-')
            return false;

        foreach (var c in label)
        {
            bool ok = (c >= 'a' && c <= 'z')
                || (c >= 'A' && c <= 'Z')
                || (c >= '0' && c <= '9')
                || c == '-';
            if (!ok) return false;
        }

        return true;
    }

    /// <summary>
    /// 1.15.6.440 (P4): validates a server-supplied download URL.
    /// Requires https and rejects loopback, private (RFC1918, CGNAT 100.64/10, fc00::/7), link-local (169.254/16, fe80::/10),
    /// unspecified, multicast and reserved hosts (literal IPs and localhost hostnames; no DNS resolution).
    /// Explicit local-testing exception: http is permitted ONLY when <paramref name="configuredServiceUri"/> uses http/ws,
    /// and a non-public host family is permitted ONLY when <paramref name="configuredServiceUri"/> is in that exact same
    /// host family (e.g. local loopback test server may serve loopback download URLs, never link-local or RFC1918).
    /// </summary>
    public static bool TryValidateDownloadUrl(string? rawUrl, Uri? configuredServiceUri, out Uri? validatedUri, out string reason)
    {
        validatedUri = null;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            reason = "empty URL";
            return false;
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
        {
            reason = "malformed absolute URL";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            reason = "URL must not contain userinfo";
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            reason = "missing host";
            return false;
        }

        bool isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        bool isHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        if (!isHttps && !isHttp)
        {
            reason = $"disallowed scheme '{uri.Scheme}'";
            return false;
        }

        if (isHttp && !IsCleartextServiceUri(configuredServiceUri))
        {
            reason = "cleartext http download URL rejected (configured server requires TLS)";
            return false;
        }

        var targetFamily = ClassifyHost(uri);
        if (targetFamily != HostFamily.Public)
        {
            var configuredFamily = configuredServiceUri != null ? ClassifyHost(configuredServiceUri) : HostFamily.Public;
            if (configuredServiceUri == null || configuredFamily != targetFamily)
            {
                reason = $"disallowed {targetFamily.ToString().ToLowerInvariant()} host";
                return false;
            }
        }

        validatedUri = uri;
        reason = string.Empty;
        return true;
    }

    /// <summary>1.15.6.440 (P4): strips query string, fragment and userinfo from a URL before logging.</summary>
    public static string RedactUrlForLog(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return "<empty>";
        if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
        {
            var authority = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
            return $"{uri.Scheme}://{authority}{uri.AbsolutePath}";
        }
        var q = rawUrl.IndexOfAny(['?', '#']);
        return q >= 0 ? rawUrl[..q] : rawUrl;
    }

    /// <summary>1.15.6.440 (R3): Uri overload that strips query string, fragment and userinfo before logging.</summary>
    public static string RedactUrlForLog(Uri? uri)
    {
        if (uri == null) return "<empty>";
        if (uri.IsAbsoluteUri)
        {
            var authority = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
            return $"{uri.Scheme}://{authority}{uri.AbsolutePath}";
        }
        return RedactUrlForLog(uri.OriginalString);
    }

    /// <summary>1.15.6.440 (R3): maximum characters of an HTTP error body written to logs.</summary>
    public const int MaxErrorBodyLogChars = 512;

    /// <summary>1.15.6.440 (R3): caps a logged HTTP error body to at most <paramref name="maxLength"/> characters (512 default).</summary>
    public static string TruncateForLog(string? text, int maxLength = MaxErrorBodyLogChars)
    {
        if (string.IsNullOrEmpty(text) || maxLength <= 0) return string.Empty;
        if (text.Length <= maxLength) return text;
        const string suffix = "...";
        if (maxLength <= suffix.Length) return text[..maxLength];
        return string.Concat(text.AsSpan(0, maxLength - suffix.Length), suffix);
    }

    public static HostFamily ClassifyHost(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var host = uri.IdnHost.Trim('[', ']');
        // Strip IPv6 zone ID (e.g. fe80::1%eth0) before IPAddress.TryParse.
        var pct = host.IndexOf('%');
        if (pct >= 0) host = host[..pct];

        if (IPAddress.TryParse(host, out var ip))
            return ClassifyIp(ip);

        // Hostname-only check (never resolve DNS).
        var normalized = host.TrimEnd('.').ToLowerInvariant();
        if (normalized == "localhost" || normalized.EndsWith(".localhost", StringComparison.Ordinal))
            return HostFamily.Loopback;

        return HostFamily.Public;
    }

    public static HostFamily ClassifyIp(IPAddress ip)
    {
        ArgumentNullException.ThrowIfNull(ip);

        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            ip.TryWriteBytes(b, out _);

            if (b[0] == 0) return HostFamily.Unspecified;                         // 0.0.0.0/8
            if (b[0] == 127) return HostFamily.Loopback;                          // 127.0.0.0/8
            if (b[0] == 10) return HostFamily.Private;                            // 10.0.0.0/8 (RFC1918)
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return HostFamily.Private; // 172.16.0.0/12 (RFC1918)
            if (b[0] == 192 && b[1] == 168) return HostFamily.Private;            // 192.168.0.0/16 (RFC1918)
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return HostFamily.Private; // 100.64.0.0/10 (CGNAT RFC6598)
            if (b[0] == 169 && b[1] == 254) return HostFamily.LinkLocal;          // 169.254.0.0/16 (RFC3927)
            if (b[0] >= 224 && b[0] <= 239) return HostFamily.Multicast;          // 224.0.0.0/4
            if (b[0] >= 240) return HostFamily.Reserved;                          // 240.0.0.0/4 + 255.255.255.255
            return HostFamily.Public;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.Equals(IPAddress.IPv6None)) return HostFamily.Unspecified;     // ::
            if (IPAddress.IsLoopback(ip)) return HostFamily.Loopback;             // ::1

            Span<byte> b = stackalloc byte[16];
            ip.TryWriteBytes(b, out _);

            // IPv4-compatible IPv6 (::w.x.y.z, deprecated) — check embedded IPv4 so ::127.0.0.1 / ::10.0.0.1 cannot bypass.
            bool allZeroPrefix = true;
            for (var i = 0; i < 12; i++)
            {
                if (b[i] != 0) { allZeroPrefix = false; break; }
            }
            if (allZeroPrefix)
                return ClassifyIp(new IPAddress(b[12..16]));

            if ((b[0] & 0xFE) == 0xFC) return HostFamily.Private;                 // fc00::/7 (ULA)
            if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return HostFamily.LinkLocal; // fe80::/10
            if (b[0] == 0xFF) return HostFamily.Multicast;                        // ff00::/8
            return HostFamily.Public;
        }

        return HostFamily.Reserved;
    }

    /// <summary>1.15.6.444 (Blocker 3): maximum manual redirect hops followed for GET/HEAD requests.</summary>
    public const int MaxRedirectHops = 5;

    /// <summary>
    /// 1.15.6.444 (Blocker 3): checks whether a resolved IP address is allowed under the same policy as
    /// <see cref="TryValidateDownloadUrl"/>, reusing <see cref="ClassifyIp"/> and <see cref="ClassifyHost"/>.
    /// </summary>
    public static bool IsIpAllowed(IPAddress ip, Uri? configuredServiceUri, out string reason)
    {
        ArgumentNullException.ThrowIfNull(ip);

        var targetFamily = ClassifyIp(ip);
        if (targetFamily != HostFamily.Public)
        {
            var configuredFamily = configuredServiceUri != null ? ClassifyHost(configuredServiceUri) : HostFamily.Public;
            if (configuredServiceUri == null || configuredFamily != targetFamily)
            {
                reason = $"disallowed {targetFamily.ToString().ToLowerInvariant()} IP address";
                return false;
            }
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>
    /// 1.15.6.444 (Blocker 3): validates ALL DNS-resolved addresses for a host. Fails closed if the list is empty
    /// or if ANY resolved address is disallowed under <see cref="IsIpAllowed"/>.
    /// </summary>
    public static bool AreResolvedAddressesAllowed(IReadOnlyList<IPAddress>? addresses, Uri? configuredServiceUri, out string reason)
    {
        if (addresses == null || addresses.Count == 0)
        {
            reason = "DNS resolution returned no addresses";
            return false;
        }

        for (var i = 0; i < addresses.Count; i++)
        {
            if (!IsIpAllowed(addresses[i], configuredServiceUri, out reason))
                return false;
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>1.15.6.444 (Blocker 3): returns true for HTTP 3xx redirect status codes that carry a Location header.</summary>
    public static bool IsRedirectStatusCode(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;

    /// <summary>1.15.6.444 (Blocker 3): true when two absolute URIs share scheme, host and port.</summary>
    public static bool IsSameOrigin(Uri a, Uri b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        return a.IsAbsoluteUri && b.IsAbsoluteUri
            && string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase)
            && a.Port == b.Port;
    }

    /// <summary>
    /// 1.15.6.444 (Blocker 3): validates a redirect hop against <see cref="MaxRedirectHops"/> and
    /// <see cref="TryValidateDownloadUrl"/> before following it.
    /// </summary>
    public static bool TryValidateRedirectTarget(
        Uri currentUri,
        Uri? locationHeader,
        Uri? configuredServiceUri,
        int redirectCount,
        out Uri? nextUri,
        out string reason)
    {
        nextUri = null;
        ArgumentNullException.ThrowIfNull(currentUri);

        if (redirectCount >= MaxRedirectHops)
        {
            reason = $"redirect limit ({MaxRedirectHops}) exceeded";
            return false;
        }

        if (locationHeader == null)
        {
            reason = "redirect response missing Location header";
            return false;
        }

        Uri resolved;
        if (locationHeader.IsAbsoluteUri)
        {
            resolved = locationHeader;
        }
        else if (!Uri.TryCreate(currentUri, locationHeader, out resolved!))
        {
            reason = "malformed relative redirect Location";
            return false;
        }

        if (!TryValidateDownloadUrl(resolved.AbsoluteUri, configuredServiceUri, out nextUri, out reason))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// 1.15.6.444 (Blocker 3): SocketsHttpHandler ConnectCallback implementation that resolves DNS, checks every
    /// resolved IP via <see cref="ClassifyIp"/>, and connects directly to a validated IP so DNS rebinding cannot occur.
    /// Fails closed on DNS errors and disposes sockets on failure, rejection, or cancellation.
    /// </summary>
    public static async ValueTask<Stream> ConnectWithIpValidationAsync(
        string host,
        int port,
        Uri? configuredServiceUri,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(host))
        {
            throw new HttpRequestException("Blocked connection: empty host");
        }

        IPAddress[] addresses;
        var trimmedHost = host.Trim('[', ']');
        if (IPAddress.TryParse(trimmedHost, out var literalIp))
        {
            addresses = [literalIp];
        }
        else
        {
            try
            {
                addresses = dnsResolver != null
                    ? await dnsResolver(host, cancellationToken).ConfigureAwait(false)
                    : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new HttpRequestException($"DNS resolution failed for '{host}': {ex.Message}", ex);
            }
        }

        if (!AreResolvedAddressesAllowed(addresses, configuredServiceUri, out var reason))
        {
            throw new HttpRequestException($"Blocked connection to '{host}': {reason}");
        }

        Exception? lastError = null;
        foreach (var address in addresses)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
            };
            try
            {
                await socket.ConnectAsync(address, port, cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException)
            {
                socket.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                socket.Dispose();
                lastError = ex;
            }
        }

        throw new HttpRequestException(
            $"Failed to connect to '{host}:{port}': {lastError?.Message ?? "no reachable addresses"}",
            lastError);
    }

    /// <summary>
    /// 1.15.6.444 (Blocker 6): validates a server-supplied Discord OAuth URI before passing it to Util.OpenLink
    /// (UseShellExecute = true). Requires an absolute https URI with a non-empty host, no userinfo, and no control/whitespace chars.
    /// </summary>
    public static bool TryValidateOAuthLinkUri(Uri? uri, out string reason)
    {
        if (uri == null)
        {
            reason = "URI is null";
            return false;
        }

        if (!uri.IsAbsoluteUri)
        {
            reason = "URI must be absolute";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            reason = $"disallowed scheme '{uri.Scheme}' (https required)";
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            reason = "missing host";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            reason = "URI must not contain userinfo";
            return false;
        }

        var text = uri.AbsoluteUri;
        foreach (var ch in text)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                reason = "URI contains invalid whitespace or control character";
                return false;
            }
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var reparsed)
            || !string.Equals(reparsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(reparsed.Host))
        {
            reason = "malformed URI";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>1.15.6.444 (Blocker 6): string overload of <see cref="TryValidateOAuthLinkUri"/>.</summary>
    public static bool TryValidateOAuthLinkUrl(string? rawUrl, out Uri? validatedUri, out string reason)
    {
        validatedUri = null;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            reason = "empty URI";
            return false;
        }

        foreach (var ch in rawUrl)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                reason = "URI contains invalid whitespace or control character";
                return false;
            }
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var parsed))
        {
            reason = "malformed URI";
            return false;
        }

        if (!TryValidateOAuthLinkUri(parsed, out reason))
            return false;

        validatedUri = parsed;
        return true;
    }

    private static bool IsCleartextServiceUri(Uri? uri)
    {
        if (uri == null) return false;
        return string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// 1.15.6.444 (Blocker 3): DelegatingHandler that pairs with SocketsHttpHandler (AllowAutoRedirect = false) to manually
/// follow GET/HEAD redirects while re-validating every hop through <see cref="NetworkUrlValidation.TryValidateRedirectTarget"/>
/// and stripping sensitive headers on cross-origin redirects.
/// </summary>
public sealed class SafeRedirectHandler : DelegatingHandler
{
    private readonly Func<Uri?>? _configuredServiceUriProvider;

    public SafeRedirectHandler(HttpMessageHandler innerHandler, Func<Uri?>? configuredServiceUriProvider = null)
        : base(innerHandler)
    {
        _configuredServiceUriProvider = configuredServiceUriProvider;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var currentRequest = request;
        var ownsCurrentRequest = false;
        var redirectCount = 0;

        try
        {
            while (true)
            {
                var response = await base.SendAsync(currentRequest, cancellationToken).ConfigureAwait(false);
                if (currentRequest.RequestUri == null
                    || !NetworkUrlValidation.IsRedirectStatusCode(response.StatusCode)
                    || (currentRequest.Method != HttpMethod.Get && currentRequest.Method != HttpMethod.Head))
                {
                    return response;
                }

                var configuredUri = _configuredServiceUriProvider?.Invoke();
                var location = response.Headers.Location;
                if (!NetworkUrlValidation.TryValidateRedirectTarget(
                    currentRequest.RequestUri, location, configuredUri, redirectCount, out var nextUri, out var reason))
                {
                    response.Dispose();
                    throw new HttpRequestException(
                        $"Blocked redirect from {NetworkUrlValidation.RedactUrlForLog(currentRequest.RequestUri)} to {NetworkUrlValidation.RedactUrlForLog(location)}: {reason}");
                }

                response.Dispose();
                redirectCount++;

                var nextRequest = CloneForRedirect(currentRequest, nextUri!);
                if (ownsCurrentRequest)
                {
                    currentRequest.Dispose();
                }
                currentRequest = nextRequest;
                ownsCurrentRequest = true;
            }
        }
        catch
        {
            if (ownsCurrentRequest)
            {
                currentRequest.Dispose();
            }
            throw;
        }
    }

    private static HttpRequestMessage CloneForRedirect(HttpRequestMessage original, Uri nextUri)
    {
        var clone = new HttpRequestMessage(original.Method, nextUri)
        {
            Version = original.Version,
            VersionPolicy = original.VersionPolicy,
        };

        var sameOrigin = original.RequestUri != null && NetworkUrlValidation.IsSameOrigin(original.RequestUri, nextUri);
        foreach (var header in original.Headers)
        {
            if (!sameOrigin
                && (string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(header.Key, "Cookie", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(header.Key, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        foreach (var option in original.Options)
        {
            ((IDictionary<string, object?>)clone.Options).TryAdd(option.Key, option.Value);
        }

        return clone;
    }
}
