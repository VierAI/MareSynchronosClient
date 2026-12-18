namespace MareSynchronos.Services.TextureCap;

/// <summary>
/// 1.15.6.442: immutable per-player live texture-cap stats snapshot (estimated GPU texture memory).
/// </summary>
public sealed record PairLiveStats(
    string Uid,
    string Name,
    int Classified,
    int Capped,
    int Swapped,
    long OriginalBytes,
    long ShrunkBytes,
    long GearSavedBytes,
    long BodySavedBytes,
    BucketBreakdown Buckets,
    DateTime LastUpdatedUtc)
{
    public long SavedBytes => Math.Max(0, OriginalBytes - ShrunkBytes);
}

/// <summary>
/// 1.15.6.442: a player who recently left view/unloaded/paused/zoned, kept in a bounded recent list for the stats window.
/// </summary>
public sealed record RecentPairStats(
    PairLiveStats Stats,
    DateTime LeftAtUtc,
    string Reason,
    bool CanRestoreOnVisibility);

/// <summary>
/// 1.15.6.442: zero-allocation headline summary for the sampler and Settings one-liner.
/// </summary>
public readonly record struct LiveSavingsHeadline(
    int PresentPlayers,
    int PresentWithSavings,
    long TotalSavedBytes,
    long GearSavedBytes,
    long BodySavedBytes,
    BucketBreakdown Buckets);

/// <summary>
/// 1.15.6.442: full immutable snapshot for the Texture Cap Savings window.
/// </summary>
public sealed record LiveSavingsSnapshot(
    LiveSavingsHeadline Headline,
    IReadOnlyList<PairLiveStats> Present,
    IReadOnlyList<RecentPairStats> Recent);

/// <summary>
/// 1.15.6.442: pure, thread-safe live tracker separating currently present players from recently-left players.
/// Headline savings sum ONLY present players. Recently-left players are bounded to <see cref="MaxRecent"/>
/// entries and expire after <see cref="RecentTtl"/>. Injectable clock for deterministic unit testing.
/// </summary>
public sealed class TextureCapLiveTracker
{
    public const int MaxRecent = 100;
    public static readonly TimeSpan RecentTtl = TimeSpan.FromMinutes(15);

    private readonly Lock _lock = new();
    private readonly Func<DateTime> _utcNow;
    private readonly Dictionary<string, PairLiveStats> _present = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RecentPairStats> _recent = new(StringComparer.Ordinal);
    // 1.15.6.442: latest background classification counts per UID so RecordClassified never resurrects a departed pair as present.
    private readonly Dictionary<string, (string Name, int Classified, int Capped)> _lastClassified = new(StringComparer.Ordinal);
    private const int MaxClassifiedCache = 512;

    public TextureCapLiveTracker(Func<DateTime>? utcNow = null)
    {
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public int PresentCount { get { lock (_lock) return _present.Count; } }
    public int RecentCount { get { lock (_lock) { PruneRecentLocked(_utcNow()); return _recent.Count; } } }

    /// <summary>Record an active apply for a currently present player (moves them out of recent if returning).</summary>
    public void RecordApplied(
        string uid,
        string name,
        int swapped,
        long originalBytes,
        long shrunkBytes,
        long gearSavedBytes,
        long bodySavedBytes,
        BucketBreakdown buckets)
    {
        if (string.IsNullOrEmpty(uid)) return;
        var now = _utcNow();
        lock (_lock)
        {
            int classified = 0, capped = 0;
            if (_present.TryGetValue(uid, out var existing))
            {
                classified = existing.Classified;
                capped = existing.Capped;
            }
            else if (_lastClassified.TryGetValue(uid, out var cls))
            {
                classified = cls.Classified;
                capped = cls.Capped;
            }
            if (capped < swapped) capped = swapped;

            _recent.Remove(uid);
            _present[uid] = new PairLiveStats(
                uid,
                string.IsNullOrEmpty(name) ? uid : name,
                classified,
                capped,
                swapped,
                Math.Max(0, originalBytes),
                Math.Max(0, shrunkBytes),
                Math.Max(0, gearSavedBytes),
                Math.Max(0, bodySavedBytes),
                buckets,
                now);
        }
    }

    /// <summary>
    /// Update classification counts from the background worker. Never inserts a departed player into present;
    /// stores counts in a bounded side cache so an imminent ApplyCaps picks them up.
    /// </summary>
    public void RecordClassified(string uid, string name, int classified, int capped)
    {
        if (string.IsNullOrEmpty(uid)) return;
        lock (_lock)
        {
            if (_lastClassified.Count >= MaxClassifiedCache && !_lastClassified.ContainsKey(uid))
                _lastClassified.Clear();
            _lastClassified[uid] = (name, classified, capped);

            if (_present.TryGetValue(uid, out var existing))
            {
                _present[uid] = existing with
                {
                    Name = !string.IsNullOrEmpty(name) ? name : existing.Name,
                    Classified = classified,
                    Capped = Math.Max(capped, existing.Swapped),
                };
            }
        }
    }

    /// <summary>
    /// Move a player from present to the bounded recent list (unload, offline, pause, left view, zone).
    /// <paramref name="canRestoreOnVisibility"/> is true only when their Penumbra temp collection stayed alive
    /// (e.g. walked out of render range) so a light visibility return can restore their live stats.
    /// </summary>
    public bool MarkLeft(string uid, string reason, bool canRestoreOnVisibility = false)
    {
        if (string.IsNullOrEmpty(uid)) return false;
        var now = _utcNow();
        lock (_lock)
        {
            if (!_present.Remove(uid, out var stats))
            {
                // If already in recent and now permanently unloaded/paused, disallow visibility restore.
                if (!canRestoreOnVisibility && _recent.TryGetValue(uid, out var existingRecent) && existingRecent.CanRestoreOnVisibility)
                {
                    _recent[uid] = existingRecent with { CanRestoreOnVisibility = false, Reason = reason };
                }
                PruneRecentLocked(now);
                return false;
            }

            if (stats.SavedBytes > 0 || stats.Capped > 0 || stats.Swapped > 0)
            {
                _recent[uid] = new RecentPairStats(stats, now, reason, canRestoreOnVisibility);
            }
            PruneRecentLocked(now);
            return true;
        }
    }

    /// <summary>
    /// Restore a player from recent back to present when they return into view and still have active capped textures
    /// (light visibility reapply skips ApplyCaps because files did not change).
    /// </summary>
    public bool RestoreOnVisibilityReturn(string uid)
    {
        if (string.IsNullOrEmpty(uid)) return false;
        var now = _utcNow();
        lock (_lock)
        {
            PruneRecentLocked(now);
            if (_present.ContainsKey(uid)) return false;
            if (!_recent.TryGetValue(uid, out var recent) || !recent.CanRestoreOnVisibility) return false;
            _recent.Remove(uid);
            _present[uid] = recent.Stats with { LastUpdatedUtc = now };
            return true;
        }
    }

    /// <summary>Move every currently present player to recent (e.g. zone switch or disconnect).</summary>
    public int MarkAllLeft(string reason, bool canRestoreOnVisibility = false)
    {
        var now = _utcNow();
        lock (_lock)
        {
            if (!canRestoreOnVisibility)
            {
                foreach (var key in _recent.Keys.ToList())
                {
                    if (_recent[key].CanRestoreOnVisibility)
                        _recent[key] = _recent[key] with { CanRestoreOnVisibility = false };
                }
            }
            int moved = _present.Count;
            if (moved == 0)
            {
                PruneRecentLocked(now);
                return 0;
            }
            foreach (var (uid, stats) in _present)
            {
                if (stats.SavedBytes > 0 || stats.Capped > 0 || stats.Swapped > 0)
                    _recent[uid] = new RecentPairStats(stats, now, reason, canRestoreOnVisibility);
            }
            _present.Clear();
            PruneRecentLocked(now);
            return moved;
        }
    }

    /// <summary>Remove a player from present without moving them to recent (e.g. became exempt or cap turned off).</summary>
    public bool RemoveFromPresent(string uid)
    {
        if (string.IsNullOrEmpty(uid)) return false;
        lock (_lock)
        {
            if (_recent.TryGetValue(uid, out var r) && r.CanRestoreOnVisibility)
                _recent[uid] = r with { CanRestoreOnVisibility = false };
            return _present.Remove(uid);
        }
    }

    /// <summary>Clear all present stats (e.g. cap turned off entirely).</summary>
    public void ClearPresent()
    {
        lock (_lock)
        {
            _present.Clear();
            foreach (var key in _recent.Keys.ToList())
            {
                if (_recent[key].CanRestoreOnVisibility)
                    _recent[key] = _recent[key] with { CanRestoreOnVisibility = false };
            }
        }
    }

    /// <summary>Clear both present and recent state (e.g. ClearAll).</summary>
    public void ClearAll()
    {
        lock (_lock)
        {
            _present.Clear();
            _recent.Clear();
            _lastClassified.Clear();
        }
    }

    /// <summary>
    /// Safety-net reconciliation against the live visible non-paused pair UID set.
    /// Any UID in present that is no longer in <paramref name="visibleNonPausedUids"/> is moved to recent.
    /// </summary>
    public int ReconcilePresent(IReadOnlySet<string> visibleNonPausedUids)
    {
        var now = _utcNow();
        lock (_lock)
        {
            List<string>? stale = null;
            foreach (var uid in _present.Keys)
            {
                if (!visibleNonPausedUids.Contains(uid))
                {
                    stale ??= new List<string>();
                    stale.Add(uid);
                }
            }
            if (stale == null)
            {
                PruneRecentLocked(now);
                return 0;
            }
            foreach (var uid in stale)
            {
                if (_present.Remove(uid, out var stats) && (stats.SavedBytes > 0 || stats.Capped > 0 || stats.Swapped > 0))
                    _recent[uid] = new RecentPairStats(stats, now, "left view", CanRestoreOnVisibility: true);
            }
            PruneRecentLocked(now);
            return stale.Count;
        }
    }

    /// <summary>Fast, allocation-free headline summary over ONLY currently present players.</summary>
    public LiveSavingsHeadline GetHeadline()
    {
        lock (_lock)
        {
            int present = _present.Count;
            int withSavings = 0;
            long totalSaved = 0, gear = 0, body = 0;
            BucketBreakdown buckets = default;
            foreach (var s in _present.Values)
            {
                var saved = s.SavedBytes;
                if (saved > 0 || s.Swapped > 0) withSavings++;
                totalSaved += saved;
                gear += s.GearSavedBytes;
                body += s.BodySavedBytes;
                buckets += s.Buckets;
            }
            return new LiveSavingsHeadline(present, withSavings, totalSaved, gear, body, buckets);
        }
    }

    public PairLiveStats? GetPresent(string uid)
    {
        if (string.IsNullOrEmpty(uid)) return null;
        lock (_lock) return _present.TryGetValue(uid, out var s) ? s : null;
    }

    /// <summary>Immutable snapshot for the stats window UI.</summary>
    public LiveSavingsSnapshot GetSnapshot(bool includeRecent)
    {
        var now = _utcNow();
        lock (_lock)
        {
            PruneRecentLocked(now);
            int presentCount = _present.Count;
            int withSavings = 0;
            long totalSaved = 0, gear = 0, body = 0;
            BucketBreakdown buckets = default;
            var presentList = new List<PairLiveStats>(presentCount);
            foreach (var s in _present.Values)
            {
                var saved = s.SavedBytes;
                if (saved > 0 || s.Swapped > 0) withSavings++;
                totalSaved += saved;
                gear += s.GearSavedBytes;
                body += s.BodySavedBytes;
                buckets += s.Buckets;
                presentList.Add(s);
            }
            presentList.Sort((a, b) =>
            {
                var cmp = b.SavedBytes.CompareTo(a.SavedBytes);
                return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            List<RecentPairStats> recentList;
            if (includeRecent && _recent.Count > 0)
            {
                recentList = new List<RecentPairStats>(_recent.Values);
                recentList.Sort((a, b) => b.LeftAtUtc.CompareTo(a.LeftAtUtc));
            }
            else
            {
                recentList = [];
            }

            var headline = new LiveSavingsHeadline(presentCount, withSavings, totalSaved, gear, body, buckets);
            return new LiveSavingsSnapshot(headline, presentList, recentList);
        }
    }

    private void PruneRecentLocked(DateTime nowUtc)
    {
        if (_recent.Count == 0) return;

        // 1) Expire entries older than RecentTtl.
        List<string>? expired = null;
        foreach (var (uid, entry) in _recent)
        {
            if (nowUtc - entry.LeftAtUtc > RecentTtl)
            {
                expired ??= new List<string>();
                expired.Add(uid);
            }
        }
        if (expired != null)
        {
            foreach (var uid in expired) _recent.Remove(uid);
        }

        // 2) Bound total count to MaxRecent by evicting oldest LeftAtUtc first.
        while (_recent.Count > MaxRecent)
        {
            string? oldestKey = null;
            DateTime oldestTime = DateTime.MaxValue;
            foreach (var (uid, entry) in _recent)
            {
                if (entry.LeftAtUtc < oldestTime || (entry.LeftAtUtc == oldestTime && string.CompareOrdinal(uid, oldestKey) < 0))
                {
                    oldestTime = entry.LeftAtUtc;
                    oldestKey = uid;
                }
            }
            if (oldestKey == null) break;
            _recent.Remove(oldestKey);
        }
    }
}
