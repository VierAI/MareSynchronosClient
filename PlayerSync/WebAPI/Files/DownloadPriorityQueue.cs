using MareSynchronos.MareConfiguration;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.WebAPI.Files;

/// <summary>
/// Tier-aware queue in front of the download slot semaphore. Every download waits here for a slot.
/// Each download has a tier (see <see cref="PriorityTiers"/>, 0 = best). Strict priority ordering of free slots:
/// whenever a slot is free it goes to the best waiting tier, ties by arrival. Nothing is reserved, paused or slowed:
/// tier 0 can use every slot, tier 1 whatever tier 0 is not using, and so on. Running downloads are never interrupted.
/// Slot accounting stays in <see cref="FileTransferOrchestrator"/>; this class only decides who gets the next free slot.
/// </summary>
public sealed class DownloadPriorityQueue
{
    private sealed class Waiter
    {
        public required string Key { get; init; }
        public int Tier { get; set; }
        public required long Sequence { get; init; }
        public required TaskCompletionSource Tcs { get; init; }
        public long EnqueuedTick { get; } = Environment.TickCount64;
        // Players that need this file; the tier is the best tier among them (re-evaluated by Retier). Guarded by _lock.
        public List<Pair> Pairs { get; } = [];
    }

    private readonly ILogger<DownloadPriorityQueue> _logger;
    private readonly InGameFriendService _friends;
    private readonly object _lock = new();
    private readonly List<Waiter> _waiters = [];
    // Slot holders by key, value = tier of the holder. _holderSeq is the waiter that took the slot (1.15.6.428: identity, not just the hash).
    private readonly Dictionary<string, int> _holders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Pair>> _holderPairs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _holderSeq = new(StringComparer.Ordinal);
    private Func<bool> _tryAcquireSlot = () => false;
    private Action _releaseSlot = () => { };
    private long _sequence;
    // Club fix: longest slot wait per player UID since the last completed apply (for the "completed in" line). Guarded by _lock.
    private readonly Dictionary<string, long> _waitMs = new(StringComparer.Ordinal);

    /// <summary>The running queue, for read-only debug readers (the debug IPC and the apply log line).</summary>
    public static DownloadPriorityQueue? Instance { get; private set; }

    public DownloadPriorityQueue(ILogger<DownloadPriorityQueue> logger, InGameFriendService friends)
    {
        _logger = logger;
        _friends = friends;
        PriorityWorkGate.TierResolver = GetTier;
        Instance = this;
        // 1.15.6.425 (424 audit I-2): a whitelist edit changes who has a whitelisted sound: re-tier waiting downloads at once.
        NoiseFilter.Changed += whitelist =>
        {
            if (whitelist && VierAIConfigStore.Current.NoisesPrioritizeWhitelistedSound) Retier("a whitelist edit");
            if (whitelist && VierAIConfigStore.Current.NoisesPrioritizeWhitelistedSound) PSyncCrowd.RequestBudgetEvaluation();
        };
    }

    /// <summary>Longest download slot wait (ms) for this player since the last call, then resets it.</summary>
    public long TakeQueueWaitMs(Pair pair)
    {
        lock (_lock)
        {
            return _waitMs.Remove(pair.UserData.UID, out var ms) ? ms : 0;
        }
    }

    /// <summary>Read-only queue view for one player: files waiting for a slot, best position among all waiting files
    /// (1 = next, 0 = nothing waiting) and files holding a slot right now.</summary>
    public (int Waiting, int BestPosition, int Running) GetQueueInfo(Pair pair)
    {
        lock (_lock)
        {
            var ordered = _waiters.OrderBy(w => w.Tier).ThenBy(w => w.Sequence).ToList();
            int waiting = 0, best = 0;
            for (var i = 0; i < ordered.Count; i++)
            {
                if (!ordered[i].Pairs.Contains(pair)) continue;
                waiting++;
                if (best == 0) best = i + 1;
            }
            var running = _holderPairs.Values.Count(l => l.Contains(pair));
            return (waiting, best, running);
        }
    }

    /// <summary>1.15.5.1401: totals for the debug IPC: files waiting for a slot and slots held right now.</summary>
    public (int Waiting, int Running) GetTotals()
    {
        lock (_lock)
        {
            return (_waiters.Count, _holders.Count);
        }
    }

    /// <summary>Called once by the orchestrator: tries to take a free slot from the semaphore without waiting.</summary>
    public void SetSlotAcquirer(Func<bool> tryAcquireSlot) => _tryAcquireSlot = tryAcquireSlot;

    /// <summary>1.15.6.427 (PFAF-28): called once by the orchestrator: gives one semaphore slot back (and pumps).</summary>
    public void SetSlotReleaser(Action releaseSlot) => _releaseSlot = releaseSlot;

    /// <summary>
    /// 1.15.6.428: forgets this key as a slot holder only when <paramref name="sequence"/> is the waiter that holds it.
    /// True when it was this waiter (its slot must then be released by the caller, with no key: another download of the same
    /// file must not be forgotten). A cancelled waiter of a re-queued file therefore does not free the new download's slot.
    /// </summary>
    public bool TryForgetHolder(string? key, long sequence)
    {
        lock (_lock)
        {
            if (!SlotHandoff.ForgetIfHolder(_holderSeq, key, sequence)) return false;
            _holderPairs.Remove(key!);
            _holderSeq.Remove(key!);
            return _holders.Remove(key!);
        }
    }

    private Func<int> _slotLimit = () => 0; // 1.15.6.213: the effective download limit (total slots)

    /// <summary>1.15.6.213: called once by the orchestrator: the effective parallel download limit, split per tier (TierSlots).</summary>
    public void SetSlotLimit(Func<int> slotLimit) => _slotLimit = slotLimit;

    /// <summary>1.15.6.213: per-tier shares right now (null = no split), with running and waiting counts per tier.</summary>
    public (int[]? Allow, int[] Running, int[] Waiting) GetTierSlots()
    {
        lock (_lock)
        {
            var running = new int[TierSlots.Tiers];
            var waiting = new int[TierSlots.Tiers];
            var allow = TierAllowancesLocked(running, waiting);
            return (allow, running, waiting);
        }
    }

    private int[]? TierAllowancesLocked(int[] running, int[] waiting)
    {
        foreach (var t in _holders.Values) running[TierSlots.Clamp(t)]++;
        foreach (var w in _waiters) waiting[TierSlots.Clamp(w.Tier)]++;
        int total;
        try { total = _slotLimit(); } catch { total = 0; }
        if (total < TierSlots.Tiers) return null;
        Span<int> demand = stackalloc int[TierSlots.Tiers];
        for (var i = 0; i < TierSlots.Tiers; i++) demand[i] = running[i] + waiting[i];
        return TierSlots.Allowances(total, demand);
    }

    /// <summary>The tier of the batch's player.</summary>
    public int GetTier(DownloadBatchInfo batch) => GetTier(batch.Pair);

    public int GetTier(Pair? pair) => GetTier(pair, null);

    /// <summary>1.15.6.425 / 1.15.6.443: the tier of a pair (fileHash == null) or one file for this player.
    /// When NoisesPrioritizeWhitelistedSound is on and the pair has a whitelisted sound, both pair-level tiering
    /// (crowd, budget, not-drawn defer, apply/batch, status) and per-file sound downloads get tier 0 (Listed).</summary>
    public int GetTier(Pair? pair, string? fileHash)
    {
        if (pair == null) return PriorityTiers.Everyone;
        var cfg = VierAIConfigStore.Current;
        var uid = pair.UserData.UID;
        var alias = pair.UserData.Alias;
        var listed = cfg.UIDsToPrioritize.Exists(p =>
            string.Equals(p, uid, StringComparison.Ordinal) || (!string.IsNullOrEmpty(alias) && string.Equals(p, alias, StringComparison.Ordinal)));
        // 1.15.6.443: pair-level whitelisted-sound boost (tier 0) while keeping per-file .scd SoundBoost intact.
        var whitelistedSound = fileHash == null
            ? PriorityTiers.PairSoundBoost(cfg.NoisesPrioritizeWhitelistedSound, () => pair.PSyncHasWhitelistedSound)
            : PriorityTiers.SoundBoost(cfg.NoisesPrioritizeWhitelistedSound, () => pair.PSyncIsSoundFile(fileHash), () => pair.PSyncHasWhitelistedSound)
              || PriorityTiers.PairSoundBoost(cfg.NoisesPrioritizeWhitelistedSound, () => pair.PSyncHasWhitelistedSound);
        return PriorityTiers.Classify(listed, _friends.IsFriend(pair.HashedCID), _friends.IsPartyMember(pair.HashedCID), pair.IsDirectlyPaired && !pair.IsOneSidedPair, whitelistedSound);
    }

    /// <summary>Starts waiting for a slot. The slot has been taken from the semaphore when the task completes.</summary>
    public SlotTicket WaitForSlotAsync(string key, int tier, CancellationToken token, Pair? pair = null)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (pair != null) tier = Math.Min(tier, GetTier(pair, key)); // 1.15.6.425: a boosted sound file waits in the top tier
        var waiter = new Waiter { Key = key, Tier = tier, Sequence = Interlocked.Increment(ref _sequence), Tcs = tcs };
        if (pair != null) waiter.Pairs.Add(pair);
        lock (_lock)
        {
            _waiters.Add(waiter);
        }

        if (token.CanBeCanceled)
        {
            var reg = token.Register(() =>
            {
                lock (_lock)
                {
                    _waiters.Remove(waiter);
                }
                // Does nothing if a slot was already handed over; the caller then runs and releases as usual.
                tcs.TrySetCanceled(token);
                // 1.15.6.214 (audit T2): a cancelled waiter lowers its tier's demand; hand out slots that became eligible now.
                Pump();
            });
            tcs.Task.ContinueWith(_ => reg.Dispose(), TaskScheduler.Default);
        }

        Pump();
        return new SlotTicket(key, waiter.Sequence, tcs.Task);
    }

    /// <summary>Raises a queued or running download to a better tier (a higher-tier player now needs a file that is already in flight).</summary>
    public void Promote(string key, int tier, Pair? pair = null)
    {
        var from = -1;
        if (pair != null) tier = Math.Min(tier, GetTier(pair, key)); // 1.15.6.425: per-file tier (sound boost)
        lock (_lock)
        {
            var waiter = _waiters.Find(w => string.Equals(w.Key, key, StringComparison.Ordinal));
            if (waiter != null)
            {
                if (pair != null && !waiter.Pairs.Contains(pair)) waiter.Pairs.Add(pair);
                if (tier < waiter.Tier) { from = waiter.Tier; waiter.Tier = tier; }
            }
            else if (_holders.TryGetValue(key, out var current))
            {
                if (pair != null && _holderPairs.TryGetValue(key, out var holderPairs) && !holderPairs.Contains(pair)) holderPairs.Add(pair);
                if (tier < current)
                {
                    from = current;
                    _holders[key] = tier;
                }
            }
        }

        if (from >= 0)
            _logger.LogInformation("Priority: promoted {hash} from tier {from} to tier {to} ({name})", key, from, tier, PriorityTiers.Name(tier));
        Pump();
    }

    /// <summary>Forgets the slot holder. Call before the semaphore slot is released, then call <see cref="Pump"/>.</summary>
    public void OnSlotReleased(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        lock (_lock)
        {
            _holders.Remove(key);
            _holderPairs.Remove(key);
            _holderSeq.Remove(key);
        }
    }

    /// <summary>
    /// Re-computes the tier of every waiting and running download from the players that need it, after the priority list
    /// or the in-game friends changed. Running downloads are never paused, only re-tiered. Then hands out free slots again.
    /// </summary>
    public void Retier(string reason)
    {
        var changed = 0;
        var considered = 0;
        lock (_lock)
        {
            try
            {
                foreach (var w in _waiters)
                {
                    if (w.Pairs.Count == 0) continue;
                    considered++;
                    var t = BestTierOf(w.Pairs, w.Key);
                    if (t != w.Tier) { w.Tier = t; changed++; }
                }

                foreach (var key in _holders.Keys.ToList())
                {
                    if (!_holderPairs.TryGetValue(key, out var pairs) || pairs.Count == 0) continue;
                    considered++;
                    var t = BestTierOf(pairs, key);
                    if (t != _holders[key]) { _holders[key] = t; changed++; }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Priority: re-tier failed");
            }
        }

        _logger.Log(changed > 0 ? LogLevel.Information : LogLevel.Debug,
            "Priority: re-evaluated tiers after {reason}: {changed} of {considered} download(s) changed tier", reason, changed, considered);
        Pump();
    }

    private int BestTierOf(List<Pair> pairs, string key)
    {
        return PriorityTiers.BestOf(pairs, p => GetTier(p, key));
    }

    /// <summary>Hands out free slots to waiting downloads, best tier first, then by arrival.</summary>
    public void Pump()
    {
        var staleHandoffs = 0;
        lock (_lock)
        {
            while (_waiters.Count > 0)
            {
                // 1.15.6.213: only tiers below their share (TierSlots) may start a download; recomputed per hand-out.
                var running = new int[TierSlots.Tiers];
                var waiting = new int[TierSlots.Tiers];
                var allow = TierAllowancesLocked(running, waiting);
                var next = PickNextLocked(allow, running);
                if (next == null) break;
                if (!_tryAcquireSlot()) break;

                _waiters.Remove(next);
                _holders[next.Key] = next.Tier;
                _holderPairs[next.Key] = next.Pairs;
                _holderSeq[next.Key] = next.Sequence;
                var waited = Environment.TickCount64 - next.EnqueuedTick;
                foreach (var wp in next.Pairs)
                {
                    var uid = wp.UserData.UID;
                    if (!_waitMs.TryGetValue(uid, out var prev) || waited > prev) _waitMs[uid] = waited;
                }
                // 1.15.6.427 (PFAF-28): when the waiter was cancelled before it got the slot, the holder entry is dropped and the slot
                // goes back (after the lock is released); before, nobody ever released it and the queue showed a permanent "+N waiting".
                SlotHandoff.Complete(() => next.Tcs.TrySetResult(), () =>
                {
                    // Only this waiter was just recorded as the holder (same key and sequence).
                    if (SlotHandoff.ForgetIfHolder(_holderSeq, next.Key, next.Sequence))
                    {
                        _holders.Remove(next.Key);
                        _holderPairs.Remove(next.Key);
                        _holderSeq.Remove(next.Key);
                    }
                }, () => staleHandoffs++);
            }
        }

        for (; staleHandoffs > 0; staleHandoffs--)
        {
            _logger.LogDebug("Priority: a download was cancelled as its slot was handed over; the slot is released");
            _releaseSlot();
        }
    }

    private static int DistanceBucket(Waiter w)
    {
        float best = float.MaxValue;
        foreach (var p in w.Pairs)
        {
            var d = MareSynchronos.Services.PSyncCrowd.DistanceOf(p.UserData.UID);
            if (d < best) best = d;
        }
        return best >= 10_000f ? int.MaxValue : (int)(best / 10f);
    }

    private Waiter? PickNextLocked(int[]? allow, int[] running)
    {
        // 1.15.5.1217: tier first, then distance (10-yalm buckets so small movements do not reshuffle), then arrival order.
        // 1.15.6.213: tiers at their share are skipped.
        bool Eligible(Waiter w) => allow == null || running[TierSlots.Clamp(w.Tier)] < allow[TierSlots.Clamp(w.Tier)];
        Waiter? pick = null;
        var pickBucket = int.MaxValue;
        foreach (var w in _waiters)
        {
            if (!Eligible(w)) continue;
            if (pick == null) { pick = w; pickBucket = DistanceBucket(w); continue; }
            if (w.Tier > pick.Tier) continue;
            var bucket = DistanceBucket(w);
            if (w.Tier < pick.Tier || bucket < pickBucket || (bucket == pickBucket && w.Sequence < pick.Sequence))
            {
                pick = w;
                pickBucket = bucket;
            }
        }

        return pick;
    }
}