using System.Collections.Concurrent;

namespace MareSynchronos.WebAPI.Files;

/// <summary>
/// 1.15.6.427 (PFAF-28): the transfer overlay once showed "+1 waiting" for a long time with nothing downloading. Pure rules (tested)
/// for dropping rows that can't ever finish, and the text that names the waiting batches.
/// </summary>
public static class DownloadRowRules
{
    /// <summary>A row with no bytes and no running work for this long is looked at for removal.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(120);

    /// <summary>
    /// True when a batch row is a ghost: older than <see cref="StaleAfter"/>, no transfer running, no bytes moved, and either nothing left
    /// in its status list, or (every file only waiting for a slot and) the slot queue knows nothing about the player. A row that has files
    /// waiting on the server queue, or in the slot queue, is real and stays.
    /// </summary>
    public static bool IsStale(long ageMs, bool active, long transferredBytes, int fileCount, bool anyStatusBeyondSlotWait, bool hasPair, int queueWaiting, int queueRunning)
    {
        if (ageMs < (long)StaleAfter.TotalMilliseconds || active || transferredBytes > 0) return false;
        if (fileCount == 0) return true;
        if (anyStatusBeyondSlotWait) return false;
        return !hasPair || (queueWaiting == 0 && queueRunning == 0);
    }

    /// <summary>1.15.6.428: INF logs name a pair by alias or UID, or the batch type when there is no pair. Never a character name.</summary>
    public static string LogWho(string? aliasOrUid, string? displayType) =>
        !string.IsNullOrWhiteSpace(aliasOrUid) ? aliasOrUid : (string.IsNullOrWhiteSpace(displayType) ? "batch" : displayType);

    /// <summary>True when a finished batch should be logged at Information (non-empty). Empty batches stay at Debug.</summary>
    public static bool LogEndAtInfo(int fileCount) => fileCount > 0;

    /// <summary>"+N waiting", with the first few batch names when known: "+3 waiting (Anna, Bo, Cy +1 more)".</summary>
    public static string WaitingSummary(int waiting, IReadOnlyList<string> names, int maxNames = 3, int maxNameLength = 16)
    {
        var text = $"+{waiting} waiting";
        var shown = names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Length > maxNameLength ? n[..maxNameLength] : n).Take(maxNames).ToList();
        if (shown.Count == 0) return text;
        var more = names.Count - shown.Count;
        return text + " (" + string.Join(", ", shown) + (more > 0 ? $" +{more} more" : string.Empty) + ")";
    }
}

/// <summary>
/// 1.15.6.427 (PFAF-28): the batches that announced a start and have not announced their end. When the download manager is disposed
/// (reconnect, server change) the ones still here are drained, so each gets its finished message and no row stays on screen.
/// </summary>
public sealed class BatchLedger<T> where T : notnull
{
    private readonly ConcurrentDictionary<T, byte> _open = new();

    public int Count => _open.Count;

    public void Begin(T batch) => _open[batch] = 0;

    public bool End(T batch) => _open.TryRemove(batch, out _);

    /// <summary>Removes and returns every batch still open.</summary>
    public IReadOnlyList<T> Drain()
    {
        var all = new List<T>();
        foreach (var key in _open.Keys.ToList())
            if (_open.TryRemove(key, out _)) all.Add(key);
        return all;
    }
}
