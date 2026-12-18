using System.Collections.Concurrent;
using MareSynchronos.Services.TextureCap;

namespace MareSynchronos.PlayerData.Pairs;

// 1.15.6.409 (PFAF-10): small pure decisions used by the apply/redraw path, kept free of game and Dalamud types so
// build/promote-redraw-wait-test can run them in the build.

/// <summary>A queued redraw only goes to the object it was queued for.</summary>
internal static class RedrawTargetCheck
{
    public static bool IsSameObject(uint queuedEntityId, ushort queuedObjectIndex, uint currentEntityId, ushort currentObjectIndex)
        => queuedEntityId == currentEntityId && queuedObjectIndex == currentObjectIndex;
}

/// <summary>Whether to hold an apply (no mods, no redraw) because some of the player's files are still not downloaded.</summary>
internal static class DownloadGate
{
    /// <summary>Holds per data version before the apply goes ahead with what is there (so one missing file cannot block a
    /// player forever).</summary>
    public const int MaxHolds = 2;

    /// <param name="stillFetchable">Files still missing that could still arrive (not forbidden or refused).</param>
    /// <param name="holdsSoFar">How often this data version was already held.</param>
    public static bool ShouldHold(int stillFetchable, int holdsSoFar) => stillFetchable > 0 && holdsSoFar < MaxHolds;
}

/// <summary>Cheap check of a cached file before it is handed to Penumbra.</summary>
internal static class CacheFileCheck
{
    /// <param name="expectedSize">Size recorded when the file was cached; -1 or 0 when unknown.</param>
    /// <param name="actualSize">Size on disk now.</param>
    public static bool LooksBroken(long expectedSize, long actualSize)
        => actualSize <= 0 || (expectedSize > 0 && expectedSize != actualSize);
}

/// <summary>Per-file cap on evict-and-download-again so a file that keeps coming back broken cannot loop.</summary>
internal sealed class FileRetryBudget
{
    private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.OrdinalIgnoreCase);

    public FileRetryBudget(int cap) => Cap = cap;

    public int Cap { get; }

    /// <summary>Uses one retry for the file. False when the cap is already used up (nothing is counted then).</summary>
    public bool TryConsume(string hash)
    {
        while (true)
        {
            var current = _counts.GetValueOrDefault(hash);
            if (current >= Cap) return false;
            if (current == 0 ? _counts.TryAdd(hash, 1) : _counts.TryUpdate(hash, current + 1, current)) return true;
        }
    }

    public int Used(string hash) => _counts.GetValueOrDefault(hash);
}

/// <summary>First retry delay after a failed apply.</summary>
internal static class ApplyRetryDelay
{
    public static readonly TimeSpan Default = TimeSpan.FromSeconds(1);

    /// <summary>The player's draw object was gone or being rebuilt (despawn, zone, outfit swap). Retrying after 1 s mostly
    /// hit the same transition, so start further out.</summary>
    public static readonly TimeSpan DrawObjectInTransition = TimeSpan.FromSeconds(3);

    public static TimeSpan FirstDelay(string? reason)
        => reason != null && reason.Contains("ended with Missing", StringComparison.Ordinal)
            ? DrawObjectInTransition
            : Default;
}

/// <summary>1.15.6.410 (409 L3): the redraw hold while a download for the player runs has a time limit.</summary>
internal static class RedrawHoldGate
{
    public static readonly TimeSpan MaxHold = TimeSpan.FromSeconds(60);

    /// <param name="heldSinceUtc">When this player's redraw was first held, or null.</param>
    public static bool ShouldHold(DateTime? heldSinceUtc, DateTime nowUtc)
        => heldSinceUtc == null || nowUtc - heldSinceUtc.Value <= MaxHold;
}

/// <summary>
/// 1.15.6.411 (410 L1): the hold timer for one player, keyed by the download that causes the hold. A new download starts a new
/// timer (an old timestamp can no longer skip the hold of a later download), a download that ran past the limit is not held
/// again, and the state is guarded by a lock because applies for one player can overlap.
/// </summary>
internal sealed class RedrawHoldTracker
{
    private readonly object _lock = new();
    private object? _key;
    private DateTime _since;
    private bool _expired;

    /// <param name="downloadKey">The running download for this player (any object that identifies it), or null when none is running.</param>
    /// <returns>True when the redraw should still be held.</returns>
    public bool ShouldHold(object? downloadKey, DateTime nowUtc)
    {
        lock (_lock)
        {
            if (downloadKey == null)
            {
                Reset();
                return false;
            }
            if (!ReferenceEquals(_key, downloadKey))
            {
                _key = downloadKey;
                _since = nowUtc;
                _expired = false;
            }
            if (_expired) return false;
            if (RedrawHoldGate.ShouldHold(_since, nowUtc)) return true;
            _expired = true;
            return false;
        }
    }

    /// <summary>How long the current download has held a redraw (for the log line after it expired).</summary>
    public TimeSpan HeldFor(DateTime nowUtc)
    {
        lock (_lock) return _key == null ? TimeSpan.Zero : nowUtc - _since;
    }

    /// <summary>True once when the hold just ran out (so the caller logs it one time).</summary>
    public bool TakeExpiredNotice()
    {
        lock (_lock)
        {
            if (!_expired || _noticed) return false;
            _noticed = true;
            return true;
        }
    }

    private bool _noticed;

    /// <summary>Forget the timer: call when an apply for this player ends.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _key = null;
            _expired = false;
            _noticed = false;
        }
    }
}

/// <summary>
/// 1.15.6.411 (410 INFO): a held (FilesIncomplete) cached reapply retries every second; this lets the caller publish its
/// Failed event once per interval per key instead of every retry.
/// </summary>
internal sealed class HeldEventThrottle
{
    private readonly TimeSpan _interval;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<object, DateTime> _last = new();

    public HeldEventThrottle(TimeSpan interval) => _interval = interval;

    public bool ShouldPublish(object key, DateTime nowUtc)
    {
        var publish = false;
        _last.AddOrUpdate(key,
            _ => { publish = true; return nowUtc; },
            (_, last) =>
            {
                publish = nowUtc - last >= _interval;
                return publish ? nowUtc : last;
            });
        return publish;
    }

    public void Forget(object key) => _last.TryRemove(key, out _);
}

/// <summary>
/// 1.15.6.411 (PFAF-12): the emote sound restart replays or restarts a character's looping emote. Doing that to a character
/// that is sitting, sitting on the ground, dozing or in a changed pose (/cpose) puts them back to the default pose, because
/// the game's PlayEmote does not keep the pose state. Such characters are left alone.
/// </summary>
internal static class EmotePoseGuard
{
    // Values of FFXIVClientStructs EmoteController.PoseType; EmoteSoundRestart checks them at compile time.
    public const byte SitPose = 2;
    public const byte GroundSitPose = 3;
    public const byte DozePose = 4;

    /// <summary>
    /// True when the emote must not be replayed or restarted for this character: the current emote is a seated / lying one
    /// (<paramref name="seatedEmote"/>, from <see cref="SeatedEmoteRule"/>), the character is in the game's in-position mode
    /// (<paramref name="inPositionMode"/>, the mode the game gives sit / ground sit / doze / lounge), or its pose type is
    /// sit, ground sit or doze. 1.15.6.412: a changed pose (<paramref name="cposeState"/> != 0) alone no longer blocks a standing
    /// dancer; the restart saves it and puts it back afterwards (EmoteSoundRestart).
    /// </summary>
    public static bool ShouldSkip(byte cposeState, byte poseType, bool seatedEmote = false, bool inPositionMode = false)
        => seatedEmote || inPositionMode || poseType is SitPose or GroundSitPose or DozePose;
}

/// <summary>
/// 1.15.6.412: which emotes are seated or lying ones, derived from the game's Emote sheet instead of a list of ids. The reference
/// emotes (/sit, /groundsit, /doze) give the EmoteMode ConditionMode values that mean "seated / lying"; every emote with such a
/// value is one too. A value shared by a large part of the sheet (the ordinary standing emotes) is never accepted, so a wrong
/// guess cannot turn the dances into "seated" emotes.
/// </summary>
internal static class SeatedEmoteRule
{
    /// <summary>Emote sheet row ids of /sit, /groundsit and /doze.</summary>
    public static readonly ushort[] ReferenceEmotes = { 50, 52, 88 };

    /// <summary>A ConditionMode used by more emotes than this is not a seated / lying class.</summary>
    public const int MaxSeatedModeEmotes = 60;

    /// <summary>The ConditionMode values of the reference emotes, minus 0 and any value that is too common.</summary>
    public static HashSet<byte> DeriveSeatedModes(IReadOnlyDictionary<ushort, byte> conditionModeByEmote)
    {
        var counts = new Dictionary<byte, int>();
        foreach (var mode in conditionModeByEmote.Values) counts[mode] = counts.GetValueOrDefault(mode) + 1;
        var result = new HashSet<byte>();
        foreach (var id in ReferenceEmotes)
        {
            if (!conditionModeByEmote.TryGetValue(id, out var mode) || mode == 0) continue;
            if (counts.GetValueOrDefault(mode) <= MaxSeatedModeEmotes) result.Add(mode);
        }
        return result;
    }

    /// <summary>True for a reference emote or an emote whose ConditionMode is one of <paramref name="seatedModes"/>.</summary>
    public static bool IsSeated(ushort emoteId, IReadOnlyDictionary<ushort, byte> conditionModeByEmote, HashSet<byte> seatedModes)
    {
        if (emoteId == 0) return false;
        if (Array.IndexOf(ReferenceEmotes, emoteId) >= 0) return true;
        return conditionModeByEmote.TryGetValue(emoteId, out var mode) && seatedModes.Contains(mode);
    }
}

/// <summary>What the emote sound restart does after an apply.</summary>
internal enum EmoteRestartKind
{
    None,
    /// <summary>Plain replay of the running emote (after an ordinary redraw).</summary>
    Replay,
    /// <summary>Stop, then play from the start (user reapply, unmute, or a sound-only change that skipped the redraw).</summary>
    FullRestart,
}

/// <summary>1.15.6.411 (PFAF-12): the one decision the apply handler uses, so the tests cover it.</summary>
internal static class EmoteRestartPolicy
{
    public static EmoteRestartKind Decide(bool redrawn, bool userReapply, bool soundRestore, bool soundOnlyNoRedraw, bool dataHasSound, bool soundOnlyFallbackRedraw = false)
    {
        if (!dataHasSound) return EmoteRestartKind.None;
        if (userReapply || soundRestore || soundOnlyNoRedraw || soundOnlyFallbackRedraw) return EmoteRestartKind.FullRestart;
        return redrawn ? EmoteRestartKind.Replay : EmoteRestartKind.None;
    }

    /// <summary>True when the restart for this character should be skipped because of its pose.</summary>
    public static bool SkipForPose(byte cposeState, byte poseType, bool seatedEmote = false, bool inPositionMode = false)
        => EmotePoseGuard.ShouldSkip(cposeState, poseType, seatedEmote, inPositionMode);
}

/// <summary>
/// 1.15.6.410 (409 L5): a cheap look at a cached file's own structure for a file cut short (for example by a crash while it was
/// being written). The size recorded in the cache database is re-read from the file, so it cannot show this.
/// </summary>
internal static class CacheTruncationCheck
{
    /// <summary>Files up to this size also get their SHA1 compared with the cached hash, once per session.</summary>
    public const long MaxHashVerifyBytes = 8L * 1024 * 1024;

    // 1.15.6.411 (410 L3): a file state (path, length, write time) that passed the check is not opened again.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, long Ticks)> OkStates = new(StringComparer.OrdinalIgnoreCase);
    private static long _reads;
    public const string MemoFileName = "cache-ok-memo.txt";
    // 1.15.6.440: rewrite cache-ok-memo.txt at most once every 45 s (plus on shutdown/dispose), only when changed.
    public const long MemoSaveIntervalMs = 45_000;
    private static string _memoPath = string.Empty;
    private static readonly object MemoLock = new();
    private static Timer? _memoTimer;
    internal static Func<long> MemoClockMs = () => Environment.TickCount64;
    private static long _memoWrites;

    /// <summary>1.15.6.434: load the verified-OK memo from the config directory so a plugin reload does not re-open every cache file.</summary>
    public static void InitializeMemo(string configDirectory)
    {
        lock (MemoLock)
        {
            _memoTimer?.Dispose();
            _memoTimer = null;
            Interlocked.Exchange(ref _lastMemoWrite, 0);
            Interlocked.Exchange(ref _memoDirty, 0);
            _memoPath = string.IsNullOrEmpty(configDirectory) ? string.Empty : Path.Combine(configDirectory, MemoFileName);
            if (!string.IsNullOrEmpty(_memoPath))
            {
                if (File.Exists(_memoPath))
                {
                    try
                    {
                        foreach (var line in File.ReadAllLines(_memoPath))
                        {
                            var parts = line.Split('\t');
                            if (parts.Length != 3) continue;
                            if (long.TryParse(parts[1], out var len) && long.TryParse(parts[2], out var ticks))
                                OkStates[parts[0]] = (len, ticks);
                        }
                    }
                    catch { }
                }
                _memoTimer = new Timer(_ => FlushMemoIfDue(), null, TimeSpan.FromMilliseconds(MemoSaveIntervalMs), TimeSpan.FromMilliseconds(MemoSaveIntervalMs));
            }
        }
    }

    private static long _lastMemoWrite;
    private static int _memoDirty;

    /// <summary>1.15.6.440: how many times cache-ok-memo.txt was actually written (tests).</summary>
    internal static long MemoWrites => Interlocked.Read(ref _memoWrites);

    /// <summary>1.15.6.440: write the verified-OK memo now if changed (tests and shutdown). <see cref="PersistMemo"/> debounces in-game writes to 45 s.</summary>
    public static void FlushMemo()
    {
        if (Interlocked.Exchange(ref _memoDirty, 0) == 0) return;
        Interlocked.Exchange(ref _lastMemoWrite, MemoClockMs());
        WriteMemo();
    }

    /// <summary>1.15.6.440: flush pending changes and stop the periodic timer on plugin shutdown/dispose.</summary>
    public static void ShutdownMemo()
    {
        lock (MemoLock)
        {
            _memoTimer?.Dispose();
            _memoTimer = null;
        }
        FlushMemo();
    }

    /// <summary>1.15.6.440: periodic timer callback; writes only when dirty and at least MemoSaveIntervalMs passed.</summary>
    internal static void FlushMemoIfDue()
    {
        if (Volatile.Read(ref _memoDirty) == 0) return;
        var now = MemoClockMs();
        var last = Interlocked.Read(ref _lastMemoWrite);
        if (last != 0 && now - last < MemoSaveIntervalMs) return;
        if (Interlocked.Exchange(ref _memoDirty, 0) == 0) return;
        Interlocked.Exchange(ref _lastMemoWrite, now);
        WriteMemo();
    }

    private static void PersistMemo()
    {
        Interlocked.Exchange(ref _memoDirty, 1);
        var now = MemoClockMs();
        var last = Interlocked.Read(ref _lastMemoWrite);
        if (last != 0 && now - last < MemoSaveIntervalMs) return;
        if (Interlocked.Exchange(ref _memoDirty, 0) == 0) return;
        Interlocked.Exchange(ref _lastMemoWrite, now);
        WriteMemo();
    }

    private static void WriteMemo()
    {
        lock (MemoLock)
        {
            if (string.IsNullOrEmpty(_memoPath)) return;
            try
            {
                var dir = Path.GetDirectoryName(_memoPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = _memoPath + ".tmp";
                var lines = OkStates.Select(kv => kv.Key + "\t" + kv.Value.Length + "\t" + kv.Value.Ticks);
                File.WriteAllLines(tmp, lines);
                File.Move(tmp, _memoPath, true);
                Interlocked.Increment(ref _memoWrites);
            }
            catch { }
        }
    }

    /// <summary>How many times a file was really opened by <see cref="LooksTruncatedMemoized"/> (tests).</summary>
    public static long Reads => Interlocked.Read(ref _reads);

    /// <summary>Same as <see cref="LooksTruncated"/>, but a file whose length and write time are unchanged since it last passed is not read again.</summary>
    public static bool LooksTruncatedMemoized(string path)
    {
        long length, ticks;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return false;
            length = info.Length;
            ticks = info.LastWriteTimeUtc.Ticks;
        }
        catch
        {
            return false;
        }

        if (OkStates.TryGetValue(path, out var seen) && seen == (length, ticks)) return false;
        Interlocked.Increment(ref _reads);
        var truncated = LooksTruncated(path);
        if (!truncated)
        {
            OkStates[path] = (length, ticks);
            PersistMemo();
        }
        return truncated;
    }

    public static bool LooksTruncated(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var length = fs.Length;
            if (length <= 0) return true;
            // The cache stores files by hash, often without an extension: sniff the header instead of trusting a name.
            // Other formats are covered by the hash check (MaxHashVerifyBytes); a header guess there could evict healthy files.
            return LooksTruncatedTex(fs, length);
        }
        catch
        {
            return false; // unreadable right now (in use): not proof of a bad file
        }
    }

    /// <summary>Mip levels smaller than this are padded oddly (a few bytes past the end of a valid file); they are not checked.</summary>
    public const int MinCheckedMipBytes = 64;

    /// <summary>
    /// .tex header (80 bytes): every mip level of at least <see cref="MinCheckedMipBytes"/> bytes must end inside the file.
    /// 1.15.6.412: tiny tail mips are ignored. Valid textures (for example 64x128, BC1, 8 mips, length 5560) have 1x2 or 2x4 tail
    /// mips whose 16-byte slots end a few bytes past the end of the file, which 410 reported as a cut file.
    /// </summary>
    private static bool LooksTruncatedTex(FileStream fs, long length)
    {
        if (length < TexMipTrimmer.HeaderSize) return false;
        var b = new byte[TexMipTrimmer.HeaderSize];
        fs.Position = 0;
        if (fs.Read(b, 0, b.Length) < b.Length) return false;
        return LooksTruncatedTexHeader(b, length);
    }

    /// <summary>The header check of <see cref="LooksTruncatedTex"/> on an already read 80-byte header (tests).</summary>
    internal static bool LooksTruncatedTexHeader(byte[] b, long length)
    {
        if (b.Length < TexMipTrimmer.HeaderSize) return false;
        if (!TexMipTrimmer.LooksLikeTexHeader(b)) return false;
        var format = BitConverter.ToUInt32(b, 4);
        int width = BitConverter.ToUInt16(b, 8), height = BitConverter.ToUInt16(b, 10);
        var mips = b[14] & 0x7F;
        if (mips < 1 || mips > 13) return false;
        // 1.15.6.434: many official .tex files store *virtual* mip offsets (often header + uncompressed RGBA size),
        // while the file itself is tightly packed compressed data starting at the 80-byte header. Using those offsets
        // as file positions flagged healthy files (size == expected) as truncated and re-downloaded them.
        // Compare the packed compressed size to the file length instead. Tiny tail mips are still ignored.
        long packed = TexMipTrimmer.HeaderSize;
        for (var i = 0; i < mips; i++)
        {
            var size = TexMipTrimmer.MipSize(format, Math.Max(1, width >> i), Math.Max(1, height >> i));
            if (size < 0) return false; // format not understood: do not evict
            if (size >= MinCheckedMipBytes && packed + size > length) return true;
            packed += size;
        }
        return false;
    }
}

/// <summary>
/// 1.15.6.444 (Blocker 4): tracks per-run apply ownership and safe post-apply delay cleanup so cancellation,
/// disposal, or a null CTS can never skip removing a pair from running apply tasks or remove a newer run.
/// </summary>
internal static class ApplyTaskCleanup
{
    public static bool TryRemoveRun<TKey>(Dictionary<TKey, long> runningTasks, TKey key, long runId) where TKey : notnull
    {
        if (runningTasks.TryGetValue(key, out var activeRunId) && activeRunId == runId)
        {
            return runningTasks.Remove(key);
        }

        return false;
    }

    public static async Task SafePostApplyDelayAsync(int delayMs, CancellationTokenSource? cts)
    {
        if (cts == null || delayMs <= 0) return;

        try
        {
            var token = cts.Token;
            if (token.IsCancellationRequested) return;
            await Task.Delay(delayMs, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Pipeline cancelled during disconnect/zone/shutdown; never throw from finally.
        }
        catch (ObjectDisposedException)
        {
            // CTS disposed concurrently; never throw from finally.
        }
    }
}
