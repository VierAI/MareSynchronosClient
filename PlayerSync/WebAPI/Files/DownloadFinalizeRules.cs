namespace MareSynchronos.WebAPI.Files;

/// <summary>
/// 1.15.6.434: how many files can unpack and be written at once, and when the transfer UI should say "Finalizing"
/// instead of a full X/X MB bar that looks stuck.
/// </summary>
public static class DownloadFinalizeRules
{
    public const int WineConcurrency = 1;
    public const int LowCoreConcurrency = 3;
    public const int LowCoreAtMost = 4;
    public const int MaxPcConcurrency = 16;

    /// <summary>1.15.6.440: cache-write workers on a PC (tunable, clamped to 6..8). Wine/Mac keeps the single disk thread.</summary>
    public const int MinPcWriteWorkers = 6;
    public const int MaxPcWriteWorkers = 8;
    public const int PcWriteWorkers = 6;

    /// <summary>1.15.6.437: decompressed bytes that may wait for (or be in) a cache write before unpacking pauses.</summary>
    public const long MaxPendingWriteBytes = 384L * 1024 * 1024;

    /// <summary>1.15.6.440: fallback ByteBudget reservation (8 MiB) when a file's expected decompressed size is unknown.</summary>
    public const long DefaultEstimatedWriteBytes = 8L * 1024 * 1024;

    /// <summary>1.15.6.440: how many threads write finalized files to the cache. 1 = the existing single disk thread (Wine/Mac); PC clamped to 6..8.</summary>
    public static int WriteWorkers(bool isWine) => WriteWorkers(isWine, PcWriteWorkers);

    /// <summary>1.15.6.440: overload accepting a requested PC worker count (clamped to MinPcWriteWorkers..MaxPcWriteWorkers; Wine/Mac always 1).</summary>
    public static int WriteWorkers(bool isWine, int requestedPcWorkers)
        => isWine ? 1 : Math.Clamp(requestedPcWorkers, MinPcWriteWorkers, MaxPcWriteWorkers);

    /// <summary>1.15.6.437: the finalize gate is released before the cache write on PC. Wine/Mac holds it through the paced write.</summary>
    public static bool ReleaseGateBeforeWrite(bool isWine) => !isWine;

    /// <summary>Wine/Mac stays at 1. PCs with 4 or fewer cores stay at 3. Otherwise (cores - 2), clamped to 6..16.</summary>
    public static int Concurrency(bool isWine, int processorCount)
    {
        if (isWine) return WineConcurrency;
        if (processorCount <= LowCoreAtMost) return LowCoreConcurrency;
        return Math.Clamp(processorCount - 2, 6, MaxPcConcurrency);
    }

    /// <summary>True when bytes are already in and work remains only in the unpack/write step (or the batch is waiting for those writes to finish).</summary>
    public static bool ShowFinalizing(int downloading, int decompressing, int finalized, int totalFiles, long transferredBytes, long totalBytes)
    {
        if (downloading > 0) return false;
        if (decompressing > 0) return true;
        if (totalFiles > 0 && finalized < totalFiles && totalBytes > 0 && transferredBytes >= totalBytes) return true;
        return false;
    }

    /// <summary>Overlay and transfer-window label. <paramref name="doneFiles"/> is how many files have finished unpacking.</summary>
    public static string Label(bool finalizing, int doneFiles, int totalFiles, string bytesText)
    {
        if (!finalizing) return bytesText;
        if (totalFiles > 0) return $"Finalizing {Math.Min(doneFiles, totalFiles)}/{totalFiles}";
        return "Finalizing";
    }
}
