using MareSynchronos.Services.Mediator;
using MareSynchronos.API.Data;
using MareSynchronos.Services;
using MareSynchronos.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace MareSynchronos.PlayerData.Pairs;

// 1.15.5.1217: force re-download, budget hold seeding. (1.15.5.1414: the missing-file auto retry is removed.)
public sealed partial class PairDataApplicationHandler
{
    private int _psyncApplyInFlight;

    /// <summary>After a budget/block release: keep the last data as pending so a later reapply can use it.</summary>
    public void PSyncSeedPendingData(CharacterData data)
    {
        lock (_cachedDataLock)
        {
            _pendingData ??= data;
        }
        PSyncNoteIncomingSounds(data);
    }

    public CharacterData? PSyncGetAnyData()
    {
        lock (_cachedDataLock)
        {
            return (_cachedData ?? _pendingData)?.DeepClone();
        }
    }

    /// <summary>Removes this pair's files from the PSync download cache (never Penumbra mod files) so the next apply downloads them fresh.</summary>
    public async Task<int> PSyncForceRedownloadAsync(IEnumerable<string>? onlyHashes = null, bool deleteFiles = true)
    {
        var hashes = onlyHashes?.Where(h => !string.IsNullOrWhiteSpace(h)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (hashes == null)
        {
            var data = PSyncGetAnyData();
            if (data == null) return 0;
            hashes = data.FileReplacements.SelectMany(k => k.Value).Select(r => r.Hash)
                .Where(h => !string.IsNullOrWhiteSpace(h)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var redirect in ActiveCompressionRedirects.Values) hashes.Add(redirect);
        }
        if (hashes.Count == 0) return 0;

        // Audit L1: never delete a file another visible pair is using right now; those are kept and simply re-used.
        int shared = 0;
        if (deleteFiles)
        {
            try
            {
                var others = PSyncCrowd.VisiblePairsProvider?.Invoke() ?? new List<Pair>();
                var inUse = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var other in others)
                {
                    if (ReferenceEquals(other, Pair) || string.Equals(other.UserData.UID, Pair.UserData.UID, StringComparison.Ordinal)) continue;
                    foreach (var h in other.PSyncGetFileHashes()) inUse.Add(h);
                }
                shared = hashes.RemoveWhere(inUse.Contains);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "PSync: could not check other pairs' files; keeping all shared candidates");
                return 0;
            }
            if (hashes.Count == 0)
            {
                Logger.LogInformation("PSync: all {n} file(s) of {pair} are shared with other visible pairs; nothing removed", shared, Pair.PairUIDName);
                return 0;
            }
        }

        // Audit L1c: cancel any apply in flight for this pair and wait (bounded) for its download task to stop
        // before deleting, so an apply never reads a file we are removing. The follow-up apply re-downloads.
        if (deleteFiles)
        {
            try { _dataApplicationCancellationTokenSource?.Cancel(); }
            catch (ObjectDisposedException) { }
            // L1d: wait (bounded) for the download task AND for any apply that is already past the download step.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            var dl = _pairDownloadTask;
            while (DateTime.UtcNow < deadline && ((dl != null && !dl.IsCompleted) || Volatile.Read(ref _psyncApplyInFlight) > 0))
                await Task.Delay(100).ConfigureAwait(false);
            if ((dl != null && !dl.IsCompleted) || Volatile.Read(ref _psyncApplyInFlight) > 0)
            {
                Logger.LogWarning("PSync: apply for {pair} still running after cancel; force re-download skipped, try again", Pair.PairUIDName);
                Mediator.Publish(new NotificationMessage("Force re-download skipped",
                    $"{Pair.UserData.AliasOrUID} is still loading. Nothing was removed; try Force Re-download again in a moment.",
                    MareSynchronos.MareConfiguration.Models.NotificationType.Warning));
                return 0;
            }
        }

        int removed = 0;
        var entries = await _fileDbManager.GetFirstFileCacheEntitiesByHashes(hashes, CancellationToken.None, validate: false, cacheResults: false).ConfigureAwait(false);
        foreach (var entry in entries.Values)
        {
            if (entry == null || !entry.IsCacheEntry) continue; // only our own cache, never Penumbra files
            try
            {
                if (deleteFiles && File.Exists(entry.ResolvedFilepath)) { File.Delete(entry.ResolvedFilepath); FilesDirtyTracker.BumpGlobal(); }
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "PSync: could not delete cache file for {hash}", entry.Hash);
            }
            // Audit L1: only forget the DB entry when the file is really gone (deleted now, or already missing).
            bool gone;
            try { gone = !File.Exists(entry.ResolvedFilepath); } catch { gone = false; }
            if (!gone)
            {
                Logger.LogDebug("PSync: cache file for {hash} is still there (in use?); keeping its entry", entry.Hash);
                continue;
            }
            if (await _fileDbManager.RemoveFileCacheEntity(entry).ConfigureAwait(false)) removed++;
        }
        Logger.LogInformation("PSync: removed {count} cache entr(ies) for {pair} for re-download ({shared} shared with other visible pairs kept)", removed, Pair.PairUIDName, shared);
        return removed;
    }

    /// <summary>
    /// "Missing files for" path. 1.15.5.1414: no automatic re-download or re-apply any more (it could reload a player
    /// over and over). Missing files are only logged; the normal download/apply path and the manual "Force Re-download"
    /// menu entry handle them.
    /// </summary>
    private void PSyncHandleMissing(string[] hashes, string why)
    {
        if (hashes.Length == 0) return;
        Logger.LogDebug("PSync: missing files for {pair} ({why}): {n} file(s), no automatic re-download", Pair.PairUIDName, why, hashes.Length);
    }
    // ---- 1.15.6.409 (PFAF-10): download gate and cache checks ----

    private bool PSyncDownloadInFlight => _pairDownloadTask is { IsCompleted: false };

    // 1.15.6.410 (409 L3): a redraw is held while a download for this player runs, but only for RedrawHoldGate.MaxHold.
    // 1.15.6.411 (410 L1): the timer is keyed by the running download task, guarded by a lock, and reset when an apply ends.
    private readonly RedrawHoldTracker _psyncRedrawHold = new();

    private bool PSyncRedrawHeldByDownload()
    {
        var now = DateTime.UtcNow;
        var download = _pairDownloadTask is { IsCompleted: false } running ? running : null;
        var hold = _psyncRedrawHold.ShouldHold(download, now);
        if (!hold && _psyncRedrawHold.TakeExpiredNotice())
        {
            Logger.LogWarning("PSync: redraw for {pair} was held for {s:0} s by a download that is still running; redrawing now", Pair.PairUIDName, _psyncRedrawHold.HeldFor(now).TotalSeconds);
        }
        return hold;
    }

    private readonly Lock _psyncHoldLock = new();
    private string? _psyncHoldDataHash;
    private int _psyncHoldCount;

    /// <summary>True when the apply should wait for missing files that could still arrive. Counts holds per data version.</summary>
    private bool PSyncShouldHoldIncompleteApply(CharacterData charaData, int stillFetchable)
    {
        var dataHash = charaData.DataHash.Value;
        lock (_psyncHoldLock)
        {
            if (!string.Equals(_psyncHoldDataHash, dataHash, StringComparison.Ordinal))
            {
                _psyncHoldDataHash = dataHash;
                _psyncHoldCount = 0;
            }
            if (!DownloadGate.ShouldHold(stillFetchable, _psyncHoldCount))
            {
                if (stillFetchable > 0)
                {
                    Logger.LogWarning("PSync: {pair} still has {n} missing file(s) after {holds} holds, applying what is there", Pair.PairUIDName, stillFetchable, _psyncHoldCount);
                }
                return false;
            }
            _psyncHoldCount++;
            return true;
        }
    }

    // Shared by all pairs: one cached file can be used by several players.
    private static readonly FileRetryBudget PSyncBrokenFileBudget = new(2);
    private const int PSyncMaxEvictionsPerApply = 20;

    // File state (path, length, write time) already hash-checked this session, so each file is read at most once.
    private static readonly ConcurrentDictionary<string, (long Length, long Ticks)> PSyncHashChecked = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> PSyncHashQueued = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim PSyncHashWorker = new(1, 1);

    /// <summary>
    /// 1.15.6.411 (410 L3): the SHA1 check of a cached file (up to 8 MB, once per file state) runs in the background, one file at a
    /// time, and never inside the apply. A file that no longer matches its hash is evicted there (retry budget as before), so the
    /// next apply downloads it again; the apply that queued the check does not wait for it.
    /// </summary>
    private void PSyncQueueHashCheck(MareSynchronos.FileCache.FileCacheEntity entry, FileInfo info)
    {
        if (info.Length > CacheTruncationCheck.MaxHashVerifyBytes) return;
        var state = (info.Length, info.LastWriteTimeUtc.Ticks);
        var path = entry.ResolvedFilepath;
        if (PSyncHashChecked.TryGetValue(path, out var seen) && seen == state) return;
        if (!PSyncHashQueued.TryAdd(path, 0)) return;
        var hash = entry.Hash;
        var pairName = Pair.PairUIDName;
        _ = Task.Run(async () =>
        {
            try
            {
                await PSyncHashWorker.WaitAsync().ConfigureAwait(false);
                try
                {
                    var now = new FileInfo(path);
                    if (!now.Exists || (now.Length, now.LastWriteTimeUtc.Ticks) != state) return; // replaced since: the next apply checks the new file
                    var computed = MareSynchronos.Utils.Crypto.GetFileHash(path);
                    PSyncHashChecked[path] = state; // match or not: a bad file is evicted (or kept at the retry cap) without being read again
                    if (string.Equals(computed, hash, StringComparison.OrdinalIgnoreCase)) return;
                    Logger.LogWarning("PSync: cached file {hash} (seen for {pair}) does not match its hash (got {got})", hash, pairName, computed);
                    if (!PSyncBrokenFileBudget.TryConsume(hash))
                    {
                        Logger.LogDebug("PSync: cached file {hash} looks broken again, retry cap reached, leaving it", hash);
                        return;
                    }
                    var again = new FileInfo(path);
                    if (!again.Exists || (again.Length, again.LastWriteTimeUtc.Ticks) != state) return; // changed while hashing
                    // 1.15.6.412 (411 LOW-2): delete first; the database entry goes only once the file is really gone, so a file that
                    // is in use keeps its entry (and the next apply tries again) instead of becoming an unknown file on disk.
                    try
                    {
                        File.Delete(path);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogDebug(ex, "PSync: could not delete mismatching cached file {hash}; keeping its entry", hash);
                        return;
                    }
                    await _fileDbManager.RemoveFileCacheEntity(entry, CancellationToken.None).ConfigureAwait(false);
                    PSyncRequestReapplyAfterEviction(hash);
                }
                finally
                {
                    PSyncHashWorker.Release();
                }
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "PSync: background hash check of cached file {hash} failed", hash);
            }
            finally
            {
                PSyncHashQueued.TryRemove(path, out _);
            }
        });
    }

    private int _psyncEvictReapplyPending;

    /// <summary>
    /// 1.15.6.412 (411 LOW-2): a file evicted by the background hash check is not fetched until something applies the pair again.
    /// One cached reapply is requested (a short delay lets several evictions of the same pair share it), so the file is downloaded now.
    /// </summary>
    private void PSyncRequestReapplyAfterEviction(string hash)
    {
        // 1.15.6.427 (426 audit M-1): mark the files dirty first, also when the pair is out of view, so the next light reapply is a full one.
        _psyncFilesTracker.MarkDirty();
        FilesDirtyTracker.BumpGlobal(); // a shared file may be used by other pairs too
        if (Interlocked.Exchange(ref _psyncEvictReapplyPending, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2000).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref _psyncEvictReapplyPending, 0);
            }
            if (!Pair.IsVisible) return;
            Logger.LogDebug("PSync: requesting one cached reapply for {pair} after evicting {hash}", Pair.UserData.AliasOrUID, hash);
            Mediator.Publish(new ReapplyCachedPairDataMessage(Pair, Force: true, Caller: "FileEviction"));
        });
    }

    private async Task PSyncEvictBrokenCacheFilesAsync(Guid applicationBase, CharacterData charaData, CancellationToken cancellationToken)
    {
        try
        {
            var hashes = charaData.FileReplacements.Values
                .SelectMany(list => list)
                .Where(r => string.IsNullOrEmpty(r.FileSwapPath) && !string.IsNullOrWhiteSpace(r.Hash))
                .Select(r => r.Hash)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (hashes.Count == 0) return;

            var entries = await _fileDbManager.GetFirstFileCacheEntitiesByHashes(hashes, cancellationToken).ConfigureAwait(false);
            var evicted = 0;
            foreach (var (hash, entry) in entries)
            {
                if (entry == null || entry.Store != MareSynchronos.FileCache.FileCacheStore.Cache) continue;
                var info = new FileInfo(entry.ResolvedFilepath);
                if (!info.Exists) continue;
                // 1.15.6.410 (409 L5): beyond empty / size changed, catch a file cut short (a texture whose last mip runs past the end).
                // 1.15.6.411 (410 L3): that structure check is remembered per file state (a file is opened once, not on every apply),
                // and the SHA1 check runs in the background (PSyncQueueHashCheck) instead of inside the apply.
                var broken = CacheFileCheck.LooksBroken(entry.Size, info.Length)
                    || await Task.Run(() => CacheTruncationCheck.LooksTruncatedMemoized(entry.ResolvedFilepath), cancellationToken).ConfigureAwait(false);
                if (!broken)
                {
                    PSyncQueueHashCheck(entry, info);
                    continue;
                }
                if (!PSyncBrokenFileBudget.TryConsume(hash))
                {
                    Logger.LogDebug("PSync: cached file {hash} for {pair} looks broken again, retry cap reached, leaving it", hash, Pair.PairUIDName);
                    continue;
                }

                Logger.LogWarning("[BASE-{appBase}] PSync: cached file {hash} for {pair} looks broken (size {actual}, expected {expected}), downloading it again ({n}/{cap})",
                    applicationBase, hash, Pair.PairUIDName, info.Length, entry.Size, PSyncBrokenFileBudget.Used(hash), PSyncBrokenFileBudget.Cap);
                // 1.15.6.412 (411 LOW-2): delete first, forget the database entry only after the delete succeeded.
                try
                {
                    File.Delete(entry.ResolvedFilepath);
                }
                catch (Exception ex)
                {
                    Logger.LogDebug(ex, "PSync: could not delete broken cached file {hash}; keeping its entry", hash);
                    continue;
                }
                await _fileDbManager.RemoveFileCacheEntity(entry, cancellationToken).ConfigureAwait(false);
                if (++evicted >= PSyncMaxEvictionsPerApply) break;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "PSync: cache check for {pair} failed, continuing", Pair.PairUIDName);
        }
    }
}
