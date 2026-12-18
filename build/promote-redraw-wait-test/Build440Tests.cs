using K4os.Compression.LZ4.Legacy;
using MareSynchronos.MareConfiguration;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.WebAPI.Files;
using MareSynchronos.WebAPI.SignalR;
using System.Buffers.Binary;

internal static class Build440Tests
{
    public static void Run(Action<bool, string> expect, Func<string[], string?> findSource)
    {
        bool Done(Task t, int ms = 2000) => t.Wait(ms);
        bool NotDone(Task t, int ms = 40) => !t.Wait(ms);

        // =========================================================================
        // Item 1: Write pool priority & PC worker count (6, clamped 6-8; Wine/Mac 1)
        // =========================================================================
        {
            expect(DownloadFinalizeRules.PcWriteWorkers == 6, "440-1: PC default write workers is 6");
            expect(DownloadFinalizeRules.WriteWorkers(isWine: false) == 6, "440-1: WriteWorkers(false) returns 6");
            expect(DownloadFinalizeRules.WriteWorkers(isWine: true) == 1, "440-1: WriteWorkers(true) keeps 1 on Wine/Mac");
            expect(DownloadFinalizeRules.WriteWorkers(false, 1) == 6, "440-1: PC write workers clamp low to 6");
            expect(DownloadFinalizeRules.WriteWorkers(false, 7) == 7, "440-1: PC write workers allow 7");
            expect(DownloadFinalizeRules.WriteWorkers(false, 8) == 8, "440-1: PC write workers allow 8");
            expect(DownloadFinalizeRules.WriteWorkers(false, 32) == 8, "440-1: PC write workers clamp high to 8");
            expect(DownloadFinalizeRules.WriteWorkers(true, 8) == 1, "440-1: Wine/Mac stays at 1 even when requested 8");

            var fcPath = findSource(["PlayerSync", "FileCache", "FileCompactor.cs"]);
            var lpfPath = findSource(["PlayerSync", "FileCache", "LowPriorityFile.cs"]);
            expect(fcPath != null && lpfPath != null, "440-1: FileCompactor and LowPriorityFile sources found");
            if (fcPath != null && lpfPath != null)
            {
                var fc = File.ReadAllText(fcPath).Replace("\r\n", "\n");
                var lpf = File.ReadAllText(lpfPath).Replace("\r\n", "\n");
                expect(!fc.Contains("BackgroundDiskWorker.EnterBackgroundIo") && !fc.Contains("BackgroundDiskWorker.LeaveBackgroundIo"),
                    "440-1: FinalizeWritePool no longer installs background thread-mode hooks");
                expect(fc.Contains("LowPriorityFile.TrySetVeryLow(fs.SafeFileHandle)"),
                    "440-1: genuinely background compaction keeps TrySetVeryLow");
                var wwtIdx = lpf.IndexOf("public static void WriteAllBytesWithTimes(", StringComparison.Ordinal);
                var wwtEnd = lpf.IndexOf("private static bool TrySetTimes(", wwtIdx > 0 ? wwtIdx : 0, StringComparison.Ordinal);
                var wwtBody = wwtIdx > 0 && wwtEnd > wwtIdx ? lpf[wwtIdx..wwtEnd] : string.Empty;
                expect(wwtBody.Contains("CreateNormalPriority(path)") && lpf.Contains("if (lowPriority)\n            TrySetVeryLow(stream.SafeFileHandle);"),
                    "440-1: finalize WriteAllBytesWithTimes runs at normal I/O priority while LowPriorityFile.Create/OpenRead keep TrySetVeryLow");
            }
        }

        // =========================================================================
        // 1.15.6.441: Strict tier priority (no cross-tier promotion by wait time) in TieredGate, ByteBudget, FinalizeWritePool
        // =========================================================================
        {
            // 441-1: TieredGate strict tier priority + FIFO within a tier (fresh higher tier beats long-waiting zone-sync tier 4).
            var gate = new TieredGate(1);
            expect(Done(gate.WaitAsync(0)), "441: hold TieredGate permit");

            var g4Old1 = gate.WaitAsync(PriorityTiers.Everyone);
            var g4Old2 = gate.WaitAsync(PriorityTiers.Everyone);
            var g3Mid = gate.WaitAsync(PriorityTiers.DirectSync);
            Thread.Sleep(30); // simulate earlier zone-sync waiters waiting before prioritized arrivals
            var g1Fresh = gate.WaitAsync(PriorityTiers.InGameFriend);
            var g0Fresh1 = gate.WaitAsync(PriorityTiers.Listed);
            var g0Fresh2 = gate.WaitAsync(PriorityTiers.Listed);

            gate.Release();
            expect(Done(g0Fresh1) && NotDone(g0Fresh2) && NotDone(g1Fresh) && NotDone(g3Mid) && NotDone(g4Old1),
                "441: TieredGate serves freshly queued tier-0 (1st FIFO) before earlier tier-4 waiters");

            // Another tier-0 arrives while g0Fresh2 is waiting: must queue behind g0Fresh2 (FIFO within tier 0).
            var g0Fresh3 = gate.WaitAsync(PriorityTiers.Listed);
            gate.Release();
            expect(Done(g0Fresh2) && NotDone(g0Fresh3) && NotDone(g4Old1),
                "441: TieredGate preserves FIFO within tier 0 (no barging past queued tier-0 waiter)");
            gate.Release();
            expect(Done(g0Fresh3) && NotDone(g1Fresh) && NotDone(g4Old1),
                "441: TieredGate serves newly arrived tier-0 ahead of waiting tier-1/3/4");
            gate.Release();
            expect(Done(g1Fresh) && NotDone(g3Mid) && NotDone(g4Old1),
                "441: TieredGate serves tier-1 before tier-3 and tier-4");
            gate.Release();
            expect(Done(g3Mid) && NotDone(g4Old1),
                "441: TieredGate serves tier-3 before tier-4");
            gate.Release();
            expect(Done(g4Old1) && NotDone(g4Old2),
                "441: TieredGate serves first tier-4 waiter (FIFO)");
            gate.Release();
            expect(Done(g4Old2),
                "441: TieredGate serves second tier-4 waiter (FIFO)");
            gate.Release();
            expect(gate.CurrentCount == 1 && gate.WaiterCount == 0, "441: TieredGate restored cleanly");
        }
        {
            // 441-2: ByteBudget strict tier priority + FIFO within a tier (fresh higher tier beats earlier zone-sync tier 4).
            var budget = new ByteBudget(100);
            var hold = budget.ReserveAsync(100).Result;

            var b4Old1 = budget.ReserveAsync(100, PriorityTiers.Everyone);
            var b4Old2 = budget.ReserveAsync(100, PriorityTiers.Everyone);
            Thread.Sleep(30); // earlier zone-sync waiters wait before prioritized arrivals
            var b2Fresh = budget.ReserveAsync(100, PriorityTiers.PartyMember);
            var b0Fresh1 = budget.ReserveAsync(100, PriorityTiers.Listed);
            var b0Fresh2 = budget.ReserveAsync(100, PriorityTiers.Listed);

            budget.Release(hold);
            expect(Done(b0Fresh1) && NotDone(b0Fresh2) && NotDone(b2Fresh) && NotDone(b4Old1) && budget.InFlight == 100,
                "441: ByteBudget serves fresh tier-0 (1st FIFO) ahead of earlier tier-4 waiters and reserves 100");
            budget.Release(b0Fresh1.Result);
            expect(Done(b0Fresh2) && NotDone(b2Fresh) && NotDone(b4Old1) && budget.InFlight == 100,
                "441: ByteBudget serves 2nd tier-0 (FIFO) ahead of tier-2 and tier-4");
            budget.Release(b0Fresh2.Result);
            expect(Done(b2Fresh) && NotDone(b4Old1) && budget.InFlight == 100,
                "441: ByteBudget serves tier-2 ahead of earlier tier-4 waiters");
            budget.Release(b2Fresh.Result);
            expect(Done(b4Old1) && NotDone(b4Old2) && budget.InFlight == 100,
                "441: ByteBudget serves 1st tier-4 waiter (FIFO)");
            budget.Release(b4Old1.Result);
            expect(Done(b4Old2) && budget.InFlight == 100,
                "441: ByteBudget serves 2nd tier-4 waiter (FIFO)");
            budget.Release(b4Old2.Result);
            expect(budget.InFlight == 0 && budget.WaiterCount == 0, "441: ByteBudget drained to 0");

            // Newly arriving higher-tier caller when partial budget is free: admitted ahead of lower-tier waiter,
            // but NEVER barges past an already-queued same-tier waiter (FIFO within tier).
            var hPart = budget.ReserveAsync(40).Result; // 60 free
            var w4Big = budget.ReserveAsync(80, PriorityTiers.Everyone); // blocked (80 > 60)
            expect(NotDone(w4Big) && budget.WaiterCount == 1, "441: tier-4 waiter (80) parked when 60 free");
            var w0Fit = budget.ReserveAsync(30, PriorityTiers.Listed); // fits in 60 and beats queued tier-4
            expect(Done(w0Fit) && budget.InFlight == 70, "441: fitting tier-0 arrival is not stalled by parked tier-4 waiter");
            var w0Head = budget.ReserveAsync(50, PriorityTiers.Listed); // doesn't fit in 30 -> queues at tier 0 ahead of w4Big
            var w0Second = budget.ReserveAsync(10, PriorityTiers.Listed); // would fit in 30, MUST queue behind w0Head (FIFO)
            var w4Tiny = budget.ReserveAsync(10, PriorityTiers.Everyone); // would fit in 30, MUST NOT jump ahead of w0Head
            expect(NotDone(w0Head) && NotDone(w0Second) && NotDone(w4Tiny) && budget.InFlight == 70,
                "441: neither newly arrived tier-0 nor tier-4 barges past queued tier-0 head waiter");
            budget.Release(w0Fit.Result); // InFlight = 40 (60 free) -> wake-all admits w0Head (50) + w0Second (10) = 60!
            expect(Done(w0Head) && Done(w0Second) && NotDone(w4Big) && NotDone(w4Tiny) && budget.InFlight == 100,
                "441: wake-all admits fitting tier-0 waiters in FIFO order (50+10) while tier-4 waiters stay parked");
            budget.Release(hPart);
            budget.Release(w0Head.Result);
            budget.Release(w0Second.Result); // InFlight = 0 -> admits w4Big (80) + w4Tiny (10) = 90!
            expect(Done(w4Big) && Done(w4Tiny) && budget.InFlight == 90,
                "441: once tier-0 clears, wake-all admits tier-4 waiters in FIFO order");
            budget.Release(w4Big.Result);
            budget.Release(w4Tiny.Result);
            expect(budget.InFlight == 0 && budget.WaiterCount == 0, "441: partial-budget strict-tier check drained cleanly");
        }
        {
            // 441-3: FinalizeWritePool strict tier priority + FIFO within a tier (fresh higher tier beats earlier zone-sync tier 4).
            using var pool = new FinalizeWritePool(1, "psync-strict-pool");
            var blockerStarted = new ManualResetEventSlim(false);
            var releaseBlocker = new ManualResetEventSlim(false);
            var blocker = pool.RunAsync(() => { blockerStarted.Set(); releaseBlocker.Wait(2000); return 0; }, PriorityTiers.Everyone);
            expect(blockerStarted.Wait(2000), "441: pool blocker running");

            var order = new List<string>();
            var t4Old1 = pool.RunAsync(() => { lock (order) order.Add("4-old1"); return 1; }, PriorityTiers.Everyone);
            var t4Old2 = pool.RunAsync(() => { lock (order) order.Add("4-old2"); return 2; }, PriorityTiers.Everyone);
            Thread.Sleep(30); // simulate earlier zone-sync writes waiting before prioritized arrivals
            var t2Fresh = pool.RunAsync(() => { lock (order) order.Add("2-fresh"); return 3; }, PriorityTiers.PartyMember);
            var t0Fresh1 = pool.RunAsync(() => { lock (order) order.Add("0-fresh1"); return 4; }, PriorityTiers.Listed);
            var t0Fresh2 = pool.RunAsync(() => { lock (order) order.Add("0-fresh2"); return 5; }, PriorityTiers.Listed);
            var t4Young = pool.RunAsync(() => { lock (order) order.Add("4-young"); return 6; }, PriorityTiers.Everyone);

            releaseBlocker.Set();
            expect(Done(blocker) && Task.WaitAll([t4Old1, t4Old2, t2Fresh, t0Fresh1, t0Fresh2, t4Young], 2000), "441: strict-priority pool items completed");
            lock (order)
                expect(string.Join(",", order) == "0-fresh1,0-fresh2,2-fresh,4-old1,4-old2,4-young",
                    $"441: FinalizeWritePool serves strict tier order (FIFO per tier) even when tier-4 waited longer (got {string.Join(",", order)})");
        }

        // =========================================================================
        // Item 2b: Budget-before-gate (no priority inversion) + cancel/error cleanup
        // =========================================================================
        {
            var gate = new TieredGate(1);
            var budget = new ByteBudget(100);
            var hold = budget.ReserveAsync(100).Result; // full budget

            // Park two tier-4 items on the full budget: gate MUST remain free (CurrentCount == 1)!
            var t4a = FinalizePipeline.RunAsync<byte[], int>(gate, budget, true,
                () => Task.CompletedTask, () => new byte[100], b => b.LongLength, b => Task.FromResult(1),
                PriorityTiers.Everyone, estimatedBytes: 100);
            var t4b = FinalizePipeline.RunAsync<byte[], int>(gate, budget, true,
                () => Task.CompletedTask, () => new byte[100], b => b.LongLength, b => Task.FromResult(2),
                PriorityTiers.Everyone, estimatedBytes: 100);
            SpinWait.SpinUntil(() => budget.WaiterCount == 2, 2000);
            expect(gate.CurrentCount == 1, "440-2b: gate slot is NOT held while tier-4 waiters wait on ByteBudget");

            // Cancel while parked on gate (after budget reserved 50): reservation MUST be returned, gate untouched.
            var gate2 = new TieredGate(1);
            var budget2 = new ByteBudget(100);
            expect(Done(gate2.WaitAsync(0)), "440-2b: occupy gate2");
            using var ctsGate = new CancellationTokenSource();
            var cancelAtGate = FinalizePipeline.RunAsync<byte[], int>(gate2, budget2, true,
                () => Task.CompletedTask, () => new byte[50], b => b.LongLength, b => Task.FromResult(1),
                PriorityTiers.Everyone, ctsGate.Token, estimatedBytes: 50);
            SpinWait.SpinUntil(() => gate2.WaiterCount == 1, 2000);
            expect(budget2.InFlight == 50, "440-2b: budget2 holds 50-byte reservation while waiting at gate2");
            ctsGate.Cancel();
            expect(Done(Task.WhenAny(cancelAtGate)) && cancelAtGate.IsCanceled, "440-2b: cancel while waiting on gate after budget ends Canceled");
            gate2.Release();
            expect(gate2.CurrentCount == 1 && budget2.InFlight == 0, "440-2b: cancel-at-gate returns reservation and leaves gate clean");

            budget.Release(hold);
            expect(Task.WaitAll([t4a, t4b], 2000) && gate.CurrentCount == 1 && budget.InFlight == 0,
                "440-2b: parked tier-4 items drain cleanly once budget frees");
        }

        // =========================================================================
        // Item 2c + R1: ByteBudget reservations, wake-all, burst cap bound, adjust-down, unknown-size default, head-of-line
        // =========================================================================
        {
            var budget = new ByteBudget(100);
            var hold = budget.ReserveAsync(100).Result;

            // Queue 4 waiters of 30 bytes each (tiers 4, 2, 0, 4). When 100 bytes free: 3 fit (30+30+30 = 90 <= 100), 4th (120 > 100) stays parked!
            var w4a = budget.ReserveAsync(30, 4);
            var w2 = budget.ReserveAsync(30, 2);
            var w0 = budget.ReserveAsync(30, 0);
            var w4b = budget.ReserveAsync(30, 4);
            expect(budget.WaiterCount == 4, "440-2c: 4 sized waiters parked on full ByteBudget");

            budget.Release(hold);
            expect(Task.WaitAll([w0, w2, w4a], 2000) && NotDone(w4b) && budget.InFlight == 90,
                "440-2c: ByteBudget.Release admits and reserves ALL 3 waiters that fit (90 <= 100) and keeps 4th parked");
            expect(budget.WaiterCount == 1, "440-2c: exactly 1 waiter remains parked");

            // Release the 3 woken waiters -> 4th wakes and reserves 30!
            budget.Release(w0.Result);
            expect(Done(w4b) && budget.InFlight == 90 && budget.WaiterCount == 0,
                "440-2c: releasing 30 wakes 4th waiter immediately (60 + 30 = 90 <= 100)");
            budget.Release(w2.Result);
            budget.Release(w4a.Result);
            budget.Release(w4b.Result);
            expect(budget.InFlight == 0, "440-2c: all reservations released cleanly");

            // R1-1: Burst of 60 files with known sizes (including one oversized 180-byte file) on Cap = 100 and TieredGate(2).
            // Peak reserved + counted bytes MUST NEVER exceed Cap + one oversized item (and <= Cap when all <= Cap)!
            {
                var burstGate = new TieredGate(2);
                var burstBudget = new ByteBudget(100);
                long peak = 0;
                void SamplePeak()
                {
                    var cur = burstBudget.InFlight;
                    long prev;
                    while (cur > (prev = Interlocked.Read(ref peak)) && Interlocked.CompareExchange(ref peak, cur, prev) != prev) { }
                }

                var tasks = new List<Task<int?>>();
                for (var i = 0; i < 60; i++)
                {
                    var size = (i % 5) switch { 0 => 25, 1 => 30, 2 => 40, 3 => 20, _ => 35 };
                    var tier = i % 5;
                    tasks.Add(FinalizePipeline.RunAsync<byte[], int>(burstGate, burstBudget, true,
                        load: async () => { SamplePeak(); await Task.Delay(1); },
                        unpack: () => { SamplePeak(); return new byte[size]; },
                        sizeOf: b => b.LongLength,
                        write: async b => { SamplePeak(); await Task.Delay(2); SamplePeak(); return size; },
                        tier: tier,
                        estimatedBytes: size));
                }
                expect(Task.WaitAll(tasks.ToArray(), 10_000), "440-R1: burst of 60 known-size files completed");
                expect(Interlocked.Read(ref peak) <= burstBudget.Cap && burstBudget.InFlight == 0 && burstGate.CurrentCount == 2,
                    $"440-R1: burst of 60 known-size files never exceeded Cap (peak={Interlocked.Read(ref peak)}, cap={burstBudget.Cap})");

                // Now burst including one oversized 180-byte file on Cap = 100.
                Interlocked.Exchange(ref peak, 0);
                var mixedTasks = new List<Task<int?>>();
                for (var i = 0; i < 30; i++)
                {
                    var size = i == 10 ? 180 : 30;
                    mixedTasks.Add(FinalizePipeline.RunAsync<byte[], int>(burstGate, burstBudget, true,
                        load: async () => { SamplePeak(); await Task.Delay(1); },
                        unpack: () => { SamplePeak(); return new byte[size]; },
                        sizeOf: b => b.LongLength,
                        write: async b => { SamplePeak(); await Task.Delay(2); SamplePeak(); return size; },
                        tier: i % 5,
                        estimatedBytes: size));
                }
                expect(Task.WaitAll(mixedTasks.ToArray(), 10_000), "440-R1: mixed burst with one oversized file completed");
                expect(Interlocked.Read(ref peak) <= burstBudget.Cap + 180 && burstBudget.InFlight == 0,
                    $"440-R1: mixed burst never exceeded Cap + one oversized item (peak={Interlocked.Read(ref peak)}, limit={burstBudget.Cap + 180})");
            }

            // R1-2: Adjust-down wakes waiting callers immediately (both direct and via FinalizePipeline).
            {
                var bAdj = new ByteBudget(100);
                var r1 = bAdj.ReserveAsync(90).Result;
                var wAdj = bAdj.ReserveAsync(70);
                expect(NotDone(wAdj) && bAdj.InFlight == 90, "440-R1: 70-byte waiter parked while 90 reserved");
                bAdj.Adjust(20 - r1); // over-estimated 90, actual 20 -> frees 70 -> wakes wAdj (20 + 70 = 90 <= 100)!
                expect(Done(wAdj) && wAdj.Result == 70 && bAdj.InFlight == 90,
                    "440-R1: negative Adjust frees room and wakes waiting caller immediately");
                bAdj.Release(20);
                bAdj.Release(wAdj.Result);
                expect(bAdj.InFlight == 0, "440-R1: adjust-down budget drained to 0");

                // End-to-end via FinalizePipeline: file1 estimates 90, unpacks 20, blocks in write -> file2 (70) wakes and finishes!
                var gAdj = new TieredGate(2);
                var releaseWrite1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var write1Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var p1 = FinalizePipeline.RunAsync<byte[], int>(gAdj, bAdj, true,
                    () => Task.CompletedTask, () => new byte[20], b => b.LongLength,
                    async b => { write1Started.TrySetResult(true); await releaseWrite1.Task; return 1; },
                    estimatedBytes: 90);
                expect(Done(write1Started.Task) && bAdj.InFlight == 20,
                    "440-R1: FinalizePipeline adjusted reservation down from 90 to actual 20 after unpack");
                var p2 = FinalizePipeline.RunAsync<byte[], int>(gAdj, bAdj, true,
                    () => Task.CompletedTask, () => new byte[70], b => b.LongLength,
                    b => Task.FromResult(2), estimatedBytes: 70);
                expect(Done(p2) && bAdj.InFlight == 20, "440-R1: second file fits and finishes while first file's 20-byte write is still pending");
                releaseWrite1.SetResult(true);
                expect(Done(p1) && bAdj.InFlight == 0 && gAdj.CurrentCount == 2, "440-R1: adjust-down pipeline drains cleanly");
            }

            // R1-3: Unknown-size items (estimatedBytes <= 0) use the documented 8 MiB DefaultEstimateBytes constant.
            {
                const long mib = 1024L * 1024;
                expect(ByteBudget.DefaultEstimateBytes == 8 * mib && DownloadFinalizeRules.DefaultEstimatedWriteBytes == 8 * mib,
                    "440-R1: default unknown-size reservation constant is 8 MiB");
                var bUnk = new ByteBudget(24 * mib); // fits 3 x 8 MiB
                var u1 = bUnk.ReserveAsync(0);
                var u2 = bUnk.ReserveAsync(-5);
                var u3 = bUnk.ReserveAsync();
                var u4 = bUnk.ReserveAsync(0);
                expect(Done(u1) && Done(u2) && Done(u3) && u1.Result == 8 * mib && u2.Result == 8 * mib && u3.Result == 8 * mib
                    && bUnk.InFlight == 24 * mib && NotDone(u4),
                    "440-R1: unknown-size items reserve 8 MiB each; 3 fit in 24 MiB cap and 4th waits");
                bUnk.Release(u1.Result);
                expect(Done(u4) && u4.Result == 8 * mib && bUnk.InFlight == 24 * mib,
                    "440-R1: releasing one 8 MiB reservation wakes 4th unknown-size waiter");
                bUnk.Release(u2.Result);
                bUnk.Release(u3.Result);
                bUnk.Release(u4.Result);
                expect(bUnk.InFlight == 0, "440-R1: unknown-size reservations drain to 0");
            }

            // R1-4 (1.15.6.441): Strict tier head-of-line: lower-tier waiter that fits MUST NOT be admitted while higher-tier head
            // does not fit; oversize best-tier file admitted when empty (no deadlock); canceling a big head waiter unblocks behind it.
            {
                var bHol = new ByteBudget(100);
                var h1 = bHol.ReserveAsync(40).Result;
                var h2 = bHol.ReserveAsync(40).Result; // InFlight = 80, 20 free
                var smallTier4 = bHol.ReserveAsync(30, PriorityTiers.Everyone); // wants 30, queued first
                var bigTier0 = bHol.ReserveAsync(80, PriorityTiers.Listed);     // wants 80, best-tier head!

                // Release h1 (40) -> InFlight = 40 (60 free): smallTier4 (30) WOULD fit, but bigTier0 (80) is best-tier head -> MUST NOT admit smallTier4!
                bHol.Release(h1);
                expect(NotDone(bigTier0) && NotDone(smallTier4) && bHol.InFlight == 40,
                    "441: ByteBudget head-of-line blocks fitting tier-4 waiter (30) while tier-0 head (80) does not fit");
                // Release h2 (40) -> InFlight = 0 (100 free): bigTier0 (80) is admitted! smallTier4 (30) > 20 left.
                bHol.Release(h2);
                expect(Done(bigTier0) && NotDone(smallTier4) && bHol.InFlight == 80,
                    "441: ByteBudget admits tier-0 head (80) as soon as budget opens");
                bHol.Release(bigTier0.Result);
                expect(Done(smallTier4) && bHol.InFlight == 30, "441: ByteBudget admits tier-4 waiter once tier-0 finishes");
                bHol.Release(smallTier4.Result);
                expect(bHol.InFlight == 0, "441: head-of-line budget drained to 0");

                // Oversize best-tier file (180 > Cap 100) waiting behind active holder: lower-tier fitting waiter stays blocked;
                // once active holder finishes (InFlight == 0), empty budget admits oversize tier-0 file (no deadlock!).
                var hOver = bHol.ReserveAsync(60).Result; // 40 free
                var oversizeTier0 = bHol.ReserveAsync(180, PriorityTiers.Listed);
                var fitTier4 = bHol.ReserveAsync(30, PriorityTiers.Everyone);
                expect(NotDone(oversizeTier0) && NotDone(fitTier4) && bHol.InFlight == 60,
                    "441: oversize tier-0 waiter holds head-of-line against fitting tier-4 waiter");
                bHol.Release(hOver); // InFlight drops to 0 -> empty budget admits oversizeTier0 (180)
                expect(Done(oversizeTier0) && oversizeTier0.Result == 180 && NotDone(fitTier4) && bHol.InFlight == 180,
                    "441: empty budget admits oversize best-tier file (no deadlock) while tier-4 remains parked");
                bHol.Release(oversizeTier0.Result);
                expect(Done(fitTier4) && bHol.InFlight == 30, "441: tier-4 admitted after oversize tier-0 releases");
                bHol.Release(fitTier4.Result);
                expect(bHol.InFlight == 0, "441: oversize head-of-line budget drained to 0");

                // Canceling a big head-of-line waiter unblocks smaller waiters behind it immediately.
                var h3 = bHol.ReserveAsync(60).Result; // 40 free
                using var bigCts = new CancellationTokenSource();
                var bigHead = bHol.ReserveAsync(80, PriorityTiers.Listed, bigCts.Token);
                var smallBehind = bHol.ReserveAsync(30, PriorityTiers.Everyone);
                expect(NotDone(bigHead) && NotDone(smallBehind), "440-R1: small waiter parked behind big head waiter");
                bigCts.Cancel();
                expect(Done(Task.WhenAny(bigHead)) && bigHead.IsCanceled && Done(smallBehind) && bHol.InFlight == 90,
                    "440-R1: canceling big head waiter unblocks smaller waiter behind it immediately");
                bHol.Release(h3);
                bHol.Release(smallBehind.Result);
                expect(bHol.InFlight == 0, "440-R1: cancel-head budget drained to 0");
            }
        }

        // =========================================================================
        // Item 3: Debounced saves (xivdatastorage.json 60 s + 1 h backup; cache-ok-memo.txt 45 s)
        // =========================================================================
        {
            var now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
            var gate = new DebouncedSaveGate(TimeSpan.FromSeconds(60), TimeSpan.FromHours(1), () => now);
            expect(!gate.ShouldSave(false) && !gate.ShouldSave(true), "440-3a: clean DebouncedSaveGate does not save even when forced");

            gate.MarkDirty();
            expect(gate.ShouldSave(false), "440-3a: first dirty mark saves on first tick");
            expect(gate.ShouldBackup(null), "440-3a: first save creates initial backup");
            gate.MarkBackedUp();
            gate.MarkSaved();
            expect(!gate.IsDirty && !gate.ShouldSave(false), "440-3a: clean after MarkSaved");

            // Dirty again 10 s later: blocked until 60 s elapses, UNLESS forced (shutdown/dispose).
            now = now.AddSeconds(10);
            gate.MarkDirty();
            expect(!gate.ShouldSave(false), "440-3a: dirty save within 60 s is debounced");
            expect(gate.ShouldSave(true), "440-3a: forced shutdown/dispose saves even within 60 s");
            expect(!gate.ShouldBackup(null), "440-3a: backup skipped within 1 hour");

            // Advance to 59 s since last save -> still debounced; 60 s -> due!
            now = now.AddSeconds(49);
            expect(!gate.ShouldSave(false), "440-3a: still debounced at 59 s");
            now = now.AddSeconds(1);
            expect(gate.ShouldSave(false), "440-3a: due at 60 s");
            expect(!gate.ShouldBackup(null), "440-3a: backup still skipped at 60 s (< 1 h)");
            gate.MarkSaved();

            // Advance 1 hour from backup -> backup due again!
            now = now.AddMinutes(59);
            expect(gate.ShouldBackup(null), "440-3a: backup due after 1 hour");
            // Existing backup on disk 10 min ago suppresses backup on fresh session!
            var freshGate = new DebouncedSaveGate(TimeSpan.FromSeconds(60), TimeSpan.FromHours(1), () => now);
            expect(!freshGate.ShouldBackup(now.AddMinutes(-10)), "440-3a: recent on-disk backup (< 1 h) suppresses redundant backup");
            expect(freshGate.ShouldBackup(now.AddMinutes(-61)), "440-3a: stale on-disk backup (> 1 h) allows new backup");

            // Verify XivDataStorageService & ConfigurationSaveService wiring.
            var xdsPath = findSource(["PlayerSync", "MareConfiguration", "XivDataStorageService.cs"]);
            var cssPath = findSource(["PlayerSync", "MareConfiguration", "ConfigurationSaveService.cs"]);
            expect(xdsPath != null && cssPath != null, "440-3a: XivDataStorageService and ConfigurationSaveService sources found");
            if (xdsPath != null && cssPath != null)
            {
                var xds = File.ReadAllText(xdsPath).Replace("\r\n", "\n");
                var css = File.ReadAllText(cssPath).Replace("\r\n", "\n");
                expect(xds.Contains("TimeSpan.FromSeconds(60)") && xds.Contains("WriteIndented => false") && xds.Contains("TimeSpan.FromHours(1)"),
                    "440-3a: XivDataStorageService configures 60 s save interval, no indentation, 1 h backup interval");
                expect(css.Contains("WriteIndented = config.WriteIndented")
                    && css.Contains("File.Move(temp, config.ConfigurationPath, true)")
                    && css.Contains("gate.ShouldBackup(latestBackupUtc)")
                    && css.Contains("SaveConfigs(force: true)"),
                    "440-3a: ConfigurationSaveService honors WriteIndented, atomic temp+move, hourly backup gate, and forced shutdown flush");
            }
        }
        {
            // Item 3b: cache-ok-memo.txt debounced to 45 s + shutdown flush, only when changed.
            expect(CacheTruncationCheck.MemoSaveIntervalMs == 45_000, "440-3b: cache-ok-memo interval is 45 s");
            var dir = Path.Combine(Path.GetTempPath(), "psync-memo440-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var origClock = CacheTruncationCheck.MemoClockMs;
            try
            {
                long fakeMs = 100_000;
                CacheTruncationCheck.MemoClockMs = () => Interlocked.Read(ref fakeMs);
                CacheTruncationCheck.InitializeMemo(dir);
                var writes0 = CacheTruncationCheck.MemoWrites;

                string MakeOtherFile(string name)
                {
                    var p = Path.Combine(dir, name);
                    File.WriteAllBytes(p, [1, 2, 3, 4]);
                    return p;
                }

                var f1 = MakeOtherFile("a.bin");
                expect(!CacheTruncationCheck.LooksTruncatedMemoized(f1), "440-3b: first file checked OK");
                expect(CacheTruncationCheck.MemoWrites == writes0 + 1, "440-3b: first change writes memo");

                // Flush with no changes must NOT rewrite.
                CacheTruncationCheck.FlushMemo();
                expect(CacheTruncationCheck.MemoWrites == writes0 + 1, "440-3b: FlushMemo with no changes does not rewrite");

                // Second change at +10 s (< 45 s) must NOT write yet.
                Interlocked.Add(ref fakeMs, 10_000);
                var f2 = MakeOtherFile("b.bin");
                expect(!CacheTruncationCheck.LooksTruncatedMemoized(f2), "440-3b: second file checked OK");
                expect(CacheTruncationCheck.MemoWrites == writes0 + 1, "440-3b: change within 45 s is debounced");

                // Periodic tick at +44 s -> still debounced.
                Interlocked.Exchange(ref fakeMs, 144_000);
                CacheTruncationCheck.FlushMemoIfDue();
                expect(CacheTruncationCheck.MemoWrites == writes0 + 1, "440-3b: FlushMemoIfDue at 44 s still debounced");

                // Periodic tick at +45 s -> writes once!
                Interlocked.Exchange(ref fakeMs, 145_000);
                CacheTruncationCheck.FlushMemoIfDue();
                expect(CacheTruncationCheck.MemoWrites == writes0 + 2, "440-3b: FlushMemoIfDue at 45 s writes pending changes");

                // Next 45 s tick with no changes -> does NOT write!
                Interlocked.Exchange(ref fakeMs, 190_000);
                CacheTruncationCheck.FlushMemoIfDue();
                expect(CacheTruncationCheck.MemoWrites == writes0 + 2, "440-3b: FlushMemoIfDue with no changes does not write");

                // Change at +5 s after write, then ShutdownMemo -> flushes immediately!
                Interlocked.Exchange(ref fakeMs, 150_000);
                var f3 = MakeOtherFile("c.bin");
                expect(!CacheTruncationCheck.LooksTruncatedMemoized(f3), "440-3b: third file checked OK");
                expect(CacheTruncationCheck.MemoWrites == writes0 + 2, "440-3b: third change debounced before shutdown");
                CacheTruncationCheck.ShutdownMemo();
                expect(CacheTruncationCheck.MemoWrites == writes0 + 3, "440-3b: ShutdownMemo flushes dirty memo immediately");
                var memoText = File.ReadAllText(Path.Combine(dir, CacheTruncationCheck.MemoFileName));
                expect(memoText.Contains(f1) && memoText.Contains(f2) && memoText.Contains(f3),
                    "440-3b: memo file contains all three verified entries");
            }
            finally
            {
                CacheTruncationCheck.ShutdownMemo();
                CacheTruncationCheck.MemoClockMs = origClock;
                try { Directory.Delete(dir, true); } catch { }
            }

            var pluginPath = findSource(["PlayerSync", "Plugin.cs"]);
            expect(pluginPath != null && File.ReadAllText(pluginPath).Contains("CacheTruncationCheck.ShutdownMemo()"),
                "440-3b: Plugin.Dispose flushes and stops cache-ok-memo timer");
        }

        // =========================================================================
        // Item 4: Stage timings (bounded ring, p50/p90/max, 60 s summary, no names)
        // =========================================================================
        {
            long clock = 0;
            var stats = new FinalizeStageStats(capacity: 10, summaryIntervalMs: 60_000, clockMs: () => Interlocked.Read(ref clock));
            expect(stats.TryTakeSummary() == null && stats.TryTakeSummary(force: true) == null,
                "440-4: empty FinalizeStageStats returns null summary");

            // Record 15 samples into capacity-10 ring (proves bounded memory + total count kept).
            // Last 10 samples have budget = 10..100 (step 10): p50 = 50, p90 = 90, max = 100.
            for (var i = 1; i <= 15; i++)
            {
                var v = i <= 5 ? 999.0 : (i - 5) * 10.0;
                stats.Record(new FinalizeStageSample(v, v * 2, v * 3, v * 4));
            }

            expect(stats.TryTakeSummary(force: false) == null, "440-4: summary withheld before 60 s window");
            Interlocked.Exchange(ref clock, 59_999);
            expect(stats.TryTakeSummary(force: false) == null, "440-4: summary withheld at 59.999 s");

            Interlocked.Exchange(ref clock, 60_000);
            var summary = stats.TryTakeSummary(force: false);
            expect(summary != null, "440-4: summary emitted at 60 s");
            if (summary is { } s)
            {
                expect(s.Count == 15, $"440-4: summary reports total count 15 even with ring capacity 10 (got {s.Count})");
                expect(s.BudgetWait.P50 == 50 && s.BudgetWait.P90 == 90 && s.BudgetWait.Max == 100,
                    $"440-4: budget p50/p90/max = 50/90/100 (got {s.BudgetWait})");
                expect(s.GateWait.P50 == 100 && s.GateWait.P90 == 180 && s.GateWait.Max == 200,
                    $"440-4: gate p50/p90/max = 100/180/200 (got {s.GateWait})");
                expect(s.WriteQueueWait.P50 == 150 && s.WriteQueueWait.P90 == 270 && s.WriteQueueWait.Max == 300,
                    $"440-4: queue p50/p90/max = 150/270/300 (got {s.WriteQueueWait})");
                expect(s.Write.P50 == 200 && s.Write.P90 == 360 && s.Write.Max == 400,
                    $"440-4: write p50/p90/max = 200/360/400 (got {s.Write})");
                // Default tier on 4-arg FinalizeStageSample is Everyone (4), total wait = v + 2v + 3v = 6v (60..600 -> p50=300, p90=540).
                expect(s.PerTier.Length == 1 && s.PerTier[0] == new TierWaitSummary(PriorityTiers.Everyone, 15, 300, 540),
                    $"441: default-tier summary reports tier 4 count=15 p50=300 p90=540 (got {s.FormatPerTier()})");
            }
            expect(stats.TryTakeSummary(force: true) == null, "440-4: stats reset after summary taken");

            // 1.15.6.441: per-tier count and p50/p90 of total finalize wait (budget + gate + write-queue), bounded ring per tier, tier clamping.
            {
                long tClock = 0;
                var tStats = new FinalizeStageStats(capacity: 5, summaryIntervalMs: 60_000, clockMs: () => Interlocked.Read(ref tClock));
                // Tier 0: 3 samples with total waits 10, 20, 30 (WriteMs = 999 excluded from wait total).
                tStats.Record(new FinalizeStageSample(2, 3, 5, 999, PriorityTiers.Listed));
                tStats.Record(new FinalizeStageSample(5, 5, 10, 999, -5)); // clamps to tier 0
                tStats.Record(new FinalizeStageSample(10, 10, 10, 999, PriorityTiers.Listed));
                // Tier 2: 2 samples with total waits 40, 80.
                tStats.Record(new FinalizeStageSample(10, 20, 10, 5, PriorityTiers.PartyMember));
                tStats.Record(new FinalizeStageSample(20, 30, 30, 5, PriorityTiers.PartyMember));
                // Tier 4: 7 samples into capacity-5 ring (first 2 overwritten: 9000, 8000; last 5 = 100, 200, 300, 400, 500 -> p50=300, p90=500).
                tStats.Record(new FinalizeStageSample(9000, 0, 0, 1, PriorityTiers.Everyone));
                tStats.Record(new FinalizeStageSample(8000, 0, 0, 1, 99)); // clamps to tier 4
                for (var i = 1; i <= 5; i++)
                    tStats.Record(new FinalizeStageSample(i * 50, i * 25, i * 25, 1, PriorityTiers.Everyone));

                Interlocked.Exchange(ref tClock, 60_000);
                var ts = tStats.TryTakeSummary(force: false);
                expect(ts != null, "441: multi-tier summary emitted at 60 s");
                if (ts is { } s2)
                {
                    expect(s2.Count == 12 && s2.PerTier.Length == 3,
                        $"441: summary reports total 12 across 3 active tiers (got count={s2.Count}, tiers={s2.PerTier.Length})");
                    expect(s2.PerTier[0] == new TierWaitSummary(0, 3, 20, 30),
                        $"441: tier-0 total wait count=3 p50=20 p90=30 (got {s2.PerTier[0]})");
                    expect(s2.PerTier[1] == new TierWaitSummary(2, 2, 40, 80),
                        $"441: tier-2 total wait count=2 p50=40 p90=80 (got {s2.PerTier[1]})");
                    expect(s2.PerTier[2] == new TierWaitSummary(4, 7, 300, 500),
                        $"441: tier-4 bounded ring keeps count=7 and last-5 p50=300 p90=500 (got {s2.PerTier[2]})");
                    var formatted = s2.FormatPerTier();
                    expect(formatted == "t0(listed)=3 p50=20.0 p90=30.0ms, t2(party)=2 p50=40.0 p90=80.0ms, t4(other)=7 p50=300.0 p90=500.0ms",
                        $"441: FormatPerTier renders compact invariant per-tier summary (got '{formatted}')");
                }
                // Next window only includes newly recorded tier (previous per-tier counters cleared).
                tStats.Record(new FinalizeStageSample(1, 2, 3, 4, PriorityTiers.InGameFriend));
                var tsNext = tStats.TryTakeSummary(force: true);
                expect(tsNext is { } sn && sn.PerTier.Length == 1 && sn.PerTier[0] == new TierWaitSummary(1, 1, 6, 6),
                    "441: per-tier stats reset cleanly between summary windows");
            }

            // Pipeline callback measures non-negative wait times.
            double measuredB = -1, measuredG = -1;
            var g4 = new TieredGate(1);
            var b4 = new ByteBudget(100);
            expect(Done(FinalizePipeline.RunAsync<byte[], int>(g4, b4, true,
                () => Task.CompletedTask, () => new byte[10], x => x.LongLength, _ => Task.FromResult(1),
                onWaitsMeasured: (bm, gm) => { measuredB = bm; measuredG = gm; })),
                "440-4: FinalizePipeline invokes onWaitsMeasured");
            expect(measuredB >= 0 && measuredG >= 0, "440-4: measured waits are non-negative");

            var fdmPath = findSource(["PlayerSync", "WebAPI", "Files", "FileDownloadManager.cs"]);
            var fcPath441 = findSource(["PlayerSync", "FileCache", "FileCompactor.cs"]);
            if (fdmPath != null)
            {
                var fdm = File.ReadAllText(fdmPath).Replace("\r\n", "\n");
                expect(fdm.Contains("Logger.LogTrace(\"Finalize timings {hash}: tier={tier} ({tierName}) budget={budgetMs:0.0}ms gate={gateMs:0.0}ms queue={queueMs:0.0}ms write={writeMs:0.0}ms\"")
                    && fdm.Contains("new FinalizeStageSample(budgetWaitMs, gateWaitMs, writeQueueWaitMs, writeMs, clampedTier)"),
                    "441: per-file Trace timing log records hash, tier, short tier name, and 4 stages without character names or full paths");
            }
            if (fcPath441 != null)
            {
                var fc = File.ReadAllText(fcPath441).Replace("\r\n", "\n");
                expect(fc.Contains("| tiers: {tiers}") && fc.Contains("s.FormatPerTier()"),
                    "441: 60 s Information timing summary appends per-tier breakdown while keeping overall numbers");
            }
        }

        // =========================================================================
        // Item 5 (P1): Token redaction — never log raw Bearer JWT or token prefix
        // =========================================================================
        {
            const string fakeJwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJ0ZXN0In0.signaturePayloadXYZ";
            var redacted = TokenRedaction.Redact(fakeJwt);
            expect(redacted == $"<redacted len={fakeJwt.Length}>" && !redacted.Contains("eyJ") && !redacted.Contains(fakeJwt),
                "440-5: TokenRedaction.Redact hides raw JWT and outputs <redacted len=N>");
            expect(TokenRedaction.Redact(null) == "<empty>" && TokenRedaction.Redact("") == "<empty>",
                "440-5: TokenRedaction.Redact handles null/empty");
            expect(TokenRedaction.RedactHeaderValue("Authorization", "Bearer " + fakeJwt).StartsWith("<redacted len=")
                && !TokenRedaction.RedactHeaderValue("Authorization", "Bearer " + fakeJwt).Contains("eyJ")
                && TokenRedaction.RedactHeaderValue("Cookie", "session=secret").StartsWith("<redacted len=")
                && TokenRedaction.RedactHeaderValue("User-Agent", "PlayerSync") == "PlayerSync",
                "440-5: TokenRedaction redacts Authorization/Cookie headers and preserves non-sensitive headers");

            var tpPath = findSource(["PlayerSync", "WebAPI", "SignalR", "TokenProvider.cs"]);
            var scmPath = findSource(["PlayerSync", "Services", "ServerConfiguration", "ServerConfigurationManager.cs"]);
            var fdmPath = findSource(["PlayerSync", "WebAPI", "Files", "FileDownloadManager.cs"]);
            expect(tpPath != null && scmPath != null && fdmPath != null, "440-5: auth/download sources found");
            if (tpPath != null && scmPath != null && fdmPath != null)
            {
                var tp = File.ReadAllText(tpPath).Replace("\r\n", "\n");
                var scm = File.ReadAllText(scmPath).Replace("\r\n", "\n");
                var fdm = File.ReadAllText(fdmPath).Replace("\r\n", "\n");
                expect(!tp.Contains("_logger.LogTrace(response);")
                    && !tp.Contains("_logger.LogTrace(\"GetNewToken: JWT {token}\", response);")
                    && !tp.Contains(".Take(10)")
                    && tp.Contains("TokenRedaction.Redact(response)"),
                    "440-5: TokenProvider never logs raw JWT or 10-char auth prefix");
                expect(!scm.Contains("OAuthToken.Take(10)") && !scm.Contains("secretKey.Key.Take(10)")
                    && scm.Contains("TokenRedaction.Redact(currentServer.OAuthToken)")
                    && scm.Contains("TokenRedaction.Redact(secretKey.Key)"),
                    "440-5: ServerConfigurationManager redacts OAuthToken and SecretKey in GetOAuth2/GetSecretKey logs");
                expect(fdm.Contains("TokenRedaction.RedactHeaderValue(header.Key, value)"),
                    "440-5: FileDownloadManager redacts sensitive headers in header dumps");
            }
        }

        // =========================================================================
        // Item 6 (P3): Bounded LZ4 decompression (header cap + streaming cap)
        // =========================================================================
        {
            // Valid compressed round-trip (Wrap & WrapHC).
            var sample = new byte[4096];
            for (var i = 0; i < sample.Length; i++) sample[i] = (byte)(i % 17);
            var wrappedHc = LZ4Wrapper.WrapHC(sample);
            var wrappedFast = LZ4Wrapper.Wrap(sample);
            expect(SafeLz4.UnwrapBounded(wrappedHc, sample.Length).SequenceEqual(sample),
                "440-6: SafeLz4.UnwrapBounded decodes valid WrapHC payload at exact expected size");
            expect(SafeLz4.UnwrapBounded(wrappedFast, 0).SequenceEqual(sample),
                "440-6: SafeLz4.UnwrapBounded decodes valid Wrap payload with unknown expected size");

            // Incompressible random payload round-trip.
            var randBytes = new byte[256];
            new Random(440).NextBytes(randBytes);
            var wrappedRand = LZ4Wrapper.WrapHC(randBytes);
            expect(SafeLz4.UnwrapBounded(wrappedRand, randBytes.Length).SequenceEqual(randBytes),
                "440-6: SafeLz4.UnwrapBounded decodes incompressible payload");

            // Empty payload round-trip.
            var wrappedEmpty = LZ4Wrapper.WrapHC([]);
            expect(SafeLz4.UnwrapBounded(wrappedEmpty, 0).Length == 0,
                "440-6: SafeLz4.UnwrapBounded decodes empty payload");

            // Reject when declared output exceeds expected raw size (before allocating!).
            // 1.15.6.440: the expected-size cap is tolerant (2x, at least +1 MiB) so a slightly-off reported raw size never fails a good file.
            expect(SafeLz4.UnwrapBounded(wrappedHc, expectedRawSize: sample.Length - 1).SequenceEqual(sample),
                "440-6: payload slightly above expectedRawSize is still accepted (tolerance)");
            expect(SafeLz4.EffectiveLimit(4L << 20) == 8L << 20 && SafeLz4.EffectiveLimit(1000) == 1000 + (1L << 20)
                && SafeLz4.EffectiveLimit(400L << 20) == SafeLz4.HardMaxDecompressedBytes && SafeLz4.EffectiveLimit(0) == SafeLz4.HardMaxDecompressedBytes,
                "440-6: EffectiveLimit = min(hard cap, expected + max(expected, 1 MiB))");
            var overExpected = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(overExpected.AsSpan(0, 4), (uint)(6L << 20));
            BinaryPrimitives.WriteUInt32LittleEndian(overExpected.AsSpan(4, 4), 8u);
            var exceededExpected = false;
            try { SafeLz4.UnwrapBounded(overExpected, expectedRawSize: 2L << 20); }
            catch (Lz4SizeLimitExceededException ex) { exceededExpected = ex.DeclaredOrReadBytes == (6L << 20) && ex.MaxAllowedBytes == (4L << 20); }
            expect(exceededExpected, "440-6: payload declaring more than the tolerant expected-size cap throws before allocating");

            // Crafted decompression bomb header declaring 2 GiB in a 16-byte buffer MUST reject without allocating!
            var bomb = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(bomb.AsSpan(0, 4), 2_000_000_000u);
            BinaryPrimitives.WriteUInt32LittleEndian(bomb.AsSpan(4, 4), 8u);
            var bombRejected = false;
            try { SafeLz4.UnwrapBounded(bomb, expectedRawSize: 0); }
            catch (Lz4SizeLimitExceededException ex) { bombRejected = ex.DeclaredOrReadBytes == 2_000_000_000L && ex.MaxAllowedBytes == SafeLz4.HardMaxDecompressedBytes; }
            expect(bombRejected, "440-6: 2 GiB crafted LZ4 header rejected immediately without allocating 2 GiB");

            // Even if server lies and sends expectedRawSize = 2 GiB, hard max (512 MiB) still caps it!
            var bombWithHugeExpected = false;
            try { SafeLz4.UnwrapBounded(bomb, expectedRawSize: 2_000_000_000L); }
            catch (Lz4SizeLimitExceededException ex) { bombWithHugeExpected = ex.MaxAllowedBytes == SafeLz4.HardMaxDecompressedBytes; }
            expect(bombWithHugeExpected, "440-6: hard 512 MiB cap enforced even if server supplies huge expectedRawSize");

            // Truncated payload throws InvalidDataException cleanly.
            var shortRejected = false;
            try { SafeLz4.UnwrapBounded(new byte[4]); }
            catch (InvalidDataException) { shortRejected = true; }
            expect(shortRejected, "440-6: truncated <8-byte LZ4 payload rejected");

            // BoundedReadStream stops immediately once cap is crossed.
            using (var ms = new MemoryStream(new byte[1024]))
            using (var bounded = new BoundedReadStream(ms, maxBytes: 512))
            {
                var buf = new byte[256];
                expect(bounded.Read(buf, 0, 256) == 256 && bounded.Read(buf, 0, 256) == 256,
                    "440-6: BoundedReadStream allows reading up to exact cap");
                var streamExceeded = false;
                try { _ = bounded.Read(buf, 0, 256); }
                catch (Lz4SizeLimitExceededException) { streamExceeded = true; }
                expect(streamExceeded, "440-6: BoundedReadStream throws Lz4SizeLimitExceededException on byte past cap");
            }

            // Wiring: no raw LZ4Wrapper.Unwrap left in FileDownloadManager or CharaDataManager.
            var fdmPath = findSource(["PlayerSync", "WebAPI", "Files", "FileDownloadManager.cs"]);
            var cdmPath = findSource(["PlayerSync", "Services", "CharaData", "CharaDataManager.cs"]);
            var cdfhPath = findSource(["PlayerSync", "Services", "CharaData", "CharaDataFileHandler.cs"]);
            if (fdmPath != null && cdmPath != null && cdfhPath != null)
            {
                expect(!File.ReadAllText(fdmPath).Contains("LZ4Wrapper.Unwrap(") && File.ReadAllText(fdmPath).Contains("SafeLz4.UnwrapBounded("),
                    "440-6: FileDownloadManager uses SafeLz4.UnwrapBounded everywhere");
                expect(!File.ReadAllText(cdmPath).Contains("LZ4Wrapper.Unwrap(") && File.ReadAllText(cdmPath).Contains("SafeLz4.UnwrapBounded("),
                    "440-6: CharaDataManager uses SafeLz4.UnwrapBounded for poses");
                expect(File.ReadAllText(cdfhPath).Contains("new BoundedReadStream(lz4Stream"),
                    "440-6: CharaDataFileHandler bounds MCDF LZ4Stream reads");
            }
        }

        // =========================================================================
        // Item 7 (P2 + P4): DNS TXT gateway label validation & download URL validation
        // =========================================================================
        {
            // P2: DNS label table.
            var validLabels = new[] { "a", "gw1", "us-east-1", "A1-b2-C3", new string('a', 63) };
            foreach (var lbl in validLabels)
                expect(NetworkUrlValidation.IsValidDnsLabel(lbl), $"440-7 (P2): valid DNS label '{lbl[..Math.Min(12, lbl.Length)]}' accepted");

            var invalidLabels = new string?[]
            {
                null, "", "-", "-gw", "gw-", new string('a', 64),
                "evil.com", "gw.evil.com", "gw/path", "gw\\path", "gw:8443", "user@evil", "gw?x=1", "gw#frag", "gw 1", "g\u00e9w",
            };
            foreach (var lbl in invalidLabels)
                expect(!NetworkUrlValidation.IsValidDnsLabel(lbl), $"440-7 (P2): invalid DNS label '{lbl ?? "<null>"}' rejected");

            // P4: Server-supplied download URL validation table.
            var prodServer = new Uri("wss://sync.playersync.io");
            var localHttpLoopback = new Uri("http://127.0.0.1:6000");
            var localWsLocalhost = new Uri("ws://localhost:6000");
            var lanHttpPrivate = new Uri("http://192.168.1.50:6000");

            // Against production https/wss server:
            expect(NetworkUrlValidation.TryValidateDownloadUrl("https://cdn.playersync.io/files/abc?sig=secret", prodServer, out _, out _),
                "440-7 (P4): public https URL allowed against prod server");
            expect(NetworkUrlValidation.TryValidateDownloadUrl("https://1.1.1.1/file", prodServer, out _, out _),
                "440-7 (P4): public IPv4 https URL allowed");
            expect(NetworkUrlValidation.TryValidateDownloadUrl("https://[2606:4700:4700::1111]/file", prodServer, out _, out _),
                "440-7 (P4): public IPv6 https URL allowed");

            var prodRejected = new[]
            {
                ("http://cdn.playersync.io/file", "cleartext http"),
                ("file:///etc/passwd", "file scheme"),
                ("ftp://cdn.playersync.io/file", "ftp scheme"),
                ("https://user:pass@cdn.playersync.io/file", "userinfo"),
                ("https://127.0.0.1/file", "IPv4 loopback"),
                ("https://127.255.255.1/file", "IPv4 loopback /8"),
                ("https://2130706433/file", "decimal loopback IPv4"),
                ("https://localhost/file", "localhost hostname"),
                ("https://sub.localhost/file", "sub.localhost hostname"),
                ("https://[::1]/file", "IPv6 loopback"),
                ("https://[::ffff:127.0.0.1]/file", "IPv4-mapped IPv6 loopback"),
                ("https://[::127.0.0.1]/file", "IPv4-compatible IPv6 loopback"),
                ("https://10.0.0.1/file", "RFC1918 10/8"),
                ("https://172.16.0.1/file", "RFC1918 172.16/12"),
                ("https://172.31.255.254/file", "RFC1918 172.31"),
                ("https://192.168.1.1/file", "RFC1918 192.168/16"),
                ("https://100.64.0.1/file", "CGNAT 100.64/10"),
                ("https://100.127.255.254/file", "CGNAT 100.127"),
                ("https://[fc00::1]/file", "IPv6 ULA fc00::/7"),
                ("https://[fd12:3456::1]/file", "IPv6 ULA fd00::/8"),
                ("https://169.254.169.254/latest/meta-data", "IPv4 link-local / cloud metadata"),
                ("https://[fe80::1]/file", "IPv6 link-local"),
                ("https://0.0.0.0/file", "IPv4 unspecified"),
                ("https://[::]/file", "IPv6 unspecified"),
                ("https://224.0.0.1/file", "IPv4 multicast"),
                ("https://[ff02::1]/file", "IPv6 multicast"),
                ("https://[::ffff:169.254.169.254]/meta", "IPv4-mapped link-local"),
            };
            foreach (var (url, label) in prodRejected)
                expect(!NetworkUrlValidation.TryValidateDownloadUrl(url, prodServer, out _, out _),
                    $"440-7 (P4): prod server rejects {label} ({url})");

            // Local-testing exceptions (same scheme/host family only):
            expect(NetworkUrlValidation.TryValidateDownloadUrl("http://127.0.0.1:6001/files/a", localHttpLoopback, out _, out _),
                "440-7 (P4): local http loopback server allows http loopback download URL");
            expect(NetworkUrlValidation.TryValidateDownloadUrl("http://localhost:6001/files/a", localWsLocalhost, out _, out _),
                "440-7 (P4): local ws localhost server allows http localhost download URL");
            expect(!NetworkUrlValidation.TryValidateDownloadUrl("http://169.254.169.254/meta", localHttpLoopback, out _, out _),
                "440-7 (P4): local loopback server STILL rejects link-local host");
            expect(!NetworkUrlValidation.TryValidateDownloadUrl("http://10.0.0.5/secret", localHttpLoopback, out _, out _),
                "440-7 (P4): local loopback server STILL rejects RFC1918 private host");
            expect(NetworkUrlValidation.TryValidateDownloadUrl("http://192.168.1.99:8080/f", lanHttpPrivate, out _, out _),
                "440-7 (P4): LAN private http server allows private http download URL");
            expect(!NetworkUrlValidation.TryValidateDownloadUrl("http://127.0.0.1:8080/f", lanHttpPrivate, out _, out _),
                "440-7 (P4): LAN private http server STILL rejects loopback host");

            // RedactUrlForLog strips query strings and fragments.
            var redactedUrl = NetworkUrlValidation.RedactUrlForLog("https://cdn.example.com/files/abc?X-Amz-Signature=supersecret#frag");
            expect(redactedUrl == "https://cdn.example.com/files/abc" && !redactedUrl.Contains("supersecret"),
                $"440-7 (P4): RedactUrlForLog strips query and fragment (got {redactedUrl})");

            var gwPath = findSource(["PlayerSync", "WebAPI", "SignalR", "GatewayUtils.cs"]);
            var imgPath = findSource(["PlayerSync", "WebAPI", "Files", "FileImageTransferHandler.cs"]);
            if (gwPath != null && imgPath != null)
            {
                expect(File.ReadAllText(gwPath).Contains("NetworkUrlValidation.IsValidDnsLabel(host)"),
                    "440-7 (P2): GatewayUtils validates every gateway host label");
                expect(File.ReadAllText(imgPath).Contains("NetworkUrlValidation.TryValidateDownloadUrl(downloadUrl, _fileTransferOrchestrator.ConfiguredServiceUri"),
                    "440-7 (P4): FileImageTransferHandler validates profile image download URLs");
            }
        }

        // =========================================================================
        // Item 8 (V3 + B1): Reapply redraw flag lifecycle + Light flag merge
        // =========================================================================
        {
            // B1: ReapplyAfterCurrent preserves Light; Full always wins over Light.
            var q = new ReapplyAfterCurrent();
            q.Queue(byUser: false, force: true, light: true);
            expect(q.TryTake(out var u1, out var f1, out var l1, out var c1) && !u1 && f1 && l1 && !c1,
                "440-8 (B1): queued light reapply stays light");

            // Light + Light -> stays Light.
            q.Queue(byUser: false, force: true, light: true);
            q.Queue(byUser: false, force: true, light: true);
            expect(q.TryTake(out _, out var f2, out var l2, out _) && f2 && l2,
                "440-8 (B1): two light reapplies stay light");

            // Light + Full -> Full wins!
            q.Queue(byUser: false, force: true, light: true);
            q.Queue(byUser: false, force: true, light: false);
            expect(q.TryTake(out _, out var f3, out var l3, out _) && f3 && !l3,
                "440-8 (B1): Light followed by Full merges to Full");

            // Full + Light -> Full wins!
            q.Queue(byUser: false, force: true, light: false);
            q.Queue(byUser: false, force: true, light: true);
            expect(q.TryTake(out _, out var f4, out var l4, out _) && f4 && !l4,
                "440-8 (B1): Full followed by Light stays Full");

            // User reapply + Light -> Full wins!
            q.Queue(byUser: true, force: true, light: false);
            q.Queue(byUser: false, force: true, light: true);
            expect(q.TryTake(out var u5, out var f5, out var l5, out _) && u5 && f5 && !l5,
                "440-8 (B1): User reapply merged with Light stays Full");

            // Light + CapRefresh -> both preserved!
            q.Queue(byUser: false, force: false, light: false, capRefresh: true);
            q.Queue(byUser: false, force: true, light: true, capRefresh: false);
            expect(q.TryTake(out _, out var f6, out var l6, out var c6) && f6 && l6 && c6,
                "440-8 (B1): CapRefresh merged with Light keeps both");

            // V3: RedrawArmed includes the new 3rd reapply-scoped flag.
            expect(ReapplyModeRule.RedrawArmed(false, false, true) && !ReapplyModeRule.RedrawArmed(false, false, false),
                "440-8 (V3): ReapplyModeRule.RedrawArmed honors reapplyRedrawOnce");

            var forkPath = findSource(["PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Fork.cs"]);
            var healPath = findSource(["PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.AutoHeal.cs"]);
            var hPath = findSource(["PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs"]);
            var mgrPath = findSource(["PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationManager.cs"]);
            if (forkPath != null && healPath != null && hPath != null && mgrPath != null)
            {
                var fk = File.ReadAllText(forkPath);
                var ah = File.ReadAllText(healPath);
                var h = File.ReadAllText(hPath);
                var mgr = File.ReadAllText(mgrPath);
                expect(!fk.Contains("Interlocked.Exchange(ref _redrawOnNextApplication, 1)"),
                    "440-8 (V3): Fork.cs no longer arms _redrawOnNextApplication");
                expect(!ah.Contains("Interlocked.Exchange(ref _redrawOnNextApplication, 1)"),
                    "440-8 (V3): AutoHeal.cs no longer arms _redrawOnNextApplication");
                expect(fk.Contains("Interlocked.Exchange(ref _psyncReapplyRedrawOnce, 0)"),
                    "440-8 (V3): ForkClearUserReapplyFlags clears _psyncReapplyRedrawOnce on dropped reapply");
                expect(h.Contains("Light: light, CapRefresh: capRefresh") && mgr.Contains("pair.QueueReapplyIfBusy(force, light, capRefresh)"),
                    "440-8 (B1): Light and CapRefresh preserved through PairDataApplicationManager and PairDataApplicationHandler");
            }
        }

        // =========================================================================
        // Item 9 (A2): Same-path write dedupe joiner gets leader's actual LastWriteUtc
        // =========================================================================
        {
            var dedupe = new InFlightWrites();
            var leaderTime = new DateTime(2012, 3, 4, 1, 1, 1, DateTimeKind.Utc);
            var joinerOwnTime = new DateTime(2020, 7, 8, 1, 1, 1, DateTimeKind.Utc);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var leaderTask = dedupe.RunAsync<DateTime>("same-cache-file.tex", async _ =>
            {
                started.TrySetResult(true);
                await release.Task;
                return leaderTime;
            }, PriorityTiers.Everyone);
            expect(Done(started.Task), "440-9 (A2): dedupe leader started");

            var joinerTask = dedupe.RunAsync<DateTime>("SAME-CACHE-FILE.TEX", _ => Task.FromResult(joinerOwnTime), PriorityTiers.Listed);
            release.SetResult(true);
            expect(Task.WaitAll([leaderTask, joinerTask], 2000), "440-9 (A2): leader and joiner both completed");
            expect(leaderTask.Result == leaderTime && joinerTask.Result == leaderTime && joinerTask.Result != joinerOwnTime,
                "440-9 (A2): joiner receives leader's actual written LastWriteUtc instead of its own");

            // If leader fails, joiner retries as new leader and gets its own written timestamp!
            var started2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var failLeader = dedupe.RunAsync<DateTime>("retry-file.tex", async _ =>
            {
                started2.TrySetResult(true);
                await release2.Task;
                throw new IOException("leader boom");
            });
            expect(Done(started2.Task), "440-9 (A2): failing leader started");
            var retryJoiner = dedupe.RunAsync<DateTime>("retry-file.tex", _ => Task.FromResult(joinerOwnTime));
            release2.SetResult(true);
            expect(Done(Task.WhenAny(failLeader)) && failLeader.IsFaulted, "440-9 (A2): failing leader faults");
            expect(Done(retryJoiner) && retryJoiner.Result == joinerOwnTime,
                "440-9 (A2): joiner retrying after leader failure returns its own written timestamp");

            var fdmPath = findSource(["PlayerSync", "WebAPI", "Files", "FileDownloadManager.cs"]);
            if (fdmPath != null)
                expect(File.ReadAllText(fdmPath).Contains("return (size, writeResult.LastWriteUtc);"),
                    "440-9 (A2): FileDownloadManager returns writeResult.LastWriteUtc (actual written timestamp)");
        }

        // =========================================================================
        // Item 11 (V2 / R2): Separate blacklisted sound removal (default ON) vs opt-in player mute (default OFF)
        // =========================================================================
        {
            // Defaults: (a)/(b) sound removal is ON; (c) whole-player mute is OFF.
            expect(NoiseBlacklistPolicy.DefaultRemoveBlacklistedSounds
                && !NoiseBlacklistPolicy.DefaultMutePlayerOnBlacklisted,
                "440-11 (R2): default remove blacklisted sounds is true, default mute player on blacklisted is false");

            // (a)/(b) active with defaults (unless manually overridden).
            expect(NoiseBlacklistPolicy.ShouldRemoveBlacklistedSounds(
                NoiseBlacklistPolicy.DefaultRemoveBlacklistedSounds, manuallyOverridden: false),
                "440-11 (R2): sound removal (a)/(b) is active with defaults");
            expect(!NoiseBlacklistPolicy.ShouldRemoveBlacklistedSounds(
                NoiseBlacklistPolicy.DefaultRemoveBlacklistedSounds, manuallyOverridden: true),
                "440-11 (R2): manual override disables sound removal for that pair");
            expect(!NoiseBlacklistPolicy.ShouldRemoveBlacklistedSounds(false, manuallyOverridden: false),
                "440-11 (R2): sound removal inactive when disabled");

            // (c) inactive with defaults; active ONLY when BOTH flags are ON.
            expect(!NoiseBlacklistPolicy.ShouldMutePlayerOnBlacklisted(
                NoiseBlacklistPolicy.DefaultRemoveBlacklistedSounds,
                NoiseBlacklistPolicy.DefaultMutePlayerOnBlacklisted),
                "440-11 (R2): whole-player mute (c) is inactive with defaults");
            expect(!NoiseBlacklistPolicy.ShouldMutePlayerOnBlacklisted(false, true),
                "440-11 (R2): whole-player mute (c) is inactive if sound removal is off even when player mute is on");
            expect(!NoiseBlacklistPolicy.ShouldMutePlayerOnBlacklisted(false, false),
                "440-11 (R2): whole-player mute (c) is inactive when both flags are off");
            expect(NoiseBlacklistPolicy.ShouldMutePlayerOnBlacklisted(true, true),
                "440-11 (R2): whole-player mute (c) is active ONLY when both flags are on");

            // StrippedSounds.IsBlockedUnder with default flag (true) still strips/blocks blacklisted sounds.
            var defaultFilter = new StrippedSounds.FilterState(NoiseBlacklistPolicy.DefaultRemoveBlacklistedSounds, ["bpmloop"], ["plap"]);
            expect(StrippedSounds.IsBlockedUnder(defaultFilter, "sound/x/plap1.scd"),
                "440-11 (R2): blacklisted .scd is blocked under default settings");

            var cfgPath = findSource(["PlayerSync", "Services", "VierAIConfig.cs"]);
            var uiPath = findSource(["PlayerSync", "UI", "Components", "NoiseFilterEditor.cs"]);
            var nmPath = findSource(["PlayerSync", "UI", "NoiseMakersUi.cs"]);
            var apiPath = findSource(["PlayerSync", "WebAPI", "SignalR", "ApiController.cs"]);
            var blPath = findSource(["PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Blacklist.cs"]);
            var mutePath = findSource(["PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Mute.cs"]);
            if (cfgPath != null && uiPath != null && nmPath != null && apiPath != null && blPath != null && mutePath != null)
            {
                var cfg = File.ReadAllText(cfgPath).Replace("\r\n", "\n");
                var ui = File.ReadAllText(uiPath).Replace("\r\n", "\n");
                var nm = File.ReadAllText(nmPath).Replace("\r\n", "\n");
                var api = File.ReadAllText(apiPath).Replace("\r\n", "\n");
                var bl = File.ReadAllText(blPath).Replace("\r\n", "\n");
                var mu = File.ReadAllText(mutePath).Replace("\r\n", "\n");

                expect(cfg.Contains("public bool NoisesAutoMuteBlacklisted { get; set; } = true;")
                    && cfg.Contains("public bool NoisesMutePlayerOnBlacklisted { get; set; } = false;")
                    && cfg.Contains("Try(nameof(VierAIConfig.NoisesMutePlayerOnBlacklisted), el => target.NoisesMutePlayerOnBlacklisted = el.GetBoolean());")
                    && !cfg.Contains("NoisesAutoMuteDefaultOffApplied")
                    && cfg.Contains("if (!_current.NoisesAutoMuteDefaultOnApplied)"),
                    "440-11 (R2): VierAIConfig restores NoisesAutoMuteBlacklisted=true + 218 migration, removes DefaultOffApplied, adds NoisesMutePlayerOnBlacklisted=false");

                expect(bl.Contains("VierAIConfigStore.Current.NoisesAutoMuteBlacklisted")
                    && mu.Contains("VierAIConfigStore.Current.NoisesAutoMuteBlacklisted"),
                    "440-11 (R2): (a) strip and (b) per-path redirects still gate on NoisesAutoMuteBlacklisted");

                expect(nm.Contains("NoiseBlacklistPolicy.ShouldMutePlayerOnBlacklisted(cfg.NoisesAutoMuteBlacklisted, cfg.NoisesMutePlayerOnBlacklisted)")
                    && api.Contains("NoiseBlacklistPolicy.ShouldMutePlayerOnBlacklisted(cfg.NoisesAutoMuteBlacklisted, cfg.NoisesMutePlayerOnBlacklisted)"),
                    "440-11 (R2): OnPairSoundLoaded and ApiController.KeepAutoMute gate whole-player mute on both flags");

                expect(ui.Contains("\"Remove blacklisted sounds##\"")
                    && ui.Contains("\"Also mute the whole player (server-side) when a blacklisted sound plays##\"")
                    && ui.Contains("cfg.NoisesMutePlayerOnBlacklisted")
                    && !ui.Contains("Auto-mute is off (default)")
                    && !nm.Contains("Auto-mute is off (default)"),
                    "440-11 (R2): NoiseFilterEditor and NoiseMakersUi reflect the two separate settings");
            }
        }

        // =========================================================================
        // R3: All download URL logs redacted + HTTP error bodies capped at 512 chars
        // =========================================================================
        {
            var signedUri = new Uri("https://user:pass@cdn.example.com:8443/files/abc.bin?X-Amz-Signature=SECRET#frag");
            expect(NetworkUrlValidation.RedactUrlForLog(signedUri) == "https://cdn.example.com:8443/files/abc.bin",
                "440-R3: RedactUrlForLog(Uri) strips userinfo, query string and fragment");
            expect(NetworkUrlValidation.RedactUrlForLog((Uri?)null) == "<empty>",
                "440-R3: RedactUrlForLog((Uri?)null) returns <empty>");

            var shortBody = "short error body";
            var exact512 = new string('x', 512);
            var longBody = new string('y', 1200);
            expect(NetworkUrlValidation.MaxErrorBodyLogChars == 512
                && NetworkUrlValidation.TruncateForLog(shortBody) == shortBody
                && NetworkUrlValidation.TruncateForLog(exact512) == exact512
                && NetworkUrlValidation.TruncateForLog(longBody).Length == 512
                && NetworkUrlValidation.TruncateForLog(longBody).EndsWith("...", StringComparison.Ordinal),
                "440-R3: TruncateForLog caps logged HTTP error bodies at 512 chars");

            var fdmPath = findSource(["PlayerSync", "WebAPI", "Files", "FileDownloadManager.cs"]);
            var imgPath = findSource(["PlayerSync", "WebAPI", "Files", "FileImageTransferHandler.cs"]);
            if (fdmPath != null && imgPath != null)
            {
                var fdm = File.ReadAllText(fdmPath).Replace("\r\n", "\n");
                var img = File.ReadAllText(imgPath).Replace("\r\n", "\n");
                var unredactedFdm = fdm.Split('\n').Where(line =>
                    (line.Contains("Logger.Log") || line.Contains("InvalidDataException"))
                    && ((line.Contains(", requestUrl") || line.Contains(": {requestUrl}"))
                        || (line.Contains("DirectDownloadUrl") && !line.Contains("RedactUrlForLog")))).ToList();
                expect(unredactedFdm.Count == 0,
                    $"440-R3: FileDownloadManager logs no unredacted requestUrl or DirectDownloadUrl (found {unredactedFdm.Count})");
                expect(fdm.Contains("NetworkUrlValidation.TruncateForLog(")
                    && !fdm.Contains("string responseText = await response.Content.ReadAsStringAsync"),
                    "440-R3: FileDownloadManager caps logged HTTP error bodies via TruncateForLog");
                expect(img.Contains("NetworkUrlValidation.RedactUrlForLog(downloadUrl)"),
                    "440-R3: FileImageTransferHandler redacts logged download URL");
            }
        }
    }
}
