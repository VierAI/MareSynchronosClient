using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.WebAPI.Files;

// 1.15.6.443: DJ / sound-only fixes:
//  1. Pair-level whitelisted-sound priority (TierOf, DefersForNotDrawn, budget hold order, batch/apply/status tiering)
//  2. 8 s verify window, late-load cancel of pending fallback redraw (no leak to unrelated redraws), post-redraw FullRestart + 2nd verify, max 1 retry
//  3. Transient mid-loop sender sound removal without full redraw vs mute/blacklist/filter removal (still redraws)
//  4. Targeted internal-only sound-switch diagnostics (rate-limited, path-safe, #if PSYNC_INTERNAL)
internal static class Build443Tests
{
    public static void Run(Action<bool, string> expect, Func<string[], string?> findSource)
    {
        TestPairLevelWhitelistPriority(expect, findSource);
        TestSoundOnlyVerifyAndFallback(expect, findSource);
        TestTransientMidLoopSoundRemoval(expect, findSource);
        TestSoundSwitchDiagnostics(expect, findSource);
    }

    private static void TestPairLevelWhitelistPriority(Action<bool, string> expect, Func<string[], string?> findSource)
    {
        var wlCalls = 0;
        bool HasWl() { wlCalls++; return true; }

        // PairSoundBoost short-circuits when option is off.
        expect(!PriorityTiers.PairSoundBoost(false, HasWl) && wlCalls == 0,
            "443-1: PairSoundBoost is false and does not evaluate whitelist when option is off");
        expect(PriorityTiers.PairSoundBoost(true, HasWl) && wlCalls == 1,
            "443-1: PairSoundBoost is true when option is on and pair has a whitelisted sound");
        expect(!PriorityTiers.PairSoundBoost(true, () => false),
            "443-1: PairSoundBoost is false when pair has no whitelisted sound");

        // PairTier: non-listed DJ boosted to tier 0 (Listed) only when option is on and pair has whitelisted sound.
        var djTierOn = PriorityTiers.PairTier(listed: false, inGameFriend: false, partyMember: false, directSync: false,
            prioritizeWhitelistedSound: true, hasWhitelistedSound: () => true);
        var djTierOff = PriorityTiers.PairTier(listed: false, inGameFriend: false, partyMember: false, directSync: false,
            prioritizeWhitelistedSound: false, hasWhitelistedSound: () => true);
        var nonDjTierOn = PriorityTiers.PairTier(listed: false, inGameFriend: false, partyMember: false, directSync: false,
            prioritizeWhitelistedSound: true, hasWhitelistedSound: () => false);
        var directNoWl = PriorityTiers.PairTier(listed: false, inGameFriend: false, partyMember: false, directSync: true,
            prioritizeWhitelistedSound: true, hasWhitelistedSound: () => false);
        expect(djTierOn == PriorityTiers.Listed,
            "443-1: whitelisted-sound DJ gets pair-level tier 0 (Listed) when option is on");
        expect(djTierOff == PriorityTiers.Everyone,
            "443-1: with option off, whitelisted-sound DJ stays at their normal tier (Everyone)");
        expect(nonDjTierOn == PriorityTiers.Everyone && directNoWl == PriorityTiers.DirectSync,
            "443-1: players without a whitelisted sound keep their normal tier when option is on");

        // DefersForNotDrawn: boosted DJ (tier 0) is never deferred while not drawn; option off / non-DJ still defers.
        expect(!PriorityTiers.DefersForNotDrawn(isNotDrawn: true, djTierOn),
            "443-1: boosted DJ (tier 0) is never deferred while not drawn");
        expect(PriorityTiers.DefersForNotDrawn(isNotDrawn: true, djTierOff),
            "443-1: with option off, non-listed DJ (tier 4) still defers while not drawn");
        expect(PriorityTiers.DefersForNotDrawn(isNotDrawn: true, directNoWl),
            "443-1: direct sync without whitelisted sound (tier 3) still defers while not drawn");
        expect(!PriorityTiers.DefersForNotDrawn(isNotDrawn: false, djTierOff),
            "443-1: drawn players are never deferred");

        // Budget hold order: boosted DJ (tier 0) sorts ahead of friends, party, direct, and everyone even if far & expensive.
        var candidatesBoosted = new[]
        {
            new PSyncBudgetOrder.Candidate("zone1", PriorityTiers.Everyone, 1f, 10L * 1024 * 1024, true),
            new PSyncBudgetOrder.Candidate("direct1", PriorityTiers.DirectSync, 2f, 20L * 1024 * 1024, true),
            new PSyncBudgetOrder.Candidate("party1", PriorityTiers.PartyMember, 3f, 30L * 1024 * 1024, true),
            new PSyncBudgetOrder.Candidate("friend1", PriorityTiers.InGameFriend, 4f, 40L * 1024 * 1024, true),
            new PSyncBudgetOrder.Candidate("dj", djTierOn, 99f, 500L * 1024 * 1024, false),
        };
        var nearOrder = PSyncBudgetOrder.Order(candidatesBoosted, c => c, PSyncBudgetOrder.NearestFirst);
        var cheapOrder = PSyncBudgetOrder.Order(candidatesBoosted, c => c, PSyncBudgetOrder.CheapestFirst);
        expect(nearOrder[0].Uid == "dj" && cheapOrder[0].Uid == "dj",
            "443-1: boosted DJ (tier 0) orders first in memory budget (both NearestFirst and CheapestFirst)");

        // With option off, the far/expensive DJ is at tier 4 and orders last (held first).
        var candidatesUnboosted = candidatesBoosted.Select(c => c.Uid == "dj" ? c with { Tier = djTierOff } : c).ToArray();
        var unboostedNear = PSyncBudgetOrder.Order(candidatesUnboosted, c => c, PSyncBudgetOrder.NearestFirst);
        expect(unboostedNear[^1].Uid == "dj",
            "443-1: with option off, non-listed far DJ sorts last in memory budget (held first)");

        // Source wiring pins.
        var qF = findSource(["PlayerSync", "WebAPI", "Files", "DownloadPriorityQueue.cs"]);
        var crF = findSource(["PlayerSync", "Services", "Crowd", "PSyncCrowd.cs"]);
        var fdmF = findSource(["PlayerSync", "WebAPI", "Files", "FileDownloadManager.cs"]);
        var mgrF = findSource(["PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationManager.cs"]);
        var ipcF = findSource(["PlayerSync", "Interop", "Ipc", "PSyncDebugIpc.cs"]);
        expect(qF != null && crF != null && fdmF != null && mgrF != null && ipcF != null, "443-1: priority sources found");
        if (qF != null && crF != null && fdmF != null && mgrF != null && ipcF != null)
        {
            var q = File.ReadAllText(qF).Replace("\r\n", "\n");
            var cr = File.ReadAllText(crF).Replace("\r\n", "\n");
            var fdm = File.ReadAllText(fdmF).Replace("\r\n", "\n");
            var mgr = File.ReadAllText(mgrF).Replace("\r\n", "\n");
            var ipc = File.ReadAllText(ipcF).Replace("\r\n", "\n");

            expect(q.Contains("PriorityTiers.PairSoundBoost(cfg.NoisesPrioritizeWhitelistedSound, () => pair.PSyncHasWhitelistedSound)")
                && q.Contains("PriorityTiers.SoundBoost(cfg.NoisesPrioritizeWhitelistedSound, () => pair.PSyncIsSoundFile(fileHash), () => pair.PSyncHasWhitelistedSound)"),
                "443-1: DownloadPriorityQueue applies pair-level PairSoundBoost and keeps per-file SoundBoost intact");
            expect(cr.Contains("public static int TierOf(Pair pair) => DownloadPriorityQueue.Instance?.GetTier(pair) ?? PriorityTiers.Everyone;")
                && cr.Contains("PriorityTiers.DefersForNotDrawn(IsNotDrawn(pair.UserData.UID), TierOf(pair))"),
                "443-1: PSyncCrowd.TierOf and DefersForNotDrawn use the pair-level tier");
            expect(fdm.Contains("var batchTier = _orchestrator.GetTier(batchInfo);")
                && fdm.Contains("Logger.LogInformation(\"Priority tier {tier} ({tierName}) for {pair}: {count} file(s)\", batchTier, PriorityTiers.Name(batchTier),"),
                "443-1: batch log line uses boosted batchTier from GetTier(batchInfo)");
            expect(mgr.Contains("pair.PSyncTrackWhitelistedSounds(dto.CharaData);")
                && mgr.Contains("var tier = q.GetTier(pair);")
                && mgr.Contains("if ((allow == null || running[t] < allow[t]) && t < bestTier)"),
                "443-1: PairDataApplicationManager notes whitelisted sounds early, prioritizes best tier in apply queue, and shows boosted tier in QueueSuffix");
            expect(ipc.Contains("var tier = q?.GetTier(pair);") && ipc.Contains("row[\"tier\"] = tier;"),
                "443-1: status/debug IPC uses pair-level GetTier(pair)");
        }
    }

    private static void TestSoundOnlyVerifyAndFallback(Action<bool, string> expect, Func<string[], string?> findSource)
    {
        // 8 s verify window & retry bounds.
        expect(SoundOnlyRefreshRule.VerifyTimeoutMs == 8000, "443-2: VerifyTimeoutMs is 8000 ms (8.0 s)");
        expect(SoundOnlyRefreshRule.MaxVerifyAttempts == 2, "443-2: MaxVerifyAttempts is 2 (initial + at most 1 retry)");
        expect(SoundOnlyRefreshRule.CanRetry(1) && !SoundOnlyRefreshRule.CanRetry(2) && !SoundOnlyRefreshRule.CanRetry(3),
            "443-2: CanRetry allows attempt 1 only, stops at attempt 2+");
        expect(SoundOnlyRefreshRule.ShouldRedraw(SoundOnlyVerifyResult.Timeout, poseSkipped: false, attempt: 1),
            "443-2: attempt 1 timeout without poseSkip triggers fallback redraw");
        expect(!SoundOnlyRefreshRule.ShouldRedraw(SoundOnlyVerifyResult.Timeout, poseSkipped: false, attempt: 2),
            "443-2: attempt 2 timeout never triggers another redraw (no infinite loop)");
        expect(!SoundOnlyRefreshRule.ShouldRedraw(SoundOnlyVerifyResult.Timeout, poseSkipped: true, attempt: 1),
            "443-2: seated/posed character never redraws on timeout");

        // Post-fallback redraw emote restart policy: FullRestart instead of bare Replay, still respecting pose guards.
        expect(EmoteRestartPolicy.Decide(redrawn: true, userReapply: false, soundRestore: false, soundOnlyNoRedraw: false, dataHasSound: true, soundOnlyFallbackRedraw: true) == EmoteRestartKind.FullRestart,
            "443-2: sound-only fallback forced redraw uses FullRestart instead of bare Replay");
        expect(EmoteRestartPolicy.Decide(redrawn: true, userReapply: false, soundRestore: false, soundOnlyNoRedraw: false, dataHasSound: true, soundOnlyFallbackRedraw: false) == EmoteRestartKind.Replay,
            "443-2: ordinary redraw still uses Replay");
        expect(EmoteRestartPolicy.Decide(redrawn: true, userReapply: false, soundRestore: false, soundOnlyNoRedraw: false, dataHasSound: false, soundOnlyFallbackRedraw: true) == EmoteRestartKind.None,
            "443-2: fallback redraw with no sound in data does not restart");
        expect(EmoteRestartPolicy.SkipForPose(0, EmotePoseGuard.SitPose)
            && EmoteRestartPolicy.SkipForPose(0, EmotePoseGuard.GroundSitPose)
            && EmoteRestartPolicy.SkipForPose(0, EmotePoseGuard.DozePose)
            && EmoteRestartPolicy.SkipForPose(0, 0, seatedEmote: true)
            && EmoteRestartPolicy.SkipForPose(0, 0, inPositionMode: true),
            "443-2: seated, ground-sitting, dozing and in-position characters still skip emote restart");

        // Second verify arming rule.
        expect(SoundOnlyRefreshRule.ShouldArmFallbackWatchdog(true, 1, false, true),
            "443-2: fallback watchdog arms after fallback redraw with expected .scd, unmuted, sound handler present");
        expect(!SoundOnlyRefreshRule.ShouldArmFallbackWatchdog(false, 1, false, true)
            && !SoundOnlyRefreshRule.ShouldArmFallbackWatchdog(true, 0, false, true)
            && !SoundOnlyRefreshRule.ShouldArmFallbackWatchdog(true, 1, true, true)
            && !SoundOnlyRefreshRule.ShouldArmFallbackWatchdog(true, 1, false, false),
            "443-2: fallback watchdog does not arm otherwise");

        // Late-load cancellation of pending fallback redraw.
        var expected = new Dictionary<string, string> { ["sound/dj/track.scd"] = "AAAABBBB" };
        var v = new SoundOnlyVerifier();
        var appId = Guid.NewGuid();
        var fb1 = v.ArmFallback(501UL, appId, expected, "HASH-1");
        expect(v.HasWatchers && !v.HasArmed && fb1.IsPending, "443-2: armed pending fallback is watched without active ticket");
        expect(!v.Observe(501UL, "sound/dj/other.scd", "/cache/aaaabbbb.scd") && fb1.IsPending,
            "443-2: wrong gamePath does not cancel pending fallback");
        expect(!v.Observe(501UL, "sound/dj/track.scd", "/cache/oldhash.scd") && fb1.IsPending,
            "443-2: wrong file hash does not cancel pending fallback");
        expect(!v.Observe(999UL, "sound/dj/track.scd", "/cache/aaaabbbb.scd") && fb1.IsPending,
            "443-2: another player's load does not cancel pending fallback");
        expect(v.Observe(501UL, "sound/dj/track.scd", "/cache/aaaabbbb.scd")
            && fb1.IsCancelled && !fb1.IsPending && fb1.MatchedGamePath == "sound/dj/track.scd" && !v.HasWatchers,
            "443-2: matching late redirected .scd load cancels pending fallback and disarms watcher");
        expect(!v.TryStartFallback(fb1) && fb1.IsCancelled,
            "443-2: cancelled fallback cannot start its redraw");

        // Cancellation does NOT leak into a later unrelated redraw (superseded fallback cannot be cancelled).
        var fb2 = v.ArmFallback(501UL, appId, expected, "HASH-1");
        v.SupersedeFallback(fb2);
        expect(fb2.IsSuperseded && !fb2.IsCancelled && !v.HasWatchers,
            "443-2: unrelated redraw supersedes pending fallback");
        expect(!v.Observe(501UL, "sound/dj/track.scd", "/cache/aaaabbbb.scd") && !fb2.IsCancelled,
            "443-2: late load after supersede does nothing and never suppresses a later unrelated redraw");

        // Once the fallback redraw starts (TryStartFallback), a late load cannot cancel it.
        var fb3 = v.ArmFallback(502UL, appId, expected, "HASH-2");
        expect(v.TryStartFallback(fb3) && fb3.IsStarted && !v.HasWatchers,
            "443-2: TryStartFallback marks fallback Started and removes it from late-load watching");
        expect(!v.Observe(502UL, "sound/dj/track.scd", "/cache/aaaabbbb.scd") && fb3.IsStarted && !fb3.IsCancelled,
            "443-2: load arriving after redraw started does not flip Started back to Cancelled");

        // SupersedeArmed keeps pending fallback alive while superseding an armed ticket; Supersede cancels both.
        var tOld = v.Arm(503UL, expected, "HASH-3", attempt: 1);
        var fb4 = v.ArmFallback(503UL, appId, expected, "HASH-3");
        v.SupersedeArmed(503UL);
        expect(tOld.Completion.IsCompleted && tOld.Completion.Result == SoundOnlyVerifyResult.Superseded && fb4.IsPending,
            "443-2: SupersedeArmed supersedes active ticket without cancelling the fallback that is starting");
        v.Supersede(503UL);
        expect(fb4.IsSuperseded && !v.HasWatchers,
            "443-2: newer apply Supersede ends both armed ticket and pending fallback");

        // Simulated 2-attempt loop termination: attempt 1 timeout -> fallback redraw -> attempt 2 timeout -> STOP.
        var t1 = v.Arm(504UL, expected, "HASH-4", attempt: 1);
        var r1 = v.WaitAsync(t1, 30).GetAwaiter().GetResult();
        var redraw1 = SoundOnlyRefreshRule.ShouldRedraw(r1, poseSkipped: false, t1.Attempt) && t1.TakeRedraw();
        expect(r1 == SoundOnlyVerifyResult.Timeout && redraw1, "443-2: attempt 1 times out and schedules one fallback redraw");
        var fbSim = v.ArmFallback(504UL, appId, expected, "HASH-4");
        expect(v.TryStartFallback(fbSim) && fbSim.IsStarted, "443-2: fallback redraw runs");
        var t2 = v.Arm(504UL, fbSim.Expected, fbSim.DataHash, attempt: 2);
        var r2 = v.WaitAsync(t2, 30).GetAwaiter().GetResult();
        var redraw2 = SoundOnlyRefreshRule.ShouldRedraw(r2, poseSkipped: false, t2.Attempt) && t2.TakeRedraw();
        expect(r2 == SoundOnlyVerifyResult.Timeout && !redraw2 && !v.HasWatchers,
            "443-2: attempt 2 timeout logs and stops (no third attempt, no infinite loop)");

        // Source wiring pins.
        var forkF = findSource(["PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Fork.cs"]);
        var hndF = findSource(["PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs"]);
        var rtrF = findSource(["PlayerSync", "PlayerData", "Handlers", "PairSoundRouter.cs"]);
        expect(forkF != null && hndF != null && rtrF != null, "443-2: fallback sources found");
        if (forkF != null && hndF != null && rtrF != null)
        {
            var fk = File.ReadAllText(forkF).Replace("\r\n", "\n");
            var h = File.ReadAllText(hndF).Replace("\r\n", "\n");
            var rt = File.ReadAllText(rtrF).Replace("\r\n", "\n");
            expect(fk.Contains("SoundOnlyRefreshRule.CanRetry(ticket.Attempt) && SoundOnlyRefreshRule.ShouldRedraw(result, poseSkipped) && ticket.TakeRedraw()")
                && fk.Contains("SoundOnlyVerifier.Shared.ArmFallback(")
                && fk.Contains("SoundOnlyRefreshRule.ShouldArmFallbackWatchdog(")
                && fk.Contains("attempt: 2"),
                "443-2: Fork handler arms fallback, runs FullRestart + attempt 2 verify, and stops after 1 retry");
            expect(h.Contains("if (dataApplication.PSyncCancelledFallback) return;")
                && h.Contains("SoundOnlyVerifier.Shared.TryStartFallback(pendingFb)"),
                "443-2: Handler cancels pending fallback cleanly before redraw starts and guards unrelated redraws");
            expect(rt.Contains("SoundOnlyVerifier.Shared.HasWatchers"),
                "443-2: PairSoundRouter feeds both armed tickets and pending fallbacks");
        }
    }

    private static void TestTransientMidLoopSoundRemoval(Action<bool, string> expect, Func<string[], string?> findSource)
    {
        IEnumerable<string>[] P(params string[][] e) => e;
        var withTrack = P(["sound/dj/track1.scd"], ["vfx/dj/stage.avfx"]);
        var twoTracks = P(["sound/dj/track1.scd"], ["sound/dj/ambient.scd"], ["vfx/dj/stage.avfx"]);
        var onlyAmbient = P(["sound/dj/ambient.scd"], ["vfx/dj/stage.avfx"]);
        var noSounds = P(["vfx/dj/stage.avfx"]);

        // Sender drops track between songs (absent from newApplied AND absent from newReceived, no mute/blacklist/filter).
        expect(SoundOnlyRefreshRule.IsSenderOnlyNetSoundRemoval(withTrack, noSounds, noSounds,
                filterChanged: false, silenceRedrawArmed: false, soundsMutedOrFiltered: false),
            "443-3: sender dropping all .scd between tracks is a sender-only net sound removal (no redraw while looping)");
        expect(SoundOnlyRefreshRule.IsSenderOnlyNetSoundRemoval(twoTracks, onlyAmbient, onlyAmbient,
                filterChanged: false, silenceRedrawArmed: false, soundsMutedOrFiltered: false),
            "443-3: sender dropping one of two .scd entries is a sender-only net sound removal");

        // Explicit mute (filterChanged or soundsMutedOrFiltered or removed path still in received data) MUST still redraw!
        expect(!SoundOnlyRefreshRule.IsSenderOnlyNetSoundRemoval(withTrack, noSounds, withTrack,
                filterChanged: true, silenceRedrawArmed: false, soundsMutedOrFiltered: true),
            "443-3: explicit mute (removed .scd still in received data, filterChanged) is NOT sender-only -> still redraws");
        expect(!SoundOnlyRefreshRule.IsSenderOnlyNetSoundRemoval(withTrack, noSounds, withTrack,
                filterChanged: false, silenceRedrawArmed: false, soundsMutedOrFiltered: false),
            "443-3: even without flags, if the removed .scd is still in received data (stripped by filter), still redraws");
        expect(!SoundOnlyRefreshRule.IsSenderOnlyNetSoundRemoval(withTrack, noSounds, noSounds,
                filterChanged: false, silenceRedrawArmed: false, soundsMutedOrFiltered: true),
            "443-3: soundsMutedOrFiltered active -> still redraws");

        // Blacklist removal (silenceRedrawArmed, filterChanged, or removed path matches blacklist/mute redirect) MUST still redraw!
        expect(!SoundOnlyRefreshRule.IsSenderOnlyNetSoundRemoval(withTrack, noSounds, noSounds,
                filterChanged: false, silenceRedrawArmed: true, soundsMutedOrFiltered: false),
            "443-3: blacklist silence redraw armed -> still redraws");
        expect(!SoundOnlyRefreshRule.IsSenderOnlyNetSoundRemoval(withTrack, noSounds, noSounds,
                filterChanged: false, silenceRedrawArmed: false, soundsMutedOrFiltered: false,
                isRemovedPathBlockedByUs: p => p.Contains("track1", StringComparison.OrdinalIgnoreCase)),
            "443-3: removed path matched by blacklist/foreign-sound mute redirect -> still redraws");

        // Non-removal (add / same path replacement) returns false (uses normal sound-only path).
        expect(!SoundOnlyRefreshRule.IsSenderOnlyNetSoundRemoval(noSounds, withTrack, withTrack, false, false, false)
            && !SoundOnlyRefreshRule.IsSenderOnlyNetSoundRemoval(withTrack, withTrack, withTrack, false, false, false),
            "443-3: adding or replacing .scd is not a net removal");

        // Pure mid-loop removal leaves emote alone even if another .scd remains; non-looping character still promotes to ForcedRedraw.
        expect(EmoteRestartPolicy.Decide(redrawn: false, userReapply: false, soundRestore: false, soundOnlyNoRedraw: false, dataHasSound: true) == EmoteRestartKind.None,
            "443-3: pure mid-loop sender sound removal leaves emote and actor alone");
        var nonLoop = SoundOnlyRefreshRule.Decide(looping: false, emoteReadFailed: false, manipEmpty: false);
        expect(nonLoop.Promote && nonLoop.Reason == "no-looping-emote",
            "443-3: when character is not in a looping emote, net removal still promotes to ForcedRedraw");

        // Source wiring pins.
        var extF = findSource(["PlayerSync", "Utils", "VariousExtensions.cs"]);
        var hndF = findSource(["PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs"]);
        expect(extF != null && hndF != null, "443-3: removal sources found");
        if (extF != null && hndF != null)
        {
            var ext = File.ReadAllText(extF).Replace("\r\n", "\n");
            var h = File.ReadAllText(hndF).Replace("\r\n", "\n");
            expect(ext.Contains("bool allowSenderNetSoundRemoval") && ext.Contains("if (!allowSenderNetSoundRemoval)"),
                "443-3: CheckUpdatedData keeps ForcedRedraw unless sender-only net removal is proven");
            expect(h.Contains("PSyncIsSenderOnlyNetSoundRemoval(cachedData, characterData, dataApplication.ReceivedData, filterChanged)")
                && h.Contains("allowSenderNetSoundRemoval: senderSoundRemovalOnly")
                && h.Contains("dataApplication.PSyncSoundOnlyRemovalOnly ="),
                "443-3: Handler distinguishes sender-only net removal from mute/blacklist and flags removal-only for OnForkDataApplied");
        }
    }

    private static void TestSoundSwitchDiagnostics(Action<bool, string> expect, Func<string[], string?> findSource)
    {
        // Ticket trace rate limiting (per-ticket max 20, bounded global total, ms since restart, attached yes/no).
        var events = new List<(bool Raw, string? Path, bool Attached, long Ms)>();
        var v = new SoundOnlyVerifier();
        var exp = new Dictionary<string, string> { ["sound/dj/bpm.scd"] = "CAFEBABE" };
        var ticket = v.Arm(601UL, exp, "H1", attempt: 1, traceHandler: (_, raw, gp, _, att, ms) => events.Add((raw, gp, att, ms)));
        expect(ticket.MsSinceRestart(1000) == -1, "443-4: ms since restart is -1 before MarkRestarted");
        ticket.MarkRestarted(1000);
        expect(ticket.MsSinceRestart(1250) == 250, "443-4: MsSinceRestart measures elapsed ms");

        expect(v.TraceLoad(601UL, raw: true, "sound/dj/bpm.scd", "sound/dj/bpm.scd", attached: true, nowTicks: 1100),
            "443-4: TraceLoad records raw attached .scd load while armed");
        expect(v.TraceUnattachedLoad(raw: false, "sound/dj/bpm.scd", "/cache/cafebabe.scd", nowTicks: 1200),
            "443-4: TraceUnattachedLoad records unattached load matching expected path");
        expect(!v.TraceUnattachedLoad(raw: false, "sound/other/unrelated.scd", "/cache/x.scd", nowTicks: 1210),
            "443-4: TraceUnattachedLoad ignores unrelated game paths");
        expect(events.Count == 2 && events[0].Raw && events[0].Attached && events[0].Ms == 100
            && !events[1].Raw && !events[1].Attached && events[1].Ms == 200,
            "443-4: trace records raw/redirected, attached flag, and ms since restart");

        // Per-ticket cap (20 lines).
        for (var i = 0; i < 30; i++)
            v.TraceLoad(601UL, raw: false, "sound/dj/bpm.scd", "/cache/other.scd", attached: true, nowTicks: 1300 + i);
        expect(events.Count == SoundOnlyVerifier.MaxTraceLinesPerTicket && ticket.TraceCount == SoundOnlyVerifier.MaxTraceLinesPerTicket,
            "443-4: ticket trace is strictly capped at MaxTraceLinesPerTicket (20)");
        v.Disarm(ticket);

        // Global window cap (200 lines across tickets).
        var vGlobal = new SoundOnlyVerifier();
        var globalCount = 0;
        for (var p = 0; p < 15; p++)
        {
            var t = vGlobal.Arm(700UL + (ulong)p, exp, "H", 1, (_, _, _, _, _, _) => globalCount++);
            for (var i = 0; i < 20; i++)
                vGlobal.TraceLoad(700UL + (ulong)p, false, "sound/dj/bpm.scd", "/cache/x.scd", true, nowTicks: 5000);
            vGlobal.Disarm(t);
        }
        expect(globalCount == SoundOnlyVerifier.MaxTraceLinesPerWindow,
            "443-4: global trace rate limiter caps total lines per window at MaxTraceLinesPerWindow (200)");

        // WhitelistedScdPresenceTracker: drops / regains with elapsed time since last track.
        var tracker = new WhitelistedScdPresenceTracker();
        expect(tracker.Observe(isWhitelistedNow: false, scdCount: 2, nowTicks: 1000) == null,
            "443-4: non-whitelisted player emits no presence log");
        expect(tracker.Observe(isWhitelistedNow: false, scdCount: 0, nowTicks: 2000) == null,
            "443-4: non-whitelisted player dropping .scd emits no presence log");
        expect(tracker.Observe(isWhitelistedNow: true, scdCount: 1, nowTicks: 3000) is { Event: "regained", PreviousCount: 0, CurrentCount: 1 },
            "443-4: player becoming whitelisted with .scd after 0 logs regained");
        expect(tracker.Observe(isWhitelistedNow: true, scdCount: 1, nowTicks: 3500) == null,
            "443-4: duplicate same-count observation emits nothing");
        var drop = tracker.Observe(isWhitelistedNow: false, scdCount: 0, nowTicks: 8500);
        expect(drop is { Event: "dropped-all", PreviousCount: 1, CurrentCount: 0, ElapsedSinceLastTrackMs: 5000 },
            "443-4: whitelisted player dropping all .scd logs dropped-all with elapsed ms since last track");
        var regain = tracker.Observe(isWhitelistedNow: true, scdCount: 1, nowTicks: 14500);
        expect(regain is { Event: "regained", PreviousCount: 0, CurrentCount: 1, ElapsedSinceLastTrackMs: 11000 },
            "443-4: whitelisted player regaining .scd logs regained with elapsed ms since last track");

        // Path-safe resolved file formatting & unmapped-ref classification.
        expect(SoundRefreshFormat.SafeResolvedName(@"C:\Users\someone\cache\AABBCCDD.scd") == "AABBCCDD.scd"
            && SoundRefreshFormat.SafeResolvedName("/home/someone/cache/11223344.scd") == "11223344.scd"
            && SoundRefreshFormat.SafeResolvedName("sound/dj/bpm.scd") == "sound/dj/bpm.scd"
            && SoundRefreshFormat.SafeResolvedName(null) == "none",
            "443-4: SafeResolvedName strips local directories (logs filename/hash only, never local user path)");
        var received = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "sound/dj/stripped.scd" };
        expect(SoundRefreshFormat.ClassifyUnmappedRef("sound/dj/stripped.scd", received) == "stripped-by-us"
            && SoundRefreshFormat.ClassifyUnmappedRef("sound/dj/missing.scd", received) == "not-in-synced-data",
            "443-4: ClassifyUnmappedRef distinguishes stripped-by-us from not-in-synced-data");

        // Source guard: all new SoundSwitchDiag bodies are strictly inside #if PSYNC_INTERNAL and partial methods.
        var forkF = findSource(["PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Fork.cs"]);
        var penF = findSource(["PlayerSync", "Interop", "Ipc", "IpcCallerPenumbra.cs"]);
        var rtrF = findSource(["PlayerSync", "PlayerData", "Handlers", "PairSoundRouter.cs"]);
        expect(forkF != null && penF != null && rtrF != null, "443-4: diagnostic sources found");
        if (forkF != null && penF != null && rtrF != null)
        {
            var fk = File.ReadAllText(forkF).Replace("\r\n", "\n");
            var pen = File.ReadAllText(penF).Replace("\r\n", "\n");
            var rt = File.ReadAllText(rtrF).Replace("\r\n", "\n");
            expect(Regex.IsMatch(fk, @"#if PSYNC_INTERNAL[\s\S]*SoundSwitchDiag scd-load[\s\S]*SoundSwitchDiag scd-presence[\s\S]*SoundSwitchDiag unmapped-ref[\s\S]*#endif"),
                "443-4: all SoundSwitchDiag logs in Fork handler are inside #if PSYNC_INTERNAL");
            expect(Regex.IsMatch(pen, @"#if PSYNC_INTERNAL[\s\S]*TraceUnattachedLoad[\s\S]*#endif"),
                "443-4: unattached .scd trace in IpcCallerPenumbra is inside #if PSYNC_INTERNAL");
            expect(Regex.IsMatch(rt, @"#if PSYNC_INTERNAL[\s\S]*TraceLoad\([\s\S]*#endif"),
                "443-4: attached .scd trace in PairSoundRouter is inside #if PSYNC_INTERNAL");
        }
    }
}
