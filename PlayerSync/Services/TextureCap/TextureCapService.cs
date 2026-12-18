using MareSynchronos.API.Data;
using MareSynchronos.MareConfiguration;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services.Mediator;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace MareSynchronos.Services.TextureCap;

/// <summary>
/// Fork (texture size cap). Hooks:
///  - <see cref="ApplyCaps"/> from the pair apply: swaps texture paths to shrunk copies that already exist and queues
///    the pair's file set for background work. Never blocks.
///  - 1.15.6.425: <see cref="WaitForFirstCapsAsync"/> before it: a pair's first apply (no decisions yet) waits up to
///    <see cref="FirstApplyGate.Wait"/> for its job, so it applies once with the smaller copies instead of full size now plus a
///    forced reapply (redraw, sounds restart) a few seconds later.
///  - <see cref="AdjustVramSize"/> from the VRAM estimate, so it counts shrunk sizes.
///  - 1.15.6.442: live present-player tracking with unload/visibility/pause/zone/disconnect pruning, GPU-size estimation from
///    .tex headers (cached per hash), per-bucket attribution, DXGI VRAM sampling and a 2-hour 10 s history ring buffer.
/// Work (classify by model size, mip-trim) runs on 1-2 dedicated BelowNormal threads, one pending job per pair.
/// </summary>
public sealed class TextureCapService : IHostedService, IMediatorSubscriber, IDisposable
{
    public static TextureCapService? Instance { get; private set; }

    private sealed record Job(string Uid, string Name, Dictionary<string, string> Map);

    private readonly ILogger<TextureCapService> _logger;
    private readonly PlayerPerformanceConfigService _perfConfig;
    private readonly MareMediator _mediator;
    private readonly IServiceProvider? _services;
    private readonly TextureSizeClassifier _classifier = new();
    private readonly BlockingCollection<Job> _queue = new(new ConcurrentQueue<Job>(), 512);
    private readonly ConcurrentDictionary<string, Job> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Dictionary<string, (int Cap, bool Eye, bool Clamp)>> _decisions = new(StringComparer.Ordinal); // uid -> hash -> cap
    // 1.15.6.421 (419 audit L-1): the caps each pair's last apply used (empty = full size), compared with what a finished job wants.
    private readonly ConcurrentDictionary<string, Dictionary<string, (int Cap, bool Eye, bool Clamp)>> _applied = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, long>> _swapped = new(StringComparer.Ordinal); // uid -> hash -> shrunk file size
    // 1.15.6.442: per-pair rule bucket attribution (uid -> hash -> CapBucket) and bounded per-hash GPU size cache.
    private readonly ConcurrentDictionary<string, Dictionary<string, CapBucket>> _buckets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _gpuSizeCache = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxGpuSizeCacheEntries = 50000;
    private readonly TextureCapLiveTracker _live = new();
    private readonly DxgiVramMonitor _vramMonitor;
    private readonly DebouncedSaveGate _historySaveGate = new(TimeSpan.FromMinutes(5), TimeSpan.Zero);
    private readonly HashSet<string> _reconcileUids = new(StringComparer.Ordinal);
    private TextureCapHistory _history = new();
    private Timer? _sampleTimer;
    private int _sampling;
    private int _diskUsageTick;
    private long _cachedDiskFiles;
    private long _cachedDiskBytes;
    // 1.15.6.442: last observed settings snapshot so NotifySettingsChanged() automatically labels graph markers.
    private (bool Enabled, int Scope, bool ClampOn, int ClampPx, int EyePx, int ExemptCount, string Sig)? _lastSettings;

    private readonly CancellationTokenSource _cts = new();
    private readonly List<Thread> _threads = new();
    private readonly FirstApplyGate _firstApply = new(); // 1.15.6.425
    // 1.15.6.426 (PFAF-26)
    private readonly ConcurrentDictionary<string, Dictionary<string, TexturePart>> _parts = new(StringComparer.Ordinal); // uid -> hash -> part
    private readonly ConcurrentDictionary<string, Dictionary<string, string>> _lastMaps = new(StringComparer.Ordinal); // uid -> last job's file set
    private readonly ConcurrentDictionary<string, Dictionary<string, string>> _enqueuedByWait = new(StringComparer.Ordinal); // uid -> map the first-apply wait queued
    private readonly ConcurrentDictionary<string, byte> _fromSettings = new(StringComparer.Ordinal); // uid -> next job result is a settings change
    private readonly object _readyLock = new();
    private readonly Dictionary<string, DateTime> _lastReady = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (bool Gear, bool Body, bool FromSettings)> _delayedReady = new(StringComparer.Ordinal);
    private readonly object _persistLock = new();
    private CapDecisionStore _store = new();
    private SavingsLedger _ledger = new();
    private Timer? _saveTimer;
    private const string DecisionsFile = "decisions.json";
    private const string SavingsFile = "savings.json";
    private const string HistoryFile = "savings-history.json";

    public DownscaledTextureCache Cache { get; }
    public MareMediator Mediator => _mediator;

    public TextureCapService(ILogger<TextureCapService> logger, MareConfigService config, PlayerPerformanceConfigService perfConfig, MareMediator mediator, IServiceProvider? services = null)
    {
        _logger = logger;
        _perfConfig = perfConfig;
        _mediator = mediator;
        _services = services;
        Cache = new DownscaledTextureCache(config);
        _vramMonitor = new DxgiVramMonitor(logger);
    }

    private static VierAIConfig Cfg => VierAIConfigStore.Current;

    /// <summary>1.15.6.416: the 4K clamp runs even when the size/cm tiers are off.</summary>
    private static bool IsActive => Cfg.TextureCapEnabled || Cfg.TextureCapClamp4K;

    public int QueueLength => _pending.Count;

    // 1.15.6.442: live present-only headline, snapshots, history ring, VRAM info, and off-thread cached disk usage.
    public LiveSavingsHeadline CurrentHeadline => _live.GetHeadline();
    public LiveSavingsSnapshot GetSnapshot(bool includeRecent) => _live.GetSnapshot(includeRecent);
    public long TotalSavedBytes => _live.GetHeadline().TotalSavedBytes;
    public (long Gear, long Body) CurrentSavedSplit
    {
        get
        {
            var h = _live.GetHeadline();
            return (h.GearSavedBytes, h.BodySavedBytes);
        }
    }
    /// <summary>1.15.6.426: running savings (each smaller copy counted once per session), this session and all sessions.</summary>
    public SavingsLedger Ledger => _ledger;
    public PairLiveStats? GetStats(string uid) => _live.GetPresent(uid);
    public TextureCapHistory History => _history;
    public VramSnapshot LastVram => _vramMonitor.LastSnapshot;
    public (int Files, long Bytes) CachedDiskUsage => ((int)Interlocked.Read(ref _cachedDiskFiles), Interlocked.Read(ref _cachedDiskBytes));

    public bool IsExempt(UserData user)
    {
        bool Match(IEnumerable<string> list) => list.Any(u => string.Equals(u, user.UID, StringComparison.Ordinal)
            || (!string.IsNullOrEmpty(user.Alias) && string.Equals(u, user.Alias, StringComparison.Ordinal)));
        return Match(_perfConfig.Current.UIDsToOverride) || Match(Cfg.TextureCapExemptUIDs);
    }

    private bool IsExemptUidOrName(string uid, string name)
    {
        bool Match(IEnumerable<string> list) => list.Any(u => string.Equals(u, uid, StringComparison.Ordinal)
            || (!string.IsNullOrEmpty(name) && string.Equals(u, name, StringComparison.Ordinal)));
        return Match(_perfConfig.Current.UIDsToOverride) || Match(Cfg.TextureCapExemptUIDs);
    }

    // 1.15.6.442: prune hooks called when pairs unload, leave view, pause, zone, or disconnect.
    public void OnPairUnloaded(string uid)
    {
        if (string.IsNullOrEmpty(uid)) return;
        _applied.TryRemove(uid, out _);
        _swapped.TryRemove(uid, out _);
        _live.MarkLeft(uid, "unloaded", canRestoreOnVisibility: false);
    }

    public void OnPairPaused(string uid)
    {
        if (string.IsNullOrEmpty(uid)) return;
        _applied.TryRemove(uid, out _);
        _swapped.TryRemove(uid, out _);
        _live.MarkLeft(uid, "paused", canRestoreOnVisibility: false);
    }

    public void OnPairVisibilityChanged(string uid, bool visible)
    {
        if (string.IsNullOrEmpty(uid)) return;
        if (!visible)
        {
            // Keep _applied intact: Penumbra temp collection stays assigned when a player merely walks out of range.
            _live.MarkLeft(uid, "left view", canRestoreOnVisibility: true);
            return;
        }
        if (IsActive && _applied.TryGetValue(uid, out var applied) && applied.Count > 0)
        {
            _live.RestoreOnVisibilityReturn(uid);
        }
    }

    public void OnZoneSwitch()
    {
        _live.MarkAllLeft("zone change", canRestoreOnVisibility: true);
    }

    public void OnDisconnected()
    {
        _applied.Clear();
        _swapped.Clear();
        _live.MarkAllLeft("disconnected", canRestoreOnVisibility: false);
    }

    /// <param name="commit">1.15.6.426: true when this apply sets the files mod; only then is what the pair uses recorded
    /// (before, an apply that did not touch the files mod still overwrote the record and hid a needed refresh).</param>
    public Dictionary<string, string> ApplyCaps(UserData user, Dictionary<string, string> moddedPaths, bool commit = true)
    {
        try
        {
            if (!IsActive || IsExempt(user))
            {
                if (commit)
                {
                    _swapped.TryRemove(user.UID, out _);
                    _applied.TryRemove(user.UID, out _);
                    _live.RemoveFromPresent(user.UID);
                }
                return moddedPaths;
            }

            // 1.15.6.426: a returning pair gets its persisted decisions (no wait, smaller copies on the first apply).
            SeedFromStore(user.UID, moddedPaths);
            // 1.15.6.426: the first-apply wait already queued (and finished) this exact file set; don't queue it twice.
            if (!(_enqueuedByWait.TryRemove(user.UID, out var waited) && SameMap(waited, moddedPaths)))
                Enqueue(user.UID, user.AliasOrUID, moddedPaths);

            _decisions.TryGetValue(user.UID, out var decisions);
            _parts.TryGetValue(user.UID, out var parts);
            _buckets.TryGetValue(user.UID, out var bucketsMap);
            var result = new Dictionary<string, string>(moddedPaths, StringComparer.Ordinal);
            var swapped = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var applied = new Dictionary<string, (int Cap, bool Eye, bool Clamp)>(StringComparer.OrdinalIgnoreCase);
            long originalGpu = 0, shrunkGpu = 0, gearSaved = 0, bodySaved = 0;
            BucketBreakdown bucketBreakdown = default;
            if (decisions != null && decisions.Count > 0)
            {
                foreach (var (gamePath, file) in moddedPaths)
                {
                    if (!gamePath.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)) continue;
                    var hash = TextureSizeClassifier.HashOf(file);
                    if (hash == null || !decisions.TryGetValue(hash, out var choice) || choice.Cap <= 0) continue;
                    if (!Cache.TryGet(hash, choice.Cap, out var smallPath, out var smallSize, choice.Eye, choice.Clamp)) continue;
                    result[gamePath] = smallPath;
                    if (swapped.TryAdd(hash, smallSize))
                    {
                        applied[hash] = choice;
                        // 1.15.6.442: estimate GPU texture memory from the 80-byte .tex headers (cached per hash), falling back to file size.
                        var copyKey = DownscaledTextureCache.Key(hash, choice.Cap, choice.Eye, choice.Clamp);
                        long fullEst = GetEstimatedGpuBytes(hash, file);
                        long smallEst = GetEstimatedGpuBytes(copyKey, smallPath, smallSize);
                        if (fullEst < smallEst) fullEst = smallEst;
                        long saved = Math.Max(0, fullEst - smallEst);
                        originalGpu += fullEst;
                        shrunkGpu += smallEst;
                        var part = parts != null && parts.TryGetValue(hash, out var p) ? p : TexturePart.Gear;
                        if (part == TexturePart.Body) bodySaved += saved; else gearSaved += saved;
                        var bucket = bucketsMap != null && bucketsMap.TryGetValue(hash, out var b) && b != CapBucket.None
                            ? b
                            : TextureCapRules.BucketFor(choice.Cap, choice.Eye, choice.Clamp);
                        bucketBreakdown = bucketBreakdown.Add(bucket, saved);
                        if (commit) _ledger.Add(Path.GetFileName(smallPath), part, fullEst, smallEst);
                    }
                }
            }

            if (!commit) return result;
            // 1.15.6.426: what this apply really uses (copies that exist), compared with what a finished job wants.
            _applied[user.UID] = applied;
            _swapped[user.UID] = swapped;
            _live.RecordApplied(user.UID, user.AliasOrUID, swapped.Count, originalGpu, shrunkGpu, gearSaved, bodySaved, bucketBreakdown);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Texture cap: apply hook failed, using full-size textures");
            return moddedPaths;
        }
    }

    /// <summary>1.15.6.425: hold a pair's first apply (no cap decisions yet) until its cap job has finished, at most
    /// <see cref="FirstApplyGate.Wait"/>. True when the job finished in time (the apply then uses its caps and the job sends no
    /// reapply). Returns at once when there is nothing to wait for.</summary>
    public async Task<bool> WaitForFirstCapsAsync(UserData user, Dictionary<string, string> moddedPaths, bool updatesModdedPaths, CancellationToken ct)
    {
        try
        {
            // 1.15.6.426: wait only for textures never decided before (persisted decisions cover the rest), and not when the
            // queue is already deep (424/425 audit L-2: the wait would time out and hold an apply slot).
            var unseen = IsActive && !IsExempt(user) ? SeedFromStore(user.UID, moddedPaths) : 0;
            if (!TextureCapRules.ShouldHoldFirst(IsActive, IsExempt(user), updatesModdedPaths, unseen, QueueLength)) return false;
            var wait = _firstApply.WaitAsync(user.UID, FirstApplyGate.Wait, ct); // register before the job can finish
            _enqueuedByWait[user.UID] = new Dictionary<string, string>(moddedPaths, StringComparer.Ordinal);
            Enqueue(user.UID, user.AliasOrUID, moddedPaths);
            var done = await wait.ConfigureAwait(false);
            if (done) _logger.LogDebug("Texture cap: first apply waited for its caps ({n} new texture(s); one apply, no second refresh)", unseen);
            else _logger.LogDebug("Texture cap: first apply did not get its caps within {s} s; applying full size", FirstApplyGate.Wait.TotalSeconds);
            return done;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Texture cap: first-apply wait failed");
            return false;
        }
    }

    /// <summary>VRAM estimate: the shrunk size when this pair is using a shrunk copy of the texture.</summary>
    public long AdjustVramSize(UserData user, string hash, long size)
    {
        if (!IsActive) return size;
        return _swapped.TryGetValue(user.UID, out var map) && map.TryGetValue(hash, out var small) && small > 0 && small < size ? small : size;
    }

    // 1.15.6.442: per-hash cached GPU memory estimate from the 80-byte .tex header, falling back to file length.
    private long GetEstimatedGpuBytes(string cacheKey, string filePath, long fallbackFileSize = -1)
    {
        if (_gpuSizeCache.TryGetValue(cacheKey, out var cached)) return cached;
        if (TexGpuSizeEstimator.TryEstimateFromFile(filePath, out var gpuBytes) && gpuBytes > 0)
        {
            if (_gpuSizeCache.Count >= MaxGpuSizeCacheEntries) _gpuSizeCache.Clear();
            _gpuSizeCache[cacheKey] = gpuBytes;
            return gpuBytes;
        }
        if (fallbackFileSize >= 0) return fallbackFileSize;
        try
        {
            var fi = new FileInfo(filePath);
            return fi.Exists ? Math.Max(0, fi.Length) : 0;
        }
        catch
        {
            return 0;
        }
    }

    private void Enqueue(string uid, string name, Dictionary<string, string> map)
    {
        if (!map.Keys.Any(k => k.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))) return;
        var job = new Job(uid, name, new Dictionary<string, string>(map, StringComparer.Ordinal));
        _lastMaps[uid] = job.Map; // 1.15.6.426: queued again on a settings change
        if (_pending.TryAdd(uid, job))
        {
            if (!_queue.TryAdd(job)) _pending.TryRemove(uid, out _);
        }
        else
        {
            _pending[uid] = job; // newer file set replaces the waiting one
        }
    }

    public void ClearAll()
    {
        // 1.15.6.427 (426 audit M-1): the downscaled copies the temp mods point to are removed; no light reapply until a full apply.
        MareSynchronos.PlayerData.Pairs.FilesDirtyTracker.BumpGlobal();
        _decisions.Clear();
        _parts.Clear();
        _buckets.Clear();
        _swapped.Clear();
        _applied.Clear();
        _gpuSizeCache.Clear();
        _live.ClearAll();
        _firstApply.Clear();
        _enqueuedByWait.Clear();
        Cache.Clear();
        Interlocked.Exchange(ref _cachedDiskFiles, 0);
        Interlocked.Exchange(ref _cachedDiskBytes, 0);
        _store.Clear();
        SaveState();
        MareSynchronos.PlayerData.Pairs.FilesDirtyTracker.BumpGlobal();
    }

    /// <summary>
    /// 1.15.6.419 (416 audit I-2): drop the last cap snapshot so the next apply uses the new settings immediately
    /// (turning the clamp or a tier off no longer needs a second apply). Visible pairs that had copies are asked to reapply once.
    /// Shrunk files on disk are kept; they are reused if the same cap comes back.
    /// 1.15.6.421 (419 audit L-1): that first apply uses full size; the job it queues compares its caps with what was applied
    /// (TextureCapTiers.NeedsReapply), so a second apply follows even when every copy was already on disk.
    /// </summary>
    /// <summary>
    /// 1.15.6.426 (PFAF-26): no full-size apply in between and no redraw. Each known pair's last file set is queued again; when
    /// its job finds different caps, the visible pair gets one in-place texture refresh (FromSettings: body textures follow on
    /// their next natural load). With the cap switched off entirely, pairs that use copies are refreshed back to full size.
    /// 1.15.6.442: also records a settings-change marker on the savings graph, prunes newly-exempt or disabled live stats,
    /// and updates the headline immediately when disabled.
    /// </summary>
    public void NotifySettingsChanged()
    {
        var label = DetectSettingsMarkerLabel();
        _history.AddMarker(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), label);
        _historySaveGate.MarkDirty();

        var uids = _decisions.Keys.Concat(_swapped.Keys).Concat(_lastMaps.Keys).Distinct(StringComparer.Ordinal).ToList();
        _decisions.Clear();
        _parts.Clear();
        _buckets.Clear();
        _swapped.Clear();
        _enqueuedByWait.Clear();
        _store.UseSignature(CurrentSignature());

        if (!IsActive)
        {
            _live.ClearPresent();
            RecordImmediateSample();
        }
        else
        {
            // 1.15.6.442: prune any present player who is now exempt and trigger refresh for them.
            var snap = _live.GetSnapshot(includeRecent: false);
            foreach (var p in snap.Present)
            {
                if (IsExemptUidOrName(p.Uid, p.Name))
                {
                    _live.RemoveFromPresent(p.Uid);
                    if (_applied.TryGetValue(p.Uid, out var used) && used.Count > 0)
                        PublishReady(p.Uid, gear: true, body: true, fromSettings: true);
                }
            }
        }

        foreach (var uid in uids)
        {
            if (!IsActive)
            {
                if (_applied.TryGetValue(uid, out var used) && used.Count > 0)
                    PublishReady(uid, gear: true, body: true, fromSettings: true);
                continue;
            }
            if (_lastMaps.TryGetValue(uid, out var map))
            {
                _fromSettings[uid] = 0;
                Enqueue(uid, _live.GetPresent(uid)?.Name ?? uid, map);
            }
        }
    }

    private string DetectSettingsMarkerLabel()
    {
        var c = Cfg;
        var sig = CurrentSignature();
        var cur = (c.TextureCapEnabled, TextureCapRules.NormalizeScope(c.TextureCapScope), c.TextureCapClamp4K, TextureCapTiers.NormalizeClampPx(c.TextureCapClampPx), c.TextureCapEyeFloorPx, c.TextureCapExemptUIDs.Count, sig);
        var prev = _lastSettings;
        _lastSettings = cur;

        if (prev.HasValue)
        {
            var p = prev.Value;
            if (p.Enabled != cur.TextureCapEnabled) return cur.TextureCapEnabled ? "Size cap ON" : "Size cap OFF";
            if (p.Scope != cur.Item2) return $"Scope: {TextureCapRules.ScopeLabels[cur.Item2]}";
            if (p.ClampOn != cur.TextureCapClamp4K) return cur.TextureCapClamp4K ? $"Clamp {TextureCapTiers.ClampLabel(cur.Item4)} ON" : "Clamp OFF";
            if (p.ClampPx != cur.Item4) return $"Clamp -> {TextureCapTiers.ClampLabel(cur.Item4)}";
            if (p.EyePx != cur.TextureCapEyeFloorPx) return $"Eye max -> {cur.TextureCapEyeFloorPx}px";
            if (p.ExemptCount != cur.Item6) return "Exempt list";
            if (!string.Equals(p.Sig, cur.sig, StringComparison.Ordinal)) return "Tier sizes updated";
        }

        if (!cur.TextureCapEnabled && !cur.TextureCapClamp4K) return "Cap OFF";
        var scope = cur.Item2 == TextureCapRules.ScopeGearAndBodies ? "Gear+Body" : "Gear";
        var clamp = cur.TextureCapClamp4K ? $"Clamp {TextureCapTiers.ClampLabel(cur.Item4)}" : "No clamp";
        return cur.TextureCapEnabled ? $"{scope}, {clamp}" : $"{scope}, {clamp} only";
    }

    private static string CurrentSignature()
    {
        var c = Cfg;
        return TextureCapRules.ConfigSignature(c.TextureCapEnabled, c.TextureCapClamp4K, c.TextureCapClampPx, c.TextureCapEyeFloorPx, c.TextureCapScope, c.TextureCapTierList());
    }

    private static bool SameMap(Dictionary<string, string> a, Dictionary<string, string> b)
        => a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && string.Equals(v, kv.Value, StringComparison.Ordinal));

    /// <summary>1.15.6.426: put the persisted decisions of this pair's textures in memory when it has none yet. Returns how many of
    /// its textures were never decided (0 when it already has decisions in memory).</summary>
    private int SeedFromStore(string uid, Dictionary<string, string> moddedPaths)
    {
        var hashes = moddedPaths.Where(kv => kv.Key.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
            .Select(kv => TextureSizeClassifier.HashOf(kv.Value)).Where(h => h != null).Select(h => h!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (hashes.Count == 0) return 0;
        if (_decisions.TryGetValue(uid, out var have) && have.Count > 0) return hashes.Count(h => !have.ContainsKey(h));
        _store.UseSignature(CurrentSignature());
        var (stored, unseen) = _store.Get(uid, hashes);
        if (stored.Count > 0)
        {
            _decisions[uid] = stored.ToDictionary(kv => kv.Key, kv => (kv.Value.Cap, kv.Value.Eye, kv.Value.Clamp), StringComparer.OrdinalIgnoreCase);
            _parts[uid] = stored.ToDictionary(kv => kv.Key, kv => kv.Value.Part, StringComparer.OrdinalIgnoreCase);
            _buckets[uid] = stored.ToDictionary(kv => kv.Key, kv => kv.Value.EffectiveBucket, StringComparer.OrdinalIgnoreCase);
            _logger.LogDebug("Texture cap: seeded {n} remembered decision(s), {u} new texture(s)", stored.Count, unseen);
        }
        return unseen;
    }

    /// <summary>1.15.6.426: at most one cap-ready per pair per 10 s; later ones fold into one at the end of the window.</summary>
    private void PublishReady(string uid, bool gear, bool body, bool fromSettings)
    {
        TimeSpan delay;
        lock (_readyLock)
        {
            var now = DateTime.UtcNow;
            DateTime? last = _lastReady.TryGetValue(uid, out var l) ? l : null;
            var pending = _delayedReady.TryGetValue(uid, out var waiting);
            var (action, wait) = TextureCapRules.Coalesce(last, now, TextureCapRules.CoalesceWindow, pending);
            if (action == CoalesceAction.Fire)
            {
                _lastReady[uid] = now;
                _mediator.Publish(new TextureCapReadyMessage(uid, gear, body, fromSettings));
                return;
            }
            if (action == CoalesceAction.Drop)
            {
                // folded into the waiting one; a settings flag stays only when every folded message was a settings change
                _delayedReady[uid] = TextureCapRules.FoldReady(waiting, gear, body, fromSettings);
                return;
            }
            _delayedReady[uid] = (gear, body, fromSettings);
            delay = wait;
        }
        _logger.LogDebug("Texture cap: caps changed again within {s} s; one refresh at the end of the window", TextureCapRules.CoalesceWindow.TotalSeconds);
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(delay, _cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            (bool Gear, bool Body, bool FromSettings) merged;
            lock (_readyLock)
            {
                if (!_delayedReady.Remove(uid, out merged)) return;
                _lastReady[uid] = DateTime.UtcNow;
            }
            _mediator.Publish(new TextureCapReadyMessage(uid, merged.Gear, merged.Body, merged.FromSettings));
        });
    }

    /// <summary>1.15.6.426: write the decision store and the savings totals (atomic replace) when they changed.</summary>
    private void SaveState()
    {
        lock (_persistLock)
        {
            try
            {
                Directory.CreateDirectory(Cache.Folder);
                if (_store.Dirty) WriteAtomic(Path.Combine(Cache.Folder, DecisionsFile), _store.ToJson());
                if (_ledger.Dirty) WriteAtomic(Path.Combine(Cache.Folder, SavingsFile), _ledger.ToJson());
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Texture cap: could not save the decision store / savings");
            }
        }
    }

    /// <summary>1.15.6.442: throttled atomic persistence of the 2-hour savings history ring buffer (off framework thread).</summary>
    private void SaveHistory(bool force)
    {
        if (!_historySaveGate.ShouldSave(force)) return;
        lock (_persistLock)
        {
            if (!_historySaveGate.ShouldSave(force)) return;
            try
            {
                Directory.CreateDirectory(Cache.Folder);
                WriteAtomic(Path.Combine(Cache.Folder, HistoryFile), _history.ToJson());
                _historySaveGate.MarkSaved();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Texture cap: could not save savings history");
            }
        }
    }

    private static void WriteAtomic(string path, string content)
    {
        var temp = path + ".new";
        try
        {
            File.WriteAllText(temp, content);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort */ }
            throw;
        }
    }

    private static string? ReadIfExists(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; } catch { return null; }
    }

    public void ResetSavingsTotals()
    {
        _ledger.ResetTotals();
        SaveState();
    }

    // 1.15.6.442: 10-second background sampler (reconciles visible pairs, queries DXGI usage once, appends to preallocated ring).
    private void SampleOnce()
    {
        if (_cts.IsCancellationRequested) return;
        if (Interlocked.Exchange(ref _sampling, 1) != 0) return;
        try
        {
            ReconcileVisiblePairs();
            var vram = _vramMonitor.Sample();
            var headline = _live.GetHeadline();
            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _history.AddSample(
                nowUnix,
                headline.TotalSavedBytes,
                vram.HasTotal ? vram.TotalDedicatedBytes : 0,
                vram.HasUsage ? vram.LocalUsageBytes : -1,
                vram.HasUsage ? vram.LocalBudgetBytes : -1,
                headline.PresentPlayers);
            _historySaveGate.MarkDirty();
            SaveHistory(force: false);

            // Refresh cached disk usage every 3rd sample (~30 s) off the framework thread so UI never scans directories.
            if (_diskUsageTick++ % 3 == 0)
            {
                var (files, bytes) = Cache.DiskUsage();
                Interlocked.Exchange(ref _cachedDiskFiles, files);
                Interlocked.Exchange(ref _cachedDiskBytes, bytes);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Texture cap: periodic sample failed");
        }
        finally
        {
            Interlocked.Exchange(ref _sampling, 0);
        }
    }

    private void RecordImmediateSample()
    {
        try
        {
            var vram = _vramMonitor.LastSnapshot;
            var headline = _live.GetHeadline();
            _history.AddSample(
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                headline.TotalSavedBytes,
                vram.HasTotal ? vram.TotalDedicatedBytes : 0,
                vram.HasUsage ? vram.LocalUsageBytes : -1,
                vram.HasUsage ? vram.LocalBudgetBytes : -1,
                headline.PresentPlayers);
            _historySaveGate.MarkDirty();
        }
        catch
        {
            // best effort
        }
    }

    private void ReconcileVisiblePairs()
    {
        if (_services?.GetService(typeof(PairManager)) is not PairManager pairManager) return;
        if (_live.PresentCount == 0) return;
        try
        {
            _reconcileUids.Clear();
            foreach (var p in pairManager.GetVisiblePairs())
            {
                if (!p.IsPaused)
                    _reconcileUids.Add(p.UserData.UID);
            }
            _live.ReconcilePresent(_reconcileUids);
        }
        catch
        {
            // best effort safety net
        }
    }

    private void WorkerLoop()
    {
        try
        {
            foreach (var queued in _queue.GetConsumingEnumerable(_cts.Token))
            {
                if (!_pending.TryRemove(queued.Uid, out var job)) job = queued;
                if (!IsActive) continue;
                try
                {
                    Process(job, _cts.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Texture cap: background job failed");
                    _firstApply.Complete(job.Uid); // 1.15.6.425: a waiting first apply goes ahead (full size) instead of timing out
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
    }

    private void Process(Job job, CancellationToken ct)
    {
        var decisions = _classifier.Classify(job.Map, Cfg, ct);
        var caps = new Dictionary<string, (int Cap, bool Eye, bool Clamp)>(StringComparer.OrdinalIgnoreCase);
        var parts = new Dictionary<string, TexturePart>(StringComparer.OrdinalIgnoreCase);
        var buckets = new Dictionary<string, CapBucket>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in decisions)
        {
            caps[d.Hash] = (d.Cap, d.Eye, d.Clamp);
            parts[d.Hash] = parts.TryGetValue(d.Hash, out var had) ? TextureCapRules.Combine(had, d.Part) : d.Part;
            buckets[d.Hash] = d.Bucket != CapBucket.None ? d.Bucket : TextureCapRules.BucketFor(d.Cap, d.Eye, d.Clamp);
        }
        foreach (var d in decisions.Where(d => d.Cap > 0).DistinctBy(d => d.Hash, StringComparer.OrdinalIgnoreCase))
        {
            // 1.15.6.410: a texture already within its cap is left alone (never enlarged, no copy made).
            if (TexMipTrimmer.TryReadHeader(d.FilePath, out var header)
                && !TextureCapTiers.NeedsReduction(header.Width, header.Height, d.Cap))
            {
                caps[d.Hash] = (0, d.Eye, d.Clamp);
                buckets[d.Hash] = CapBucket.None;
            }
        }
        // Publish snapshots so ApplyCaps never reads a dictionary that is still being mutated.
        _decisions[job.Uid] = new Dictionary<string, (int Cap, bool Eye, bool Clamp)>(caps, StringComparer.OrdinalIgnoreCase);
        _parts[job.Uid] = parts;
        _buckets[job.Uid] = buckets;

        int made = 0, capped = 0;
        foreach (var d in decisions.Where(d => d.Cap > 0).DistinctBy(d => d.Hash, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (!caps.TryGetValue(d.Hash, out var choice) || choice.Cap <= 0) continue;
            var cap = choice.Cap;
            var eye = choice.Eye;
            var clamp = choice.Clamp;
            // 1706: Capped counts only textures that really have a smaller copy (already cached or made now).
            if (Cache.TryGet(d.Hash, cap, out var existingPath, out var existingSize, eye, clamp))
            {
                // 1.15.6.442: warm per-hash GPU size cache off the apply path.
                _ = GetEstimatedGpuBytes(d.Hash, d.FilePath);
                _ = GetEstimatedGpuBytes(DownscaledTextureCache.Key(d.Hash, cap, eye, clamp), existingPath, existingSize);
                capped++;
                continue;
            }
            if (Cache.HasFailed(d.Hash, cap, eye, clamp)) continue;
            if (!File.Exists(d.FilePath)) continue;
            var dest = Cache.PathFor(d.Hash, cap, eye, clamp);
            if (TexMipTrimmer.TryTrim(d.FilePath, cap, dest, out var before, out var w, out var h, out var reason))
            {
                var destLen = new FileInfo(dest).Length;
                Cache.Record(d.Hash, cap, destLen, eye, clamp);
                _ = GetEstimatedGpuBytes(d.Hash, d.FilePath);
                _ = GetEstimatedGpuBytes(DownscaledTextureCache.Key(d.Hash, cap, eye, clamp), dest, destLen);
                made++;
                capped++;
                _logger.LogDebug("Texture cap: {hash} {ow}x{oh} -> {w}x{h} (model {m:0.000} m, eye {eye})", d.Hash, before.Width, before.Height, w, h, d.LargestModelMetres, d.Eye);
            }
            else
            {
                Cache.MarkFailed(d.Hash, cap, reason, eye, clamp);
                _logger.LogDebug("Texture cap: skipped {hash}: {reason}", d.Hash, reason);
            }
        }

        // 1.15.6.442: update classification counts only if the pair is present (never resurrects departed players).
        _live.RecordClassified(job.Uid, job.Name, decisions.Count, capped);

        // 1.15.6.426: remember the decisions for the next session; a returning pair is applied capped at once.
        _store.UseSignature(CurrentSignature());
        _store.Put(job.Uid, caps.ToDictionary(
            kv => kv.Key,
            kv => new StoredDecision(kv.Value.Cap, kv.Value.Eye, kv.Value.Clamp, parts.GetValueOrDefault(kv.Key), buckets.GetValueOrDefault(kv.Key)),
            StringComparer.OrdinalIgnoreCase));
        // What the pair can use now: caps with a copy on disk (a failed copy is not "wanted", so it never asks for a refresh).
        var wanted = caps.Where(kv => kv.Value.Cap > 0 && Cache.TryGet(kv.Key, kv.Value.Cap, out _, out _, kv.Value.Eye, kv.Value.Clamp))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        var fromSettings = _fromSettings.TryRemove(job.Uid, out _);
        // 1.15.6.421 (419 audit L-1): reapply when copies were made or when the wanted caps differ from the caps the last apply
        // used (tightened, loosened or removed), so a settings change takes effect even when every copy is already on disk.
        // 1.15.6.425: a first apply is waiting for this job: it applies the caps now (copies made above included), so no reapply.
        if (_firstApply.Complete(job.Uid))
        {
            _logger.LogDebug("Texture cap: caps ready for the waiting first apply ({made} made); no reapply", made);
            return;
        }
        _applied.TryGetValue(job.Uid, out var applied);
        if (TextureCapTiers.NeedsReapply(applied, wanted, made))
        {
            var changed = TextureCapRules.ChangedHashes(applied, wanted);
            var (gear, body) = TextureCapRules.PartsOf(changed, parts);
            if (!gear && !body) return; // copies made for textures the pair already uses at that cap: nothing to refresh
            _logger.LogInformation("Texture cap: caps changed ({n} texture(s), gear {gear}, body {body}, {made} copies made{settings})",
                changed.Count, gear, body, made, fromSettings ? ", settings change" : string.Empty);
            PublishReady(job.Uid, gear, body, fromSettings);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Instance = this;
        // 1.15.6.426: remembered decisions and the savings totals (beside the copies, never in the main file cache).
        _store = CapDecisionStore.FromJson(ReadIfExists(Path.Combine(Cache.Folder, DecisionsFile)));
        _ledger = SavingsLedger.FromJson(ReadIfExists(Path.Combine(Cache.Folder, SavingsFile)));
        // 1.15.6.442: load persisted 2-hour savings history ring (entries older than 2 h are dropped on load).
        _history = TextureCapHistory.FromJson(ReadIfExists(Path.Combine(Cache.Folder, HistoryFile)), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var cInit = Cfg;
        _lastSettings = (cInit.TextureCapEnabled, TextureCapRules.NormalizeScope(cInit.TextureCapScope), cInit.TextureCapClamp4K, TextureCapTiers.NormalizeClampPx(cInit.TextureCapClampPx), cInit.TextureCapEyeFloorPx, cInit.TextureCapExemptUIDs.Count, CurrentSignature());

        // 1.15.6.442: subscribe to pair lifecycle / zone / disconnect events to prune live stats immediately.
        _mediator.Subscribe<PairOfflineMessage>(this, msg => OnPairUnloaded(msg.Pair.UserData.UID));
        _mediator.Subscribe<PauseMessage>(this, msg => OnPairPaused(msg.UserData.UID));
        _mediator.Subscribe<ZoneSwitchStartMessage>(this, _ => OnZoneSwitch());
        _mediator.Subscribe<DisconnectedMessage>(this, _ => OnDisconnected());
        _mediator.Subscribe<DalamudLogoutMessage>(this, _ => OnDisconnected());

        _saveTimer = new Timer(_ => SaveState(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        _sampleTimer = new Timer(_ => SampleOnce(), null, TimeSpan.FromSeconds(2), TextureCapHistory.SampleInterval);
        // 1.15.6.421 (419 audit L-3): bound the downscaled folder before any pair is applied (no copy is in use yet).
        var evicted = Cache.EvictAtStartup(DateTime.UtcNow);
        if (evicted > 0) _logger.LogInformation("Texture cap: deleted {n} old smaller texture copies at startup", evicted);
        var count = Math.Clamp(Cfg.TextureCapWorkerThreads, 1, 2);
        for (var i = 0; i < count; i++)
        {
            var t = new Thread(WorkerLoop) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = $"PSync texture cap {i}" };
            _threads.Add(t);
            t.Start();
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (Instance == this) Instance = null;
        _mediator.UnsubscribeAll(this);
        _sampleTimer?.Dispose();
        _sampleTimer = null;
        _saveTimer?.Dispose();
        _saveTimer = null;
        SaveState();
        SaveHistory(force: true);
        _cts.Cancel();
        _queue.CompleteAdding();
        _firstApply.Clear();
        _vramMonitor.Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (Instance == this) Instance = null;
        try { _mediator.UnsubscribeAll(this); } catch { /* disposed */ }
        try { _sampleTimer?.Dispose(); } catch { /* disposed */ }
        try { _saveTimer?.Dispose(); } catch { /* disposed */ }
        try { SaveHistory(force: true); } catch { /* best effort */ }
        try { _cts.Cancel(); } catch { /* disposed */ }
        foreach (var t in _threads) t.Join(1000);
        _vramMonitor.Dispose();
        _cts.Dispose();
        _queue.Dispose();
    }
}
