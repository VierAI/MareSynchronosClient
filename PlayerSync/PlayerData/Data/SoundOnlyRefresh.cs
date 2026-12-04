using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MareSynchronos.PlayerData.Pairs;

/// <summary>
/// 1.15.6.414: the sound-only (DJ) refresh. With SkipRedrawOnSoundOnlyChanges on, a .scd-only change only swaps the pair's
/// files mod and restarts their looping emote. Penumbra does not bump the collection's change counter for a files-only
/// temporary mod update, so the restarted emote reused its cached .tmb/.avfx handles and with them the old .scd (no music).
/// The fix re-sends the pair's meta mod with the same manipulation string after the files mod (that bumps the counter),
/// then restarts the emote, then waits for the new .scd to resolve and redraws once if it does not.
/// </summary>
internal static class SoundOnlyRefreshRule
{
    /// <summary>How long the watchdog waits after the emote restart for the new .scd to resolve.</summary>
    public const int VerifyTimeoutMs = 3000;

    public readonly record struct PromoteDecision(bool Promote, string Reason);

    /// <summary>
    /// 1.15.6.422 (421 audit F-1): the diff baseline. The cache keeps the unfiltered received data, so the applied (filtered) file
    /// list may stand in for it only when the cached data is the same received data that was applied. Compare the cached hash
    /// with the received hash stored at apply time, never with the hash of the filtered copy (that never matches for muted,
    /// filtered or stripped pairs, and turned every DJ track change of a muted pair into a full redraw).
    /// </summary>
    public static T? AppliedBaseline<T>(T? cached, string? cachedHash, T? applied, string? appliedReceivedHash, Func<T, T, T> withAppliedFiles)
        where T : class
    {
        if (cached == null || applied == null || string.IsNullOrEmpty(appliedReceivedHash)
            || !string.Equals(cachedHash, appliedReceivedHash, StringComparison.Ordinal))
            return cached;
        return withAppliedFiles(cached, applied);
    }

    /// <summary>
    /// Keep the sound-only path only with a looping emote to restart and a manipulation string to re-send.
    /// Anything else becomes a ForcedRedraw (the Normal-mode fallback is unchanged).
    /// </summary>
    public static PromoteDecision Decide(bool looping, bool emoteReadFailed, bool manipEmpty)
    {
        if (emoteReadFailed) return new PromoteDecision(true, "emote-read-failed");
        if (!looping) return new PromoteDecision(true, "no-looping-emote");
        if (manipEmpty) return new PromoteDecision(true, "empty-manip");
        return new PromoteDecision(false, "looping-emote");
    }

    /// <summary>
    /// The meta re-send right after the files mod: Player only, only when the files mod was set in this apply, only when the
    /// meta mod was not already sent in it (a manip change already bumps the counter), and only while the change is still a
    /// sound-only refresh without a redraw.
    /// </summary>
    public static bool ShouldResendMeta(bool isPlayer, bool filesSet, bool manipSent, bool manipEmpty, HashSet<PlayerChanges> liveChanges)
        => isPlayer && filesSet && !manipSent && !manipEmpty && CharacterChangeSet.NeedsSoundOnlyPromotionCheck(liveChanges);

    /// <summary>
    /// The .scd game paths whose file is new or changed, mapped to the new file hash. Removed paths are not listed
    /// (there is no new file to wait for).
    /// </summary>
    public static Dictionary<string, string> ChangedScd(IEnumerable<(IEnumerable<string> GamePaths, string? Hash)>? oldEntries,
        IEnumerable<(IEnumerable<string> GamePaths, string? Hash)>? newEntries)
    {
        static Dictionary<string, string> Map(IEnumerable<(IEnumerable<string> GamePaths, string? Hash)>? entries)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (entries == null) return map;
            foreach (var (paths, hash) in entries)
            {
                if (string.IsNullOrEmpty(hash) || paths == null) continue;
                foreach (var p in paths)
                {
                    if (!string.IsNullOrEmpty(p) && p.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)) map[p] = hash;
                }
            }
            return map;
        }

        var oldMap = Map(oldEntries);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, hash) in Map(newEntries))
        {
            if (!oldMap.TryGetValue(path, out var oldHash) || !string.Equals(oldHash, hash, StringComparison.OrdinalIgnoreCase))
                result[path] = hash;
        }
        return result;
    }

    /// <summary>
    /// 1.15.6.421 (mute fix): a net sound removal is never a sound-only refresh. When .scd game paths disappear and the pair ends
    /// up with fewer of them (muting strips every sound, so 59 transients become 52), the sounds already playing must be stopped
    /// by a redraw; restarting the emote would keep the old sound handles. A DJ track change replaces files at the same paths
    /// (or swaps one path for another) and stays sound-only.
    /// </summary>
    public static bool IsNetSoundRemoval(IEnumerable<IEnumerable<string>?>? oldGamePaths, IEnumerable<IEnumerable<string>?>? newGamePaths)
    {
        static HashSet<string> Scd(IEnumerable<IEnumerable<string>?>? entries)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (entries == null) return set;
            foreach (var paths in entries)
            {
                if (paths == null) continue;
                foreach (var p in paths)
                {
                    if (!string.IsNullOrEmpty(p) && p.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)) set.Add(p);
                }
            }
            return set;
        }

        var oldSet = Scd(oldGamePaths);
        var newSet = Scd(newGamePaths);
        return newSet.Count < oldSet.Count && oldSet.Any(p => !newSet.Contains(p));
    }

    /// <summary>
    /// 1.15.6.421 (mute fix): a filter change (mute/unmute, sound/animation/VFX permission or filter option) since the last apply.
    /// Decided by the filter signature alone. The 1204 rule also required the filtered copy's data hash to equal the applied
    /// one, but stripping files from the copy changes its hash, so a mute was never seen as a filter change and its redraw was
    /// skipped (music kept playing). Nothing applied yet (no signature) is not a change.
    /// </summary>
    public static bool FilterChanged(bool hasBaseline, string? appliedSignature, string currentSignature)
        => hasBaseline && appliedSignature != null && !string.Equals(currentSignature, appliedSignature, StringComparison.Ordinal);

    /// <summary>True when a resolved file is the expected new file (cache files are named after their hash).</summary>
    public static bool IsExpectedFile(string? filePath, string? expectedHash)
        => !string.IsNullOrEmpty(filePath) && !string.IsNullOrEmpty(expectedHash)
           && filePath.Contains(expectedHash, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The watchdog arms only on the sound-only path (no redraw) after the meta re-send, with at least one new .scd to wait
    /// for, and not for a pair whose sounds are muted (their .scd is redirected to the mute target, so it would never match).
    /// </summary>
    public static bool ShouldArmWatchdog(bool soundOnlyNoRedraw, bool metaResent, int expectedCount, bool soundsMuted)
        => soundOnlyNoRedraw && metaResent && expectedCount > 0 && !soundsMuted;

    /// <summary>
    /// 1.15.6.415 (414 audit L-1): also only when the pair has a sound router handler. Without one no .scd load is ever reported
    /// for them, so the wait could only time out and cause a needless redraw.
    /// </summary>
    public static bool ShouldArmWatchdog(bool soundOnlyNoRedraw, bool metaResent, int expectedCount, bool soundsMuted, bool hasSoundHandler)
        => hasSoundHandler && ShouldArmWatchdog(soundOnlyNoRedraw, metaResent, expectedCount, soundsMuted);

    /// <summary>What to do once the wait ends. Only a timeout redraws; a superseded or pose-skipped wait never does.</summary>
    public static bool ShouldRedraw(SoundOnlyVerifyResult result, bool poseSkipped)
        => result == SoundOnlyVerifyResult.Timeout && !poseSkipped;

    public static string Word(SoundOnlyVerifyResult result) => result switch
    {
        SoundOnlyVerifyResult.Ok => "ok",
        SoundOnlyVerifyResult.Timeout => "timeout",
        _ => "superseded",
    };
}

internal enum SoundOnlyVerifyResult
{
    Ok,
    Timeout,
    Superseded,
}

/// <summary>
/// 1.15.6.414: waits for a pair's changed .scd to resolve to its new file after the sound-only emote restart.
/// One armed wait per player; a newer apply for the same player supersedes it (no redraw from the old one).
/// Fed from the Penumbra resolve hook through PairSoundRouter (framework thread); cheap when nothing is armed.
/// </summary>
internal sealed class SoundOnlyVerifier
{
    public static readonly SoundOnlyVerifier Shared = new();

    private readonly ConcurrentDictionary<ulong, Ticket> _armed = new();

    public bool HasArmed => !_armed.IsEmpty;

    public sealed class Ticket
    {
        private readonly TaskCompletionSource<SoundOnlyVerifyResult> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _redrawTaken;

        internal Ticket(ulong contentId, IReadOnlyDictionary<string, string> expected)
        {
            ContentId = contentId;
            Expected = expected;
        }

        public ulong ContentId { get; }
        public IReadOnlyDictionary<string, string> Expected { get; }
        public string MatchedGamePath { get; private set; } = string.Empty;
        public Task<SoundOnlyVerifyResult> Completion => _tcs.Task;

        internal bool TryMatch(string gamePath)
        {
            if (_tcs.Task.IsCompleted) return false;
            MatchedGamePath = gamePath;
            return _tcs.TrySetResult(SoundOnlyVerifyResult.Ok);
        }

        internal void Supersede() => _tcs.TrySetResult(SoundOnlyVerifyResult.Superseded);

        /// <summary>True the first time only: the fallback redraw happens at most once per wait.</summary>
        public bool TakeRedraw() => Interlocked.Exchange(ref _redrawTaken, 1) == 0;
    }

    public Ticket Arm(ulong contentId, IReadOnlyDictionary<string, string> expected)
    {
        var copy = new Dictionary<string, string>(expected, StringComparer.OrdinalIgnoreCase);
        var ticket = new Ticket(contentId, copy);
        _armed.AddOrUpdate(contentId, ticket, (_, previous) => { previous.Supersede(); return ticket; });
        return ticket;
    }

    /// <summary>Ends this wait (as superseded) if it is still the armed one.</summary>
    public void Disarm(Ticket ticket)
    {
        if (_armed.TryRemove(new KeyValuePair<ulong, Ticket>(ticket.ContentId, ticket))) ticket.Supersede();
    }

    /// <summary>A newer apply for this player ends any wait still armed for them (as superseded).</summary>
    public void Supersede(ulong contentId)
    {
        if (_armed.TryRemove(contentId, out var t)) t.Supersede();
    }

    /// <summary>
    /// One resolved .scd for a player. Returns true when it completed their armed wait. <paramref name="muteTarget"/> is true
    /// when the path was redirected to the mute target (a blacklisted sound): the game did reload it, so that counts too.
    /// </summary>
    public bool Observe(ulong contentId, string? gamePath, string? filePath, bool muteTarget = false)
    {
        if (_armed.IsEmpty || string.IsNullOrEmpty(gamePath) || !_armed.TryGetValue(contentId, out var t)) return false;
        if (!t.Expected.TryGetValue(gamePath, out var hash)) return false;
        if (!muteTarget && !SoundOnlyRefreshRule.IsExpectedFile(filePath, hash)) return false;
        return t.TryMatch(gamePath);
    }

    /// <summary>Waits up to <paramref name="timeoutMs"/> and disarms the ticket.</summary>
    public async Task<SoundOnlyVerifyResult> WaitAsync(Ticket ticket, int timeoutMs, CancellationToken cancellationToken = default)
    {
        // 1.15.6.415 (audit info): the delay gets its own token so an early match stops the timer, and a cancelled wait (the
        // pair moved on or was disposed) reports Superseded instead of Timeout, so it can never trigger the full-reapply fallback.
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var delay = Task.Delay(timeoutMs, delayCts.Token);
            var done = await Task.WhenAny(ticket.Completion, delay).ConfigureAwait(false);
            if (done == ticket.Completion) return ticket.Completion.Result;
            // A match that landed together with the timeout still counts.
            if (ticket.Completion.IsCompleted) return ticket.Completion.Result;
            return cancellationToken.IsCancellationRequested ? SoundOnlyVerifyResult.Superseded : SoundOnlyVerifyResult.Timeout;
        }
        finally
        {
            try { delayCts.Cancel(); }
            catch (ObjectDisposedException) { }
            _armed.TryRemove(new KeyValuePair<ulong, Ticket>(ticket.ContentId, ticket));
        }
    }
}
