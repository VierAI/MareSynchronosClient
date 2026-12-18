using MareSynchronos.WebAPI.Files;

internal static class FinalizePriorityTests
{
    public static void Run(Action<bool, string> expect)
    {
        bool Done(Task t, int ms = 2000) => t.Wait(ms);
        bool NotDone(Task t, int ms = 40) => !t.Wait(ms);

        // 1. TieredGate: priority order, FIFO within tier, CurrentCount, no barging, tier clamping.
        {
            var gate = new TieredGate(1);
            expect(gate.CurrentCount == 1 && gate.MaxCount == 1, "439: TieredGate starts at full capacity");
            expect(Done(gate.WaitAsync(PriorityTiers.Everyone)) && gate.CurrentCount == 0, "439: TieredGate takes free permit immediately");

            // Queue waiters of tiers 4, 4, 2, 0, 3, 0 in arrival order.
            var specs = new (int Tier, string Id)[]
            {
                (4, "4a"), (4, "4b"), (2, "2"), (0, "0a"), (3, "3"), (0, "0b"),
            };
            var tasks = new Task[specs.Length];
            for (var i = 0; i < specs.Length; i++)
                tasks[i] = gate.WaitAsync(specs[i].Tier);

            expect(gate.CurrentCount == 0, "439: CurrentCount stays 0 while waiters are queued");
            for (var i = 0; i < tasks.Length; i++)
                expect(!tasks[i].IsCompleted, $"439: waiter {specs[i].Id} waits while permit is held");

            var served = new List<string>();
            for (var step = 0; step < specs.Length; step++)
            {
                gate.Release();
                var deadline = Environment.TickCount64 + 2000;
                int? won = null;
                while (Environment.TickCount64 < deadline)
                {
                    for (var i = 0; i < tasks.Length; i++)
                    {
                        if (tasks[i].IsCompleted && !served.Contains(specs[i].Id))
                        {
                            won = i;
                            break;
                        }
                    }
                    if (won != null) break;
                    Thread.Yield();
                }
                expect(won != null, $"439: Release step {step} wakes exactly one waiter");
                if (won != null) served.Add(specs[won.Value].Id);
                // Ensure no second waiter woke on this single Release.
                var completedCount = 0;
                for (var i = 0; i < tasks.Length; i++) if (tasks[i].IsCompleted) completedCount++;
                expect(completedCount == step + 1, $"439: Release step {step} wakes only 1 waiter");
            }
            expect(string.Join(",", served) == "0a,0b,2,3,4a,4b",
                $"439: TieredGate serves 0,0(FIFO),2,3,4,4 (got {string.Join(",", served)})");
            expect(gate.CurrentCount == 0, "439: permit handed to last waiter is still held");

            gate.Release();
            expect(gate.CurrentCount == 1, "439: Release with no waiters restores CurrentCount");

            var overReleased = false;
            try { gate.Release(); } catch (SemaphoreFullException) { overReleased = true; }
            expect(overReleased, "439: Release above capacity throws SemaphoreFullException");

            // No barging: while a tier-4 waiter waits, a newly arriving tier-4 caller must queue behind it (not barge).
            expect(Done(gate.WaitAsync(PriorityTiers.Everyone)), "439: hold permit for no-barging check");
            var first = gate.WaitAsync(PriorityTiers.Everyone);
            var second = gate.WaitAsync(PriorityTiers.Everyone);
            expect(!first.IsCompleted && !second.IsCompleted, "439: both callers queued");
            gate.Release();
            expect(Done(first) && NotDone(second), "439: newly arriving caller does not barge past queued waiter");
            gate.Release();
            expect(Done(second), "439: second waiter gets next Release");
            gate.Release();
            expect(gate.CurrentCount == 1, "439: gate restored after no-barging check");

            // Out-of-range tiers clamp to 0..4 instead of throwing.
            expect(Done(gate.WaitAsync(-5)), "439: negative tier clamps cleanly");
            var clampedHigh = gate.WaitAsync(99);
            var clampedLow = gate.WaitAsync(-99);
            gate.Release();
            expect(Done(clampedLow) && NotDone(clampedHigh), "439: negative tier clamps to 0 and beats clamped 99 (->4)");
            gate.Release();
            expect(Done(clampedHigh), "439: clamped 99 waiter served next");
            gate.Release();
            expect(gate.CurrentCount == 1, "439: gate restored after clamping check");
        }

        // 2. TieredGate cancellation: canceled waiter removed, next waiter served, cancel vs Release race stress (2000 iters).
        {
            var gate = new TieredGate(1);
            expect(Done(gate.WaitAsync(0)), "439: hold permit for cancel test");

            using var cts1 = new CancellationTokenSource();
            var canceledWaiter = gate.WaitAsync(0, cts1.Token);
            var nextWaiter = gate.WaitAsync(4);
            cts1.Cancel();
            expect(Done(Task.WhenAny(canceledWaiter)) && canceledWaiter.IsCanceled, "439: canceled queued waiter ends as Canceled");
            expect(gate.CurrentCount == 0 && !nextWaiter.IsCompleted, "439: canceling a queued waiter does not leak or grant a permit");

            gate.Release();
            expect(Done(nextWaiter), "439: Release after cancel serves the next waiter");
            gate.Release();
            expect(gate.CurrentCount == 1, "439: CurrentCount restored after cancel + Release");

            // Pre-canceled token returns canceled immediately without taking a permit.
            using var preCanceled = new CancellationTokenSource();
            preCanceled.Cancel();
            var preTask = gate.WaitAsync(0, preCanceled.Token);
            expect(preTask.IsCanceled && gate.CurrentCount == 1, "439: pre-canceled WaitAsync does not take a permit");

            // Stress loop: cancel racing Release on a capacity-1 gate must never lose or duplicate a permit.
            var stressOk = true;
            for (var iter = 0; iter < 2000; iter++)
            {
                var g = new TieredGate(1);
                g.WaitAsync(0).GetAwaiter().GetResult();
                using var cts = new CancellationTokenSource();
                var w1 = g.WaitAsync(0, cts.Token);
                var w2 = g.WaitAsync(4);

                var go = new ManualResetEventSlim(false);
                var tCancel = Task.Run(() => { go.Wait(); cts.Cancel(); });
                var tRelease = Task.Run(() => { go.Wait(); g.Release(); });
                go.Set();
                Task.WaitAll(tCancel, tRelease);

                // Exactly one outcome: either w1 got the permit (so w1 succeeded and w2 waits), or w1 canceled (so w2 got the permit).
                Task.WhenAny(w1).Wait(2000);
                if (w1.IsCompletedSuccessfully)
                {
                    g.Release(); // w1 releases -> hands permit to w2
                    if (!w2.Wait(2000)) { stressOk = false; break; }
                    g.Release(); // w2 releases -> restores count to 1
                }
                else if (w1.IsCanceled)
                {
                    if (!w2.Wait(2000)) { stressOk = false; break; }
                    g.Release(); // w2 releases -> restores count to 1
                }
                else
                {
                    stressOk = false;
                    break;
                }

                if (g.CurrentCount != 1) { stressOk = false; break; }
            }
            expect(stressOk, "439: TieredGate cancel racing Release never leaks a permit across 2000 iterations");
        }

        // 3. ByteBudget: tier-ordered waking, FIFO within tier, cancellation, over-cap alone, cancel vs Release race.
        {
            var budget = new ByteBudget(100);
            expect(budget.Cap == 100 && budget.InFlight == 0, "439: ByteBudget Cap/InFlight unchanged");

            // Empty budget lets one over-cap file through and reserves its size.
            var bigRes = budget.ReserveAsync(250, PriorityTiers.Everyone);
            expect(Done(bigRes) && bigRes.Result == 250 && budget.InFlight == 250, "439: empty budget lets over-cap file through and reserves it");

            // Queue mixed tiers while over cap: 4a, 4b, 2, 0a, 3, 0b (each sized to full cap 100 so 1 fits at a time).
            var specs = new (int Tier, string Id)[]
            {
                (4, "4a"), (4, "4b"), (2, "2"), (0, "0a"), (3, "3"), (0, "0b"),
            };
            var tasks = new Task<long>[specs.Length];
            for (var i = 0; i < specs.Length; i++)
                tasks[i] = budget.ReserveAsync(100, specs[i].Tier);

            // Release partial (still >= 100): nobody wakes.
            budget.Release(150);
            expect(budget.InFlight == 100, "439: Release to exact cap still blocks");
            for (var i = 0; i < tasks.Length; i++)
                expect(!tasks[i].IsCompleted, $"439: budget waiter {specs[i].Id} stays parked at exact cap");

            // Release remaining 100 -> wakes best tier one at a time, each reserving 100 until it releases.
            var served = new List<string>();
            budget.Release(100);
            for (var step = 0; step < specs.Length; step++)
            {
                var deadline = Environment.TickCount64 + 2000;
                int? won = null;
                while (Environment.TickCount64 < deadline)
                {
                    for (var i = 0; i < tasks.Length; i++)
                    {
                        if (tasks[i].IsCompleted && !served.Contains(specs[i].Id))
                        {
                            won = i;
                            break;
                        }
                    }
                    if (won != null) break;
                    Thread.Yield();
                }
                expect(won != null, $"439: ByteBudget step {step} woke a waiter");
                if (won != null) served.Add(specs[won.Value].Id);
                var completedCount = 0;
                for (var i = 0; i < tasks.Length; i++) if (tasks[i].IsCompleted) completedCount++;
                expect(completedCount == step + 1, $"439: ByteBudget step {step} woke only 1 waiter");
                expect(budget.InFlight == 100, $"439: ByteBudget step {step} reserved 100 on admission");

                budget.Release(tasks[won!.Value].Result);
            }
            expect(string.Join(",", served) == "0a,0b,2,3,4a,4b",
                $"439: ByteBudget wakes 0,0(FIFO),2,3,4,4 (got {string.Join(",", served)})");
            expect(budget.InFlight == 0, "439: ByteBudget InFlight back to 0");

            // Cancellation removes a waiter cleanly without losing wakeups.
            var hold = budget.ReserveAsync(100).Result;
            using var bCts = new CancellationTokenSource();
            var bCanceled = budget.ReserveAsync(50, 0, bCts.Token);
            var bNext = budget.ReserveAsync(50, 4);
            bCts.Cancel();
            expect(Done(Task.WhenAny(bCanceled)) && bCanceled.IsCanceled, "439: canceled ByteBudget waiter ends as Canceled");
            budget.Release(hold);
            expect(Done(bNext) && bNext.Result == 50 && budget.InFlight == 50, "439: ByteBudget Release after cancel wakes the next waiter and reserves its bytes");
            budget.Release(bNext.Result);
            expect(budget.InFlight == 0, "439: ByteBudget back to 0 after releasing next waiter");

            // Cancel racing Release on ByteBudget never loses a wakeup and never leaks a reservation.
            var budgetRaceOk = true;
            for (var iter = 0; iter < 500; iter++)
            {
                var bb = new ByteBudget(100);
                var h = bb.ReserveAsync(100).Result;
                using var cts = new CancellationTokenSource();
                var w1 = bb.ReserveAsync(100, 0, cts.Token);
                var w2 = bb.ReserveAsync(100, 4);
                var go = new ManualResetEventSlim(false);
                var tc = Task.Run(() => { go.Wait(); cts.Cancel(); });
                var tr = Task.Run(() => { go.Wait(); bb.Release(h); });
                go.Set();
                Task.WaitAll(tc, tr);
                Task.WhenAny(w1).Wait(2000);
                if (w1.IsCompletedSuccessfully)
                {
                    bb.Release(w1.Result); // w1 was admitted -> caller releases its reservation, waking w2
                    if (!w2.Wait(2000)) { budgetRaceOk = false; break; }
                    bb.Release(w2.Result);
                }
                else if (w1.IsCanceled)
                {
                    // w1 canceled (before or after admission race): reservation must be refunded and w2 woken!
                    if (!w2.Wait(2000)) { budgetRaceOk = false; break; }
                    bb.Release(w2.Result);
                }
                else
                {
                    budgetRaceOk = false;
                    break;
                }
                if (bb.InFlight != 0) { budgetRaceOk = false; break; }
            }
            expect(budgetRaceOk, "439: ByteBudget cancel racing Release never loses a wakeup or leaks a reservation across 500 iterations");
        }

        // 4. FinalizeWritePool: tier order, FIFO within tier, Queued, hooks, Dispose drains, post-Dispose faults, 3 workers parallel, promotion.
        {
            using var pool = new FinalizeWritePool(1, "psync-tier-test");
            var blockerStarted = new ManualResetEventSlim(false);
            var releaseBlocker = new ManualResetEventSlim(false);
            var blocker = pool.RunAsync(() =>
            {
                blockerStarted.Set();
                releaseBlocker.Wait(2000);
                return "blocker";
            }, PriorityTiers.Everyone);
            expect(blockerStarted.Wait(2000), "439: write pool blocker started");

            var order = new List<string>();
            var specs = new (int Tier, string Id)[]
            {
                (4, "4"), (3, "3"), (0, "0a"), (0, "0b"), (2, "2"),
            };
            var tasks = new List<Task<string>>();
            foreach (var (tier, id) in specs)
            {
                tasks.Add(pool.RunAsync(() =>
                {
                    lock (order) order.Add(id);
                    return id;
                }, tier));
            }
            expect(pool.Queued == 5 && pool.Workers == 1, $"439: Queued == 5 while blocker holds 1-worker pool (got {pool.Queued})");

            releaseBlocker.Set();
            expect(Done(blocker) && Task.WaitAll(tasks.ToArray(), 2000), "439: all queued write-pool items completed");
            expect(pool.Queued == 0, "439: Queued == 0 after drain");
            lock (order)
                expect(string.Join(",", order) == "0a,0b,2,3,4",
                    $"439: FinalizeWritePool runs 0,0(FIFO),2,3,4 (got {string.Join(",", order)})");

            // Promotion of a queued item jumps it ahead of lower-tier queued items and places it at the tail of its new tier.
            blockerStarted.Reset();
            releaseBlocker.Reset();
            var blocker2 = pool.RunAsync(() => { blockerStarted.Set(); releaseBlocker.Wait(2000); return 0; }, PriorityTiers.Everyone);
            expect(blockerStarted.Wait(2000), "439: second blocker started for promotion test");
            var promoOrder = new List<string>();
            var t0Existing = pool.RunAsync(() => { lock (promoOrder) promoOrder.Add("0-existing"); return 0; }, PriorityTiers.Listed);
            var t4a = pool.RunAsync(() => { lock (promoOrder) promoOrder.Add("4a"); return 1; }, PriorityTiers.Everyone);
            var t4b = pool.RunAsync(() => { lock (promoOrder) promoOrder.Add("4b-promoted"); return 2; }, PriorityTiers.Everyone, out var promoter);
            var t2 = pool.RunAsync(() => { lock (promoOrder) promoOrder.Add("2"); return 3; }, PriorityTiers.PartyMember);
            promoter?.Promote(PriorityTiers.Listed);
            releaseBlocker.Set();
            expect(Done(blocker2) && Task.WaitAll([t0Existing, t4a, t4b, t2], 2000), "439: promotion test items completed");
            lock (promoOrder)
                expect(string.Join(",", promoOrder) == "0-existing,4b-promoted,2,4a",
                    $"441: promoted write goes to tail of new tier (after existing tier-0, ahead of tier-2 and tier-4) (got {string.Join(",", promoOrder)})");
        }
        {
            // Hooks, Dispose drains queued items, post-Dispose faults with ObjectDisposedException, 3 workers run in parallel.
            var startHooks = 0;
            var endHooks = 0;
            var pool = new FinalizeWritePool(3, "psync-3w-test",
                () => Interlocked.Increment(ref startHooks),
                () => Interlocked.Increment(ref endHooks));
            var allThreeRunning = new CountdownEvent(3);
            var releaseThree = new ManualResetEventSlim(false);
            var t = new Task<int>[4];
            for (var i = 0; i < 3; i++)
            {
                t[i] = pool.RunAsync(() =>
                {
                    allThreeRunning.Signal();
                    releaseThree.Wait(2000);
                    return 1;
                }, PriorityTiers.Everyone);
            }
            expect(allThreeRunning.Wait(2000), "439: 3-worker pool runs 3 writes in parallel");
            t[3] = pool.RunAsync(() => 2, PriorityTiers.Listed);
            var disposer = Task.Run(() => pool.Dispose());
            // Wait until Dispose marks pool completed before releasing workers.
            SpinWait.SpinUntil(() => pool.RunAsync(() => 0).IsFaulted, 2000);
            releaseThree.Set();
            expect(Done(disposer, 4000) && Task.WaitAll(t, 2000), "439: Dispose drains queued writes before returning");
            expect(Volatile.Read(ref startHooks) == 3 && Volatile.Read(ref endHooks) == 3, "439: start and end hooks run once per worker");
            var afterDispose = pool.RunAsync(() => 99, PriorityTiers.Listed);
            expect(afterDispose.IsFaulted && afterDispose.Exception?.InnerException is ObjectDisposedException,
                "439: RunAsync after Dispose faults with ObjectDisposedException");
        }

        // 5. FinalizePipeline end-to-end: tier-0 beats waiting tier-4 at gate, budget, write pool, and combined; Wine mode; cleanup.
        // 5a. Gate line only.
        {
            var gate = new TieredGate(1);
            var budget = new ByteBudget(10_000);
            var holdStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holdRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var order = new List<string>();

            var holder = FinalizePipeline.RunAsync<byte[], int>(gate, budget, false,
                async () => { holdStarted.TrySetResult(true); await holdRelease.Task; },
                () => new byte[10], b => b.LongLength, b => Task.FromResult(0), PriorityTiers.Everyone, estimatedBytes: 10);
            expect(Done(holdStarted.Task), "439: gate-line holder entered gate");

            var f4a = FinalizePipeline.RunAsync<byte[], int>(gate, budget, false,
                () => Task.CompletedTask, () => new byte[10], b => b.LongLength,
                b => { lock (order) order.Add("4a"); return Task.FromResult(1); }, PriorityTiers.Everyone, estimatedBytes: 10);
            var f4b = FinalizePipeline.RunAsync<byte[], int>(gate, budget, false,
                () => Task.CompletedTask, () => new byte[10], b => b.LongLength,
                b => { lock (order) order.Add("4b"); return Task.FromResult(2); }, PriorityTiers.Everyone, estimatedBytes: 10);
            var f0 = FinalizePipeline.RunAsync<byte[], int>(gate, budget, false,
                () => Task.CompletedTask, () => new byte[10], b => b.LongLength,
                b => { lock (order) order.Add("0"); return Task.FromResult(3); }, PriorityTiers.Listed, estimatedBytes: 10);

            holdRelease.SetResult(true);
            expect(Task.WaitAll([holder, f4a, f4b, f0], 2000), "439: gate-line pipeline tasks completed");
            lock (order)
                expect(string.Join(",", order) == "0,4a,4b",
                    $"439: pipeline tier-0 beats waiting tier-4 at gate (got {string.Join(",", order)})");
            expect(gate.CurrentCount == 1 && budget.InFlight == 0, "439: gate-line cleanup complete");
        }

        // 5b. Budget line only (1.15.6.440: budget is acquired BEFORE gate, so gate stays free while parked on budget).
        {
            var gate = new TieredGate(8);
            var budget = new ByteBudget(100);
            var holdInWrite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseHold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var order = new List<string>();

            var holder = FinalizePipeline.RunAsync<byte[], int>(gate, budget, true,
                () => Task.CompletedTask, () => new byte[100], b => b.LongLength,
                async b => { holdInWrite.TrySetResult(true); await releaseHold.Task; return 0; }, PriorityTiers.Everyone, estimatedBytes: 100);
            expect(Done(holdInWrite.Task) && budget.InFlight == 100, "439: budget-line holder filled budget");

            Task<int?> StartBudgetItem(string id, int tier) => FinalizePipeline.RunAsync<byte[], int>(gate, budget, true,
                () => Task.CompletedTask,
                () => new byte[100], b => b.LongLength,
                b => { lock (order) order.Add(id); return Task.FromResult(1); }, tier, estimatedBytes: 100);

            var f4a = StartBudgetItem("4a", PriorityTiers.Everyone);
            SpinWait.SpinUntil(() => budget.WaiterCount == 1, 2000);
            var f4b = StartBudgetItem("4b", PriorityTiers.Everyone);
            SpinWait.SpinUntil(() => budget.WaiterCount == 2, 2000);
            var f0 = StartBudgetItem("0", PriorityTiers.Listed);
            SpinWait.SpinUntil(() => budget.WaiterCount == 3, 2000);
            expect(gate.CurrentCount == 8, "440: gate permits stay completely free while waiters park on ByteBudget");

            releaseHold.SetResult(true);
            expect(Task.WaitAll([holder, f4a, f4b, f0], 2000), "439: budget-line pipeline tasks completed");
            lock (order)
                expect(string.Join(",", order) == "0,4a,4b",
                    $"439: pipeline tier-0 beats waiting tier-4 at budget (got {string.Join(",", order)})");
            expect(gate.CurrentCount == 8 && budget.InFlight == 0, "439: budget-line cleanup complete");
        }

        // 5c. Write pool line only.
        {
            var gate = new TieredGate(8);
            var budget = new ByteBudget(10_000);
            using var pool = new FinalizeWritePool(1, "psync-pipe-pool");
            var blockerStarted = new ManualResetEventSlim(false);
            var releaseBlocker = new ManualResetEventSlim(false);
            var order = new List<string>();

            var holder = FinalizePipeline.RunAsync<byte[], int>(gate, budget, true,
                () => Task.CompletedTask, () => new byte[10], b => b.LongLength,
                b => pool.RunAsync(() => { blockerStarted.Set(); releaseBlocker.Wait(2000); return 0; }, PriorityTiers.Everyone),
                PriorityTiers.Everyone, estimatedBytes: 10);
            expect(blockerStarted.Wait(2000), "439: pool-line holder running in write pool");

            Task<int?> StartPoolItem(string id, int tier) => FinalizePipeline.RunAsync<byte[], int>(gate, budget, true,
                () => Task.CompletedTask, () => new byte[10], b => b.LongLength,
                b => pool.RunAsync(() => { lock (order) order.Add(id); return 1; }, tier), tier, estimatedBytes: 10);

            var f4a = StartPoolItem("4a", PriorityTiers.Everyone);
            SpinWait.SpinUntil(() => pool.Queued == 1, 2000);
            var f4b = StartPoolItem("4b", PriorityTiers.Everyone);
            SpinWait.SpinUntil(() => pool.Queued == 2, 2000);
            var f0 = StartPoolItem("0", PriorityTiers.Listed);
            SpinWait.SpinUntil(() => pool.Queued == 3, 2000);

            releaseBlocker.Set();
            expect(Task.WaitAll([holder, f4a, f4b, f0], 2000), "439: pool-line pipeline tasks completed");
            lock (order)
                expect(string.Join(",", order) == "0,4a,4b",
                    $"439: pipeline tier-0 beats waiting tier-4 at write pool (got {string.Join(",", order)})");
            expect(gate.CurrentCount == 8 && budget.InFlight == 0 && pool.Queued == 0, "439: pool-line cleanup complete");
        }

        // 5d. Combined end-to-end (gate + budget + write pool all congested; 1.15.6.440: budget before gate eliminates inversion!).
        {
            var gate = new TieredGate(1);
            var budget = new ByteBudget(100);
            using var pool = new FinalizeWritePool(1, "psync-pipe-combined");
            var poolBlockerStarted = new ManualResetEventSlim(false);
            var releasePoolBlocker = new ManualResetEventSlim(false);
            var order = new List<string>();

            // Occupy the write pool and fill the budget with one PC file (gate is released before write).
            var first = FinalizePipeline.RunAsync<byte[], int>(gate, budget, true,
                () => Task.CompletedTask, () => new byte[100], b => b.LongLength,
                b => pool.RunAsync(() => { poolBlockerStarted.Set(); releasePoolBlocker.Wait(2000); return 0; }, PriorityTiers.Everyone),
                PriorityTiers.Everyone, estimatedBytes: 100);
            expect(poolBlockerStarted.Wait(2000) && budget.InFlight == 100 && gate.CurrentCount == 1,
                "439: combined setup: pool busy, budget full, gate free");

            // Queue three tier-4 files and one tier-0 file while budget is full: none holds the gate, and tier-0 jumps ahead of ALL tier-4!
            var f4a = FinalizePipeline.RunAsync<byte[], int>(gate, budget, true,
                () => Task.CompletedTask, () => new byte[100], b => b.LongLength,
                b => pool.RunAsync(() => { lock (order) order.Add("4a"); return 1; }, PriorityTiers.Everyone),
                PriorityTiers.Everyone, estimatedBytes: 100);
            SpinWait.SpinUntil(() => budget.WaiterCount == 1, 2000);
            var f4b = FinalizePipeline.RunAsync<byte[], int>(gate, budget, true,
                () => Task.CompletedTask, () => new byte[100], b => b.LongLength,
                b => pool.RunAsync(() => { lock (order) order.Add("4b"); return 2; }, PriorityTiers.Everyone),
                PriorityTiers.Everyone, estimatedBytes: 100);
            SpinWait.SpinUntil(() => budget.WaiterCount == 2, 2000);
            var f4c = FinalizePipeline.RunAsync<byte[], int>(gate, budget, true,
                () => Task.CompletedTask, () => new byte[100], b => b.LongLength,
                b => pool.RunAsync(() => { lock (order) order.Add("4c"); return 3; }, PriorityTiers.Everyone),
                PriorityTiers.Everyone, estimatedBytes: 100);
            SpinWait.SpinUntil(() => budget.WaiterCount == 3, 2000);
            var f0 = FinalizePipeline.RunAsync<byte[], int>(gate, budget, true,
                () => Task.CompletedTask, () => new byte[100], b => b.LongLength,
                b => pool.RunAsync(() => { lock (order) order.Add("0"); return 4; }, PriorityTiers.Listed),
                PriorityTiers.Listed, estimatedBytes: 100);
            SpinWait.SpinUntil(() => budget.WaiterCount == 4, 2000);
            expect(gate.CurrentCount == 1, "440: no gate permit held while parked on full ByteBudget (no priority inversion)");

            releasePoolBlocker.Set();
            expect(Task.WaitAll([first, f4a, f4b, f4c, f0], 3000), "439: combined pipeline tasks all completed");
            lock (order)
                expect(string.Join(",", order) == "0,4a,4b,4c",
                    $"440: combined pipeline serves tier-0 ahead of ALL tier-4 waiters with zero inversion (got {string.Join(",", order)})");
            expect(gate.CurrentCount == 1 && budget.InFlight == 0 && pool.Queued == 0, "439: combined cleanup complete");
        }

        // 5e. Wine mode (releaseGateBeforeWrite == false) + cancel at gate + cancel at budget + exceptions.
        {
            var gate = new TieredGate(1);
            var budget = new ByteBudget(100);
            var writeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseWrite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var wine = FinalizePipeline.RunAsync<byte[], int>(gate, budget, false,
                () => Task.CompletedTask, () => new byte[40], b => b.LongLength,
                async b => { writeStarted.TrySetResult(true); await releaseWrite.Task; return 1; },
                PriorityTiers.Everyone, estimatedBytes: 40);
            expect(Done(writeStarted.Task) && gate.CurrentCount == 0 && budget.InFlight == 40,
                "439: Wine mode holds gate through write");

            // Cancel while waiting at the gate (after budget reserved 10): reservation must be returned!
            using var gateCts = new CancellationTokenSource();
            var cancelAtGate = FinalizePipeline.RunAsync<byte[], int>(gate, budget, true,
                () => Task.CompletedTask, () => new byte[10], b => b.LongLength,
                b => Task.FromResult(2), PriorityTiers.Listed, gateCts.Token, estimatedBytes: 10);
            SpinWait.SpinUntil(() => gate.WaiterCount == 1, 2000);
            expect(budget.InFlight == 50, "440: waiter at gate holds its 10-byte budget reservation");
            gateCts.Cancel();
            expect(Done(Task.WhenAny(cancelAtGate)) && cancelAtGate.IsCanceled, "439: pipeline cancel at gate ends as Canceled");
            expect(budget.InFlight == 40, "440: cancel at gate returns its 10-byte budget reservation immediately");

            releaseWrite.SetResult(true);
            expect(Done(wine) && gate.CurrentCount == 1 && budget.InFlight == 0,
                "439: Wine mode releases gate and budget after write, unaffected by canceled waiter");

            // Cancel while waiting at the budget: gate was never taken, budget stays clean!
            var hold1 = budget.ReserveAsync(100).Result;
            using var budgetCts = new CancellationTokenSource();
            var loadRan = false;
            var cancelAtBudget = FinalizePipeline.RunAsync<byte[], int>(gate, budget, true,
                () => { loadRan = true; return Task.CompletedTask; },
                () => new byte[10], b => b.LongLength,
                b => Task.FromResult(3), PriorityTiers.Listed, budgetCts.Token, estimatedBytes: 10);
            SpinWait.SpinUntil(() => budget.WaiterCount == 1, 2000);
            expect(gate.CurrentCount == 1 && !loadRan, "440: waiter parked on budget does not take gate or run load()");
            budgetCts.Cancel();
            expect(Done(Task.WhenAny(cancelAtBudget)) && cancelAtBudget.IsCanceled, "439: pipeline cancel at budget ends as Canceled");
            expect(gate.CurrentCount == 1 && budget.InFlight == 100 && budget.WaiterCount == 0, "439: cancel at budget leaves gate free and does not corrupt budget");
            budget.Release(hold1);
            expect(budget.InFlight == 0, "439: budget back to 0");

            // Exception in unpack after reserving budget releases the reservation (waking the next waiter) and frees gate.
            var hold2 = budget.ReserveAsync(100).Result;
            var gate2 = new TieredGate(2);
            var failingUnpack = FinalizePipeline.RunAsync<byte[], int>(gate2, budget, true,
                () => Task.CompletedTask,
                () => throw new InvalidDataException("corrupt"), b => b.LongLength,
                b => Task.FromResult(1), PriorityTiers.Listed, estimatedBytes: 100);
            SpinWait.SpinUntil(() => budget.WaiterCount == 1, 2000);
            var waitingBehind = FinalizePipeline.RunAsync<byte[], int>(gate2, budget, true,
                () => Task.CompletedTask,
                () => new byte[10], b => b.LongLength,
                b => Task.FromResult(42), PriorityTiers.Everyone, estimatedBytes: 100);
            SpinWait.SpinUntil(() => budget.WaiterCount == 2, 2000);
            budget.Release(hold2);
            expect(Done(Task.WhenAny(failingUnpack)) && failingUnpack.IsFaulted, "439: failing unpack faults");
            expect(Done(waitingBehind) && waitingBehind.Result == 42 && gate2.CurrentCount == 2 && budget.InFlight == 0,
                "439: unpack failure releases reservation, wakes next budget waiter, and leaves gate and budget clean");
        }

        // 6. Same-hash write dedupe helper (InFlightWrites).
        {
            var dedupe = new InFlightWrites();
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var runs = 0;

            var c1 = dedupe.RunAsync(@"C:\Cache\ABCDEF01.tex", async () =>
            {
                Interlocked.Increment(ref runs);
                started.TrySetResult(true);
                await release.Task;
            });
            expect(Done(started.Task) && dedupe.Count == 1, "439: first write registered in InFlightWrites");

            // Case-insensitive match like Windows paths.
            var c2 = dedupe.RunAsync(@"c:\cache\abcdef01.tex", () =>
            {
                Interlocked.Increment(ref runs);
                return Task.CompletedTask;
            });

            // Different key runs concurrently without blocking on the first key.
            var otherDone = dedupe.RunAsync(@"C:\Cache\OTHER999.tex", () => Task.CompletedTask);
            expect(Done(otherDone), "439: different key does not block on in-flight key");

            release.SetResult(true);
            expect(Task.WaitAll([c1, c2], 2000), "439: both concurrent same-key callers complete");
            expect(Volatile.Read(ref runs) == 1 && dedupe.Count == 0,
                "439: same-key concurrent writes ran underlying write once and cleaned up entry");

            // Entry is gone afterwards: a third write for the same key runs again.
            var c3 = dedupe.RunAsync(@"C:\Cache\ABCDEF01.tex", () =>
            {
                Interlocked.Increment(ref runs);
                return Task.CompletedTask;
            });
            expect(Done(c3) && Volatile.Read(ref runs) == 2 && dedupe.Count == 0,
                "439: subsequent write after completion runs again");
        }
        {
            // First write throws -> waiting second caller retries once and succeeds.
            var dedupe = new InFlightWrites();
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFail = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;

            var c1 = dedupe.RunAsync("key-fail-recover", async () =>
            {
                Interlocked.Increment(ref calls);
                started.TrySetResult(true);
                await releaseFail.Task;
                throw new IOException("first failed");
            });
            expect(Done(started.Task), "439: failing leader started");

            var c2 = dedupe.RunAsync("KEY-FAIL-RECOVER", () =>
            {
                Interlocked.Increment(ref calls);
                return Task.CompletedTask;
            });

            releaseFail.SetResult(true);
            expect(Done(Task.WhenAny(c1)) && c1.IsFaulted && c1.Exception?.InnerException is IOException,
                "439: first caller propagates its IOException");
            expect(Done(c2) && c2.IsCompletedSuccessfully && Volatile.Read(ref calls) == 2 && dedupe.Count == 0,
                "439: second caller retries once on leader failure and succeeds, map empty");
        }
        {
            // First write throws AND retry also throws -> exception propagates to both.
            var dedupe = new InFlightWrites();
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFail = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;

            var c1 = dedupe.RunAsync("key-both-fail", async () =>
            {
                Interlocked.Increment(ref calls);
                started.TrySetResult(true);
                await releaseFail.Task;
                throw new IOException("first failed");
            });
            expect(Done(started.Task), "439: both-fail leader started");

            var c2 = dedupe.RunAsync("key-both-fail", () =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromException(new IOException("second failed"));
            });

            releaseFail.SetResult(true);
            expect(Done(Task.WhenAny(c1)) && c1.IsFaulted, "439: first caller faults");
            expect(Done(Task.WhenAny(c2)) && c2.IsFaulted && c2.Exception?.InnerException?.Message == "second failed",
                "439: second caller propagates its own retry exception");
            expect(Volatile.Read(ref calls) == 2 && dedupe.Count == 0, "439: both-fail cleaned up map");
        }
        {
            // 3 concurrent callers when leader fails: retry also fails -> neither waiter silently succeeds.
            var dedupe = new InFlightWrites();
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFail = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var c1 = dedupe.RunAsync("key-3-fail", async () =>
            {
                started.TrySetResult(true);
                await releaseFail.Task;
                throw new IOException("fail-1");
            });
            expect(Done(started.Task), "439: 3-caller leader started");
            var c2 = dedupe.RunAsync("key-3-fail", () => Task.FromException(new IOException("fail-retry")));
            var c3 = dedupe.RunAsync("key-3-fail", () => Task.FromException(new IOException("fail-retry")));
            releaseFail.SetResult(true);
            Task.WhenAll(c1, c2, c3).ContinueWith(_ => { }).Wait(2000);
            expect(c1.IsFaulted && c2.IsFaulted && c3.IsFaulted && dedupe.Count == 0,
                "439: 3 concurrent callers all fault when leader and retry both fail (no silent success)");
        }
        {
            // Waiter cancellation while awaiting leader does not disturb leader or leak map entry.
            var dedupe = new InFlightWrites();
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var c1 = dedupe.RunAsync("key-cancel-waiter", async () =>
            {
                started.TrySetResult(true);
                await release.Task;
            });
            expect(Done(started.Task), "439: leader started for cancel-waiter test");
            using var cts = new CancellationTokenSource();
            var c2 = dedupe.RunAsync("key-cancel-waiter", () => Task.CompletedTask, cts.Token);
            cts.Cancel();
            expect(Done(Task.WhenAny(c2)) && c2.IsCanceled, "439: canceled waiter exits promptly");
            release.SetResult(true);
            expect(Done(c1) && dedupe.Count == 0, "439: leader completes normally and map is empty");
        }
        {
            // Dedupe + FinalizeWritePool promotion: tier-0 joining a queued tier-4 write promotes it ahead of other tier-4 writes.
            using var pool = new FinalizeWritePool(1, "psync-dedupe-promo");
            var dedupe = new InFlightWrites();
            var blockerStarted = new ManualResetEventSlim(false);
            var releaseBlocker = new ManualResetEventSlim(false);
            var order = new List<string>();

            var blocker = pool.RunAsync(() => { blockerStarted.Set(); releaseBlocker.Wait(2000); return 0; }, PriorityTiers.Everyone);
            expect(blockerStarted.Wait(2000), "439: dedupe-promo blocker running");

            var wOther = dedupe.RunAsync("other.tex", slot =>
            {
                var t = pool.RunAsync(() => { lock (order) order.Add("other"); return true; }, PriorityTiers.Everyone, out var p);
                slot.Attach(p);
                return t;
            }, PriorityTiers.Everyone);
            SpinWait.SpinUntil(() => pool.Queued == 1, 2000);

            var wTargetLow = dedupe.RunAsync("target.tex", slot =>
            {
                var t = pool.RunAsync(() => { lock (order) order.Add("target"); return true; }, PriorityTiers.Everyone, out var p);
                slot.Attach(p);
                return t;
            }, PriorityTiers.Everyone);
            SpinWait.SpinUntil(() => pool.Queued == 2, 2000);

            // Tier-0 caller joins "target.tex" -> promotes it ahead of "other.tex" and runs target once!
            var wTargetHigh = dedupe.RunAsync("TARGET.TEX", slot =>
            {
                var t = pool.RunAsync(() => { lock (order) order.Add("target-dup"); return true; }, PriorityTiers.Listed, out var p);
                slot.Attach(p);
                return t;
            }, PriorityTiers.Listed);

            releaseBlocker.Set();
            expect(Done(blocker) && Task.WaitAll([wOther, wTargetLow, wTargetHigh], 2000), "439: dedupe-promo writes completed");
            lock (order)
                expect(string.Join(",", order) == "target,other",
                    $"439: tier-0 join promoted queued tier-4 write ahead of earlier tier-4 and deduped it (got {string.Join(",", order)})");
            expect(dedupe.Count == 0 && pool.Queued == 0, "439: dedupe-promo cleaned up");
        }
    }
}
