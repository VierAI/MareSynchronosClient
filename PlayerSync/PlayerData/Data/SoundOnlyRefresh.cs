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
    /// <summary>1.15.6.443: raised from 3 s to 8 s so slower DJ track switches do not prematurely time out into a fallback redraw.</summary>
    public const int VerifyTimeoutMs = 8000;

    /// <summary>1.15.6.443: at most one fallback retry after the initial sound-only verify (attempt 1 -> fallback redraw -> attempt 2 -> stop).</summary>
    public const int MaxVerifyAttempts = 2;

    /// <summary>True when a timeout on this verify attempt is allowed to trigger a fallback forced redraw.</summary>
    public static bool CanRetry(int attempt) => attempt < MaxVerifyAttempts;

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
        var oldSet = ScdPathSet(oldGamePaths);
        var newSet = ScdPathSet(newGamePaths);
        return newSet.Count < oldSet.Count && oldSet.Any(p => !newSet.Contains(p));
    }

    private static HashSet<string> ScdPathSet(IEnumerable<IEnumerable<string>?>? entries)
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

    /// <summary>
    /// 1.15.6.443: true when a net .scd removal is purely sender-driven (not caused by our mute, blacklist, sound filter, or
    /// foreign-sound mute redirects). Every .scd path removed from the applied baseline must also be absent from the unfiltered
    /// received data, and no filter/mute change, silence redraw, or blacklist match on a removed path may be active.
    /// </summary>
    public static bool IsSenderOnlyNetSoundRemoval(
        IEnumerable<IEnumerable<string>?>? oldAppliedGamePaths,
        IEnumerable<IEnumerable<string>?>? newAppliedGamePaths,
        IEnumerable<IEnumerable<string>?>? newReceivedGamePaths,
        bool filterChanged,
        bool silenceRedrawArmed,
        bool soundsMutedOrFiltered,
        Func<string, bool>? isRemovedPathBlockedByUs = null)
    {
        if (filterChanged || silenceRedrawArmed || soundsMutedOrFiltered) return false;
        var oldSet = ScdPathSet(oldAppliedGamePaths);
        var newSet = ScdPathSet(newAppliedGamePaths);
        if (!(newSet.Count < oldSet.Count && oldSet.Any(p => !newSet.Contains(p)))) return false;
        var receivedSet = ScdPathSet(newReceivedGamePaths);
        foreach (var p in oldSet)
        {
            if (newSet.Contains(p)) continue;
            if (receivedSet.Contains(p)) return false;
            if (isRemovedPathBlockedByUs != null && isRemovedPathBlockedByUs(p)) return false;
        }
        return true;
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

    /// <summary>1.15.6.443: second verify check after a sound-only fallback forced redraw settles and restarts the emote.</summary>
    public static bool ShouldArmFallbackWatchdog(bool isFallbackRedraw, int expectedCount, bool soundsMuted, bool hasSoundHandler)
        => isFallbackRedraw && expectedCount > 0 && !soundsMuted && hasSoundHandler;

    /// <summary>
    /// 1.15.6.427 (PFAF-27): the emote state is read again at the settle, right before the sound-only full restart. The promotion check
    /// at apply time can be stale (a DJ in Normal mode was restarted as if looping, and the new sound never played). When the pair is
    /// there but no longer in a restartable looping emote, the sound-only refresh becomes one forced redraw. A pair that is gone is left alone.
    /// </summary>
    public static bool PromoteAtSettle(bool soundOnlyNoRedraw, bool pairFound, bool stillLooping)
        => soundOnlyNoRedraw && pairFound && !stillLooping;

    /// <summary>1.15.6.427 (PFAF-27): one short description of a resolved .scd for the verify log: size and whether the header magic is right.</summary>
    public static string DescribeScdHeader(ReadOnlySpan<byte> head, long length)
        => $"len={length} magic={(head.Length >= 8 && head[..8].SequenceEqual("SEDBSSCF"u8) ? "ok" : "bad")}";

    /// <summary>Reads the first bytes of the file for <see cref="DescribeScdHeader"/>; never throws.</summary>
    public static string DescribeScdFile(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath)) return "none";
        try
        {
            var info = new System.IO.FileInfo(filePath);
            if (!info.Exists) return "missing";
            var head = new byte[8];
            using var fs = info.OpenRead();
            var read = fs.Read(head, 0, head.Length);
            return DescribeScdHeader(head.AsSpan(0, read), info.Length);
        }
        catch (Exception ex)
        {
            return "unreadable(" + ex.GetType().Name + ")";
        }
    }

    /// <summary>What to do once the wait ends. Only a timeout redraws; a superseded or pose-skipped wait never does.</summary>
    public static bool ShouldRedraw(SoundOnlyVerifyResult result, bool poseSkipped)
        => result == SoundOnlyVerifyResult.Timeout && !poseSkipped;

    /// <summary>1.15.6.443: only attempt 1 may trigger a fallback redraw; attempt 2+ logs and stops (never loops).</summary>
    public static bool ShouldRedraw(SoundOnlyVerifyResult result, bool poseSkipped, int attempt)
        => CanRetry(attempt) && ShouldRedraw(result, poseSkipped);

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

    /// <summary>1.15.6.443: per-ticket and global trace caps for internal sound-switch diagnostics.</summary>
    public const int MaxTraceLinesPerTicket = 20;
    public const int MaxTraceLinesPerWindow = 200;
    public const long TraceWindowMs = 60_000;

    private readonly ConcurrentDictionary<ulong, Ticket> _armed = new();
    private readonly ConcurrentDictionary<ulong, PendingFallback> _pendingFallbacks = new();
    private readonly Lock _traceWindowLock = new();
    private long _traceWindowStart;
    private int _traceWindowCount;

    public bool HasArmed => !_armed.IsEmpty;

    /// <summary>1.15.6.443: true when either an active verify ticket or a pending fallback redraw is watching for redirected .scd loads.</summary>
    public bool HasWatchers => !_armed.IsEmpty || !_pendingFallbacks.IsEmpty;

    public sealed class Ticket
    {
        private readonly TaskCompletionSource<SoundOnlyVerifyResult> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action<Ticket, bool, string?, string?, bool, long>? _traceHandler;
        private int _redrawTaken;
        private long _restartTicks;
        private int _traceCount;

        internal Ticket(ulong contentId, IReadOnlyDictionary<string, string> expected, string? dataHash = null, int attempt = 1,
            Action<Ticket, bool, string?, string?, bool, long>? traceHandler = null)
        {
            ContentId = contentId;
            Expected = expected;
            DataHash = dataHash ?? string.Empty;
            Attempt = attempt < 1 ? 1 : attempt;
            _traceHandler = traceHandler;
        }

        public ulong ContentId { get; }
        public IReadOnlyDictionary<string, string> Expected { get; }
        public string DataHash { get; }
        public int Attempt { get; }
        public string MatchedGamePath { get; private set; } = string.Empty;
        /// <summary>1.15.6.427 (PFAF-27): the file the matched .scd resolved to (for the verify log).</summary>
        public string MatchedFilePath { get; private set; } = string.Empty;
        public Task<SoundOnlyVerifyResult> Completion => _tcs.Task;
        public int TraceCount => Volatile.Read(ref _traceCount);

        public void MarkRestarted(long? nowTicks = null)
            => Interlocked.Exchange(ref _restartTicks, nowTicks ?? Environment.TickCount64);

        public long MsSinceRestart(long? nowTicks = null)
        {
            var start = Interlocked.Read(ref _restartTicks);
            if (start == 0) return -1;
            var elapsed = (nowTicks ?? Environment.TickCount64) - start;
            return elapsed < 0 ? 0 : elapsed;
        }

        internal bool HasTraceHandler => _traceHandler != null;

        internal bool TryConsumeTraceSlot()
        {
            if (_traceHandler == null) return false;
            var n = Interlocked.Increment(ref _traceCount);
            if (n <= MaxTraceLinesPerTicket) return true;
            Interlocked.Decrement(ref _traceCount);
            return false;
        }

        internal void EmitTrace(bool raw, string? gamePath, string? filePath, bool attached, long msSinceRestart)
            => _traceHandler?.Invoke(this, raw, gamePath, filePath, attached, msSinceRestart);

        internal bool TryMatch(string gamePath, string? filePath = null)
        {
            if (_tcs.Task.IsCompleted) return false;
            MatchedGamePath = gamePath;
            MatchedFilePath = filePath ?? string.Empty;
            return _tcs.TrySetResult(SoundOnlyVerifyResult.Ok);
        }

        internal void Supersede() => _tcs.TrySetResult(SoundOnlyVerifyResult.Superseded);

        /// <summary>True the first time only: the fallback redraw happens at most once per wait.</summary>
        public bool TakeRedraw() => Interlocked.Exchange(ref _redrawTaken, 1) == 0;
    }

    /// <summary>
    /// 1.15.6.443: a fallback forced redraw requested after an Attempt 1 timeout. While still Pending (queued / not yet started),
    /// a matching late redirected .scd load cancels it atomically without touching any later or unrelated redraw of that pair.
    /// Once TryStart() succeeds (redraw begins), late loads can no longer cancel it; instead it completes and arms Attempt 2.
    /// </summary>
    public sealed class PendingFallback
    {
        public const int StatePending = 0;
        public const int StateStarted = 1;
        public const int StateCancelled = 2;
        public const int StateSuperseded = 3;

        private int _state = StatePending;

        internal PendingFallback(ulong contentId, Guid sourceApplicationId, IReadOnlyDictionary<string, string> expected, string? dataHash)
        {
            ContentId = contentId;
            SourceApplicationId = sourceApplicationId;
            Expected = expected;
            DataHash = dataHash ?? string.Empty;
        }

        public ulong ContentId { get; }
        public Guid SourceApplicationId { get; }
        public IReadOnlyDictionary<string, string> Expected { get; }
        public string DataHash { get; }
        public string MatchedGamePath { get; private set; } = string.Empty;
        public string MatchedFilePath { get; private set; } = string.Empty;

        public int State => Volatile.Read(ref _state);
        public bool IsPending => State == StatePending;
        public bool IsStarted => State == StateStarted;
        public bool IsCancelled => State == StateCancelled;
        public bool IsSuperseded => State == StateSuperseded;

        public bool TryStart() => Interlocked.CompareExchange(ref _state, StateStarted, StatePending) == StatePending;

        internal bool TryCancelByLateLoad(string gamePath, string? filePath)
        {
            if (Interlocked.CompareExchange(ref _state, StateCancelled, StatePending) != StatePending) return false;
            MatchedGamePath = gamePath;
            MatchedFilePath = filePath ?? string.Empty;
            return true;
        }

        public bool TrySupersede() => Interlocked.CompareExchange(ref _state, StateSuperseded, StatePending) == StatePending;
    }

    public Ticket Arm(ulong contentId, IReadOnlyDictionary<string, string> expected, string? dataHash = null, int attempt = 1,
        Action<Ticket, bool, string?, string?, bool, long>? traceHandler = null)
    {
        var copy = new Dictionary<string, string>(expected, StringComparer.OrdinalIgnoreCase);
        var ticket = new Ticket(contentId, copy, dataHash, attempt, traceHandler);
        _armed.AddOrUpdate(contentId, ticket, (_, previous) => { previous.Supersede(); return ticket; });
        return ticket;
    }

    /// <summary>1.15.6.443: registers a pending fallback redraw so a late matching redirected .scd load can cancel it before it starts.</summary>
    public PendingFallback ArmFallback(ulong contentId, Guid sourceApplicationId, IReadOnlyDictionary<string, string> expected, string? dataHash = null)
    {
        var copy = new Dictionary<string, string>(expected, StringComparer.OrdinalIgnoreCase);
        var fb = new PendingFallback(contentId, sourceApplicationId, copy, dataHash);
        _pendingFallbacks.AddOrUpdate(contentId, fb, (_, previous) => { previous.TrySupersede(); return fb; });
        return fb;
    }

    /// <summary>1.15.6.443: marks the fallback redraw as started (point of no return) and removes it from late-load watching.</summary>
    public bool TryStartFallback(PendingFallback fallback)
    {
        _pendingFallbacks.TryRemove(new KeyValuePair<ulong, PendingFallback>(fallback.ContentId, fallback));
        return fallback.TryStart();
    }

    /// <summary>1.15.6.443: supersedes one specific pending fallback (e.g. an unrelated redraw or newer data arrived).</summary>
    public void SupersedeFallback(PendingFallback fallback)
    {
        _pendingFallbacks.TryRemove(new KeyValuePair<ulong, PendingFallback>(fallback.ContentId, fallback));
        fallback.TrySupersede();
    }

    /// <summary>Ends this wait (as superseded) if it is still the armed one.</summary>
    public void Disarm(Ticket ticket)
    {
        if (_armed.TryRemove(new KeyValuePair<ulong, Ticket>(ticket.ContentId, ticket))) ticket.Supersede();
    }

    /// <summary>1.15.6.443: supersedes only an armed verify ticket (leaving an active pending fallback intact until it starts or finishes).</summary>
    public void SupersedeArmed(ulong contentId)
    {
        if (_armed.TryRemove(contentId, out var t)) t.Supersede();
    }

    /// <summary>A newer apply for this player ends any wait or pending fallback still armed for them (as superseded).</summary>
    public void Supersede(ulong contentId)
    {
        if (_armed.TryRemove(contentId, out var t)) t.Supersede();
        if (_pendingFallbacks.TryRemove(contentId, out var fb)) fb.TrySupersede();
    }

    /// <summary>
    /// One resolved .scd for a player. Returns true when it completed their armed wait or cancelled their pending fallback redraw.
    /// <paramref name="muteTarget"/> is true when the path was redirected to the mute target (a blacklisted sound): the game did reload it, so that counts too.
    /// </summary>
    public bool Observe(ulong contentId, string? gamePath, string? filePath, bool muteTarget = false)
    {
        if (string.IsNullOrEmpty(gamePath)) return false;
        if (!_armed.IsEmpty && _armed.TryGetValue(contentId, out var t))
        {
            if (t.Expected.TryGetValue(gamePath, out var hash) && (muteTarget || SoundOnlyRefreshRule.IsExpectedFile(filePath, hash)))
                return t.TryMatch(gamePath, filePath);
        }
        if (!_pendingFallbacks.IsEmpty && _pendingFallbacks.TryGetValue(contentId, out var fb))
        {
            if (fb.Expected.TryGetValue(gamePath, out var hash) && (muteTarget || SoundOnlyRefreshRule.IsExpectedFile(filePath, hash)))
            {
                if (fb.TryCancelByLateLoad(gamePath, filePath))
                {
                    _pendingFallbacks.TryRemove(new KeyValuePair<ulong, PendingFallback>(contentId, fb));
                    return true;
                }
            }
        }
        return false;
    }

    private bool TryConsumeGlobalTraceSlot(long nowTicks)
    {
        lock (_traceWindowLock)
        {
            if (_traceWindowStart == 0 || nowTicks - _traceWindowStart >= TraceWindowMs)
            {
                _traceWindowStart = nowTicks;
                _traceWindowCount = 0;
            }
            if (_traceWindowCount >= MaxTraceLinesPerWindow) return false;
            _traceWindowCount++;
            return true;
        }
    }

    /// <summary>1.15.6.443: trace an attached .scd load for a player if they currently have an armed verify ticket with a trace handler.</summary>
    public bool TraceLoad(ulong contentId, bool raw, string? gamePath, string? filePath, bool attached, long? nowTicks = null)
    {
        if (_armed.IsEmpty || string.IsNullOrEmpty(gamePath) || !_armed.TryGetValue(contentId, out var t)) return false;
        if (!t.HasTraceHandler) return false;
        var now = nowTicks ?? Environment.TickCount64;
        if (!TryConsumeGlobalTraceSlot(now) || !t.TryConsumeTraceSlot()) return false;
        t.EmitTrace(raw, gamePath, filePath, attached, t.MsSinceRestart(now));
        return true;
    }

    /// <summary>1.15.6.443: trace an unattached (ptr == 0) .scd load if any armed ticket expects that gamePath.</summary>
    public bool TraceUnattachedLoad(bool raw, string? gamePath, string? filePath, long? nowTicks = null)
    {
        if (_armed.IsEmpty || string.IsNullOrEmpty(gamePath)) return false;
        var emitted = false;
        var now = nowTicks ?? Environment.TickCount64;
        foreach (var kv in _armed)
        {
            var t = kv.Value;
            if (!t.HasTraceHandler || !t.Expected.ContainsKey(gamePath)) continue;
            if (!TryConsumeGlobalTraceSlot(now) || !t.TryConsumeTraceSlot()) continue;
            t.EmitTrace(raw, gamePath, filePath, attached: false, t.MsSinceRestart(now));
            emitted = true;
        }
        return emitted;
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

/// <summary>
/// 1.15.6.443: pure tracker for when a whitelisted-sound player's synced data drops or regains .scd entries,
/// recording elapsed time since their last track data. Thread-safe via lock.
/// </summary>
internal sealed class WhitelistedScdPresenceTracker
{
    public readonly record struct Transition(string Event, int PreviousCount, int CurrentCount, long ElapsedSinceLastTrackMs);

    private readonly Lock _lock = new();
    private bool _everWhitelisted;
    private int _lastScdCount = -1;
    private long _lastTrackTicks;

    public void Reset()
    {
        lock (_lock)
        {
            _everWhitelisted = false;
            _lastScdCount = -1;
            _lastTrackTicks = 0;
        }
    }

    public Transition? Observe(bool isWhitelistedNow, int scdCount, long nowTicks)
    {
        if (scdCount < 0) scdCount = 0;
        lock (_lock)
        {
            if (isWhitelistedNow) _everWhitelisted = true;
            var prev = _lastScdCount;
            var prevTrackTicks = _lastTrackTicks;
            _lastScdCount = scdCount;
            if (scdCount > 0) _lastTrackTicks = nowTicks;

            if (!_everWhitelisted || prev < 0 || prev == scdCount) return null;

            long elapsed = prevTrackTicks > 0 ? Math.Max(0, nowTicks - prevTrackTicks) : -1;
            if (scdCount < prev) return new Transition(scdCount == 0 ? "dropped-all" : "dropped", prev, scdCount, elapsed);
            return new Transition(prev == 0 ? "regained" : "added", prev, scdCount, elapsed);
        }
    }
}

/// <summary>1.15.6.443: path-safe formatting for sound refresh logs (never logs local directory paths).</summary>
internal static class SoundRefreshFormat
{
    public static string SafeResolvedName(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath)) return "none";
        var p = filePath.Trim();
        // Local disk path (drive, UNC, unix root, or backslash): keep only the file name (cache hash / file name).
        if (p.IndexOf('\\') >= 0 || p.StartsWith('/') || (p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':'))
        {
            var slash = Math.Max(p.LastIndexOf('/'), p.LastIndexOf('\\'));
            var name = slash >= 0 && slash + 1 < p.Length ? p[(slash + 1)..] : p;
            return string.IsNullOrEmpty(name) ? "-" : name;
        }
        return p.Length <= 80 ? p : "…" + p[^79..];
    }

    /// <summary>1.15.6.443: classifies a referenced-but-unmapped .scd path as stripped-by-us vs not-in-synced-data.</summary>
    public static string ClassifyUnmappedRef(string gamePath, IReadOnlySet<string>? receivedScdPaths)
        => receivedScdPaths != null && receivedScdPaths.Contains(gamePath) ? "stripped-by-us" : "not-in-synced-data";
}
