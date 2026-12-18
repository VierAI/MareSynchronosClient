using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;

namespace MareSynchronos.WebAPI.Files;

/// <summary>
/// 1.15.6.439: handle for raising a queued work item to a better priority tier (used when a higher-tier caller joins an
/// already-queued write).
/// </summary>
public interface ITierPromoter
{
    void Promote(int tier);
}

internal interface IIntrusiveTierNode<T> where T : class, IIntrusiveTierNode<T>
{
    int Tier { get; set; }
    T? Prev { get; set; }
    T? Next { get; set; }
    bool Queued { get; set; }
}

/// <summary>
/// 1.15.6.439: per-tier FIFO intrusive queues (0 = best, 4 = everyone else). Caller holds its own lock.
/// O(1) enqueue, O(1) removal on cancellation, O(1) dequeue of the oldest item in the best non-empty tier, and O(1) promotion.
/// 1.15.6.441: strict tier priority only (no cross-tier promotion by wait time); best non-empty tier always goes first, FIFO within a tier.
/// </summary>
internal sealed class TieredQueue<T> where T : class, IIntrusiveTierNode<T>
{
    private const int TierCount = PriorityTiers.Everyone + 1;

    private readonly T?[] _heads = new T?[TierCount];
    private readonly T?[] _tails = new T?[TierCount];

    public int Count { get; private set; }

    public static int ClampTier(int tier) => Math.Clamp(tier, PriorityTiers.Listed, PriorityTiers.Everyone);

    public void Enqueue(T node)
    {
        var t = ClampTier(node.Tier);
        node.Tier = t;
        node.Prev = _tails[t];
        node.Next = null;
        if (_tails[t] != null) _tails[t]!.Next = node;
        else _heads[t] = node;
        _tails[t] = node;
        node.Queued = true;
        Count++;
    }

    public void Remove(T node)
    {
        if (!node.Queued) return;
        var t = node.Tier;
        if (node.Prev != null) node.Prev.Next = node.Next;
        else _heads[t] = node.Next;
        if (node.Next != null) node.Next.Prev = node.Prev;
        else _tails[t] = node.Prev;
        node.Prev = null;
        node.Next = null;
        node.Queued = false;
        Count--;
    }

    public T? PeekBest()
    {
        if (Count == 0) return null;
        for (var i = 0; i < TierCount; i++)
        {
            var head = _heads[i];
            if (head != null) return head;
        }
        return null;
    }

    public T? DequeueBest()
    {
        var best = PeekBest();
        if (best == null) return null;
        Remove(best);
        return best;
    }

    public void Promote(T node, int newTier)
    {
        var clamped = ClampTier(newTier);
        if (!node.Queued || clamped >= node.Tier) return;
        // 1.15.6.441: move node to the tail of its new (better) tier list so it preserves FIFO among items already in that tier.
        Remove(node);
        node.Tier = clamped;
        Enqueue(node);
    }
}

/// <summary>
/// 1.15.6.439: tier-ordered async permit gate with the same capacity semantics as SemaphoreSlim(n, n).
/// Waiters are served best-tier-first, strictly FIFO within each tier. Newly arriving callers never barge past waiting callers.
/// 1.15.6.441: strict tier priority only (lower tiers never bump higher tiers regardless of wait duration).
/// Pure (no game or service types) so it is unit-tested.
/// </summary>
public sealed class TieredGate
{
    private sealed class Waiter : TaskCompletionSource<bool>, IIntrusiveTierNode<Waiter>
    {
        public readonly TieredGate Gate;
        public readonly CancellationToken Token;
        public int Tier { get; set; }
        public Waiter? Prev { get; set; }
        public Waiter? Next { get; set; }
        public bool Queued { get; set; }
        public CancellationTokenRegistration Registration;
        public bool Completed;

        public Waiter(TieredGate gate, int tier, CancellationToken token)
            : base(TaskCreationOptions.RunContinuationsAsynchronously)
        {
            Gate = gate;
            Tier = tier;
            Token = token;
        }
    }

    private readonly object _lock = new();
    private readonly TieredQueue<Waiter> _waiters = new();
    private int _count;

    public TieredGate(int maxCount)
    {
        if (maxCount < 1) throw new ArgumentOutOfRangeException(nameof(maxCount));
        MaxCount = maxCount;
        _count = maxCount;
    }

    public int MaxCount { get; }

    public int CurrentCount { get { lock (_lock) return _count; } }

    public int WaiterCount { get { lock (_lock) return _waiters.Count; } }

    /// <summary>Takes a permit immediately only if one is free and nobody is waiting; otherwise queues by tier.</summary>
    public Task WaitAsync(int tier = PriorityTiers.Everyone, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled(ct);

        Waiter waiter;
        lock (_lock)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled(ct);
            if (_count > 0 && _waiters.Count == 0)
            {
                _count--;
                return Task.CompletedTask;
            }
            waiter = new Waiter(this, tier, ct);
            _waiters.Enqueue(waiter);
        }

        if (ct.CanBeCanceled)
        {
            var reg = ct.Register(static state =>
            {
                var w = (Waiter)state!;
                w.Gate.CancelWaiter(w);
            }, waiter);

            bool unregisterNow;
            lock (_lock)
            {
                if (waiter.Completed)
                {
                    unregisterNow = true;
                }
                else
                {
                    waiter.Registration = reg;
                    unregisterNow = false;
                }
            }
            if (unregisterNow) reg.Unregister();
        }

        return waiter.Task;
    }

    /// <summary>Hands the permit to the oldest waiter of the best non-empty tier, or restores CurrentCount if nobody waits.</summary>
    public void Release()
    {
        while (true)
        {
            Waiter? next;
            lock (_lock)
            {
                next = _waiters.DequeueBest();
                if (next == null)
                {
                    if (_count >= MaxCount) throw new SemaphoreFullException();
                    _count++;
                    return;
                }
            }

            // Complete outside the lock. If the waiter canceled in the same instant, loop to hand the permit to the next waiter.
            var handed = next.TrySetResult(true);
            if (next.Token.CanBeCanceled) CleanupRegistration(next);
            if (handed) return;
        }
    }

    private void CancelWaiter(Waiter waiter)
    {
        lock (_lock)
        {
            _waiters.Remove(waiter);
        }
        waiter.TrySetCanceled(waiter.Token);
        CleanupRegistration(waiter);
    }

    private void CleanupRegistration(Waiter waiter)
    {
        CancellationTokenRegistration reg;
        lock (_lock)
        {
            waiter.Completed = true;
            reg = waiter.Registration;
            waiter.Registration = default;
        }
        reg.Unregister();
    }
}

/// <summary>
/// 1.15.6.437: bounds the decompressed bytes that are unpacked or about to unpack for cache writes so a burst of 1,000+ files
/// cannot pile decompressed buffers up in memory. Pure (no game or service types) so it is tested.
/// 1.15.6.440: admission RESERVES bytes under the lock (estimatedBytes when > 0, otherwise DefaultEstimate = 8 MiB by default).
/// An empty budget always admits one item even if larger than Cap (no deadlock). After unpack, callers Adjust(actual - reserved)
/// so an over-estimate frees room and wakes waiting callers immediately, and Release(held) returns the held bytes on every exit.
/// 1.15.6.441: strict tier priority only (best-tier-first, FIFO inside each tier), waking ALL fitting waiters head-of-line
/// and stopping at the first waiter that does not fit so a lower tier never takes budget a waiting higher-tier waiter needs.
/// </summary>
public sealed class ByteBudget
{
    /// <summary>1.15.6.440: fixed fallback reservation (8 MiB) used when estimatedBytes &lt;= 0.</summary>
    public const long DefaultEstimateBytes = DownloadFinalizeRules.DefaultEstimatedWriteBytes;

    private sealed class Waiter : TaskCompletionSource<long>, IIntrusiveTierNode<Waiter>
    {
        public readonly ByteBudget Budget;
        public readonly CancellationToken Token;
        public readonly long Reservation;
        public int Tier { get; set; }
        public Waiter? Prev { get; set; }
        public Waiter? Next { get; set; }
        public bool Queued { get; set; }
        public CancellationTokenRegistration Registration;
        public bool Completed;

        public Waiter(ByteBudget budget, int tier, CancellationToken token, long reservation)
            : base(TaskCreationOptions.RunContinuationsAsynchronously)
        {
            Budget = budget;
            Tier = tier;
            Token = token;
            Reservation = reservation;
        }
    }

    private readonly object _lock = new();
    private readonly TieredQueue<Waiter> _waiters = new();
    private long _inFlight;

    public ByteBudget(long cap, long defaultEstimate = DefaultEstimateBytes)
    {
        if (cap < 1) throw new ArgumentOutOfRangeException(nameof(cap));
        if (defaultEstimate < 1) throw new ArgumentOutOfRangeException(nameof(defaultEstimate));
        Cap = cap;
        DefaultEstimate = defaultEstimate;
    }

    public long Cap { get; }

    /// <summary>1.15.6.440: fallback reservation used when ReserveAsync receives estimatedBytes &lt;= 0 (defaults to 8 MiB).</summary>
    public long DefaultEstimate { get; }

    /// <summary>Total currently reserved and actual in-flight bytes.</summary>
    public long InFlight { get { lock (_lock) return _inFlight; } }

    public int WaiterCount { get { lock (_lock) return _waiters.Count; } }

    /// <summary>
    /// 1.15.6.440: reserves bytes before unpacking/gate entry. Uses <paramref name="estimatedBytes"/> when &gt; 0, otherwise
    /// <see cref="DefaultEstimate"/>. Completes immediately when no equal-or-better tier waiter is queued and the reservation fits
    /// (an empty budget always admits one item larger than <see cref="Cap"/>). Returns the exact reserved byte count that must later be adjusted/released.
    /// </summary>
    public Task<long> ReserveAsync(long estimatedBytes = 0, int tier = PriorityTiers.Everyone, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<long>(ct);

        var reservation = estimatedBytes > 0 ? estimatedBytes : DefaultEstimate;
        var clampedTier = TieredQueue<Waiter>.ClampTier(tier);
        Waiter waiter;
        lock (_lock)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled<long>(ct);
            // 1.15.6.441: admit immediately only if no waiter of equal or better tier is queued ahead and the reservation fits (no barging within a tier).
            var head = _waiters.PeekBest();
            if ((head == null || clampedTier < head.Tier) && FitsLocked(reservation))
            {
                AddInFlightLocked(reservation);
                return Task.FromResult(reservation);
            }
            waiter = new Waiter(this, clampedTier, ct, reservation);
            _waiters.Enqueue(waiter);
        }

        if (ct.CanBeCanceled)
        {
            var reg = ct.Register(static state =>
            {
                var w = (Waiter)state!;
                w.Budget.CancelWaiter(w);
            }, waiter);

            bool unregisterNow;
            lock (_lock)
            {
                if (waiter.Completed)
                {
                    unregisterNow = true;
                }
                else
                {
                    waiter.Registration = reg;
                    unregisterNow = false;
                }
            }
            if (unregisterNow) reg.Unregister();
        }

        return waiter.Task;
    }

    /// <summary>
    /// 1.15.6.440: adjusts an existing reservation by <paramref name="deltaBytes"/> (actual - reserved).
    /// Positive deltas add to InFlight; negative deltas free room and wake all fitting waiters in strict tier order.
    /// </summary>
    public void Adjust(long deltaBytes)
    {
        if (deltaBytes == 0) return;
        if (deltaBytes > 0)
        {
            lock (_lock)
            {
                AddInFlightLocked(deltaBytes);
            }
            return;
        }
        var freed = deltaBytes == long.MinValue ? long.MaxValue : -deltaBytes;
        Release(freed);
    }

    /// <summary>1.15.6.440: frees held bytes and admits/wakes ALL waiters whose reservations now fit (head-of-line in strict tier order).</summary>
    public void Release(long bytes)
    {
        if (bytes <= 0) return;
        List<Waiter>? woken;
        lock (_lock)
        {
            _inFlight = bytes >= _inFlight ? 0 : _inFlight - bytes;
            woken = DequeueFittingLocked();
        }
        if (woken != null) CompleteWakers(woken);
    }

    private bool FitsLocked(long reservation)
    {
        // Empty budget always admits one item, even if larger than Cap (no deadlock).
        if (_inFlight == 0) return true;
        return _inFlight < Cap && reservation <= Cap - _inFlight;
    }

    private void AddInFlightLocked(long bytes)
    {
        _inFlight = bytes > long.MaxValue - _inFlight ? long.MaxValue : _inFlight + bytes;
    }

    private List<Waiter>? DequeueFittingLocked()
    {
        if (_waiters.Count == 0) return null;

        List<Waiter>? woken = null;
        while (_waiters.Count > 0)
        {
            var head = _waiters.PeekBest();
            if (head == null) break;

            // 1.15.6.441: strict tier head-of-line: stop at the first waiter that does not fit so a lower tier never takes budget a higher tier needs.
            if (!FitsLocked(head.Reservation))
                break;

            var next = _waiters.DequeueBest()!;
            AddInFlightLocked(next.Reservation);
            woken ??= new List<Waiter>();
            woken.Add(next);
        }
        return woken;
    }

    private void CompleteWakers(List<Waiter> initial)
    {
        var batch = initial;
        while (batch != null && batch.Count > 0)
        {
            long refund = 0;
            for (var i = 0; i < batch.Count; i++)
            {
                var w = batch[i];
                // Complete outside the lock in exact tier order.
                var admitted = w.TrySetResult(w.Reservation);
                if (w.Token.CanBeCanceled) CleanupRegistration(w);
                if (!admitted)
                {
                    // Waiter canceled concurrently after admission: return its reservation.
                    refund = w.Reservation > long.MaxValue - refund ? long.MaxValue : refund + w.Reservation;
                }
            }

            if (refund == 0) return;

            lock (_lock)
            {
                _inFlight = refund >= _inFlight ? 0 : _inFlight - refund;
                batch = DequeueFittingLocked();
            }
        }
    }

    private void CancelWaiter(Waiter waiter)
    {
        List<Waiter>? woken = null;
        lock (_lock)
        {
            var wasQueued = waiter.Queued;
            if (wasQueued)
            {
                _waiters.Remove(waiter);
                // Removing a large head-of-line waiter may allow smaller waiting items behind it to fit now.
                woken = DequeueFittingLocked();
            }
        }
        waiter.TrySetCanceled(waiter.Token);
        CleanupRegistration(waiter);
        if (woken != null) CompleteWakers(woken);
    }

    private void CleanupRegistration(Waiter waiter)
    {
        CancellationTokenRegistration reg;
        lock (_lock)
        {
            waiter.Completed = true;
            reg = waiter.Registration;
            waiter.Registration = default;
        }
        reg.Unregister();
    }
}

/// <summary>
/// 1.15.6.437: one finalize step for a downloaded file: load and unpack under the finalize gate, then (PC) release the gate and
/// write, so a slow cache write no longer holds a gate slot. The result only comes back after the write finished, so the caller
/// marks the file done and saves its database row strictly after the write. Wine/Mac keeps the gate through the (paced) write.
/// 1.15.6.439: gate and budget waits are tier-ordered and accept an optional CancellationToken (real calls pass None).
/// 1.15.6.440: reserves byte budget BEFORE acquiring the finalize gate slot so a gate slot is never held while waiting for budget
/// (eliminates gate->budget priority inversion) while strictly bounding reserved + unpacked bytes. After unpack, adjusts the
/// reservation to the actual buffer size and releases exactly what is held on every exit path.
/// Pure (no game or service types) so it is tested.
/// </summary>
public static class FinalizePipeline
{
    /// <param name="load">Reads the compressed bytes (under the gate, after the budget reservation is held).</param>
    /// <param name="unpack">Decompresses and verifies (under the gate, after the budget reservation is held). Null = blocked, nothing to write.</param>
    /// <param name="sizeOf">Bytes the unpacked buffer holds, counted against the budget until its write is over.</param>
    /// <param name="write">Writes the buffer; the gate is already released when <paramref name="releaseGateBeforeWrite"/>.</param>
    /// <param name="estimatedBytes">Optional expected decompressed bytes for budget reservation (&lt;= 0 uses ByteBudget.DefaultEstimate).</param>
    /// <param name="onWaitsMeasured">Optional callback receiving (budgetWaitMs, gateWaitMs) once both waits complete.</param>
    public static async Task<TResult?> RunAsync<TBuf, TResult>(
        TieredGate gate, ByteBudget budget, bool releaseGateBeforeWrite,
        Func<Task> load, Func<TBuf?> unpack, Func<TBuf, long> sizeOf, Func<TBuf, Task<TResult>> write,
        int tier = PriorityTiers.Everyone, CancellationToken ct = default,
        long estimatedBytes = 0, Action<double, double>? onWaitsMeasured = null)
        where TBuf : class
        where TResult : struct
    {
        long held = 0;
        var gateHeld = false;
        try
        {
            var budgetStart = Stopwatch.GetTimestamp();
            held = await budget.ReserveAsync(estimatedBytes, tier, ct).ConfigureAwait(false);
            var budgetWaitMs = Stopwatch.GetElapsedTime(budgetStart).TotalMilliseconds;

            var gateStart = Stopwatch.GetTimestamp();
            await gate.WaitAsync(tier, ct).ConfigureAwait(false);
            gateHeld = true;
            var gateWaitMs = Stopwatch.GetElapsedTime(gateStart).TotalMilliseconds;
            onWaitsMeasured?.Invoke(budgetWaitMs, gateWaitMs);

            await load().ConfigureAwait(false);
            var buffer = unpack();
            if (buffer == null) return null;
            var actual = Math.Max(0, sizeOf(buffer));
            var delta = actual - held;
            held = actual;
            if (delta != 0) budget.Adjust(delta);
            if (releaseGateBeforeWrite)
            {
                gateHeld = false;
                gate.Release();
            }
            return await write(buffer).ConfigureAwait(false);
        }
        finally
        {
            if (held > 0) budget.Release(held);
            if (gateHeld) gate.Release();
        }
    }
}

/// <summary>
/// 1.15.6.437: a small pool of dedicated threads for the finalize cache writes (the single disk thread was the queue every
/// finalizing file waited in). The optional hooks run on each worker thread.
/// Dispose lets the queued writes finish (they never take a cancellation token), then joins the workers.
/// 1.15.6.439: workers always take the oldest item from the best non-empty priority tier; queued items can be promoted when
/// a higher-tier caller joins the same write.
/// 1.15.6.441: strict tier priority only (no cross-tier promotion by wait time).
/// </summary>
public sealed class FinalizeWritePool : IDisposable
{
    private abstract class WorkItem : IIntrusiveTierNode<WorkItem>, ITierPromoter
    {
        public readonly FinalizeWritePool Pool;
        public int Tier { get; set; }
        public WorkItem? Prev { get; set; }
        public WorkItem? Next { get; set; }
        public bool Queued { get; set; }

        protected WorkItem(FinalizeWritePool pool, int tier)
        {
            Pool = pool;
            Tier = tier;
        }

        public void Promote(int tier) => Pool.PromoteItem(this, tier);
        public abstract void Execute();
    }

    private sealed class WorkItem<T> : WorkItem
    {
        private readonly Func<T> _action;
        public readonly TaskCompletionSource<T> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WorkItem(FinalizeWritePool pool, int tier, Func<T> action) : base(pool, tier)
            => _action = action;

        public override void Execute()
        {
            try { Tcs.TrySetResult(_action()); }
            catch (Exception ex) { Tcs.TrySetException(ex); }
        }
    }

    private readonly object _lock = new();
    private readonly TieredQueue<WorkItem> _queue = new();
    private readonly List<Thread> _threads = new();
    private readonly Action? _onThreadEnd;
    private bool _completed;
    private int _disposed;

    public FinalizeWritePool(int workers, string name, Action? onThreadStart = null, Action? onThreadEnd = null)
    {
        if (workers < 1) throw new ArgumentOutOfRangeException(nameof(workers));
        Workers = workers;
        _onThreadEnd = onThreadEnd;
        for (var i = 0; i < workers; i++)
        {
            var thread = new Thread(() => Main(onThreadStart)) { IsBackground = true, Name = $"{name} {i + 1}" };
            _threads.Add(thread);
            thread.Start();
        }
    }

    public int Workers { get; }

    public int Queued { get { lock (_lock) return _queue.Count; } }

    public Task<T> RunAsync<T>(Func<T> action, int tier = PriorityTiers.Everyone)
        => RunAsync(action, tier, out _);

    public Task<T> RunAsync<T>(Func<T> action, int tier, out ITierPromoter? promoter)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Volatile.Read(ref _disposed) != 0)
        {
            promoter = null;
            return Task.FromException<T>(new ObjectDisposedException(nameof(FinalizeWritePool)));
        }
        var item = new WorkItem<T>(this, tier, action);
        var rejected = false;
        lock (_lock)
        {
            if (_completed)
            {
                rejected = true;
            }
            else
            {
                _queue.Enqueue(item);
                Monitor.Pulse(_lock);
            }
        }
        if (rejected)
        {
            promoter = null;
            return Task.FromException<T>(new ObjectDisposedException(nameof(FinalizeWritePool)));
        }
        promoter = item;
        return item.Tcs.Task;
    }

    private void PromoteItem(WorkItem item, int newTier)
    {
        lock (_lock)
        {
            _queue.Promote(item, newTier);
        }
    }

    private void Main(Action? onStart)
    {
        try
        {
            onStart?.Invoke();
        }
        catch
        {
            // a hook that cannot run must not stop the worker
        }
        try
        {
            while (true)
            {
                WorkItem? work;
                lock (_lock)
                {
                    while (_queue.Count == 0 && !_completed)
                        Monitor.Wait(_lock);

                    work = _queue.DequeueBest();
                    if (work == null)
                        break;
                }
                work.Execute();
            }
        }
        finally
        {
            try { _onThreadEnd?.Invoke(); } catch { /* see above */ }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        lock (_lock)
        {
            _completed = true;
            Monitor.PulseAll(_lock);
        }
        foreach (var t in _threads)
            if (t.IsAlive && t != Thread.CurrentThread) t.Join(TimeSpan.FromSeconds(5));
    }
}

/// <summary>
/// 1.15.6.439: deduplicates concurrent cache writes to the same normalized file path (for example, the same hash arriving
/// from two batches at nearly the same time). A joining caller awaits the in-flight write (promoting its priority tier if
/// higher) instead of opening the same file with FileShare.None. If the in-flight write fails, waiting callers retry once;
/// map entries are always removed in finally. Pure (no disk or service types) so it is unit-tested.
/// 1.15.6.440 (A2): generic RunAsync&lt;TResult&gt; propagates the leader's result (e.g. actual written lastWriteUtc) to joiners.
/// </summary>
public sealed class InFlightWrites
{
    internal sealed class Entry
    {
        public readonly TaskCompletionSource<bool> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _promoteLock = new();
        private ITierPromoter? _promoter;
        private int _bestTier;
        public object? Result;
        public Exception? Failure;

        public Entry(int tier) => _bestTier = tier;

        public void AttachPromoter(ITierPromoter? promoter)
        {
            if (promoter == null) return;
            int bestTier;
            lock (_promoteLock)
            {
                _promoter = promoter;
                bestTier = _bestTier;
            }
            promoter.Promote(bestTier);
        }

        public void Promote(int tier)
        {
            ITierPromoter? promoter;
            lock (_promoteLock)
            {
                if (tier >= _bestTier) return;
                _bestTier = tier;
                promoter = _promoter;
            }
            promoter?.Promote(tier);
        }
    }

    public readonly struct PromotionSlot
    {
        private readonly Entry _entry;
        internal PromotionSlot(Entry entry) => _entry = entry;
        public void Attach(ITierPromoter? promoter) => _entry.AttachPromoter(promoter);
    }

    private readonly ConcurrentDictionary<string, Entry> _inFlight;

    public InFlightWrites(StringComparer? comparer = null)
    {
        _inFlight = new ConcurrentDictionary<string, Entry>(comparer ?? StringComparer.OrdinalIgnoreCase);
    }

    public int Count => _inFlight.Count;

    public Task RunAsync(string key, Func<Task> write, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        return RunAsync(key, _ => write(), PriorityTiers.Everyone, ct);
    }

    public Task RunAsync(string key, Func<PromotionSlot, Task> write, int tier = PriorityTiers.Everyone, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        return RunAsync<bool>(key, async slot =>
        {
            await write(slot).ConfigureAwait(false);
            return true;
        }, tier, ct);
    }

    public Task<TResult> RunAsync<TResult>(string key, Func<Task<TResult>> write, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        return RunAsync(key, _ => write(), PriorityTiers.Everyone, ct);
    }

    public async Task<TResult> RunAsync<TResult>(string key, Func<PromotionSlot, Task<TResult>> write, int tier = PriorityTiers.Everyone, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(write);
        var clamped = Math.Clamp(tier, PriorityTiers.Listed, PriorityTiers.Everyone);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            Entry? created = null;
            Entry active;
            while (true)
            {
                if (_inFlight.TryGetValue(key, out var existing))
                {
                    active = existing;
                    break;
                }
                created ??= new Entry(clamped);
                if (_inFlight.TryAdd(key, created))
                {
                    active = created;
                    break;
                }
            }

            if (ReferenceEquals(active, created))
            {
                TResult result = default!;
                Exception? failure = null;
                try
                {
                    result = await write(new PromotionSlot(active)).ConfigureAwait(false);
                    active.Result = result;
                }
                catch (Exception ex)
                {
                    failure = ex;
                    throw;
                }
                finally
                {
                    if (failure != null) active.Failure = failure;
                    // Remove before completing Done so retrying waiters never re-attach to the finished entry.
                    _inFlight.TryRemove(new KeyValuePair<string, Entry>(key, active));
                    active.Done.TrySetResult(failure == null);
                }
                return result;
            }

            active.Promote(clamped);
            var succeeded = ct.CanBeCanceled
                ? await active.Done.Task.WaitAsync(ct).ConfigureAwait(false)
                : await active.Done.Task.ConfigureAwait(false);

            if (succeeded)
                return (TResult)active.Result!;

            if (attempt == 1)
                ExceptionDispatchInfo.Throw(active.Failure ?? new IOException("In-flight write failed"));
        }

        throw new InvalidOperationException("Unreachable");
    }
}

/// <summary>1.15.6.440: per-file finalize stage timings (ms). 1.15.6.441: includes priority tier.</summary>
public readonly record struct FinalizeStageSample(
    double BudgetWaitMs,
    double GateWaitMs,
    double WriteQueueWaitMs,
    double WriteMs,
    int Tier = PriorityTiers.Everyone);

/// <summary>1.15.6.440: p50/p90/max summary for one finalize stage (ms).</summary>
public readonly record struct StagePercentiles(double P50, double P90, double Max);

/// <summary>1.15.6.441: per-tier count and p50/p90 of total finalize queue wait (budget + gate + write-queue, ms).</summary>
public readonly record struct TierWaitSummary(int Tier, int Count, double P50, double P90);

/// <summary>1.15.6.440: aggregated 60 s finalize timing summary (no names or paths).
/// 1.15.6.441: adds per-tier count and p50/p90 of total finalize wait (budget + gate + write-queue).</summary>
public readonly record struct FinalizeStageSummary(
    int Count,
    StagePercentiles BudgetWait,
    StagePercentiles GateWait,
    StagePercentiles WriteQueueWait,
    StagePercentiles Write,
    TierWaitSummary[] PerTier)
{
    /// <summary>1.15.6.441: compact per-tier breakdown for the 60 s Information log (non-empty tiers in 0..4 order, invariant formatting).</summary>
    public string FormatPerTier()
    {
        if (PerTier == null || PerTier.Length == 0) return string.Empty;
        var parts = new string[PerTier.Length];
        for (var i = 0; i < PerTier.Length; i++)
        {
            var t = PerTier[i];
            parts[i] = string.Create(CultureInfo.InvariantCulture, $"t{t.Tier}({PriorityTiers.ShortName(t.Tier)})={t.Count} p50={t.P50:0.0} p90={t.P90:0.0}ms");
        }
        return string.Join(", ", parts);
    }
}

/// <summary>
/// 1.15.6.440: bounded-memory fixed ring buffer for finalize stage timings. Zero allocations on Record; computes
/// p50/p90/max across the buffered window at most once per SummaryIntervalMs (60 s default) when count &gt; 0.
/// 1.15.6.441: adds fixed per-tier rings for total finalize wait (budget + gate + write-queue) with zero hot-path allocations.
/// </summary>
public sealed class FinalizeStageStats
{
    public const int DefaultRingCapacity = 1024;
    public const long DefaultSummaryIntervalMs = 60_000;
    private const int TierCount = PriorityTiers.Everyone + 1;

    private readonly object _lock = new();
    private readonly double[] _budget;
    private readonly double[] _gate;
    private readonly double[] _queue;
    private readonly double[] _write;
    // 1.15.6.441: one fixed ring per tier (0..4) storing total finalize wait (budget + gate + write-queue).
    private readonly double[][] _tierTotalWait;
    private readonly int[] _tierWriteIndex = new int[TierCount];
    private readonly int[] _tierStored = new int[TierCount];
    private readonly int[] _tierCount = new int[TierCount];
    private readonly long _summaryIntervalMs;
    private readonly Func<long> _clockMs;
    private int _writeIndex;
    private int _stored;
    private int _totalCount;
    private long _windowStartMs;

    public FinalizeStageStats(int capacity = DefaultRingCapacity, long summaryIntervalMs = DefaultSummaryIntervalMs, Func<long>? clockMs = null)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (summaryIntervalMs < 1) throw new ArgumentOutOfRangeException(nameof(summaryIntervalMs));
        Capacity = capacity;
        _summaryIntervalMs = summaryIntervalMs;
        _clockMs = clockMs ?? (() => Environment.TickCount64);
        _budget = new double[capacity];
        _gate = new double[capacity];
        _queue = new double[capacity];
        _write = new double[capacity];
        _tierTotalWait = new double[TierCount][];
        for (var t = 0; t < TierCount; t++)
            _tierTotalWait[t] = new double[capacity];
        _windowStartMs = _clockMs();
    }

    public int Capacity { get; }

    public void Record(FinalizeStageSample sample)
    {
        var b = Math.Max(0, sample.BudgetWaitMs);
        var g = Math.Max(0, sample.GateWaitMs);
        var q = Math.Max(0, sample.WriteQueueWaitMs);
        var w = Math.Max(0, sample.WriteMs);
        var totalWait = b + g + q;
        var tier = Math.Clamp(sample.Tier, PriorityTiers.Listed, PriorityTiers.Everyone);

        lock (_lock)
        {
            if (_totalCount == 0)
                _windowStartMs = _clockMs();
            _budget[_writeIndex] = b;
            _gate[_writeIndex] = g;
            _queue[_writeIndex] = q;
            _write[_writeIndex] = w;
            _writeIndex = (_writeIndex + 1) % Capacity;
            if (_stored < Capacity) _stored++;
            _totalCount++;

            var tIdx = _tierWriteIndex[tier];
            _tierTotalWait[tier][tIdx] = totalWait;
            _tierWriteIndex[tier] = (tIdx + 1) % Capacity;
            if (_tierStored[tier] < Capacity) _tierStored[tier]++;
            _tierCount[tier]++;
        }
    }

    public FinalizeStageSummary? TryTakeSummary(bool force = false)
    {
        double[] b, g, q, w;
        int count;
        int[] tierCounts;
        double[]?[] tierSamples;
        var activeTiers = 0;
        lock (_lock)
        {
            if (_totalCount == 0) return null;
            var now = _clockMs();
            if (!force && now - _windowStartMs < _summaryIntervalMs) return null;

            count = _totalCount;
            var n = _stored;
            b = new double[n];
            g = new double[n];
            q = new double[n];
            w = new double[n];
            Array.Copy(_budget, b, n);
            Array.Copy(_gate, g, n);
            Array.Copy(_queue, q, n);
            Array.Copy(_write, w, n);

            tierCounts = new int[TierCount];
            tierSamples = new double[]?[TierCount];
            for (var t = 0; t < TierCount; t++)
            {
                var tc = _tierCount[t];
                if (tc == 0) continue;
                tierCounts[t] = tc;
                var tn = _tierStored[t];
                var copy = new double[tn];
                Array.Copy(_tierTotalWait[t], copy, tn);
                tierSamples[t] = copy;
                activeTiers++;
                _tierCount[t] = 0;
                _tierStored[t] = 0;
                _tierWriteIndex[t] = 0;
            }

            _totalCount = 0;
            _stored = 0;
            _writeIndex = 0;
            _windowStartMs = now;
        }

        var perTier = new TierWaitSummary[activeTiers];
        var pos = 0;
        for (var t = 0; t < TierCount; t++)
        {
            var vals = tierSamples[t];
            if (vals == null) continue;
            var p = ComputePercentiles(vals);
            perTier[pos++] = new TierWaitSummary(t, tierCounts[t], p.P50, p.P90);
        }

        return new FinalizeStageSummary(
            count,
            ComputePercentiles(b),
            ComputePercentiles(g),
            ComputePercentiles(q),
            ComputePercentiles(w),
            perTier);
    }

    private static StagePercentiles ComputePercentiles(double[] values)
    {
        Array.Sort(values);
        var n = values.Length;
        var p50 = values[Math.Clamp((int)Math.Ceiling(0.50 * n) - 1, 0, n - 1)];
        var p90 = values[Math.Clamp((int)Math.Ceiling(0.90 * n) - 1, 0, n - 1)];
        var max = values[n - 1];
        return new StagePercentiles(p50, p90, max);
    }
}
