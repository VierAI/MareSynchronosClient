using MareSynchronos.Services.TextureCap;

// 1.15.6.442: unit tests for accurate texture-cap GPU-size estimation, present-player pruning + bounded recent list,
// 2-hour savings history ring buffer + settings markers + VRAM % calculation, per-bucket attribution, and wiring.
internal static class Build442Tests
{
    private static byte[] MakeTexHeader(uint attribute, uint format, ushort width, ushort height, ushort depth, byte mipCount, byte arraySize, uint firstMipOffset = 80)
    {
        var b = new byte[TexMipTrimmer.HeaderSize];
        BitConverter.TryWriteBytes(b.AsSpan(0), attribute);
        BitConverter.TryWriteBytes(b.AsSpan(4), format);
        BitConverter.TryWriteBytes(b.AsSpan(8), width);
        BitConverter.TryWriteBytes(b.AsSpan(10), height);
        BitConverter.TryWriteBytes(b.AsSpan(12), depth);
        b[14] = mipCount;
        b[15] = arraySize;
        BitConverter.TryWriteBytes(b.AsSpan(28), firstMipOffset);
        return b;
    }

    public static void Run(Action<bool, string> expect, Func<string[], string?> findSource)
    {
        // =========================================================================
        // 1. GPU-size estimator (BC1/BC2/BC3/BC4/BC5/BC6H/BC7, uncompressed, non-4x, mips, cube/array/3D, malformed)
        // =========================================================================
        {
            const uint Type1D = TexGpuSizeEstimator.TextureType1D;
            const uint Type2D = TexGpuSizeEstimator.TextureType2D;
            const uint Type3D = TexGpuSizeEstimator.TextureType3D;
            const uint TypeCube = TexGpuSizeEstimator.TextureTypeCube;
            const uint Type2DArray = TexGpuSizeEstimator.TextureType2DArray;

            // BC1 (0x3420): 8 bytes per 4x4 block
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x3420, 256, 256, 1, 1, 0)) == 32768,
                "442-est: BC1 256x256 1 mip = 32,768 B");
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x3420, 1024, 1024, 1, 1, 0)) == 524288,
                "442-est: BC1 1024x1024 1 mip = 524,288 B");
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x3420, 4096, 4096, 1, 1, 0)) == 8388608,
                "442-est: BC1 4096x4096 1 mip = 8 MiB");

            // BC3 (0x3431), BC5 (0x6230), BC6H (0x6330), BC7 (0x6432): 16 bytes per 4x4 block
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x3431, 512, 512, 1, 1, 0)) == 262144,
                "442-est: BC3 512x512 1 mip = 256 KiB");
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x6230, 1024, 1024, 1, 1, 0)) == 1048576,
                "442-est: BC5 1024x1024 1 mip = 1 MiB");
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x6330, 1024, 1024, 1, 1, 0)) == 1048576,
                "442-est: BC6H 1024x1024 1 mip = 1 MiB");
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x6432, 2048, 2048, 1, 1, 0)) == 4194304,
                "442-est: BC7 2048x2048 1 mip = 4 MiB");
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x6432, 4096, 2048, 1, 1, 0)) == 8388608,
                "442-est: BC7 rectangular 4096x2048 1 mip = 8 MiB");
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x6120, 512, 512, 1, 1, 0)) == 131072,
                "442-est: BC4 512x512 1 mip = 128 KiB");
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x3430, 512, 512, 1, 1, 0)) == 262144,
                "442-est: BC2 512x512 1 mip = 256 KiB");

            // Uncompressed RGBA8 / BGRA8 (0x1450) and other BPP formats
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x1450, 256, 256, 1, 1, 0)) == 262144,
                "442-est: RGBA8 256x256 1 mip = 256 KiB");
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x1450, 1024, 512, 1, 1, 0)) == 2097152,
                "442-est: RGBA8 1024x512 1 mip = 2 MiB");
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x1130, 512, 512, 1, 1, 0)) == 262144,
                "442-est: L8 512x512 1 mip = 256 KiB");
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x1440, 256, 256, 1, 1, 0)) == 131072,
                "442-est: B4G4R4A4 256x256 1 mip = 128 KiB");
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x2460, 256, 256, 1, 1, 0)) == 524288,
                "442-est: RGBA16F 256x256 1 mip = 512 KiB");
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x2470, 128, 128, 1, 1, 0)) == 262144,
                "442-est: RGBA32F 128x128 1 mip = 256 KiB");

            // Non-multiple-of-4 dimensions (4x4 block ceil, min 1 block per side)
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x3420, 5, 5, 1, 1, 0)) == 32,
                "442-est: BC1 5x5 rounds up to 2x2 blocks = 32 B");
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x6432, 7, 3, 1, 1, 0)) == 32,
                "442-est: BC7 7x3 rounds up to 2x1 blocks = 32 B");
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x3420, 1, 1, 1, 1, 0)) == 8,
                "442-est: BC1 1x1 has min 1 block = 8 B");
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x6432, 2, 2, 1, 2, 0)) == 32,
                "442-est: BC7 2x2 with 2 mips (2x2 + 1x1) = 16 + 16 = 32 B");
            // 300x150 BC3 with 3 mips: (75*38 + 38*19 + 19*10) * 16 = (2850 + 722 + 190) * 16 = 60,192 B
            expect(TexGpuSizeEstimator.Estimate(new(Type2D, 0x3431, 300, 150, 1, 3, 0)) == 60192,
                "442-est: BC3 non-pow2 300x150 3 mips = 60,192 B");

            // Full mip chains: 4096x4096 BC7 13 mips vs 1024x1024 BC7 11 mips = exact 20 MiB saved
            long bc7_4k = TexGpuSizeEstimator.Estimate(new(Type2D, 0x6432, 4096, 4096, 1, 13, 0));
            long bc7_1k = TexGpuSizeEstimator.Estimate(new(Type2D, 0x6432, 1024, 1024, 1, 11, 0));
            expect(bc7_4k == 22369648, $"442-est: BC7 4096x4096 13 mips = 22,369,648 B (got {bc7_4k})");
            expect(bc7_1k == 1398128, $"442-est: BC7 1024x1024 11 mips = 1,398,128 B (got {bc7_1k})");
            expect(bc7_4k - bc7_1k == 20L * 1024 * 1024, "442-est: BC7 4k -> 1k mip chain saves exactly 20 MiB");

            // RGBA8 256x256 9 mips: (256^2 + 128^2 + ... + 1^2) * 4 = 87,381 * 4 = 349,524 B
            long rgba256Mips = TexGpuSizeEstimator.Estimate(new(Type2D, 0x1450, 256, 256, 1, 9, 0));
            expect(rgba256Mips == 349524, $"442-est: RGBA8 256x256 9 mips = 349,524 B (got {rgba256Mips})");

            // Cube map (6 faces) & Cube array (6 * ArraySize)
            long cubeSingle = TexGpuSizeEstimator.Estimate(new(TypeCube, 0x3420, 256, 256, 1, 1, 0));
            long cubeArray3 = TexGpuSizeEstimator.Estimate(new(TypeCube, 0x3420, 256, 256, 1, 1, 3));
            expect(cubeSingle == 32768L * 6, "442-est: BC1 256x256 cubemap = 6 faces");
            expect(cubeArray3 == 32768L * 6 * 3, "442-est: BC1 256x256 cubemap array(3) = 18 faces");

            // 2D texture array
            long arr4 = TexGpuSizeEstimator.Estimate(new(Type2DArray, 0x6432, 512, 512, 1, 1, 4));
            expect(arr4 == 262144L * 4, "442-est: BC7 512x512 2D array(4) = 1 MiB");

            // 3D texture with mip depth halving: 8x8x4 RGBA8 3 mips -> 8*8*4*4 + 4*4*2*4 + 2*2*1*4 = 1024 + 128 + 16 = 1168 B
            long tex3d = TexGpuSizeEstimator.Estimate(new(Type3D, 0x1450, 8, 8, 4, 3, 0));
            expect(tex3d == 1168, $"442-est: RGBA8 3D 8x8x4 3 mips = 1,168 B (got {tex3d})");

            // 1D texture
            long tex1d = TexGpuSizeEstimator.Estimate(new(Type1D, 0x1450, 16, 1, 1, 5, 0));
            expect(tex1d == (16 + 8 + 4 + 2 + 1) * 4, "442-est: RGBA8 1D 16px 5 mips = 124 B");

            // Header parsing & malformed header rejection
            var validHdr = MakeTexHeader(Type2D, 0x6432, 1024, 1024, 1, 11, 0, firstMipOffset: 80);
            expect(TexGpuSizeEstimator.TryEstimateFromHeader(validHdr, out var estFromHdr) && estFromHdr == bc7_1k,
                "442-est: TryEstimateFromHeader parses valid 80-byte BC7 1k header");

            expect(!TexGpuSizeEstimator.TryEstimateFromHeader(validHdr.AsSpan(0, 40), out _),
                "442-est: truncated header (<80 B) rejected");
            expect(!TexGpuSizeEstimator.TryEstimateFromHeader(MakeTexHeader(0, 0x6432, 512, 512, 1, 1, 0), out _),
                "442-est: invalid attribute type (0) rejected");
            expect(!TexGpuSizeEstimator.TryEstimateFromHeader(MakeTexHeader(Type2D, 0x9999, 512, 512, 1, 1, 0), out _),
                "442-est: unknown format rejected");
            expect(!TexGpuSizeEstimator.TryEstimateFromHeader(MakeTexHeader(Type2D, 0x6432, 0, 512, 1, 1, 0), out _),
                "442-est: zero width rejected");
            expect(!TexGpuSizeEstimator.TryEstimateFromHeader(MakeTexHeader(Type2D, 0x6432, 512, 512, 1, 0, 0), out _),
                "442-est: zero mipCount rejected");
            expect(!TexGpuSizeEstimator.TryEstimateFromHeader(MakeTexHeader(Type2D, 0x6432, 512, 512, 1, 14, 0), out _),
                "442-est: mipCount > 13 rejected");
            expect(!TexGpuSizeEstimator.TryEstimateFromHeader(MakeTexHeader(Type2D, 0x6432, 512, 512, 1, 1, 0, firstMipOffset: 12), out _),
                "442-est: firstMipOffset inside header (<80) rejected");
            expect(!TexGpuSizeEstimator.TryEstimateFromHeader(MakeTexHeader(Type2D, 0x6432, 512, 512, 4, 1, 0), out _),
                "442-est: non-3D texture with depth > 1 rejected");

            // File-based estimation reads header only & falls back to file size when malformed
            var tempDir = Path.Combine(Path.GetTempPath(), "psync-442-est-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var headerOnlyTex = Path.Combine(tempDir, "valid_header_only.tex");
                File.WriteAllBytes(headerOnlyTex, validHdr); // only 80 bytes on disk, header claims 1024x1024 BC7 11 mips
                expect(TexGpuSizeEstimator.EstimateFileOrFallback(headerOnlyTex, fallbackFileSize: 80) == bc7_1k,
                    "442-est: file estimation uses 80-byte header GPU size rather than disk file size");

                var corruptTex = Path.Combine(tempDir, "corrupt.tex");
                File.WriteAllBytes(corruptTex, new byte[12345]);
                expect(TexGpuSizeEstimator.EstimateFileOrFallback(corruptTex, fallbackFileSize: 12345) == 12345,
                    "442-est: malformed file falls back to provided file size");
                expect(TexGpuSizeEstimator.EstimateFileOrFallback(corruptTex, fallbackFileSize: -1) == 12345,
                    "442-est: malformed file with negative fallback reads actual file length");
                expect(TexGpuSizeEstimator.EstimateFileOrFallback(Path.Combine(tempDir, "missing.tex"), fallbackFileSize: 777) == 777,
                    "442-est: missing file returns fallback size cleanly");
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { /* cleanup */ }
            }
        }

        // =========================================================================
        // 2. Present-player pruning, recent list bounding & expiry, headline accuracy
        // =========================================================================
        {
            var now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
            var tracker = new TextureCapLiveTracker(() => now);
            const long MiB = 1024L * 1024L;

            var b1 = default(BucketBreakdown).Add(CapBucket.Tier1024, 10 * MiB).Add(CapBucket.Clamp, 5 * MiB);
            var b2 = default(BucketBreakdown).Add(CapBucket.Tier512, 4 * MiB);
            var b3 = default(BucketBreakdown).Add(CapBucket.Tier2048, 8 * MiB);

            tracker.RecordApplied("uid-1", "Alpha", 2, 20 * MiB, 5 * MiB, 15 * MiB, 0, b1);
            tracker.RecordApplied("uid-2", "Beta", 1, 6 * MiB, 2 * MiB, 4 * MiB, 0, b2);
            tracker.RecordApplied("uid-3", "Gamma", 1, 12 * MiB, 4 * MiB, 8 * MiB, 0, b3);

            var h = tracker.GetHeadline();
            expect(h.PresentPlayers == 3 && h.TotalSavedBytes == 27 * MiB,
                "442-live: headline sums all 3 present players (27 MiB)");

            // Unload uid-1 -> removed from present, moved to recent, headline drops immediately
            expect(tracker.MarkLeft("uid-1", "unloaded", canRestoreOnVisibility: false), "442-live: unload marks uid-1 left");
            h = tracker.GetHeadline();
            expect(h.PresentPlayers == 2 && h.TotalSavedBytes == 12 * MiB,
                "442-live: headline drops to 12 MiB after uid-1 unloads");
            expect(tracker.RecentCount == 1, "442-live: unloaded player moved to recent");
            expect(!tracker.RestoreOnVisibilityReturn("uid-1"),
                "442-live: unloaded player is NOT restored on visibility return");

            // Background RecordClassified for departed uid-1 must NOT resurrect them as present
            tracker.RecordClassified("uid-1", "Alpha", 20, 5);
            expect(tracker.PresentCount == 2 && tracker.GetPresent("uid-1") == null,
                "442-live: background classification never resurrects a departed player");

            // Pause uid-2 -> removed from present, moved to recent, cannot restore on visibility
            expect(tracker.MarkLeft("uid-2", "paused", canRestoreOnVisibility: false), "442-live: pause marks uid-2 left");
            h = tracker.GetHeadline();
            expect(h.PresentPlayers == 1 && h.TotalSavedBytes == 8 * MiB,
                "442-live: headline drops to 8 MiB after uid-2 pauses");
            expect(!tracker.RestoreOnVisibilityReturn("uid-2"),
                "442-live: paused player is NOT restored on visibility return");

            // Left view for uid-3 -> removed from present, moved to recent, CAN restore on visibility return (light reapply)
            expect(tracker.MarkLeft("uid-3", "left view", canRestoreOnVisibility: true), "442-live: left view marks uid-3 left");
            expect(tracker.GetHeadline().TotalSavedBytes == 0 && tracker.PresentCount == 0,
                "442-live: headline is 0 when all players left");
            expect(tracker.RestoreOnVisibilityReturn("uid-3"),
                "442-live: player who left view restores to present on visibility return");
            expect(tracker.PresentCount == 1 && tracker.GetHeadline().TotalSavedBytes == 8 * MiB,
                "442-live: restored player's 8 MiB returns to headline");

            // Safety-net reconcile prunes present players missing from visible set
            tracker.RecordApplied("uid-4", "Delta", 1, 10 * MiB, 2 * MiB, 8 * MiB, 0, b3);
            expect(tracker.PresentCount == 2, "442-live: 2 present before reconcile");
            var pruned = tracker.ReconcilePresent(new HashSet<string>(StringComparer.Ordinal) { "uid-3" });
            expect(pruned == 1 && tracker.PresentCount == 1 && tracker.GetPresent("uid-4") == null,
                "442-live: ReconcilePresent prunes stale player not in visible set");

            // Recent expiry after 15 minutes
            now = now.AddMinutes(16);
            expect(tracker.RecentCount == 0, "442-live: recent entries expire after 15 minutes");

            // Recent list bounded to MaxRecent (100), evicting oldest first
            tracker.ClearAll();
            for (int i = 0; i < 120; i++)
            {
                now = now.AddSeconds(1);
                var uid = $"u-{i:D3}";
                tracker.RecordApplied(uid, $"Player{i}", 1, 2 * MiB, 1 * MiB, 1 * MiB, 0, default(BucketBreakdown).Add(CapBucket.Tier256, 1 * MiB));
                tracker.MarkLeft(uid, "unloaded");
            }
            var snap = tracker.GetSnapshot(includeRecent: true);
            expect(snap.Present.Count == 0 && snap.Recent.Count == TextureCapLiveTracker.MaxRecent,
                $"442-live: recent list bounded to {TextureCapLiveTracker.MaxRecent} (got {snap.Recent.Count})");
            expect(snap.Recent[0].Stats.Uid == "u-119" && snap.Recent[^1].Stats.Uid == "u-020",
                "442-live: oldest 20 recent players evicted, newest 100 kept in newest-first order");

            // ClearPresent zeroes headline when cap is turned off
            tracker.RecordApplied("uid-on", "On", 1, 5 * MiB, 1 * MiB, 4 * MiB, 0, b2);
            tracker.ClearPresent();
            expect(tracker.PresentCount == 0 && tracker.GetHeadline().TotalSavedBytes == 0,
                "442-live: ClearPresent immediately drops headline to 0");
        }

        // =========================================================================
        // 3. History ring buffer wrap/order, settings markers, % with unknown VRAM, JSON persistence
        // =========================================================================
        {
            const long MiB = 1024L * 1024L;
            const long GiB = 1024L * MiB;

            // % computation with known and unknown total VRAM
            var pctKnown = TextureCapHistory.ComputeSavedPercent(2457L * MiB, 24L * GiB);
            expect(pctKnown.HasValue && Math.Abs(pctKnown.Value - (2457.0 * 100.0 / 24576.0)) < 0.001,
                "442-hist: ComputeSavedPercent accurate for 24 GiB GPU");
            expect(TextureCapHistory.ComputeSavedPercent(100 * MiB, 0) == null,
                "442-hist: ComputeSavedPercent returns null when total VRAM is 0 (unknown)");
            expect(TextureCapHistory.ComputeSavedPercent(100 * MiB, -1) == null,
                "442-hist: ComputeSavedPercent returns null when total VRAM is negative");

            // Ring wrap & chronological order: push 1000 samples into 720-capacity ring
            var hist = new TextureCapHistory();
            long t0 = 1_700_000_000;
            for (int i = 0; i < 1000; i++)
            {
                hist.AddSample(t0 + i * 10L, (long)i * MiB, 24L * GiB, 8L * GiB, 22L * GiB, i % 15);
            }
            expect(hist.Count == TextureCapHistory.Capacity,
                $"442-hist: ring caps at {TextureCapHistory.Capacity} samples (got {hist.Count})");

            var xs = new double[TextureCapHistory.Capacity];
            var mibs = new double[TextureCapHistory.Capacity];
            var pcts = new double[TextureCapHistory.Capacity];
            var used = new double[TextureCapHistory.Capacity];
            var players = new int[TextureCapHistory.Capacity];
            long nowUnix = t0 + 999 * 10L;
            int copied = hist.CopySamples(xs, mibs, pcts, used, players, nowUnix, out var oldest, out var newest, out var hasPct, out var hasUsage);
            expect(copied == TextureCapHistory.Capacity, "442-hist: CopySamples returns all 720 wrapped samples");
            expect(oldest == t0 + 280 * 10L && newest == nowUnix,
                "442-hist: wrapped ring oldest is sample #280 and newest is sample #999");
            expect(Math.Abs(mibs[0] - 280.0) < 0.01 && Math.Abs(mibs[^1] - 999.0) < 0.01,
                "442-hist: values preserve chronological order across ring wrap");
            expect(hasPct && hasUsage, "442-hist: hasPct and hasUsage true when DXGI data present");

            bool monotonic = true;
            for (int i = 1; i < copied; i++)
            {
                if (xs[i] <= xs[i - 1]) { monotonic = false; break; }
            }
            expect(monotonic && Math.Abs(xs[^1]) < 0.001, "442-hist: X timestamps strictly increasing ending at 0m");

            // Unknown total VRAM hides % (hasPct == false, NaN entries)
            var histNoVram = new TextureCapHistory();
            histNoVram.AddSample(t0, 60 * MiB, totalVramBytes: 0, vramUsedBytes: -1, vramBudgetBytes: -1, presentPlayers: 11);
            histNoVram.AddSample(t0 + 10, 65 * MiB, totalVramBytes: 0, vramUsedBytes: -1, vramBudgetBytes: -1, presentPlayers: 11);
            int c2 = histNoVram.CopySamples(xs, mibs, pcts, used, players, t0 + 10, out _, out _, out var hasPct2, out var hasUsage2);
            expect(c2 == 2 && !hasPct2 && !hasUsage2 && double.IsNaN(pcts[0]) && double.IsNaN(used[0]),
                "442-hist: unknown total VRAM yields hasPct=false and NaN series values");

            // Settings-change markers: window filtering & ring wrap
            for (int i = 0; i < 70; i++)
                hist.AddMarker(t0 + (900 + i) * 10L, $"Change {i}");
            expect(hist.MarkerCount == TextureCapHistory.MaxMarkers, "442-hist: markers bounded to MaxMarkers (64)");
            var mXs = new double[TextureCapHistory.MaxMarkers];
            var mLabels = new string[TextureCapHistory.MaxMarkers];
            int mCount = hist.CopyMarkers(mXs, mLabels, nowUnix, minUnixSec: t0 + 960 * 10L);
            expect(mCount == 10 && mLabels[0] == "Change 60" && mLabels[mCount - 1] == "Change 69",
                $"442-hist: CopyMarkers filters to window in order (got {mCount})");

            // JSON round-trip drops stale (>2h) samples and survives malformed input
            var histJson = new TextureCapHistory();
            histJson.AddSample(nowUnix - 8000, 10 * MiB, 24L * GiB, -1, -1, 2); // older than 2h -> dropped
            histJson.AddSample(nowUnix - 60, 50 * MiB, 24L * GiB, 6L * GiB, 22L * GiB, 8);
            histJson.AddSample(nowUnix, 60 * MiB, 24L * GiB, 6L * GiB, 22L * GiB, 11);
            histJson.AddMarker(nowUnix - 8000, "Too old");
            histJson.AddMarker(nowUnix - 30, "Clamp -> 2k");
            var reloaded = TextureCapHistory.FromJson(histJson.ToJson(), nowUnix);
            expect(reloaded.Count == 2 && reloaded.MarkerCount == 1,
                "442-hist: JSON round-trip keeps recent entries and drops >2h entries");
            expect(TextureCapHistory.FromJson("{corrupt", nowUnix).Count == 0,
                "442-hist: malformed JSON loads cleanly as empty");
        }

        // =========================================================================
        // 4. Per-bucket attribution sums to total & backward-compatible persistence
        // =========================================================================
        {
            const long MiB = 1024L * 1024L;

            expect(TextureCapRules.BucketFor(0, false, false) == CapBucket.None, "442-bucket: cap 0 -> None");
            expect(TextureCapRules.BucketFor(256, false, false) == CapBucket.Tier256, "442-bucket: 256 -> Tier256");
            expect(TextureCapRules.BucketFor(512, false, false) == CapBucket.Tier512, "442-bucket: 512 -> Tier512");
            expect(TextureCapRules.BucketFor(1024, false, false) == CapBucket.Tier1024, "442-bucket: 1024 -> Tier1024");
            expect(TextureCapRules.BucketFor(2048, false, false) == CapBucket.Tier2048, "442-bucket: 2048 -> Tier2048");
            expect(TextureCapRules.BucketFor(4096, false, true) == CapBucket.Clamp, "442-bucket: clamp 4k -> Clamp");
            expect(TextureCapRules.BucketFor(1024, false, true) == CapBucket.Clamp, "442-bucket: clamp 1k -> Clamp");
            expect(TextureCapRules.BucketFor(2048, true, false) == CapBucket.Eye, "442-bucket: eye 2048 -> Eye");

            var tracker = new TextureCapLiveTracker();
            var p1Buckets = default(BucketBreakdown)
                .Add(CapBucket.Tier256, 2 * MiB)
                .Add(CapBucket.Tier512, 3 * MiB)
                .Add(CapBucket.Tier1024, 7 * MiB);
            var p2Buckets = default(BucketBreakdown)
                .Add(CapBucket.Tier2048, 11 * MiB)
                .Add(CapBucket.Clamp, 19 * MiB)
                .Add(CapBucket.Eye, 5 * MiB);

            tracker.RecordApplied("p1", "One", 3, 15 * MiB, 3 * MiB, 12 * MiB, 0, p1Buckets);
            tracker.RecordApplied("p2", "Two", 3, 45 * MiB, 10 * MiB, 30 * MiB, 5 * MiB, p2Buckets);

            var hl = tracker.GetHeadline();
            long manualBucketSum =
                hl.Buckets.BytesFor(CapBucket.Tier256)
                + hl.Buckets.BytesFor(CapBucket.Tier512)
                + hl.Buckets.BytesFor(CapBucket.Tier1024)
                + hl.Buckets.BytesFor(CapBucket.Tier2048)
                + hl.Buckets.BytesFor(CapBucket.Clamp)
                + hl.Buckets.BytesFor(CapBucket.Eye);

            expect(manualBucketSum == hl.TotalSavedBytes && hl.Buckets.TotalSavedBytes == hl.TotalSavedBytes,
                "442-bucket: sum of all per-bucket savings equals headline TotalSavedBytes (47 MiB)");
            expect(hl.Buckets.TotalTextures == 6, "442-bucket: total bucket texture count matches swapped textures");

            // Backward compatibility: old 4-element decisions.json still loads and derives EffectiveBucket
            var legacyDecisionsJson = "{\"Signature\":\"v1|1|1|4096|2048|0|\",\"Decisions\":{\"uidA\":{\"HASH1\":[1024,0,0,0],\"HASH2\":[4096,0,1,0],\"HASH3\":[2048,1,0,2]}}}";
            var store = CapDecisionStore.FromJson(legacyDecisionsJson);
            var (decs, unseen) = store.Get("uidA", ["HASH1", "HASH2", "HASH3"]);
            expect(unseen == 0 && decs.Count == 3, "442-compat: legacy 4-element decisions.json loads");
            expect(decs["HASH1"].EffectiveBucket == CapBucket.Tier1024
                && decs["HASH2"].EffectiveBucket == CapBucket.Clamp
                && decs["HASH3"].EffectiveBucket == CapBucket.Eye,
                "442-compat: legacy decisions derive exact CapBucket");

            // Backward compatibility: existing savings.json loads unchanged
            var legacySavings = SavingsLedger.FromJson("{\"TotalGear\":6141802086,\"TotalBody\":123456}");
            expect(legacySavings.TotalGear == 6141802086L && legacySavings.TotalBody == 123456L,
                "442-compat: legacy savings.json loads existing gear/body lifetime totals");
        }

        // =========================================================================
        // 5. Structural wiring checks (window registration, slash subcommand, prune hooks, no per-player table in Settings)
        // =========================================================================
        {
            var pluginSrc = findSource(["PlayerSync", "Plugin.cs"]);
            var cmdSrc = findSource(["PlayerSync", "Services", "CommandManagerService.cs"]);
            var settingsSrc = findSource(["PlayerSync", "UI", "SettingsUi.TextureCap.cs"]);
            var statsUiSrc = findSource(["PlayerSync", "UI", "TextureCapStatsUi.cs"]);
            var handlerSrc = findSource(["PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs"]);
            var pairMgrSrc = findSource(["PlayerSync", "PlayerData", "Pairs", "Managers", "PairManager.cs"]);
            var svcSrc = findSource(["PlayerSync", "Services", "TextureCap", "TextureCapService.cs"]);

            expect(pluginSrc != null && cmdSrc != null && settingsSrc != null && statsUiSrc != null && handlerSrc != null && pairMgrSrc != null && svcSrc != null,
                "442-wiring: all source files found");

            if (pluginSrc != null && cmdSrc != null && settingsSrc != null && statsUiSrc != null && handlerSrc != null && pairMgrSrc != null && svcSrc != null)
            {
                var plugin = File.ReadAllText(pluginSrc);
                var cmd = File.ReadAllText(cmdSrc);
                var settings = File.ReadAllText(settingsSrc);
                var statsUi = File.ReadAllText(statsUiSrc);
                var handler = File.ReadAllText(handlerSrc);
                var pairMgr = File.ReadAllText(pairMgrSrc);
                var svc = File.ReadAllText(svcSrc);

                expect(plugin.Contains("AddScoped<WindowMediatorSubscriberBase, TextureCapStatsUi>()"),
                    "442-wiring: TextureCapStatsUi registered in Plugin.cs");
                expect(cmd.Contains("\"texcap\"") && cmd.Contains("typeof(TextureCapStatsUi)"),
                    "442-wiring: /sync|/psync texcap subcommand toggles TextureCapStatsUi");
                expect(!settings.Contains("##texcapstats") && settings.Contains("typeof(TextureCapStatsUi)") && settings.Contains("estimated texture memory"),
                    "442-wiring: SettingsUi.TextureCap moved per-player table out and opens TextureCapStatsUi");
                expect(statsUi.Contains("ImPlot.BeginPlot") && statsUi.Contains("PlotInfLines") && statsUi.Contains("Show recently left players"),
                    "442-wiring: TextureCapStatsUi uses ImPlot with settings-change markers and recent-players toggle");
                expect(handler.Contains("OnPairUnloaded(Pair.UserData.UID)") && handler.Contains("OnPairVisibilityChanged(Pair.UserData.UID, visible: false)"),
                    "442-wiring: PairDataApplicationHandler hooks Dispose and UpdateVisibility");
                expect(pairMgr.Contains("OnPairPaused(pair.UserData.UID)"),
                    "442-wiring: PairManager hooks pause transitions");
                expect(svc.Contains("Subscribe<PairOfflineMessage>") && svc.Contains("Subscribe<PauseMessage>")
                    && svc.Contains("Subscribe<ZoneSwitchStartMessage>") && svc.Contains("Subscribe<DisconnectedMessage>"),
                    "442-wiring: TextureCapService subscribes to offline, pause, zone switch, and disconnect");
            }
        }
    }
}
