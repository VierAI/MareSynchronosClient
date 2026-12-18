using Dalamud.Plugin.Services;
using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.FileCache;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Configurations;
using MareSynchronos.PlayerData.Factories;
using MareSynchronos.PlayerData.Handlers;
using MareSynchronos.Services;
using MareSynchronos.Services.Events;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Utils;
using MareSynchronos.WebAPI.Files;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using PlayerSync.FileCache;
using PlayerSync.Validation;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;

namespace MareSynchronos.PlayerData.Pairs;

public sealed partial class PairDataApplicationHandler : DisposableMediatorSubscriberBase
{
    private int _drawTimeouts;
    // 1225: every draw timeout in a row, backoff window or not; at DrawParkAfterTimeouts the pair is parked.
    private int _drawTimeoutStreak;
    private const int DrawParkAfterTimeouts = 10;
    private DateTime _drawBackoffUntil = DateTime.MinValue;
    private sealed record DataApplication
    {
        public required Guid ApplicationBase;
        public required CharacterData CharacterData;
        public CharacterData? ReceivedData; // fork: unfiltered copy, kept as the 'last received' data
        public required long Sequence;
        public bool ForceApplyCustomization = false;
        public PSyncReapplyMode PSyncMode = PSyncReapplyMode.None; // 1.15.6.426: what the cached reapply asked for
        public bool PSyncCollectionOurs = false;                      // 1.15.6.426: still drawn with the temp collection (light check)
        public bool PSyncFilesIntact = false;                         // 1.15.6.427 (M-1): no missing/dirty files, applied paths exist (light check)
        public FilesDirtyTracker.Snapshot PSyncFilesSnap;             // 1.15.6.427 (M-1): dirty counters taken before this apply
        public bool PSyncLight = false;                               // 1.15.6.426: light reapply (no mods, no redraw)
        public bool PSyncCapRefreshOnly = false;                      // 1.15.6.426: texture cap refresh (files mod + meta re-send only)
        public SoundOnlyVerifier.PendingFallback? PSyncSoundOnlyFallback = null; // 1.15.6.443: pending sound-only fallback redraw
        public bool PSyncCancelledFallback = false;                   // 1.15.6.443: fallback cancelled by a late matching .scd load
        public bool PSyncSoundOnlyRemovalOnly = false;                // 1.15.6.443: pure sender-driven mid-loop sound removal (leave emote alone)
        public Dictionary<ObjectKind, HashSet<PlayerChanges>> CharacterDataToUpdate = [];
        public bool UpdateManip => CharacterDataToUpdate.Values.Any(v => v.Any(p => p == PlayerChanges.ModManip));
        public bool UpdateModdedPaths => CharacterDataToUpdate.Values.Any(v => v.Any(p => p == PlayerChanges.ModFiles));
    }

    private static readonly PriorityWorkGate _dataApplicationGate = PriorityWorkGate.Apply; // fork: tier-ordered when full
    private static readonly IImmutableList<string> FileExtensionsToValidate = [".avfx", ".tmb", ".mdl", ".pap"]; // 1415: + .mdl; 1700: + .pap (upstream)
    private static readonly ConcurrentDictionary<string, byte> _filesThatHaveBeenVerifiedGood = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> _filesThatHaveBeenVerifiedBad = new(StringComparer.OrdinalIgnoreCase);
    // 1225 (audit 8): the verified-file sets are only a shortcut; past this size they start over (files are just checked again).
    private const int MaxVerifiedEntries = 100000;
    // 1.15.5.1415: persisted bad hashes (PSyncFileSafetyStore) are seeded here at startup; the settings button clears them.
    public static void ForkSeedVerifiedBad(IEnumerable<string> hashes)
    {
        foreach (var hash in hashes) _filesThatHaveBeenVerifiedBad.TryAdd(hash, 0);
    }
    /// <summary>1.15.6.215: one blocked file expired or was unblocked in Settings; it is checked again on its next apply.</summary>
    public static void ForkRemoveVerifiedBad(string hash)
    {
        _filesThatHaveBeenVerifiedBad.TryRemove(hash, out _);
        _filesThatHaveBeenVerifiedGood.TryRemove(hash, out _);
    }
    public static void ForkClearVerifiedBad()
    {
        _filesThatHaveBeenVerifiedBad.Clear();
        _filesThatHaveBeenVerifiedGood.Clear();
    }
    private static void ForkTrimVerified(ConcurrentDictionary<string, byte> set)
    {
        if (set.Count >= MaxVerifiedEntries) set.Clear();
    }
    private static readonly Dictionary<PlayerChanges, AddonPlugin> _playerChangesToAddonPlugin = new()
            {
                { PlayerChanges.Honorific, AddonPlugin.Honorific },
                { PlayerChanges.Heels, AddonPlugin.Heels },
                { PlayerChanges.Moodles, AddonPlugin.Moodles },
                { PlayerChanges.Loci, AddonPlugin.Loci },
                { PlayerChanges.PetNames, AddonPlugin.PetNames }
            };
    private static int _pendingDataIpcCounts = 0;

    private readonly DalamudUtilService _dalamudUtil;
    private readonly FileDownloadManager _downloadManager;
    private readonly FileCacheManager _fileDbManager;
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly IpcManager _ipcManager;
    private readonly PlayerPerformanceService _playerPerformanceService;
    private readonly PluginWarningNotificationService _pluginWarningNotificationManager;
    private readonly PlayerPerformanceConfigService _performanceConfig;
    private readonly MareConfigService _configService;
    private readonly ZoneSyncConfigService _zoneSyncConfig;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly IDataManager _dataManager;

    private readonly ICompressedAlternateManager _compressedAlternateManager;
    private readonly Dictionary<ObjectKind, Guid?> _customizeIds = [];
    private readonly Dictionary<ObjectKind, bool> _lociRegistrations = [];
    private readonly object _cachedDataLock = new();
    private readonly object _dataApplicationRunningLock = new();
    // https://learn.microsoft.com/en-us/dotnet/api/system.collections.concurrent.concurrentdictionary-2.-ctor?view=net-10.0#system-collections-concurrent-concurrentdictionary-2-ctor(system-collections-generic-ienumerable((system-collections-generic-keyvaluepair((-0-1))))-system-collections-generic-iequalitycomparer((-0)))
    private readonly ConcurrentDictionary<ObjectKind, ConcurrentDictionary<PlayerChanges, double>> _frameworkTimings = 
        new(Enum.GetValues<ObjectKind>().Select(kind => 
        new KeyValuePair<ObjectKind, ConcurrentDictionary<PlayerChanges, double>>(kind,new ConcurrentDictionary<PlayerChanges, double>(Enum.GetValues<PlayerChanges>().Select(change => 
        new KeyValuePair<PlayerChanges, double>(change, 0d))))));

    private GameObjectHandler? _charaHandler;
    private CharacterData? _cachedData = null;
    /// <summary>1.15.6.204: .scd game paths in the last received (unfiltered) data.</summary>
    public IReadOnlySet<string>? PSyncReceivedScdPaths { get; private set; }
    // 1.15.6.424: the .scd paths of the data being applied, taken as soon as it arrives (before any download starts), for the
    // "Prioritize players playing a whitelisted sound" option.
    private readonly MareSynchronos.WebAPI.Files.WhitelistedSoundPriority _psyncWhitelistedSound = new();
    /// <summary>1.15.6.425: this download hash is one of the pair's sound files (last received data).</summary>
    public bool PSyncIsSoundFile(string hash) => _psyncWhitelistedSound.IsSoundFile(hash);
    public bool PSyncHasWhitelistedSound => _psyncWhitelistedSound.Has(NoiseFilter.WhitelistSignature(), NoiseFilter.IsWhitelisted);

    private void PSyncNoteIncomingSounds(CharacterData? data)
    {
        var paths = data == null ? null : MareSynchronos.WebAPI.Files.WhitelistedSoundPriority.ScdPathsOf(data.FileReplacements.Values.SelectMany(l => l).Select(r => (IEnumerable<string>?)r.GamePaths));
        // 1.15.6.425 (424 audit L-2): the sound files' hashes, so only those get the top tier.
        var soundHashes = data == null ? null : MareSynchronos.WebAPI.Files.WhitelistedSoundPriority.ScdHashesOf(data.FileReplacements.Values.SelectMany(l => l).Select(r => ((IEnumerable<string>?)r.GamePaths, (string?)r.Hash)));
        var hitChanged = _psyncWhitelistedSound.Set(paths, NoiseFilter.WhitelistSignature(), NoiseFilter.IsWhitelisted, soundHashes);
        PSyncDiagWhitelistedScdPresence(paths != null && PSyncHasWhitelistedSound, paths?.Count ?? -1);
        if (!hitChanged) return;
        var on = MareSynchronos.Services.VierAIConfigStore.Current.NoisesPrioritizeWhitelistedSound;
        Logger.LogInformation("Priority: {pair} {state} a whitelisted sound in their data (Prioritize players playing a whitelisted sound is {option}){effect}",
            Pair.UserData.AliasOrUID, paths != null && PSyncHasWhitelistedSound ? "now has" : "no longer has", on ? "on" : "off",
            on ? ": re-evaluating download tiers" : string.Empty);
        if (on) MareSynchronos.WebAPI.Files.DownloadPriorityQueue.Instance?.Retier("a whitelisted sound appearing or leaving in a player's data");
        if (on) MareSynchronos.Services.PSyncCrowd.RequestBudgetEvaluation();
    }
    private CharacterData? _pendingData = null;
    private Guid? _penumbraCollection;
    private CancellationTokenSource? _dataApplicationCancellationTokenSource = new();
    private bool _forceApplyMods = false;
    private int _redrawOnNextApplication;
    private int _isRedrawVanillaRunning = 0;
    private bool _isVanillaEnforced;
    private bool _isLocked = false;
    private long _currentVersion = -1;
    private long _pendingVersion = -1;
    private bool _isPairValid = false;
    private Guid? _runningApplicationId = null;
    private bool _initialized;

    public PairDataApplicationHandler(ILogger<PairDataApplicationHandler> logger, Pair pair,
        GameObjectHandlerFactory gameObjectHandlerFactory,
        IpcManager ipcManager, FileDownloadManager transferManager,
        PluginWarningNotificationService pluginWarningNotificationManager,
        DalamudUtilService dalamudUtil, IHostApplicationLifetime lifetime,
        FileCacheManager fileDbManager, MareMediator mediator,
        PlayerPerformanceService playerPerformanceService,
        ICompressedAlternateManager compressedAlternateManager,
        MareConfigService configService,
        PlayerPerformanceConfigService performanceConfig,
        ZoneSyncConfigService zoneSyncConfig,
        IDataManager dataManager
        ) : base(logger, mediator)
    {
        Pair = pair;
        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        _ipcManager = ipcManager;
        _downloadManager = transferManager;
        _pluginWarningNotificationManager = pluginWarningNotificationManager;
        _dalamudUtil = dalamudUtil;
        _lifetime = lifetime;
        _fileDbManager = fileDbManager;
        _playerPerformanceService = playerPerformanceService;
        _compressedAlternateManager = compressedAlternateManager;
        _performanceConfig = performanceConfig;
        _dataManager = dataManager;
        _configService = configService;
        _zoneSyncConfig = zoneSyncConfig;
        _isVanillaEnforced = IsVanillaEnforced();
        PSyncInitAutoHeal(); // 1.15.6.215

        Mediator.Subscribe<PenumbraInitializedMessage>(this, (_) =>
        {
            ForkForgetDrawApplied(); // 1225: new temporary collection, so the next re-apply must run in full
            _penumbraCollection = _ipcManager.Penumbra.CreateTemporaryCollectionAsync(logger, Pair.UserData.UID).ConfigureAwait(false).GetAwaiter().GetResult();
            if (!pair.IsVisible && _charaHandler != null)
            {
                _charaHandler = null;
            }
        });

        // 1225: after a cutscene or GPose the next forced re-apply always runs in full.
        Mediator.Subscribe<CutsceneEndMessage>(this, (_) => ForkForgetDrawApplied());
        Mediator.Subscribe<GposeEndMessage>(this, (_) => ForkForgetDrawApplied());

        Mediator.Subscribe<ClassJobChangedMessage>(this, (msg) =>
        {
            if (msg.GameObjectHandler == _charaHandler)
            {
                PSyncSupersedeSoundOnlyFallback();
                Interlocked.Exchange(ref _redrawOnNextApplication, 1);
            }
        });

        Mediator.Subscribe<PlayerIdleEndMessage>(this, _ =>
        {
            if (!Pair.IsVisible)
            {
                Logger.LogTrace("Removing deferred pair data for {uid} after IDLE has become ACTIVE.", Pair.UserData.UID);
                SetPairCharacterData(null);
            }
        });

        Mediator.Subscribe<PlayerDrawEndMessage>(this, (msg) =>
        {
            if (msg.PlayerName == Pair.PlayerName && _isVanillaEnforced)
            {
                CheckForVanillaLoadingOfPair();
            }
        });

        LastAppliedDataBytes = -1;
    }

    public bool HasCachedData
    {
        get
        {
            lock (_cachedDataLock)
            {
                return _cachedData != null || _pendingData != null;
            }
        }
    }
    public bool HasDataApplicationTaskRunning
    {
        get
        {
            lock (_dataApplicationRunningLock)
            {
                return _runningApplicationId != null;
            }
        }
    }
    // Maps from hash in the last applied data to compressed hash
    public ConcurrentDictionary<string, string> ActiveCompressionRedirects { get; private set; } = new ConcurrentDictionary<string, string>();
    public IReadOnlyDictionary<ObjectKind, ConcurrentDictionary<PlayerChanges, double>> DataApplicationTiming => _frameworkTimings;
    public ConcurrentDictionary<string, string> MissingFiles { get; private set; } = new ConcurrentDictionary<string, string>();
    public long LastAppliedDataBytes { get; private set; }
    // 1.15.5.1703: what the last mod-file apply handed to Penumbra (game path -> cache file or swap game path), for the sync info dump.
    public IReadOnlyDictionary<string, string>? PSyncLastAppliedModPaths { get; private set; }
    public IReadOnlySet<string>? PSyncLastAppliedSwapPaths { get; private set; }
    public DateTimeOffset? PSyncLastAppliedModPathsAt { get; private set; }
    public long PendingDataSequenceNumber => Volatile.Read(ref _pendingVersion);
    public DateTimeOffset? LastDataApplicationTime { get; private set; } = DateTimeOffset.MinValue;
    private Pair Pair { get; set; }
    private string PlayerName => Pair.PlayerName ?? string.Empty;
    private Task? _pairDownloadTask;

    public override string ToString()
    {
        return Pair == null ? base.ToString() ?? string.Empty : Pair.UserData.AliasOrUID + ":" + PlayerName + ":" + (Pair.IsVisible ? "HasChar" : "NoChar");
    }

    public async Task Initialize(GameObjectHandler charaHandler)
    {
        _charaHandler = charaHandler;
        await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            _penumbraCollection ??= _ipcManager.Penumbra.CreateTemporaryCollectionOnFramework(Logger, Pair.UserData.UID);
            // Fork crash guard: read the draw state fresh in this tick instead of the cached ModelReady flag, so the
            // collection is never swapped while the character is mid-draw. Not ready: the data application assigns it later.
            _dalamudUtil.TryActOnFramework(Pair.ContendId, (chara, address) =>
            {
                var drawState = _dalamudUtil.GetCharacterDrawStateFromFramework(address, requireRenderable: true);
                if (drawState.State == DrawState.Ready)
                {
                    _ipcManager.Penumbra.AssignTemporaryCollection(Logger, _penumbraCollection.Value, chara.ObjectIndex);
                }
                else
                {
                    Logger.LogDebug("Skipping initial collection assign for {this}, draw state {condition}", this, drawState.Condition);
                }
            }, out _);
        }).ConfigureAwait(false);
        if (_initialized)
        {
            return;
        }
        _initialized = true;
        Mediator.Subscribe<HonorificReadyMessage>(this, (__) =>
        {
            if (string.IsNullOrEmpty(_cachedData?.HonorificData))
            {
                return;
            }

            Logger.LogTrace("Reapplying Honorific data for {this}", this);
            string honorificData = string.IsNullOrEmpty(_cachedData.HonorificData) ? string.Empty : Encoding.UTF8.GetString(Convert.FromBase64String(_cachedData.HonorificData));
            _dalamudUtil.RunOnFrameworkThread(() =>
            {
                _dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(Pair.ContendId, out _, out var index);
                _ipcManager.Honorific.SetTitleOnFramework(index, honorificData);
            }).GetAwaiter().GetResult();
        });

        Mediator.Subscribe<PetNamesReadyMessage>(this, (__) =>
        {
            if (string.IsNullOrEmpty(_cachedData?.PetNamesData))
            {
                return;
            }

            Logger.LogTrace("Reapplying Pet Names data for {this}", this);
            _dalamudUtil.RunOnFrameworkThread(() =>
            {
                _dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(Pair.ContendId, out _, out var index);
                _ipcManager.PetNames.SetPlayerDataOnFramework(index, _cachedData.PetNamesData);
            }).GetAwaiter().GetResult();
        });

        Mediator.Subscribe<LociReadyMessage>(this, (__) =>
        {
            if (_cachedData == null)
            {
                return;
            }
            if (!_cachedData.LociData.TryGetValue(ObjectKind.Player, out var data) || string.IsNullOrEmpty(data))
            {
                return;
            }

            Logger.LogTrace("Reapplying Loci data for {this}", this);

            _dalamudUtil.RunOnFrameworkThread(() =>
            {
                _dalamudUtil.TryActOnFramework(Pair.ContendId, (chara, address) =>
                {
                    bool registered = _ipcManager.Loci.RegisterActorOnFramework(address);
                    _lociRegistrations[ObjectKind.Player] = registered;
                    if (registered)
                    {
                        _ipcManager.Loci.SetActorManagerOnFramework(address, data);
                    }
                }, out _);
            }).GetAwaiter().GetResult();
        });
    }

    // When a pair enters or exits the ObjectTable frame-to-frame, we treat that has "visible" vs not
    // If they are mid data application then become no longer visible, we need to stop processing their data
    // It is very important to keep and honor the CTokens throughout the pipeline
    public void UpdateVisibility(bool visible)
    {
        // 1225: a visibility change unparks a pair that kept timing out on its draw wait.
        if (_drawTimeoutStreak != 0 && visible != _isPairValid)
        {
            if (_drawTimeoutStreak >= DrawParkAfterTimeouts)
                Logger.LogDebug("Pair {pair} visibility changed, unparked from draw timeouts", Pair.PairUIDName);
            _drawTimeoutStreak = 0;
        }

        if (!visible)
        {
            ForkResetDebounce();
            PSyncSupersedeSoundOnlyFallback();
            if (_isPairValid)
            {
                _isPairValid = false;
                var cts = Interlocked.Exchange(ref _dataApplicationCancellationTokenSource, null);
                if (cts != null)
                {
                    try
                    {
                        // We need to wait for the cancelled tasks to resolve before disposing of the CT
                        // We really want to preserve a predictable state for a pair at all times
                        _ = cts.CancelAsync().ContinueWith((_) => cts.Dispose(), TaskScheduler.Default);
                    }
                    catch (ObjectDisposedException)
                    {
                        //
                    }
                }
            }

            // 1.15.6.442: player left view; prune from live texture-cap savings (kept in recent for visibility return).
            MareSynchronos.Services.TextureCap.TextureCapService.Instance?.OnPairVisibilityChanged(Pair.UserData.UID, visible: false);
            return;
        }

        // 1.15.6.442: player returned into view; restore live texture-cap stats if a light reapply keeps their capped temp mod.
        MareSynchronos.Services.TextureCap.TextureCapService.Instance?.OnPairVisibilityChanged(Pair.UserData.UID, visible: true);

        if (visible && !_isPairValid)
        {
            _isPairValid = true;

            // It is questionable how much of this is needed vs letter Glam/Pen handle it with cached player state
            // This at least validates any file issues, but realistically this should be reviewed in depth
            if (HasCachedData)
            {
                Logger.LogDebug("Pair {pair} has cached data {data}", Pair.PairUIDName, HasCachedData);
                // this is OK because it is not a SameThreadMessage
                // 1.15.6.426 (PFAF-26): light (no mods, no redraw when nothing changed) and coalesced over 2.5 s against flaps.
                PSyncRequestVisibilityReapply();
            }
        }
    }

    public async Task<Dictionary<ObjectKind, List<FileReplacementData>>?> TryGetMissingFileReplacementData()
    {
        var cachedData = GetCopyOfPairCharacterData();
        if (cachedData == null)
        {
            return null;
        }

        Dictionary<ObjectKind, List<FileReplacementData>> returnData = [];

        HashSet<string> hashes = cachedData.FileReplacements.Values
            .SelectMany(f => f)
            .Where(f => string.IsNullOrWhiteSpace(f.FileSwapPath) && !string.IsNullOrWhiteSpace(f.Hash))
            .Select(f => f.Hash)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (hashes.Count == 0)
        {
            return returnData;
        }

        var fileCachesByHash = await _fileDbManager.GetFirstFileCacheEntitiesByHashes(hashes, CancellationToken.None).ConfigureAwait(false);

        foreach (var fileReplacements in cachedData.FileReplacements)
        {
            List<FileReplacementData>? missingFiles = null;

            foreach (var fileReplacement in fileReplacements.Value)
            {
                if (!string.IsNullOrWhiteSpace(fileReplacement.FileSwapPath) || string.IsNullOrWhiteSpace(fileReplacement.Hash))
                {
                    continue;
                }

                if (fileCachesByHash.TryGetValue(fileReplacement.Hash, out var fileCache) && fileCache != null)
                {
                    continue;
                }

                missingFiles ??= [];
                missingFiles.Add(fileReplacement);
            }

            if (missingFiles != null)
            {
                returnData[fileReplacements.Key] = missingFiles;
            }
        }

        return returnData;
    }

    public bool TryStartDataApplication(Guid appId, bool overwriteRunningApplication = false)
    {
        lock (_dataApplicationRunningLock)
        {
            if (_runningApplicationId != null && !overwriteRunningApplication)
            {
                Logger.LogTrace("Tried to start data application but cannot! Running: {id} Called: {cid} Overwrite: {overwrite}",
                    _runningApplicationId, appId, overwriteRunningApplication);

                return false;
            }

            Logger.LogTrace("Start for data application Id: {id} Overwrite: {overwrite}", appId, overwriteRunningApplication);
            _runningApplicationId = appId;

            return true;
        }
    }

    public void EndDataApplcation(Guid appId)
    {
        var runQueued = false;
        var queuedByUser = false;
        var queuedForce = false;
        var queuedLight = false;
        var queuedCapRefresh = false;
        lock (_dataApplicationRunningLock)
        {
            if (_runningApplicationId == appId)
            {
                Logger.LogTrace("End for data application {id}", appId);
                _runningApplicationId = null;
                // 1.15.6.423: a reapply that was refused while this one ran (unmute during the mute redraw) runs now, once.
                // 1.15.6.440 (B1): preserve Light and CapRefresh flags across the queued reapply (Full wins over Light).
                runQueued = _psyncReapplyAfterCurrent.TryTake(out queuedByUser, out queuedForce, out queuedLight, out queuedCapRefresh);
            }
            else
            {
                Logger.LogTrace("End for data application called for a different application id! Running: {id} Called: {cid}", _runningApplicationId, appId);
            }
        }
        if (runQueued) PSyncRunQueuedReapply(queuedByUser, queuedForce, queuedLight, queuedCapRefresh);
    }

    // 1.15.6.423: see ReapplyAfterCurrent
    private readonly ReapplyAfterCurrent _psyncReapplyAfterCurrent = new();

    /// <summary>
    /// 1.15.6.423: when an application is running, remember a forced cached reapply for when it ends and return true.
    /// Returns false when nothing is running (the caller starts the reapply itself). <paramref name="byUser"/> null means
    /// "by user if a user reapply (unmute, Reapply Last Data) is waiting".
    /// 1.15.6.440 (B1): preserves Light and CapRefresh flags (Full wins over Light).
    /// </summary>
    public bool PSyncQueueReapplyIfBusy(bool? byUser = null, bool force = true, bool light = false, bool capRefresh = false)
    {
        if (_psyncDisposed) return false;
        var user = byUser ?? Volatile.Read(ref _forkUserReapplyPending) == 1;
        lock (_dataApplicationRunningLock)
        {
            if (_runningApplicationId == null) return false;
            _psyncReapplyAfterCurrent.Queue(user, force, light, capRefresh);
            Logger.LogDebug("Reapply for {pair} queued until the running application {id} ends (by user: {user}, light: {light})", Pair.PairUIDName, _runningApplicationId, user, light);
        }
        return true;
    }

    private void PSyncRunQueuedReapply(bool byUser, bool force, bool light, bool capRefresh)
    {
        if (_psyncDisposed) return;
        Logger.LogDebug("Running the reapply queued for {pair} (by user: {user}, forced: {force}, light: {light})", Pair.PairUIDName, byUser, force, light);
        // the finished application may have taken the user flags (debounce bypass, full emote restart); set them again
        if (byUser) ForkBypassDebounceOnce();
        Mediator.Publish(new ReapplyCachedPairDataMessage(Pair, Force: force, Caller: byUser ? "QueuedUserReapply" : "QueuedReapply", Light: light, CapRefresh: capRefresh));
    }

    public Dictionary<PlayerChanges, bool> GetPairPlayerChanges()
    {
        var cachedData = _cachedData;

        return new Dictionary<PlayerChanges, bool>
        {
            [PlayerChanges.ModFiles] = cachedData?.FileReplacements.GetValueOrDefault(ObjectKind.Player)?.Count > 0,
            [PlayerChanges.Glamourer] = !string.IsNullOrWhiteSpace(cachedData?.GlamourerData.GetValueOrDefault(ObjectKind.Player)),
            [PlayerChanges.Customize] = !string.IsNullOrWhiteSpace(cachedData?.CustomizePlusData.GetValueOrDefault(ObjectKind.Player)),
            [PlayerChanges.Loci] = !string.IsNullOrWhiteSpace(cachedData?.LociData.GetValueOrDefault(ObjectKind.Player)),
            [PlayerChanges.Heels] = !string.IsNullOrWhiteSpace(cachedData?.HeelsData),
            [PlayerChanges.Honorific] = !string.IsNullOrWhiteSpace(cachedData?.HonorificData),
            [PlayerChanges.Moodles] = !string.IsNullOrWhiteSpace(cachedData?.MoodlesData),
            [PlayerChanges.PetNames] = !string.IsNullOrWhiteSpace(cachedData?.PetNamesData)
        };
    }

    internal void SetUploading(bool isUploading = true)
    {
        Logger.LogTrace("Setting {this} uploading {uploading}", this, isUploading);
        if (_charaHandler != null)
        {
            Mediator.Publish(new PlayerUploadingMessage(_charaHandler, isUploading));
        }
    }

    public CharacterData? GetCopyOfPairCharacterData()
    {
        lock (_cachedDataLock)
        {
            return _cachedData?.DeepClone();
        }
    }

    // 1.15.5.1226: data hash of the cached data without a deep copy per read. The hash is worked out once per data change
    // (same value as GetCopyOfPairCharacterData()?.DataHash.Value) and reused until the cached data is replaced or changed.
    private CharacterData? _psyncHashSource;
    private string? _psyncHashValue;

    public string? PSyncGetCachedDataHash()
    {
        lock (_cachedDataLock)
        {
            var data = _cachedData;
            if (data == null) return null;
            if (_psyncHashValue != null && ReferenceEquals(_psyncHashSource, data)) return _psyncHashValue;
            var hash = data.DeepClone().DataHash.Value;
            _psyncHashSource = data;
            _psyncHashValue = hash;
            return hash;
        }
    }

    /// <summary>Call with _cachedDataLock held after changing fields of _cachedData in place.</summary>
    private void PSyncCachedDataChanged()
    {
        _psyncHashSource = null;
        _psyncHashValue = null;
        MareSynchronos.Services.PSyncPairRevision.Bump();
    }

    public async Task HandleOptionalPluginDataAsync(AddonPlugin plugin, CharacterData charaData)
    {
        if (_isVanillaEnforced)
        {
            return;
        }

        if (_currentVersion < 0)
        {
            Logger.LogDebug("Called to apply addon data for {pair} but pair hasn't finished full data application yet!", Pair.PairUIDName);

            return;
        }
        lock (_cachedDataLock)
        {
            if (_cachedData == null)
            {
                Logger.LogDebug("Called to apply addon data but cached data is null.");
                _cachedData = new();
                PSyncCachedDataChanged();
            }
        }

        bool isCharacterInvalid = _charaHandler == null || !Pair.IsVisible;

        string honorificData = !string.IsNullOrEmpty(charaData.HonorificData) ? Encoding.UTF8.GetString(Convert.FromBase64String(charaData.HonorificData)) : string.Empty;

        await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            try
            {
                if (!_dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(Pair.ContendId, out var address, out var index))
                {
                    return;
                }

                switch (plugin)
                {
                    case AddonPlugin.Honorific:
                        if (charaData.HonorificData == null || string.Equals(_cachedData!.HonorificData, charaData.HonorificData, StringComparison.Ordinal))
                        {
                            return;
                        }
                        UpdateCachedAddonData(plugin, charaData);
                        if (isCharacterInvalid)
                        {
                            return;
                        }
                        _ipcManager.Honorific.SetTitleOnFramework(index, honorificData);

                        return;

                    case AddonPlugin.Heels:
                        if (string.Equals(_cachedData!.HeelsData, charaData.HeelsData, StringComparison.Ordinal))
                        {
                            return;
                        }
                        UpdateCachedAddonData(plugin, charaData);
                        if (isCharacterInvalid)
                        {
                            return;
                        }
                        _ipcManager.Heels.SetOffsetForPlayerOnFramework(index, charaData.HeelsData);

                        return;

                    case AddonPlugin.Moodles:
                        if (string.Equals(_cachedData!.MoodlesData, charaData.MoodlesData, StringComparison.Ordinal))
                        {
                            return;
                        }
                        UpdateCachedAddonData(plugin, charaData);
                        if (isCharacterInvalid)
                        {
                            return;
                        }
                        _ipcManager.Moodles.SetStatusOnFramework(address, charaData.MoodlesData);

                        return;

                    case AddonPlugin.PetNames:
                        if (string.Equals(_cachedData!.PetNamesData, charaData.PetNamesData, StringComparison.Ordinal))
                        {
                            return;
                        }
                        UpdateCachedAddonData(plugin, charaData);
                        if (isCharacterInvalid)
                        {
                            return;
                        }
                        _ipcManager.PetNames.SetPlayerDataOnFramework(index, charaData.PetNamesData);

                        return;

                    case AddonPlugin.Loci:
                        UpdateCachedAddonData(plugin, charaData);
                        if (isCharacterInvalid)
                        {
                            return;
                        }
                        try
                        {
                            if (!_lociRegistrations.GetValueOrDefault(ObjectKind.Player, false))
                            {
                                _lociRegistrations[ObjectKind.Player] = _ipcManager.Loci.RegisterActorOnFramework(address);
                            }
                            var lociDataToApply = charaData.LociData.GetValueOrDefault(ObjectKind.Player, string.Empty);
                            _ipcManager.Loci.SetActorManagerOnFramework(address, lociDataToApply);
                        }
                        catch (Exception ex)
                        {
                            Logger.LogError(ex, "Failed to set Loci data for {uid}", Pair.UserData.UID);
                        }

                        return;

                    default:
                        return;
                }
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Failed to apply Addon data for {pair}", Pair.PairUIDName);
            }
        }).ConfigureAwait(false);
    }

    public async Task ApplyCharacterDataAsync(Guid applicationBase, CharacterData characterData, long sequence, CancellationToken topLevelToken, bool forceApplyCustomization = false,
        PSyncReapplyMode psyncMode = PSyncReapplyMode.None, bool psyncCollectionOurs = false, bool psyncFilesIntact = false)
    {
        var soundOnlyFallback = s_psyncActiveSoundOnlyFallback.Value;
        s_psyncActiveSoundOnlyFallback.Value = null;
        if (characterData == null)
        {
            Logger.LogWarning("[BASE-{appBase}] Tried to apply character data for {pair} but character data was null!", applicationBase, Pair.PairUIDName);

            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Pair was in an invalid state during cached data application");
        }
        if (sequence < _currentVersion)
        {
            Logger.LogDebug("[BASE-{appBase}] Skipping outdated character data sequence {sequence}; current sequence is {current}", applicationBase, sequence, _currentVersion);

            return;
        }

        _pendingData = characterData.DeepClone(); // this is used as a contingency if pair visibility changes during data application for only one side and is later treated as cached
        _pendingVersion = sequence;

        _dataApplicationCancellationTokenSource = _dataApplicationCancellationTokenSource.CancelRecreate();
        var dataApplicationToken = _dataApplicationCancellationTokenSource.Token;
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(dataApplicationToken, topLevelToken);
        var linkedToken = linkedCts.Token;
        Interlocked.Increment(ref _psyncApplyInFlight); // L1d: force re-download waits for this
        PSyncGlobalApplyStart(); // 1.15.6.215: compaction waits while any apply runs
        PSyncOnApplyStart(characterData.DataHash.Value); // 1.15.6.216: cancel a pending auto-fix check; count a requested auto-fix try
        if (soundOnlyFallback == null)
        {
            SoundOnlyVerifier.Shared.Supersede(Pair.ContendId); // 1.15.6.414: a newer apply ends an older sound-only wait (no redraw from it)
            PSyncSupersedeSoundOnlyFallback();
        }
        else
        {
            SoundOnlyVerifier.Shared.SupersedeArmed(Pair.ContendId);
        }
        try
        {

        // Fork fix: a Penumbra (re)initialize clears _charaHandler for pairs that are out of view at that moment, and the pair's
        // one-time initialize never runs again (it already has a cached player). Every later apply then failed instantly with
        // 'invalid pair state' and was requeued on every deferred tick. Rebind the live handler (and the temp collection) here.
        if (_charaHandler == null && Pair.IsVisible && Pair.CachedPlayer?.CharacterHandler is { } liveHandler)
        {
            Logger.LogInformation("[BASE-{appBase}] Rebinding character handler for {uid} (lost after a Penumbra reinitialize)", applicationBase, Pair.UserData.UID);
            await Initialize(liveHandler).ConfigureAwait(false);
        }

        DataApplication dataApplication = new()
        {
            ApplicationBase = applicationBase,
            CharacterData = characterData,
            Sequence = sequence,
            ForceApplyCustomization = forceApplyCustomization,
            PSyncMode = psyncMode,
            PSyncCollectionOurs = psyncCollectionOurs,
            PSyncFilesIntact = psyncFilesIntact,
            PSyncFilesSnap = _psyncFilesTracker.Take(),
            PSyncSoundOnlyFallback = soundOnlyFallback,
        };

        await ValidatePairDataApplicationReadiness(dataApplication, linkedToken).ConfigureAwait(false);
        if (dataApplication.PSyncCancelledFallback) return;

        // this is a shortcut for instances where only addon data has changed and we don't want to check mod files again
        if (dataApplication.CharacterDataToUpdate.Count == 1 && dataApplication.CharacterDataToUpdate.TryGetValue(ObjectKind.Player, out var playerChanges) && playerChanges.Count == 1)
        {
            var playerChange = playerChanges.First();
            if (_playerChangesToAddonPlugin.ContainsKey(playerChange))
            {
                // this updates the cached data so we don't need to do it again
                await HandleOptionalPluginDataAsync(_playerChangesToAddonPlugin[playerChange], characterData).ConfigureAwait(false);
                _currentVersion = _pendingVersion;
                LastDataApplicationTime = DateTimeOffset.UtcNow;
                Logger.LogTrace("[BASE-{appId}] Running fast path for addon {addon} for {pair}", applicationBase, playerChange, Pair.PairUIDName);
                Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Completed, Pair.PlayerName,
                    Pair.UserData, nameof(HandleOptionalPluginDataAsync), EventSeverity.Informational, $"Applied addon data {playerChange} for {Pair.PairUIDName}")));

                return;
            }
        }

        var moddedPaths = await DownloadAndVerifyCharacterModFilesAsync(dataApplication, linkedToken).ConfigureAwait(false);
        if (moddedPaths == null)
        {
            SetPairCharacterData(characterData);
            ForkSetApplied(dataApplication.CharacterData, dataApplication.ReceivedData);
            _currentVersion = _pendingVersion;
            LastDataApplicationTime = DateTimeOffset.UtcNow;
            Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Completed,
                Pair.PlayerName, Pair.UserData, nameof(DownloadAndVerifyCharacterModFilesAsync), EventSeverity.Informational,
                $"Pair {Pair.PairUIDName} has no updates to apply.")));

            return;
        }
        // Fork: file validation (reads + checks) is tier-ordered when several pairs validate at once
        await PriorityWorkGate.Validation.WaitAsync(Pair, linkedToken).ConfigureAwait(false);
        try
        {
            await ValidateCharacterModFilesAsync(dataApplication, moddedPaths, linkedToken).ConfigureAwait(false);
        }
        finally
        {
            PriorityWorkGate.Validation.Release();
        }
        await ApplyDataApplicationAsync(dataApplication, moddedPaths, linkedToken).ConfigureAwait(false);
        if (dataApplication.PSyncSoundOnlyFallback is { IsPending: true } pendingFbDone)
            SoundOnlyVerifier.Shared.SupersedeFallback(pendingFbDone);
        }
        finally
        {
            Interlocked.Decrement(ref _psyncApplyInFlight);
            PSyncGlobalApplyEnd();
        }
    }

    public async Task ApplyCachedCharacterDataASync(Guid applicationBase, CancellationToken topLevelToken, bool forceApplyCustomization = false)
    {
        var charaData = GetCopyOfPairCharacterData() ?? _pendingData;
        if (charaData == null)
        {
            Logger.LogWarning("[BASE-{appId}] Called to apply cached data for {pair} but no cached or pending data exists", applicationBase, Pair.PairUIDName);

            return; // probably don't just return, throw or something; to think about later
        }

        // 1.15.6.426: take what the reapply requests asked for (light, cap refresh, full). An apply that took Full and then fails
        // or is cancelled puts Full back, so a later light request can't turn the needed full apply into a light one.
        var psyncMode = PSyncTakeReapplyMode();
        var soundOnlyFallback = PSyncTakePendingSoundOnlyFallback();
        var wantsLight = (psyncMode & PSyncReapplyMode.Light) != 0 && (psyncMode & PSyncReapplyMode.Full) == 0;
        var collectionOurs = wantsLight && await PSyncCollectionIsOursAsync().ConfigureAwait(false);
        // 1.15.6.427 (426 audit M-1): a light reapply sends no mods, so it never refetches a missing file. Only go light when the pair has
        // no missing files, nothing marked its files dirty and every file path the last apply set still exists; else the full path runs.
        var filesIntact = wantsLight && await PSyncFilesIntactAsync().ConfigureAwait(false);
        try
        {
            s_psyncActiveSoundOnlyFallback.Value = soundOnlyFallback;
            await ApplyCharacterDataAsync(applicationBase, charaData, _currentVersion, topLevelToken, forceApplyCustomization, psyncMode, collectionOurs, filesIntact).ConfigureAwait(false);
        }
        catch
        {
            PSyncRestoreReapplyMode(psyncMode);
            if (soundOnlyFallback != null)
            {
                if (soundOnlyFallback.IsPending && !_psyncDisposed && Pair.IsVisible)
                {
                    if (Interlocked.CompareExchange(ref _psyncSoundOnlyFallback, soundOnlyFallback, null) != null)
                        SoundOnlyVerifier.Shared.SupersedeFallback(soundOnlyFallback);
                }
                else
                {
                    SoundOnlyVerifier.Shared.SupersedeFallback(soundOnlyFallback);
                }
            }
            throw;
        }
        finally
        {
            s_psyncActiveSoundOnlyFallback.Value = null;
        }
    }

    private void SetPairCharacterData(CharacterData? data)
    {
        lock (_cachedDataLock)
        {
            _cachedData = data?.DeepClone();
            // 1.15.6.204: .scd game paths in the last RECEIVED data (kept while their sounds are muted: the mute strips them
            // only from the applied copy), for the auto-unmute on a whitelisted sound.
            PSyncReceivedScdPaths = data == null ? null : new HashSet<string>(data.FileReplacements.Values.SelectMany(l => l).SelectMany(r => r.GamePaths)
                .Where(p => p.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase);
            _pendingData = null;
            if (data == null) { ForkSetApplied(null, null); Pair.SoundLastSustained = null; PSyncNoteIncomingSounds(null); } // 1.15.6.207: data reset clears the restore sound
            PSyncCachedDataChanged();
        }
    }

    private Task ValidatePairDataApplicationReadiness(DataApplication dataApplication, CancellationToken cancellationToken)
    {
        Logger.LogTrace("[BASE-{appBase}] {method} {pair}", dataApplication.ApplicationBase, nameof(ValidatePairDataApplicationReadiness), Pair.PairUIDName);
        cancellationToken.ThrowIfCancellationRequested();

        var applicationBase = dataApplication.ApplicationBase;
        var characterData = dataApplication.CharacterData;
        var forceApplyCustomization = dataApplication.ForceApplyCustomization;

        Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Starting,
            Pair.PlayerName, Pair.UserData, nameof(ValidatePairDataApplicationReadiness), EventSeverity.Informational,
            $"Preparing to start data application for {Pair.PairUIDName}")));

        var cachedData = GetCopyOfPairCharacterData();
        // Fork fix: filter a copy, so the cached 'last received' data keeps files we skip right now (muted sounds, animations,
        // VFX) and unmute/unpause can restore them; diff against what was actually applied.
        dataApplication.ReceivedData ??= characterData;
        PSyncNoteIncomingSounds(characterData); // 1.15.6.424: before any download for this data starts
        PSyncNoteStripSignature(characterData); // 1.15.6.217: which blacklisted sounds get stripped (filter signature)
        characterData = RemoveNotSyncedFiles(characterData.DeepClone())!;
        dataApplication.CharacterData = characterData;
        cachedData = ForkAppliedBaseline(cachedData);
        var filterChanged = ForkFilterChanged(characterData, cachedData);

        // Check if we are in combat or performing and need to defer pair loading
        if ((_configService.Current.AutoPauseDataApplicationWhenPerforming && _dalamudUtil.IsPerforming) || _dalamudUtil.IsInCombat)
        {
            Mediator.Publish(new EventMessage(new Event(PlayerName, Pair.UserData, nameof(PairDataApplicationHandler), EventSeverity.Warning,
                "Cannot apply character data: you are in combat or performing music, deferring application")));

            Logger.LogDebug("[BASE-{appBase}] Received data but player is in combat or performing", applicationBase);
            SetUploading(isUploading: false);

            throw new PairDataApplicationException(PairDataExceptionReason.CombatOrPerformance,
                "Character data application deferred because the player is in combat or performing.");
        }

        // Check if the pair has become an invalid state and we need to defer loading
        if (_charaHandler == null || !Pair.IsVisible)
        {
            Mediator.Publish(new EventMessage(new Event(PlayerName, Pair.UserData, nameof(PairDataApplicationHandler), EventSeverity.Warning,
                "Cannot apply character data: Receiving Player is in an invalid state, deferring application")));
            Logger.LogDebug("[BASE-{appBase}] Received data but player was in invalid state, charaHandlerIsNull: {charaIsNull}, playerPointerIsNull: {ptrIsNull}",
                applicationBase, _charaHandler == null, !Pair.IsVisible);

            // 1.15.6.414 (413 audit L-2): this precheck is not an apply, so it does not write a RedrawDiag apply line.
            var hasDiffMods = characterData.CheckUpdatedData(applicationBase, cachedData, Logger,
                Pair.CachedPlayer!, forceApplyCustomization, forceApplyMods: false, diag: false)
                .Any(p => p.Value.Contains(PlayerChanges.ModManip) || p.Value.Contains(PlayerChanges.ModFiles));

            _forceApplyMods = hasDiffMods || _forceApplyMods || (!Pair.IsVisible && !HasCachedData);

            Logger.LogDebug("[BASE-{appBase}] Setting data: {hash}, forceApplyMods: {force}", applicationBase, characterData.DataHash.Value, _forceApplyMods);

            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Character data application deferred due to invalid pair state.");
        }

        // Reset pair upload status
        SetUploading(isUploading: false);

        // Check pair data if we are filtering
        if (_isVanillaEnforced && !_isLocked)
        {
            _isLocked = true;
            CheckForVanillaLoadingOfPair();
        }

        // We don't apply data to vanilla pairs (when we're filtering them)
        if (_isVanillaEnforced)
        {
            Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Completed, Pair.PlayerName, Pair.UserData, nameof(ValidatePairDataApplicationReadiness), EventSeverity.Informational,
                $"Pair {Pair.PairUIDName} is being filtered.")));

            return Task.CompletedTask;
        }

        Logger.LogDebug("[BASE-{appbase}] Applying data for {player}, forceApplyCustomization: {forced}, forceApplyMods: {forceMods}",
            applicationBase, this, forceApplyCustomization, _forceApplyMods);
        Logger.LogDebug("[BASE-{appbase}] Hash for data is {newHash}, current cache hash is {oldHash}",
            applicationBase, characterData.DataHash.Value, cachedData?.DataHash.Value ?? "NODATA");

        // 1.15.6.426 (PFAF-26): light reapply / texture cap refresh (ReapplyModeRule): same data, nothing else pending.
        var psyncSameHash = string.Equals(characterData.DataHash.Value, cachedData?.DataHash.Value ?? string.Empty, StringComparison.Ordinal);
        // 1.15.6.443: if this reapply was queued solely for a sound-only fallback redraw and a matching .scd arrived late,
        // cancel it cleanly. Any unrelated redraw reason (different data, filter change, user reapply, blacklist silence, job change)
        // supersedes the fallback so a late-load cancellation can never suppress an unrelated redraw.
        if (dataApplication.PSyncSoundOnlyFallback is { } pendingFallback)
        {
            var unrelatedRedraw = !psyncSameHash
                || filterChanged
                || !string.Equals(characterData.DataHash.Value, pendingFallback.DataHash, StringComparison.Ordinal)
                || Volatile.Read(ref _forkUserReapplyPending) != 0
                || Volatile.Read(ref _psyncSilenceRedrawOnce) != 0
                || Volatile.Read(ref _redrawOnNextApplication) != 0;
            if (unrelatedRedraw)
            {
                SoundOnlyVerifier.Shared.SupersedeFallback(pendingFallback);
                dataApplication.PSyncSoundOnlyFallback = null;
            }
            else if (pendingFallback.IsCancelled)
            {
                Interlocked.Exchange(ref _forkBypassDebounceOnce, 0);
                Interlocked.Exchange(ref _psyncReapplyRedrawOnce, 0);
                dataApplication.PSyncCancelledFallback = true;
                _currentVersion = _pendingVersion;
                Logger.LogInformation("[BASE-{appbase}] Sound-only fallback redraw for {pair} cancelled: expected .scd loaded late ({path})",
                    applicationBase, Pair.UserData.AliasOrUID, ApplyChangeSummary.TruncateGamePath(pendingFallback.MatchedGamePath));
                return Task.CompletedTask;
            }
        }
        var psyncCapRefresh = ReapplyModeRule.IsCapRefresh(dataApplication.PSyncMode, forceApplyCustomization, psyncSameHash, filterChanged, _forceApplyMods);
        var psyncLight = forceApplyCustomization && ReapplyModeRule.IsLight(dataApplication.PSyncMode, psyncSameHash, filterChanged,
            ReapplyModeRule.RedrawArmed(Volatile.Read(ref _redrawOnNextApplication) != 0, Volatile.Read(ref _psyncSilenceRedrawOnce) != 0, Volatile.Read(ref _psyncReapplyRedrawOnce) != 0), _forceApplyMods,
            dataApplication.PSyncCollectionOurs, dataApplication.PSyncFilesIntact);
        // 1.15.6.427 (426 audit L-1): the fallback is Debug and names the pair by alias or UID, not UID:character name.
        if ((dataApplication.PSyncMode & PSyncReapplyMode.Light) != 0 && !psyncLight && forceApplyCustomization)
            Logger.LogDebug("[BASE-{appbase}] Reapply of {pair} is full, not light (same data {same}, filter changed {filter}, still in its collection {coll}, files intact {files})",
                applicationBase, Pair.UserData.AliasOrUID, psyncSameHash, filterChanged, dataApplication.PSyncCollectionOurs, dataApplication.PSyncFilesIntact);

        // Fork: skip a forced re-apply of identical data seconds after the last finished apply (see PairDataApplicationHandler.Fork.cs)

        if (!filterChanged && ForkIsDuplicateApply(characterData.DataHash.Value, cachedData?.DataHash.Value, forceApplyCustomization))

        {

            Logger.LogDebug("[BASE-{appbase}] Skipping duplicate forced re-apply of {hash} for {player}", applicationBase, characterData.DataHash.Value, this);

            _currentVersion = _pendingVersion;

            return Task.CompletedTask;

        }


        // Check if the pairs data is what we already expect, if we're not forcing it, just stop here
        if (string.Equals(characterData.DataHash.Value, cachedData?.DataHash.Value ?? string.Empty, StringComparison.Ordinal) && !forceApplyCustomization && !filterChanged && !psyncCapRefresh)
        {
            _currentVersion = _pendingVersion;
            Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Completed, Pair.PlayerName, Pair.UserData, nameof(ValidatePairDataApplicationReadiness), EventSeverity.Informational,
                $"Pair {Pair.PairUIDName} already has this data applied.")));

            return Task.CompletedTask;
        }

        // More safety/sanity checks
        if (_dalamudUtil.IsInCutscene || _dalamudUtil.IsOccupiedInCutSceneEvent || _dalamudUtil.IsInGpose || !_ipcManager.Penumbra.APIAvailable || !_ipcManager.Glamourer.APIAvailable)
        {
            Mediator.Publish(new EventMessage(new Event(PlayerName, Pair.UserData, nameof(PairDataApplicationHandler), EventSeverity.Warning,
                "Cannot apply character data: you are in GPose, a Cutscene or Penumbra/Glamourer is not available")));
            Logger.LogInformation("[BASE-{appbase}] Application of data for {player} while in cutscene/gpose or Penumbra/Glamourer unavailable, returning",
                applicationBase, this);

            throw new PairDataApplicationException(PairDataExceptionReason.GposeOrCutscene, "Character data application deferred because the player is in a cutscene or gposing.");
        }

        Mediator.Publish(new EventMessage(new Event(PlayerName, Pair.UserData, nameof(PairDataApplicationHandler), EventSeverity.Informational, "Applying Character Data")));

        Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Processing, Pair.PlayerName, Pair.UserData, nameof(ValidatePairDataApplicationReadiness), EventSeverity.Informational,
                $"Processing data for {Pair.PairUIDName}.")));

        // 1.15.6.426: texture cap refresh: only the files mod (with the capped paths) and the meta re-send; Glamourer re-flags the
        // gear slots after the temp-mod change by itself. No redraw. An armed redraw stays armed for the next apply.
        if (psyncCapRefresh && !psyncLight)
        {
            dataApplication.PSyncCapRefreshOnly = true;
            dataApplication.CharacterDataToUpdate = new() { [ObjectKind.Player] = [PlayerChanges.ModFiles] };
            Logger.LogDebug("[BASE-{appbase}] Texture cap refresh for {player}: files mod and meta re-send only, no redraw", applicationBase, this);
            return Task.CompletedTask;
        }

        // 1.15.6.426: a light reapply re-sends Glamourer and the other plugin data (forceApplyCustomization) without forcing the mods.
        // Before, every forced reapply set _forceApplyMods, which adds ModFiles + ModManip + ForcedRedraw (a full redraw).
        dataApplication.PSyncLight = psyncLight;
        if (!psyncLight) _forceApplyMods |= forceApplyCustomization;
        else Logger.LogDebug("[BASE-{appbase}] Light reapply of {player}: same data, still drawn with its collection; no mods, no redraw", applicationBase, this);

        // This is a huge check worth reviewing, this builds tha actual "changes" to apply. This dictionary gets passed through 4 method calls before doing anything
        // 1.15.6.443: distinguish a sender-driven mid-loop .scd drop (between tracks) from our own mute/blacklist/filter removal.
        var senderSoundRemovalOnly = PSyncIsSenderOnlyNetSoundRemoval(cachedData, characterData, dataApplication.ReceivedData, filterChanged);
        dataApplication.CharacterDataToUpdate = characterData.CheckUpdatedData(applicationBase, cachedData ?? new(), Logger, Pair.CachedPlayer!, forceApplyCustomization, _forceApplyMods, diag: true, allowSenderNetSoundRemoval: senderSoundRemovalOnly);
        var charaDataToUpdate = dataApplication.CharacterDataToUpdate;
        if (psyncCapRefresh)
        {
            // light + cap refresh: also set the files mod (the capped paths), still no redraw
            if (!charaDataToUpdate.TryGetValue(ObjectKind.Player, out var capPlayer)) charaDataToUpdate[ObjectKind.Player] = capPlayer = [];
            capPlayer.Add(PlayerChanges.ModFiles);
            dataApplication.PSyncCapRefreshOnly = true;
        }
        PSyncNoteSoundOnlyExpected(cachedData, characterData, charaDataToUpdate); // 1.15.6.414: the new .scd files the sound-only watchdog waits for
        dataApplication.PSyncSoundOnlyRemovalOnly = senderSoundRemovalOnly
            && charaDataToUpdate.TryGetValue(ObjectKind.Player, out var soundOnlyCh)
            && soundOnlyCh.Contains(PlayerChanges.SoundOnlyRefresh)
            && !soundOnlyCh.Contains(PlayerChanges.ForcedRedraw)
            && (_psyncSoundOnlyExpected?.Count ?? 0) == 0;

        if (_charaHandler != null && _forceApplyMods)
        {
            _forceApplyMods = false;
        }

        // Redraw if the pair changed jobs (as noted by their GameObjectHandler)
        if (charaDataToUpdate.TryGetValue(ObjectKind.Player, out var player) && Interlocked.Exchange(ref _redrawOnNextApplication, 0) == 1)
        {
            player.Add(PlayerChanges.ForcedRedraw);
        }

        // 1.15.6.426 (425 audit I-3): the blacklist silence redraw has its own flag, cleared with the user reapply flags when its reapply
        // stops early (before, it used _redrawOnNextApplication and outlived a dropped reapply, redrawing a later unrelated apply).
        // 1.15.6.440 (V3): one-shot reapply redraws (sound-only fallbacks & auto-heal) use _psyncReapplyRedrawOnce with the same lifecycle.
        // Non-short-circuiting | ensures both one-shot flags are consumed together if both were armed.
        if ((Interlocked.Exchange(ref _psyncSilenceRedrawOnce, 0) == 1) | (Interlocked.Exchange(ref _psyncReapplyRedrawOnce, 0) == 1))
        {
            if (!charaDataToUpdate.TryGetValue(ObjectKind.Player, out var silencePlayer)) charaDataToUpdate[ObjectKind.Player] = silencePlayer = [];
            silencePlayer.Add(PlayerChanges.ForcedRedraw);
        }

        // Fork fix: files were added back or taken out by a permission change (mute/unmute): redraw so the game reloads them
        if (filterChanged)
        {
            if (!charaDataToUpdate.TryGetValue(ObjectKind.Player, out var filterPlayer)) charaDataToUpdate[ObjectKind.Player] = filterPlayer = [];
            filterPlayer.Add(PlayerChanges.ForcedRedraw);
        }

        // Check for any pair data for optional plugins that we don't have installed/enabled
        if (charaDataToUpdate.TryGetValue(ObjectKind.Player, out var playerChanges))
        {
            _pluginWarningNotificationManager.NotifyForMissingPlugins(Pair.UserData, PlayerName!, playerChanges, Pair);
        }

        return Task.CompletedTask;
    }

    // This step figures out what mod files we need for the pair and downloads them
    private async Task<Dictionary<(string GamePath, string? Hash), string>?> DownloadAndVerifyCharacterModFilesAsync(DataApplication dataApplication, CancellationToken cancellationToken)
    {
        Logger.LogTrace("[BASE-{appBase}] {method} {pair}", dataApplication.ApplicationBase, nameof(DownloadAndVerifyCharacterModFilesAsync), Pair.PairUIDName);
        cancellationToken.ThrowIfCancellationRequested();

        var applicationBase = dataApplication.ApplicationBase;
        var updatedData = dataApplication.CharacterDataToUpdate;
        var charaData = dataApplication.CharacterData;

        Logger.LogDebug("[BASE-{appbase}] Downloading and applying character for {name}", applicationBase, this);

        if (!updatedData.Any())
        {
            Logger.LogDebug("[BASE-{appBase}] Nothing to update for {obj}", applicationBase, this);

            return null;
        }

        Stopwatch stopwatch;
        Dictionary<(string GamePath, string? Hash), string> moddedPaths = [];
        HashSet<string> locallyPresentFiles;
        List<FileReplacementData> toDownloadReplacements;
        int numberOfFilesToDownload = -1;
        var compressedAlternateUsage = ComputeCompressedAlternateUsage(); // check if we are using comp alts or not for this pair

        //var updateModdedPaths = updatedData.Values.Any(v => v.Any(p => p == PlayerChanges.ModFiles));
        if (dataApplication.UpdateModdedPaths)
        {
            int maxAttempts = 10;
            int attempts = 0;
            ActiveCompressionRedirects.Clear();
            // 1.15.6.409 (PFAF-10): evict cached files that are empty or no longer the size they were cached at, so the
            // calculation below sees them as missing and downloads them again (capped per file).
            await PSyncEvictBrokenCacheFilesAsync(applicationBase, charaData, cancellationToken).ConfigureAwait(false);
            // This part does a ton of lifting, but basically checks for mod files we do not have yet that we will need for this pair
            (toDownloadReplacements, locallyPresentFiles, moddedPaths) = await TryCalculateModdedDictionary(applicationBase, charaData,
                compressedAlternateUsage, ActiveCompressionRedirects, cancellationToken).ConfigureAwait(false);

            Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Downloading, Pair.PlayerName,
                Pair.UserData, nameof(DownloadAndVerifyCharacterModFilesAsync), EventSeverity.Informational,
                $"Starting checks and file downloads for {Pair.PairUIDName}")));

            stopwatch = Stopwatch.StartNew();
            // We go through the download loop up to 10 times in case any of the downloads fail. This is honestly hacky and should be better handled based on failure reason.
            while (toDownloadReplacements.Count > 0 && attempts < maxAttempts && !cancellationToken.IsCancellationRequested)
            {
                attempts++;

                if (_pairDownloadTask != null && !_pairDownloadTask.IsCompleted)
                {
                    Logger.LogDebug("[BASE-{appBase}] Finishing prior running download task for player {pair}", applicationBase, Pair.PairUIDName);
                    await _pairDownloadTask.ConfigureAwait(false);
                }

                Logger.LogDebug("[BASE-{appBase}] Downloading/checking for missing files for player {pair}", applicationBase, Pair.PairUIDName);

                Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Downloading, PlayerName,
                    Pair.UserData, nameof(DownloadAndVerifyCharacterModFilesAsync), EventSeverity.Informational,
                    $"Downloading {toDownloadReplacements.Count} files for {Pair.PairUIDName}")));

                Dictionary<string, string> compressionSubstitutions = new Dictionary<string, string>();
                // This gets a list of file download dtos from the file server that we need for this pair, not the actual files.
                // This contains meta data and download links for each file.
                var toDownloadFiles = await _downloadManager.InitiateDownloadList(_charaHandler!.Name, toDownloadReplacements
                    .Select(f => f.Hash)
                    .Distinct(StringComparer.Ordinal)
                    .ToList(), compressedAlternateUsage, compressionSubstitutions, locallyPresentFiles, 0, cancellationToken).ConfigureAwait(false);
                if (numberOfFilesToDownload < 0)
                {
                    numberOfFilesToDownload = toDownloadFiles.Count;
                }

                // basically check the meta data for each of the files before we even download them to see if it'll exceed thresholds
                if (!await _playerPerformanceService.ComputeAndAutoPauseOnVRAMUsageThresholds(Pair, charaData, toDownloadFiles, cancellationToken).ConfigureAwait(false))
                {
                    _downloadManager.ClearDownload();

                    Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Cancelled,
                        Pair.PlayerName, Pair.UserData, nameof(DownloadAndVerifyCharacterModFilesAsync), EventSeverity.Warning,
                        $"Pair {Pair.PairUIDName} exceeded performance thresholds.")));

                    throw new PairDataApplicationException(PairDataExceptionReason.ThresholdViolation, "Pair vioalates the VRAM/triangle threshold.");
                }

                Mediator.Publish(new EventMessage(new Event(PlayerName, Pair.UserData, nameof(PairDataApplicationHandler), EventSeverity.Informational,
                    $"Starting download for {toDownloadReplacements.Count} files")));

                // start download for needed files
                _pairDownloadTask = Task.Run(async () => await _downloadManager.DownloadFiles(new DownloadBatchInfo(_charaHandler!.Name, "Player", _charaHandler, Pair),
                    toDownloadReplacements, compressionSubstitutions, cancellationToken).ConfigureAwait(false));

                await _pairDownloadTask.ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();

                // check again if we have files we still need to download, if so, this loop begins again
                (toDownloadReplacements, locallyPresentFiles, moddedPaths) = await TryCalculateModdedDictionary(applicationBase, charaData,
                    compressedAlternateUsage, ActiveCompressionRedirects, cancellationToken).ConfigureAwait(false);

                if (toDownloadReplacements.TrueForAll(c => _downloadManager.ForbiddenTransfers.Exists(f => string.Equals(f.Hash, c.Hash, StringComparison.OrdinalIgnoreCase))
                    || PSyncFileSafety.IsRefusedForPair(Pair.UserData.UID, c.Hash)))
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);

                (toDownloadReplacements, locallyPresentFiles, moddedPaths) = await TryCalculateModdedDictionary(applicationBase, charaData,
                    compressedAlternateUsage, ActiveCompressionRedirects, cancellationToken).ConfigureAwait(false);
            }

            stopwatch.Stop();

            // we do a bunch of rechecks and file validation for stuff to make sure nothing wound up missing

            var hashes = moddedPaths.Keys.Select(key => key.Hash).Where(hash => !string.IsNullOrWhiteSpace(hash)).Select(hash => hash!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var rescan = await _fileDbManager.GetFirstFileCacheEntitiesByHashes(hashes, cancellationToken).ConfigureAwait(false);
            var foundHashes = rescan.Where(entry => entry.Value != null).Select(entry => entry.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missingHashes = hashes.Except(foundHashes, StringComparer.OrdinalIgnoreCase).ToArray();
            var missingMappedPaths = moddedPaths.Where(entry => entry.Key.Hash != null && !File.Exists(entry.Value)).ToArray();
            if (missingHashes.Length > 0 || missingMappedPaths.Length > 0)
            {
                Logger.LogWarning("[BASE-{appBase}] Missing hashes: {hashes}; missing mapped files: {paths}", 
                    applicationBase, string.Join(", ", missingHashes), string.Join(", ", missingMappedPaths.Select(entry => $"{entry.Key.GamePath} [{entry.Key.Hash}] => {entry.Value}")));
                if (missingMappedPaths.Length > 0)
                    PSyncHandleMissing(missingMappedPaths.Select(entry => entry.Key.Hash!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), "mapped file missing on disk");
            }

            if (toDownloadReplacements.Count == 0)
            {
                // 1.15.6.427 (426 audit M-1): nothing is missing any more; a stale entry from an earlier apply must not block light reapplies.
                MissingFiles.Clear();
            }

            if (toDownloadReplacements.Count > 0)
            {
                // 1.15.6.409 (PFAF-10): do not apply (and redraw) with files still missing that could still arrive. Hold
                // up to DownloadGate.MaxHolds times per data version, then go ahead with what is there.
                var stillFetchable = toDownloadReplacements.Count(c => !_downloadManager.ForbiddenTransfers.Exists(f => string.Equals(f.Hash, c.Hash, StringComparison.OrdinalIgnoreCase))
                    && !PSyncFileSafety.IsRefusedForPair(Pair.UserData.UID, c.Hash));
                if (PSyncShouldHoldIncompleteApply(charaData, stillFetchable))
                {
                    Logger.LogInformation("[BASE-{appBase}] Holding apply for {pair}: {count} file(s) still missing after download, will retry",
                        applicationBase, Pair.PairUIDName, stillFetchable);
                    throw new PairDataApplicationException(PairDataExceptionReason.FilesIncomplete, $"{stillFetchable} file(s) still missing after download");
                }

                MissingFiles.Clear();

                foreach (var missing in toDownloadReplacements)
                {
                    var sourceHashes = ActiveCompressionRedirects
                        .Where(redirect => string.Equals(redirect.Value, missing.Hash, StringComparison.OrdinalIgnoreCase))
                        .Select(redirect => redirect.Key)
                        .Append(missing.Hash)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    var dtoEntries = charaData.FileReplacements
                        .SelectMany(kind => kind.Value
                        .Where(replacement => sourceHashes.Contains(replacement.Hash))
                        .Select(replacement => $"{kind.Key} [{replacement.Hash}]: {string.Join(", ", replacement.GamePaths)}"))
                        .ToArray();

                    MissingFiles.TryAdd(missing.Hash, string.Join(", ", missing.GamePaths));

                    Logger.LogWarning("[BASE-{appBase}] Missing files for {pair}: Requested Hash: {hash}, Requested Paths: {paths}, DTO entries: {dtoEntries}",
                        applicationBase, Pair.PairUIDName, missing.Hash, string.Join(", ", missing.GamePaths), string.Join(" | ", dtoEntries));
                }

                Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Failed, Pair.PlayerName, Pair.UserData,
                    nameof(DownloadAndVerifyCharacterModFilesAsync), EventSeverity.Error, $"At least one file failed to download for {Pair.PairUIDName}")));

                PSyncHandleMissing(toDownloadReplacements.Select(m => m.Hash).ToArray(), "download did not complete");

                //Logger.LogError("Still missing files for {pair}: {missing}", Pair.PairUIDName, string.Join(", ", toDownloadReplacements.Select(file => file.Hash)));
            }

            if (numberOfFilesToDownload > 0) // we may not have needed to download anything, so don't report it
            {
                Logger.LogDebug("[BASE-{appBase}] Downloaded {count} file(s) in {attempts} total attempt(s) for {player}:{uid} in {elapsedMs}ms",
                applicationBase, numberOfFilesToDownload, attempts, PlayerName, Pair.UserData.UID, stopwatch.ElapsedMilliseconds);
            }

            // VRAM/Tris threshold checks
            if (!await _playerPerformanceService.CheckBothThresholds(Pair, charaData).ConfigureAwait(false))
            {
                Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Cancelled, Pair.PlayerName,
                    Pair.UserData, nameof(DownloadAndVerifyCharacterModFilesAsync), EventSeverity.Warning,
                    $"Pair {Pair.PairUIDName} exceeded performance thresholds.")));

                throw new PairDataApplicationException(PairDataExceptionReason.ThresholdViolation, "Pair vioalates the VRAM/triangle threshold.");
            }

            // height threshold check
            if (!_playerPerformanceService.CheckForRspHeight(Pair, charaData))
            {
                Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Cancelled, Pair.PlayerName,
                    Pair.UserData, nameof(DownloadAndVerifyCharacterModFilesAsync), EventSeverity.Warning,
                    $"Pair {Pair.PairUIDName} exceeded height threshold.")));

                throw new PairDataApplicationException(PairDataExceptionReason.ThresholdViolation, "Pair vioalates the height threshold.");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Downloading, Pair.PlayerName,
            Pair.UserData, nameof(DownloadAndVerifyCharacterModFilesAsync), EventSeverity.Informational,
            $"Finished file checks and downloads for {Pair.PairUIDName}")));

        return moddedPaths;
    }

    private static readonly string[] ExpansionNames = [
        "A Realm Reborn",
        "Heavensward",
        "Stormblood",
        "Shadowbringers",
        "Endwalker",
        "Dawntrail",
        "Evercold",
    ];

    private async Task ValidateCharacterModFilesAsync(DataApplication dataApplication, Dictionary<(string GamePath, string? Hash), string> moddedPaths, CancellationToken cancellationToken)
    {
        Logger.LogTrace("[BASE-{appBase}] {method} {pair}", dataApplication.ApplicationBase, nameof(ValidateCharacterModFilesAsync), Pair.PairUIDName);
        var applicationBase = dataApplication.ApplicationBase;
        var charaData = dataApplication.CharacterData;

        var startTime = Stopwatch.GetTimestamp();

        // Proactively check the incoming files for specific known sources of crashes
        if (_configService.Current.EnableValidationChecks)
        {
            _psyncSkippedBad.Clear(); // 1.15.6.215: rebuilt below for the pair tooltip and Settings blocked list
            Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Applying, Pair.PlayerName,
                Pair.UserData, nameof(ApplyDataApplicationAsync), EventSeverity.Informational,
                $"Performing file validation checks for {Pair.PairUIDName}")));

            var replacementPaths = charaData.FileReplacements.Values
                .SelectMany(value => value)
                .SelectMany(replacement => replacement.GamePaths)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var file in moddedPaths.ToArray()) // .ToArray() so we can modify the dictionary as we loop through it
            {
                if (file.Key.Hash == null)
                {
                    // 1.15.6.444 (Blocker 5): validate vanilla redirection (file swap) paths to prevent rooted/UNC/.. injection
                    // and guard expansionId bounds before indexing ExpansionNames.
                    if (!ValidationUtils.IsValidFileSwapPath(file.Value) || !ValidationUtils.IsValidSwapGamePath(file.Key.GamePath))
                    {
                        ForkTrimVerified(_filesThatHaveBeenVerifiedBad);
                        _filesThatHaveBeenVerifiedBad.TryAdd(file.Value ?? string.Empty, 0);
                        Logger.LogWarning("{uid} ({name}): Rejected invalid file swap path {dest} for {source}.",
                            Pair.UserData.UID, PlayerName, file.Value, file.Key.GamePath);
                        moddedPaths.Remove(file.Key);
                        continue;
                    }

                    int expansionId = ValidationUtils.ParseExpansionId(file.Value);
                    if (!_dalamudUtil.IsExpansionInstalled(expansionId))
                    {
                        ForkTrimVerified(_filesThatHaveBeenVerifiedBad);
                        _filesThatHaveBeenVerifiedBad.TryAdd(file.Value, 0);
                        string expansionName = ValidationUtils.FormatExpansionName(expansionId, ExpansionNames);
                        Logger.LogWarning("{uid} ({name}): File {dest} to be used as {source} is from the {expansionName} expansion which is not installed.",
                            Pair.UserData.UID, PlayerName, file.Value, file.Key.GamePath, expansionName);
                        moddedPaths.Remove(file.Key);
                    }
                }
                else
                {
                    // Validate modded file
                    var extension = Path.GetExtension(file.Key.GamePath);
                    if (PSyncFileSafetyStore.IsKnownBad(file.Key.Hash) || _filesThatHaveBeenVerifiedBad.ContainsKey(file.Key.Hash)) // 215: store first, it drops expired entries from both
                    {
                        Logger.LogWarning("{uid} ({name}): File {hash} to be used as {gamePath} looks like it could crash game and will be ignored.",
                            Pair.UserData.UID, PlayerName, file.Key.Hash, file.Key.GamePath);
                        moddedPaths.Remove(file.Key);
                        PSyncNoteSkippedBad(file.Key.Hash, file.Key.GamePath); // 1.15.6.215

                        continue;
                    }
                    if (!FileExtensionsToValidate.Contains(extension, StringComparer.OrdinalIgnoreCase) || _filesThatHaveBeenVerifiedGood.ContainsKey(file.Key.Hash))
                    {
                        continue;
                    }

                    var filePath = file.Value;
                    if (filePath != null)
                    {
                        try
                        {
                            var bytes = await ReadForValidationAsync(file.Key.Hash!, filePath, cancellationToken).ConfigureAwait(false);
                            if (bytes == null) { if (LowPriorityFile.IsWine || !File.Exists(filePath)) moddedPaths.Remove(file.Key); continue; }
                            var validationMessages = FileValidation.ValidateFile(_dataManager.Excel, _dalamudUtil.InstalledExpansions, bytes, extension, path => path.Contains('/')
                                && (_dataManager.FileExists(path) || replacementPaths.Contains(path))).ToArray();

                            if (validationMessages.Length > 0)
                            {
                                var messageString = string.Join(", ", validationMessages.Select(message => $"[{message.ID}]: {message.Title} ({message.Level})"));

                                if (validationMessages.Any(message => message.Level == MessageLevel.Crash))
                                {
                                    ForkTrimVerified(_filesThatHaveBeenVerifiedBad);
                                    _filesThatHaveBeenVerifiedBad.TryAdd(file.Key.Hash, 0);
                                    PSyncFileSafetyStore.Instance?.RecordBad(file.Key.Hash, messageString, Pair.UserData.UID); // 1415: persist
                                    PSyncNoteSkippedBad(file.Key.Hash, file.Key.GamePath); // 1.15.6.215
                                    Logger.LogWarning("{uid} ({name}): File {hash} to be used as {gamePath} looks like it could crash game and will be ignored. \n  {description}",
                                        Pair.UserData.UID, PlayerName, file.Key.Hash, file.Key.GamePath, messageString);
                                    moddedPaths.Remove(file.Key);

                                    continue;
                                }
                                else
                                {
                                    ForkTrimVerified(_filesThatHaveBeenVerifiedGood);
                                    _filesThatHaveBeenVerifiedGood.TryAdd(file.Key.Hash, 0);
                                    Logger.LogDebug("{uid} ({name}): File {hash} to be used as {gamePath} looks like it might have some mistakes, but will still be used. \n  {description}",
                                        Pair.UserData.UID, PlayerName, file.Key.Hash, file.Key.GamePath, messageString);
                                }
                            }

                            ForkTrimVerified(_filesThatHaveBeenVerifiedGood);

                            _filesThatHaveBeenVerifiedGood.TryAdd(file.Key.Hash, 0);
                        }
                        catch (IOException ex)
                        {
                            Logger.LogWarning(ex, "Couldn't read downloaded file {filePath} for validation!", filePath);
                        }
                    }
                }
            }
        }

        if (_configService.Current.EnableValidationChecks) PSyncNotifySkippedBlocked(); // 1.15.6.415

        var totalTime = Stopwatch.GetElapsedTime(startTime).TotalMilliseconds;
        Logger.LogDebug("[BASE-{appBase}] Mod validation for {pair} took {totalTime:F3}ms", applicationBase, Pair.PairUIDName, totalTime);
    }

    private async Task ApplyDataApplicationAsync(DataApplication dataApplication, Dictionary<(string GamePath, string? Hash), string> moddedPaths, CancellationToken cancellationToken)
    {
        Logger.LogTrace("[BASE-{appBase}] {method} {pair}", dataApplication.ApplicationBase, nameof(ApplyDataApplicationAsync), Pair.PairUIDName);
        var applicationId = Guid.NewGuid();
        var applicationBase = dataApplication.ApplicationBase;
        var charaData = dataApplication.CharacterData;
        var updatedData = dataApplication.CharacterDataToUpdate;

        if (_penumbraCollection == null)
        {
            Logger.LogError("No penumbra collection exists for {pair}!", Pair.PlayerName);

            Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Failed, Pair.PlayerName,
                Pair.UserData, nameof(ApplyDataApplicationAsync), EventSeverity.Error,
                $"No Penumbra collection exists for {Pair.PairUIDName}")));

            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Pair does not have a valid Penumbra collection applied.");
        }

        try
        {
            // do height checking
            if (!_playerPerformanceService.CheckForRspHeight(Pair, charaData))
            {
                Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Cancelled, Pair.PlayerName,
                    Pair.UserData, nameof(ApplyDataApplicationAsync), EventSeverity.Warning,
                        $"Pair {Pair.PairUIDName} exceeded height threshold.")));

                throw new PairDataApplicationException(PairDataExceptionReason.ThresholdViolation, "Pair violates the height threshold.");
            }

            Logger.LogDebug("[BASE-{applicationId}] Starting application task for {this}: {appId}", applicationBase, this, applicationId);
            Logger.LogDebug("[{applicationId}] Waiting for initial draw for for {handler}", applicationId, _charaHandler);
            // Fork: draw-timeout backoff. A player who keeps timing out (usually culled at the edge of a crowd) gets only a
            // short, silent draw check until the backoff window ends, and only the first timeout of each window is logged.
            // 1225: after DrawParkAfterTimeouts timeouts in a row the pair is parked: one quick draw probe per try, no
            // waiting, until it draws or its visibility changes.
            // 1228 RedrawCap legacy (pre-1225): no parking, timeouts are not counted toward it.
            const bool legacyNoPark = true; // 1.15.5.1412: RedrawCap reverted to upstream: no draw-timeout parking
            var parked = !legacyNoPark && _drawTimeoutStreak >= DrawParkAfterTimeouts;
            var inDrawBackoff = parked || DateTime.UtcNow < _drawBackoffUntil;
            var drawResult = await _dalamudUtil.WaitWhileCharacterIsDrawing(Logger, _charaHandler!, applicationId, parked ? 100 : inDrawBackoff ? 500 : 10000, cancellationToken, logTimeout: false).ConfigureAwait(false);
            if (drawResult == DrawWaitResult.TimedOut && !legacyNoPark)
            {
                if (++_drawTimeoutStreak == DrawParkAfterTimeouts)
                {
                    Logger.LogInformation("[{applicationId}] {handler} timed out drawing {count} times in a row; parked until it draws or leaves view", applicationId, _charaHandler, _drawTimeoutStreak);
                }
            }
            if (drawResult == DrawWaitResult.TimedOut && !parked)
            {
                if (!inDrawBackoff)
                {
                    _drawTimeouts++;
                    var backoff = TimeSpan.FromSeconds(Math.Min(120, 10 * Math.Pow(2, Math.Min(_drawTimeouts - 1, 4))));
                    _drawBackoffUntil = DateTime.UtcNow + backoff;
                    Logger.LogWarning("[{applicationId}] Timed out waiting for {handler} to draw ({count} in a row), backing off {seconds}s", applicationId, _charaHandler, _drawTimeouts, (int)backoff.TotalSeconds);
                }
                else
                {
                    Logger.LogDebug("[{applicationId}] {handler} still not drawn (draw backoff)", applicationId, _charaHandler);
                }
            }
            else if (drawResult == DrawWaitResult.Ready)
            {
                if (_drawTimeoutStreak >= DrawParkAfterTimeouts)
                {
                    Logger.LogInformation("[{applicationId}] {handler} drew again, unparked", applicationId, _charaHandler);
                }
                _drawTimeouts = 0;
                _drawTimeoutStreak = 0;
                _drawBackoffUntil = DateTime.MinValue;
            }
            if (drawResult != DrawWaitResult.Ready)
            {
                throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState,
                    $"Character data application deferred because the player draw wait ended with {drawResult}");
            }

            cancellationToken.ThrowIfCancellationRequested();

            var moddedPathsData = moddedPaths.GroupBy(entry => entry.Key.GamePath, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group
                    .OrderByDescending(entry => entry.Key.Hash == null)
                    .ThenBy(entry => entry.Key.Hash, StringComparer.Ordinal)
                    .First().Value, StringComparer.Ordinal);
            // 1.15.6.425: a first apply (no cap decisions yet) waits briefly for the texture cap job, so the pair is applied once with
            // the smaller copies; before, a forced reapply ~6 s later redrew them and restarted their sounds (DJ tracks).
            if (MareSynchronos.Services.TextureCap.TextureCapService.Instance is { } psyncCap
                && await psyncCap.WaitForFirstCapsAsync(Pair.UserData, moddedPathsData, dataApplication.UpdateModdedPaths, cancellationToken).ConfigureAwait(false))
            {
                Logger.LogDebug("[{applicationId}] {pair}: texture caps ready before the first apply", applicationId, Pair.PairUIDName);
            }
            cancellationToken.ThrowIfCancellationRequested();
            // Fork: texture size cap (swaps to existing smaller copies, queues the rest in the background)
            // 1.15.6.426: what the pair now uses is only recorded when this apply sets the files mod (UpdateModdedPaths).
            moddedPathsData = MareSynchronos.Services.TextureCap.TextureCapService.Instance?.ApplyCaps(Pair.UserData, moddedPathsData, dataApplication.UpdateModdedPaths) ?? moddedPathsData;

            if (dataApplication.UpdateModdedPaths)
            {
                Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Applying, Pair.PlayerName,
                    Pair.UserData, nameof(ApplyDataApplicationAsync), EventSeverity.Informational,
                    $"Applying Penumbra updates for {Pair.PairUIDName}")));
       

                var duplicatePaths = moddedPaths.GroupBy(entry => entry.Key.GamePath, StringComparer.Ordinal).Where(group => group.Count() > 1).ToList();
                foreach (var duplicate in duplicatePaths)
                {
                    Logger.LogWarning("[BASE-{applicationId}] {pair} Multiple replacements target {gamePath}: {replacements}",
                        applicationId, Pair.PairUIDName, duplicate.Key, string.Join(", ", duplicate.Select(entry => $"Hash: {entry.Key.Hash ?? "SWAP"}, Path:{entry.Value}")));
                }
            }

            // This runs against each object kind, player, pet, etc. and applies the changes
            bool penumbraApplied = false;
            // 1.15.5.1415 crash-loop quarantine: mark this pair's model files as "being applied" (on disk) until the redraw
            // settled. If the game dies in between, the next start blocks those hashes and names the pair in chat.
            string? applyMarker = null;
            var safetyStore = PSyncFileSafetyStore.Instance;
            if (safetyStore != null && dataApplication.UpdateModdedPaths)
            {
                // 1.15.6.215: a shared body model (chara/human/cXXXX/obj/body/) is written as "~HASH": one crash only makes it a suspect.
                var mdlHashes = moddedPaths.Keys
                    .Where(k => k.Hash != null && k.GamePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                    .GroupBy(k => k.Hash!, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.All(k => PSyncIsBodyModelPath(k.GamePath)) ? PSyncFileSafetyStore.BodyModelMarkerPrefix + g.Key : g.Key)
                    .ToArray();
                applyMarker = await safetyStore.BeginApplyAsync(Pair.UserData.UID, mdlHashes, cancellationToken).ConfigureAwait(false);
            }
            try
            {
                foreach (var kind in updatedData)
                {
                    Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Applying, Pair.PlayerName, 
                        Pair.UserData, nameof(ApplyDataApplicationAsync), EventSeverity.Informational, $"Applying character data of type {kind.Key} for {Pair.PairUIDName}")));

                    penumbraApplied = await ApplyCustomizationDataAsync(dataApplication, kind.Key, moddedPathsData, penumbraApplied, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            finally
            {
                safetyStore?.EndApply(applyMarker);
            }

            if (safetyStore != null && penumbraApplied && dataApplication.UpdateModdedPaths)
            {
                safetyStore.RecordApplied(moddedPaths.Keys.Where(k => k.Hash != null).Select(k => (k.Hash!, k.GamePath)).Distinct().ToArray());
            }

            if (penumbraApplied && dataApplication.UpdateModdedPaths)
            {
                // 1.15.5.1703: snapshot for the sync info dump (read-only use).
                var snapshot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in moddedPathsData) snapshot[kv.Key] = kv.Value;
                PSyncLastAppliedModPaths = snapshot;
                PSyncLastAppliedSwapPaths = moddedPaths.Keys.Where(k => k.Hash == null).Select(k => k.GamePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                PSyncLastAppliedModPathsAt = DateTimeOffset.UtcNow;
                // 1.15.6.427 (426 audit M-1): the file paths this apply set (swaps are game paths, not files), and the dirty counters
                // taken before it, so a later light reapply can check they still exist and nothing was marked dirty since.
                var appliedFileGamePaths = moddedPaths.Keys.Where(k => k.Hash != null).Select(k => k.GamePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                _psyncAppliedFiles = moddedPathsData.Where(kv => appliedFileGamePaths.Contains(kv.Key)).Select(kv => kv.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                _psyncFilesTracker.MarkApplied(dataApplication.PSyncFilesSnap);
                // 1.15.5.1704: find the .scd paths their applied .tmb/.pap/.avfx play (background), then refresh the mute redirects.
                PSyncStartReferenceScan(snapshot, PSyncLastAppliedSwapPaths!);
            }

            if (dataApplication.UpdateModdedPaths)
            {
                LastAppliedDataBytes = -1;
                foreach (var path in moddedPathsData.Values.Distinct(StringComparer.OrdinalIgnoreCase).Select(v => new FileInfo(v)).Where(p => p.Exists))
                {
                    if (LastAppliedDataBytes == -1) LastAppliedDataBytes = 0;

                    LastAppliedDataBytes += path.Length;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidDataException ex)
        {
            _forceApplyMods = true;
            Logger.LogDebug(ex, "[{applicationId}] Player became invalid during application", applicationId);

            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState,
                "Character data application deferred because the player became invalid during application.");
        }
        catch (AggregateException ex) when (ex.InnerExceptions.Any(e => e is NullReferenceException or ArgumentNullException or InvalidDataException))
        {
            _forceApplyMods = true;
            Logger.LogDebug("[{applicationId}] Cancelled, player turned null during application", applicationId);
            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState,
                "Character data application deferred because the player became invalid during application.");
        }
        catch (PairDataApplicationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[{applicationId}] Cancelled", applicationId);
            throw;
        }

        Logger.LogDebug("[{applicationId}] Application finished", applicationId);

        OnForkDataApplied(applicationId, charaData, updatedData, dataApplication.PSyncSoundOnlyFallback, dataApplication.PSyncSoundOnlyRemovalOnly);

        SetPairCharacterData(dataApplication.ReceivedData ?? charaData);
        ForkSetApplied(charaData, dataApplication.ReceivedData);
        _currentVersion = _pendingVersion;
        LastDataApplicationTime = DateTimeOffset.UtcNow;
    }

    private async Task<bool> ApplyCustomizationDataAsync(DataApplication dataApplication, ObjectKind objectKind, Dictionary<string, string> moddedPathsData, bool penumbraApplied, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var applicationId = dataApplication.ApplicationBase;
        var charaData = dataApplication.CharacterData;
        var characterChanges = dataApplication.CharacterDataToUpdate[objectKind];

        if (_charaHandler == null)
        {
            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Character data application deferred because the player became unavailable");
        }

        string? handlerInfo = await WaitForCharacterToDrawAsync(applicationId, objectKind, cancellationToken).ConfigureAwait(false);
        if (handlerInfo == null)
        {
            return penumbraApplied;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var orderedCharacterChanges = CharacterChangeSet.Order(characterChanges);

        // calculate plugin data before calling Framework thread

        string? glamourerData = null;
        if (characterChanges.Contains(PlayerChanges.Glamourer))
        {
            charaData.GlamourerData.TryGetValue(objectKind, out glamourerData);
        }

        bool hasScale = false;
        string? decodedScale = null;
        if (characterChanges.Contains(PlayerChanges.Customize) && charaData.CustomizePlusData.TryGetValue(objectKind, out var encodedScale))
        {
            decodedScale = Encoding.UTF8.GetString(Convert.FromBase64String(encodedScale));
            hasScale = true;
        }

        string honorificData = string.Empty;
        if (characterChanges.Contains(PlayerChanges.Honorific) && !string.IsNullOrEmpty(charaData.HonorificData))
        {
            honorificData = Encoding.UTF8.GetString(Convert.FromBase64String(charaData.HonorificData));
        }

        string lociData = characterChanges.Contains(PlayerChanges.Loci) ? charaData.LociData.GetValueOrDefault(objectKind, string.Empty) : string.Empty;

        var timings = _frameworkTimings[objectKind];
        foreach (var change in timings.Keys)
        {
            timings[change] = 0d;
        }

        PlayerChanges? lastFinishedUpdate = null;

        // yes I know _frameworkTimings exists, it was added after this and I was lazy to clean it all up
        double penumbraAssignTempTime = 0;
        double penumbraSetTempTime = 0;
        double penumbraSetManipTime = 0;
        double customizeSetTime = 0;
        double customizeRevertTime = 0;
        double heelsTime = 0;
        double honorificTime = 0;
        double glamourerTime = 0;
        double moodlesTime = 0;
        double lociRegisterTime = 0;
        double lociSetTime = 0;
        double petNamesTime = 0;
        double redrawTime = 0;

        // Groups: Penumbra (temp collection, mods, manips) -> Glamourer -> Everything else -> Redraw.
        // Fork: with SplitApplyAcrossFrames (VierAIConfig, default on) each group runs in its own framework call, so one heavy
        // apply is spread over several frames; otherwise all groups run in one framework call as before. Redraw is always last.
        var changeGroup = new[]
        {
            Array.Empty<PlayerChanges>(), // Penumbra stage: no PlayerChanges of its own, runs when mods/manips need updating
            orderedCharacterChanges.Where(change => change == PlayerChanges.Glamourer).ToArray(),
            orderedCharacterChanges.Where(change => change != PlayerChanges.Glamourer && change != PlayerChanges.ForcedRedraw && change != PlayerChanges.SoundOnlyRefresh).ToArray(),
            orderedCharacterChanges.Where(change => change == PlayerChanges.ForcedRedraw).Take(1).ToArray(), // hash set so this should only ever be one, but just in case someone changes it
        };

        // 1.15.6.407: a sound-only change skips ForcedRedraw only when a looping emote can be
        // restarted from the start (so the new .scd actually plays). Otherwise promote to a redraw.
        await MaybePromoteSoundOnlyRefreshAsync(applicationId, characterChanges, changeGroup, objectKind, charaData.ManipulationData, cancellationToken).ConfigureAwait(false);
        // 1.15.6.408 (407 M1): promotion may add ForcedRedraw after the snapshot above was taken.
        // Refresh it so any later use of the ordered list sees the live set.
        orderedCharacterChanges = CharacterChangeSet.Order(characterChanges);

        var penumbraCollection = _penumbraCollection!.Value;
        var updateModdedPaths = dataApplication.UpdateModdedPaths;
        var updateManip = dataApplication.UpdateManip;

        Logger.LogDebug("[{applicationId}] Applying Mod Data for {handler}", applicationId, handlerInfo);

        Interlocked.Increment(ref _pendingDataIpcCounts);
        Logger.LogTrace("Number of pending data applications via IPCs: {count}", Volatile.Read(ref _pendingDataIpcCounts));
        try
        {
            // 1.15.6.409 (PFAF-10): a held redraw while this player's files are still downloading. The apply after the
            // download redraws once with the complete set (redraws coalesce into that one).
            // 1.15.6.410 (409 L3): the hold ends after RedrawHoldGate.MaxHold so a stuck download cannot block a redraw for good.
            if (CharacterChangeSet.ShouldWaitAfterRedraw(objectKind == ObjectKind.Player, characterChanges) && PSyncRedrawHeldByDownload())
            {
                Logger.LogDebug("[{applicationId}] Redraw for {pair} held, a download for this player is still running", applicationId, Pair.PairUIDName);
                throw new PairDataApplicationException(PairDataExceptionReason.FilesIncomplete, "Redraw held while a download for this player is still running");
            }

            var applyReachedEnd = false;
            // 1.15.6.410 (409 L4): true only when THIS apply turned IsRedrawingViaIpcRequest on, so it only turns off its own flag.
            var redrawFlagSetHere = false;
            await _dataApplicationGate.WaitAsync(Pair, cancellationToken).ConfigureAwait(false);
            try
            {
                bool nonPlayerObjectAndNull = false;
                string? failureReason = null;
                PlayerChanges? failedChange = null;

                bool needsPenumbraStage = !penumbraApplied && (updateModdedPaths || updateManip);

                // Runs one change group on the framework thread. null = go on with the next group; true/false = stop with that result.
                bool? RunGroup(PlayerChanges[] changes)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    {
                        bool groupValid = _dalamudUtil.TryActOnFramework(Pair.ContendId,
                            (player, playerAddress) =>
                            {
                                nint characterAddress = _dalamudUtil.GetObjectAddressByObjectKindAndAddress(objectKind, playerAddress);
                                var chara = _dalamudUtil.GetCharacterFromObjectTableByAddressWhenAlreadyOnFrameworkThread(characterAddress);
                                if (chara == null)
                                {
                                    if (objectKind != ObjectKind.Player)
                                    {
                                        nonPlayerObjectAndNull = true;
                                        return;
                                    }

                                    throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Character data application deferred because the player became unavailable");
                                }

                                var playerIndex = player.ObjectIndex;
                                var characterIndex = chara.ObjectIndex;

                                if (!penumbraApplied && (updateModdedPaths || updateManip))
                                {
                                    // Fork crash guard: same-tick draw re-check right before the collection swap. The pre-apply wait ran
                                    // ticks earlier; the character may have started a new draw since. Defer through the normal retry path.
                                    var assignDrawState = _dalamudUtil.GetCharacterDrawStateFromFramework(playerAddress, requireRenderable: true);
                                    if (assignDrawState.State != DrawState.Ready)
                                    {
                                        throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState,
                                            $"Character data application deferred because the player is drawing ({assignDrawState.Condition})");
                                    }
                                    if (updateModdedPaths)
                                    {
                                        IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.Penumbra.AssignTemporaryCollection(Logger, penumbraCollection, playerIndex), out penumbraAssignTempTime);
                                        IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.Penumbra.SetTemporaryModsOnFramework(Logger, applicationId, penumbraCollection, 
                                            moddedPathsData, Pair.UserData.UID), out penumbraSetTempTime);
                                        _frameworkTimings[objectKind][PlayerChanges.ModFiles] = penumbraAssignTempTime + penumbraSetTempTime;
                                    }
                                    if (updateManip)
                                    {
                                        IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.Penumbra.SetManipulationDataOnFramework(Logger, applicationId, penumbraCollection, 
                                            charaData.ManipulationData, Pair.UserData.UID), out penumbraSetManipTime);
                                        _frameworkTimings[objectKind][PlayerChanges.ModManip] = penumbraSetManipTime;
                                    }
                                    // 1.15.6.414 (DJ sound-only fix): Penumbra does not bump the collection's change counter for a
                                    // files-only temp mod update, so the restarted emote would reuse its cached .tmb/.avfx and their
                                    // old .scd. Re-send the meta mod with the same manipulation string (that bumps it) after the files.
                                    var soundOnlyPlayerChanges = dataApplication.CharacterDataToUpdate.GetValueOrDefault(ObjectKind.Player);
                                    if (SoundOnlyRefreshRule.ShouldResendMeta(soundOnlyPlayerChanges != null, updateModdedPaths, updateManip,
                                            string.IsNullOrEmpty(charaData.ManipulationData), soundOnlyPlayerChanges ?? []))
                                    {
                                        _ipcManager.Penumbra.SetManipulationDataOnFramework(Logger, applicationId, penumbraCollection,
                                            charaData.ManipulationData, Pair.UserData.UID);
                                        Interlocked.Exchange(ref _psyncSoundOnlyMetaResent, 1);
                                        Logger.LogDebug("[{applicationId}] Sound-only change for {pair}: meta mod re-sent after the files mod", applicationId, Pair.PairUIDName);
                                    }
                                    // 1.15.6.426 (PFAF-26): texture cap refresh: same re-send, so the gear slots Glamourer re-flags after
                                    // this temp-mod change load the capped textures. No manipulation string: the caps show on the next load.
                                    else if (ReapplyModeRule.ResendMetaForCapRefresh(objectKind == ObjectKind.Player, dataApplication.PSyncCapRefreshOnly,
                                            updateModdedPaths, updateManip, string.IsNullOrEmpty(charaData.ManipulationData)))
                                    {
                                        _ipcManager.Penumbra.SetManipulationDataOnFramework(Logger, applicationId, penumbraCollection,
                                            charaData.ManipulationData, Pair.UserData.UID);
                                        Logger.LogDebug("[{applicationId}] Texture cap refresh for {pair}: meta mod re-sent after the files mod", applicationId, Pair.PairUIDName);
                                    }
                                    penumbraApplied = true;
                                }

                                foreach (var change in changes)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    Logger.LogTrace("[{applicationId}] {change} requested for {kind}", applicationId, change.ToString(), objectKind.ToString());
                                    switch (change)
                                    {
                                        case PlayerChanges.Glamourer:
                                            if (glamourerData != null)
                                            {
                                                IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.Glamourer.ApplyAllOnFramework(characterIndex, glamourerData, applicationId), out glamourerTime);
                                            }
                                            _frameworkTimings[objectKind][change] = glamourerTime;
                                            break;

                                        case PlayerChanges.Customize:
                                            if (hasScale)
                                            {
                                                _customizeIds[objectKind] = IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.CustomizePlus.SetBodyScaleOnFramework(characterIndex, decodedScale!), out customizeSetTime);
                                            }
                                            else if (_customizeIds.TryGetValue(objectKind, out var customizeId))
                                            {
                                                IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.CustomizePlus.RevertByIdFromFramework(customizeId), out customizeRevertTime);
                                                _customizeIds.Remove(objectKind);
                                            }
                                            _frameworkTimings[objectKind][change] = customizeRevertTime + customizeSetTime;
                                            break;

                                        case PlayerChanges.Heels:
                                            IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.Heels.SetOffsetForPlayerOnFramework(playerIndex, charaData.HeelsData), out heelsTime);
                                            _frameworkTimings[objectKind][change] = heelsTime;
                                            break;

                                        case PlayerChanges.Honorific:
                                            IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.Honorific.SetTitleOnFramework(playerIndex, honorificData), out honorificTime);
                                            _frameworkTimings[objectKind][change] = honorificTime;
                                            break;

                                        case PlayerChanges.Moodles:
                                            IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.Moodles.SetStatusOnFramework(playerAddress, charaData.MoodlesData), out moodlesTime);
                                            _frameworkTimings[objectKind][change] = moodlesTime;
                                            break;

                                        case PlayerChanges.Loci:
                                            if (!_lociRegistrations.GetValueOrDefault(objectKind, false))
                                            {
                                                _lociRegistrations[objectKind] = IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.Loci.RegisterActorOnFramework(characterAddress), out lociRegisterTime);
                                            }
                                            IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.Loci.SetActorManagerOnFramework(characterAddress, lociData), out lociSetTime);
                                            _frameworkTimings[objectKind][change] = lociRegisterTime + lociSetTime;
                                            break;

                                        case PlayerChanges.PetNames:
                                            IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.PetNames.SetPlayerDataOnFramework(playerIndex, charaData.PetNamesData), out petNamesTime);
                                            _frameworkTimings[objectKind][change] = petNamesTime;
                                            break;

                                        case PlayerChanges.ForcedRedraw:
                                            if (objectKind == ObjectKind.Player && dataApplication.PSyncSoundOnlyFallback is { } pendingFb)
                                            {
                                                if (!SoundOnlyVerifier.Shared.TryStartFallback(pendingFb) && pendingFb.IsCancelled)
                                                {
                                                    characterChanges.Remove(PlayerChanges.ForcedRedraw);
                                                    Logger.LogInformation("[{applicationId}] Sound-only fallback redraw for {pair} cancelled before starting: expected .scd loaded late ({path})",
                                                        applicationId, Pair.UserData.AliasOrUID, ApplyChangeSummary.TruncateGamePath(pendingFb.MatchedGamePath));
                                                    break;
                                                }
                                            }
                                            if (objectKind == ObjectKind.Player)
                                            {
                                                _charaHandler.IsRedrawingViaIpcRequest = true;
                                                redrawFlagSetHere = true;
                                            }
#if PSYNC_INTERNAL
                                            if (objectKind == ObjectKind.Player) EmoteSoundRestart.LogPoseDiag(Logger, "before-redraw", characterAddress, Pair.UserData.AliasOrUID);
#endif
                                            var redrawRequested = IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.Penumbra.RedrawOnFramework(Logger, applicationId, characterAddress), out redrawTime);
                                            if (!redrawRequested && objectKind == ObjectKind.Player)
                                            {
                                                _charaHandler.IsRedrawingViaIpcRequest = false;
                                                redrawFlagSetHere = false;

                                                throw new PairDataApplicationException(PairDataExceptionReason.IpcInvocationError, "Penumbra redraw request failed");
                                            }
                                            Pair.LastLoadedSoundSinceRedrawTime = null;
                                            _frameworkTimings[objectKind][change] = redrawTime;
                                            break;
                                    }

                                    lastFinishedUpdate = change;
                                }
                            },
                            out var actionFailureReason);

                        if (!groupValid)
                        {
                            failureReason = actionFailureReason;
                            failedChange = changes.Length > 0 ? changes[0] : PlayerChanges.ModFiles;

                            return false;
                        }
                        if (nonPlayerObjectAndNull)
                        {
                            return true;
                        }
                    }

                    return null;
                }

                bool playerIsStillValid;
                if (VierAIConfigStore.Current.SplitApplyAcrossFrames)
                {
                    playerIsStillValid = await ForkApplyChangeGroupsSplitAsync(changeGroup, needsPenumbraStage, RunGroup, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    playerIsStillValid = await _dalamudUtil.RunOnFrameworkThread(() =>
                    {
                        for (int i = 0; i < changeGroup.Length; i++)
                        {
                            if (changeGroup[i].Length == 0 && !(i == 0 && needsPenumbraStage))
                            {
                                continue;
                            }

                            var result = RunGroup(changeGroup[i]);
                            if (result.HasValue)
                            {
                                return result.Value;
                            }
                        }

                        return true;
                    }).ConfigureAwait(false);
                }

                if (!playerIsStillValid)
                {
                    Logger.LogWarning("[{applicationId}] Data application failed for {ident}/{objectKind}. Failed change: {failedChange} last completed change: {lastCompletedChange} reason: {failureReason}",
                        applicationId, Pair.HashedCID, objectKind, failedChange, lastFinishedUpdate, failureReason);

                    throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState,"Character data application deferred because the player changed or became unavailable.");
                }
                if (nonPlayerObjectAndNull)
                {
                    applyReachedEnd = true;
                    return penumbraApplied;
                }
                
                // we can't simply wait for the IsRedrawingViaIpcRequest to turn false because the character could become invalid
                // 1.15.6.410 (409 L1): one helper takes the LIVE set (a HashSet; the ordered snapshot is an array and does not compile here).
                if (CharacterChangeSet.ShouldWaitAfterRedraw(objectKind == ObjectKind.Player, characterChanges))
                {
                    try
                    {
                        // so we need to wait for it properly
                        await WaitForCharacterToDrawAsync(applicationId, objectKind, cancellationToken, _charaHandler).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (redrawFlagSetHere)
                        {
                            _charaHandler.IsRedrawingViaIpcRequest = false;
                            redrawFlagSetHere = false;
                        }
                    }

                    // Fork: the redraw rebuilds the skeleton, so Customize+ and Heels applied before it can land on a half-built
                    // model (long fingers, broken bones). Wait for the skeleton (max ~3s, timeout = proceed) and apply them once more.
                    if (VierAIConfigStore.Current.ReapplyScaleAfterRedraw)
                    {
                        await ReapplyScaleAndHeelsAfterRedrawAsync(applicationId, charaData, cancellationToken).ConfigureAwait(false);
                    }
                }
                applyReachedEnd = true;
            }
            finally
            {
                // 1.15.6.409 (408 I1): the redraw flag never stays set when the apply stops between the redraw request
                // and the wait (throw, cancel, or a failed change group).
                // 1.15.6.410 (409 L4): only when this apply set it; another apply's flag or a cutscene halt is left alone.
                if (redrawFlagSetHere && _charaHandler != null)
                {
                    _charaHandler.IsRedrawingViaIpcRequest = false;
                }
                // 1.15.6.409 (PFAF-10): an apply that did not finish drops its queued redraw. The 5:48 AM crash followed a
                // queued redraw for a player who had despawned going to the next player spawned at the same address.
                if (!applyReachedEnd)
                {
                    _ipcManager.Penumbra.CancelDeferredRedraws(applicationId);
                }
                else
                {
                    // 1.15.6.411 (410 L1): a finished apply ends any hold timer. A held (thrown) apply must not reset it,
                    // or the 60 s limit would restart on every retry; the timer is also keyed by the download task.
                    _psyncRedrawHold.Reset();
                }
                _dataApplicationGate.Release();
            }

            return penumbraApplied;
        }
        finally
        {
            Interlocked.Decrement(ref _pendingDataIpcCounts);
            Logger.LogTrace("Number of pending data applications via IPCs: {count}", Volatile.Read(ref _pendingDataIpcCounts));

            double totalIpcTime = customizeSetTime + customizeRevertTime + heelsTime + honorificTime +
                glamourerTime + moodlesTime + lociRegisterTime + lociSetTime + petNamesTime + redrawTime +
                penumbraAssignTempTime + penumbraSetManipTime + penumbraSetTempTime;

            double penumbraMods = penumbraAssignTempTime + penumbraSetManipTime + penumbraSetTempTime;
            double otherMods = customizeSetTime + customizeRevertTime + heelsTime + honorificTime +
                glamourerTime + moodlesTime + lociRegisterTime + lociSetTime + petNamesTime;

            if (totalIpcTime > 20d)
            {
                Logger.LogWarning("[{applicationId}] Total Data Application for {pair} took {time:F3}ms Penumbra manip: {manip:F3}ms other mods: {mods:F3}ms", 
                    applicationId, Pair.PairUIDName, totalIpcTime, penumbraMods, otherMods);
            }
            else
            {
                if (penumbraMods > 20d)
                {
                    Logger.LogWarning("[{applicationId}] Data Application for {pair} of Penumbra manip took {time:F3}ms", applicationId, Pair.PairUIDName, penumbraMods);
                }

                if (otherMods > 20d)
                {
                    Logger.LogWarning("[{applicationId}] Data Application for {pair} of mod data took {time:F3}ms", applicationId, Pair.PairUIDName, otherMods);
                }
            }

            Logger.LogTrace("[{applicationId}] Framework IPC times for {player} {objectKind}: PenumbraAssignTemp {PenumbraAssignTemp:F3}ms PenumbraSetTemp {PenumbraSetTemp:F3}ms PenumbraSetManip {PenumbraSetManip:F3}ms CustomizeSet {CustomizeSetMs:F3}ms CustomizeRevert {CustomizeRevertMs:F3}ms Heels {HeelsMs:F3}ms Honorific {HonorificMs:F3}ms Glamourer {GlamourerMs:F3}ms Moodles {MoodlesMs:F3}ms LociRegister {LociRegisterMs:F3}ms LociSet {LociSetMs:F3}ms PetNames {PetNamesMs:F3}ms Redraw {RedrawMs:F3}ms Total framework time: {TotalMs:F3}ms",
                applicationId, Pair.PairUIDName, objectKind, penumbraAssignTempTime, penumbraSetTempTime, penumbraSetManipTime, customizeSetTime, customizeRevertTime, heelsTime, honorificTime,
                glamourerTime, moodlesTime, lociRegisterTime, lociSetTime, petNamesTime, redrawTime, totalIpcTime);
        }
    }

    // 1.15.5.1414: at most one post-redraw Customize+/Heels reapply per character per window, and never two at once.
    private int _scaleReapplyInFlight;
    private long _lastScaleReapplyTick = long.MinValue / 2;
    private const long ScaleReapplyWindowMs = 3000;

    private async Task ReapplyScaleAndHeelsAfterRedrawAsync(Guid applicationId, CharacterData charaData, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _scaleReapplyInFlight, 1, 0) != 0)
        {
            Logger.LogDebug("[{applicationId}] Post-redraw C+/Heels reapply for {pair} skipped, one is already running", applicationId, Pair.PairUIDName);
            return;
        }
        try
        {
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastScaleReapplyTick) < ScaleReapplyWindowMs)
            {
                Logger.LogDebug("[{applicationId}] Post-redraw C+/Heels reapply for {pair} skipped, one ran in the last {ms} ms", applicationId, Pair.PairUIDName, ScaleReapplyWindowMs);
                return;
            }
            Interlocked.Exchange(ref _lastScaleReapplyTick, now);
            await ReapplyScaleAndHeelsAfterRedrawCoreAsync(applicationId, charaData, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _scaleReapplyInFlight, 0);
        }
    }

    private async Task ReapplyScaleAndHeelsAfterRedrawCoreAsync(Guid applicationId, CharacterData charaData, CancellationToken cancellationToken)
    {
        string? scale = null;
        if (charaData.CustomizePlusData.TryGetValue(ObjectKind.Player, out var encoded) && !string.IsNullOrEmpty(encoded))
        {
            scale = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        }
        var heels = charaData.HeelsData;
        bool doScale = scale != null && _ipcManager.CustomizePlus.APIAvailable;
        bool doHeels = !string.IsNullOrEmpty(heels);
        if (!doScale && !doHeels) return;

        await _dalamudUtil.ForkWaitForSkeletonReadyAsync(Pair.ContendId, 3000, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        // 1.15.6.444 (Blocker 2): continuation after ConfigureAwait(false) runs on the ThreadPool; dispatch onto the
        // framework thread before calling TryActOnFramework (which enforces EnsureIsOnFramework).
        string? failure = null;
        await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            if (cancellationToken.IsCancellationRequested) return;
            _dalamudUtil.TryActOnFramework(Pair.ContendId, (player, playerAddress) =>
            {
                if (doScale)
                {
                    var id = _ipcManager.CustomizePlus.SetBodyScaleOnFramework(player.ObjectIndex, scale!);
                    if (id != null) _customizeIds[ObjectKind.Player] = id;
                }
                if (doHeels)
                {
                    _ipcManager.Heels.SetOffsetForPlayerOnFramework(player.ObjectIndex, heels);
                }
            }, out failure);
        }).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        Logger.LogDebug("[{applicationId}] Post-redraw C+/Heels reapply for {pair}: scale={scale} heels={heels} {failure}", applicationId, Pair.PairUIDName, doScale, doHeels, failure ?? string.Empty);
    }
    private async Task<string?> WaitForCharacterToDrawAsync(Guid applicationId, ObjectKind objectKind, CancellationToken linkedToken, GameObjectHandler? charaHandler = null)
    {
        linkedToken.ThrowIfCancellationRequested();

        if (_charaHandler == null)
        {
            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Character data application deferred because the player became unavailable");
        }

        var result = await _dalamudUtil.WaitWhileCharacterIsDrawing(Logger, Pair.ContendId, objectKind, applicationId, 10000, linkedToken, charaHandler).ConfigureAwait(false);
        if (result == DrawWaitResult.Missing)
        {
            if (objectKind != ObjectKind.Player)
            {
                return null;
            }
            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, $"Draw wait for {objectKind} ended with {result}");
        }
        // I wanted to do DrawWaitResult.Ready above but you just have to sit and wait forever or just move on because loading with a ton of playes and the games culling
        // can cause some wicked player loading loops if we throw and retry over and over again with redraws

        return $"{Pair.PairUIDName}/{objectKind}";
    }

    private async Task<(List<FileReplacementData> MissingFiles, HashSet<string> LocallyPresentFiles, Dictionary<(string GamePath, string? Hash), string> ModdedDictionary)> TryCalculateModdedDictionary(Guid applicationBase, CharacterData charaData, CompressedAlternateUsage compressedAlternateUsage, ConcurrentDictionary<string, string> compressionSubstitutions, CancellationToken token)
    {
        Stopwatch st = Stopwatch.StartNew();
        List<FileReplacementData> missingFiles = [];
        HashSet<string> locallyPresentFiles = [];
        Dictionary<(string GamePath, string? Hash), string> moddedDictionary = [];
        Dictionary<(string GamePath, string? Hash), string> outputDict = [];
        List<FileReplacementData> replacementList = [];
        List<FileReplacementData> fileSwapList = [];
        HashSet<string> sourceHashes = new(StringComparer.Ordinal);
        HashSet<string> nonTextureHashes = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> invalidPaths = new(StringComparer.OrdinalIgnoreCase);
        int invalidReplacementCount = 0;

        foreach (var replacements in charaData.FileReplacements.Values)
        {
            foreach (var replacement in replacements)
            {
                if (!string.IsNullOrWhiteSpace(replacement.FileSwapPath))
                {
                    fileSwapList.Add(replacement);

                    continue;
                }

                if (string.IsNullOrWhiteSpace(replacement.Hash))
                {
                    invalidReplacementCount++;

                    foreach (var gamePath in replacement.GamePaths)
                    {
                        invalidPaths.Add(gamePath);
                    }

                    continue;
                }

                replacementList.Add(replacement);
                sourceHashes.Add(replacement.Hash);
                if (replacement.GamePaths.Length == 0 || replacement.GamePaths.Any(path => !path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) 
                && !path.EndsWith(".atex", StringComparison.OrdinalIgnoreCase)))
                {
                    nonTextureHashes.Add(replacement.Hash);
                }
            }
        }

        if (invalidReplacementCount > 0)
        {
            Logger.LogWarning("[BASE-{applicationBase}] Ignoring {count} replacement(s) without a hash or file swap path for {pair} Paths: {paths}",
                applicationBase, invalidReplacementCount, Pair.PairUIDName, string.Join(", ", invalidPaths));
        }

        try
        {
            if (compressedAlternateUsage != CompressedAlternateUsage.AlwaysSourceQuality
                && compressedAlternateUsage != CompressedAlternateUsage.CompressedNewDownloads
                && compressedAlternateUsage != CompressedAlternateUsage.AlwaysCompressed)
            {
                throw new ArgumentException("Invalid compressed alternate usage specified!", nameof(compressedAlternateUsage));
            }

            Dictionary<string, (bool Confirmed, string? AlternateHash)> alternateInfo = [];
            HashSet<string> initialLookupHashes = new(StringComparer.OrdinalIgnoreCase);

            if (compressedAlternateUsage == CompressedAlternateUsage.AlwaysSourceQuality)
            {
                initialLookupHashes.UnionWith(sourceHashes);
            }
            else
            {
                foreach (var sourceHash in sourceHashes)
                {
                    token.ThrowIfCancellationRequested();

                    if (nonTextureHashes.Contains(sourceHash))
                    {
                        alternateInfo[sourceHash] = (true, null);
                        initialLookupHashes.Add(sourceHash);

                        continue;
                    }

                    var confirmed = _compressedAlternateManager.TryGetCachedCompressedAlternate(sourceHash, out var alternateHash);
                    alternateInfo[sourceHash] = (confirmed, alternateHash);

                    if (compressedAlternateUsage == CompressedAlternateUsage.AlwaysCompressed && confirmed && alternateHash != null)
                    {
                        initialLookupHashes.Add(alternateHash);
                    }
                    else
                    {
                        initialLookupHashes.Add(sourceHash);
                    }
                }
            }

            var fileCachesByHash = await _fileDbManager.GetFirstFileCacheEntitiesByHashes(initialLookupHashes, token).ConfigureAwait(false);

            // filter out non-tex files and files smaller than 4KB since we're never going to have alternates for them anyway
            if (compressedAlternateUsage != CompressedAlternateUsage.AlwaysSourceQuality)
            {
                foreach (var sourceHash in sourceHashes)
                {
                    if (!nonTextureHashes.Contains(sourceHash) && fileCachesByHash.TryGetValue(sourceHash, out var sourceFileCache))
                    {
                        if (sourceFileCache != null && sourceFileCache.Size >= 0 && sourceFileCache.Size < 4096)
                        {
                            _compressedAlternateManager.SetCompressedAlternate(sourceHash, null, neverWillHaveAlternate: true);
                            alternateInfo[sourceHash] = (true, null);
                        }
                    }
                }
            }

            if (compressedAlternateUsage == CompressedAlternateUsage.CompressedNewDownloads)
            {
                HashSet<string> alternateHashesToLookup = new(StringComparer.OrdinalIgnoreCase);

                foreach (var sourceHash in sourceHashes)
                {
                    fileCachesByHash.TryGetValue(sourceHash, out var sourceFileCache);
                    var alternate = alternateInfo[sourceHash];

                    if (sourceFileCache == null && alternate.Confirmed && alternate.AlternateHash != null)
                    {
                        alternateHashesToLookup.Add(alternate.AlternateHash);
                    }
                }

                if (alternateHashesToLookup.Count > 0)
                {
                    var alternateFileCaches = await _fileDbManager.GetFirstFileCacheEntitiesByHashes(alternateHashesToLookup, token).ConfigureAwait(false);

                    foreach (var alternateFileCache in alternateFileCaches)
                    {
                        fileCachesByHash[alternateFileCache.Key] = alternateFileCache.Value;
                    }
                }
            }

            foreach (var item in replacementList)
            {
                token.ThrowIfCancellationRequested();

                var sourceHash = item.Hash;
                var selectedHash = sourceHash;
                var alternateSelected = false;

                fileCachesByHash.TryGetValue(sourceHash, out var fileCache);

                if (compressedAlternateUsage != CompressedAlternateUsage.AlwaysSourceQuality)
                {
                    var alternate = alternateInfo[sourceHash];
                    var useAlternate = alternate.Confirmed && alternate.AlternateHash != null
                        && (compressedAlternateUsage == CompressedAlternateUsage.AlwaysCompressed || fileCache == null);

                    if (useAlternate)
                    {
                        selectedHash = alternate.AlternateHash!;
                        alternateSelected = true;
                        compressionSubstitutions[sourceHash] = selectedHash;
                        fileCachesByHash.TryGetValue(selectedHash, out fileCache);

                        Logger.LogTrace("CompressSubstitution[{character}]: {path} is [{new}] instead of source [{old}] (TryCalculateModdedDictionary)",
                                PlayerName, string.Join(',', item.GamePaths), selectedHash, sourceHash);
                    }
                    else if (compressedAlternateUsage == CompressedAlternateUsage.AlwaysCompressed && !alternate.Confirmed)
                    {
                        if (fileCache != null)
                        {
                            Logger.LogTrace("CompressSubstitution[{character}]: sending {path} source [{old}] for re-download to check for alternates (TryCalculateModdedDictionary)",
                                    PlayerName, string.Join(',', item.GamePaths), sourceHash);

                            locallyPresentFiles.Add(sourceHash);
                        }

                        fileCache = null;
                    }
                }

                if (fileCache != null)
                {
                    if (!Path.HasExtension(fileCache.ResolvedFilepath))
                    {
                        fileCache = _fileDbManager.MigrateFileHashToExtension(fileCache, Path.GetExtension(item.GamePaths[0]).TrimStart('.'));
                        fileCachesByHash[selectedHash] = fileCache;
                    }

                    foreach (var gamePath in item.GamePaths)
                    {
                        outputDict[(gamePath, selectedHash)] = fileCache.ResolvedFilepath;
                    }
                }
                else
                {
                    Logger.LogTrace("Missing file: {hash}", selectedHash);

                    if (alternateSelected)
                    {
                        missingFiles.Add(new FileReplacementData()
                        {
                            GamePaths = item.GamePaths,
                            Hash = selectedHash,
                        });
                    }
                    else
                    {
                        missingFiles.Add(item);
                    }
                }
            }

            moddedDictionary = outputDict;

            foreach (var item in fileSwapList)
            {
                // 1.15.6.444 (Blocker 5): validate swap paths unconditionally (even if EnableValidationChecks is off).
                if (!ValidationUtils.IsValidFileSwapPath(item.FileSwapPath))
                {
                    Logger.LogWarning("[BASE-{appBase}] Skipping invalid file swap path {fileSwap} for {pair}", applicationBase, item.FileSwapPath, Pair.PairUIDName);
                    continue;
                }

                foreach (var gamePath in item.GamePaths)
                {
                    if (!ValidationUtils.IsValidSwapGamePath(gamePath))
                    {
                        Logger.LogWarning("[BASE-{appBase}] Skipping file swap with invalid game path {path} for {pair}", applicationBase, gamePath, Pair.PairUIDName);
                        continue;
                    }
                    Logger.LogTrace("[BASE-{appBase}] Adding file swap for {path}: {fileSwap}", applicationBase, gamePath, item.FileSwapPath);
                    moddedDictionary[(gamePath, null)] = item.FileSwapPath;
                }
            }
        }
        catch (OperationCanceledException)
        {
            locallyPresentFiles = [];
            Logger.LogDebug("[BASE-{appBase}] Calculation of replacements was cancelled", applicationBase);
        }
        catch (Exception ex)
        {
            locallyPresentFiles = [];
            Logger.LogError(ex, "[BASE-{appBase}] Something went wrong during calculation replacements", applicationBase);
        }

        st.Stop();
        Logger.LogDebug("[BASE-{appBase}] ModdedPaths calculated in {time}ms, missing files: {count}, total files: {total}",
            applicationBase, st.ElapsedMilliseconds, missingFiles.Count, moddedDictionary.Count);

        return (missingFiles, locallyPresentFiles, moddedDictionary);
    }

    /// <summary>
    /// Determines whether to use compressed alternate files for this pair.
    /// </summary>
    /// <returns></returns>
    private CompressedAlternateUsage ComputeCompressedAlternateUsage()
    {
        // whitelist check
        if (_performanceConfig.Current.UIDsToOverride
            .Exists(uid => string.Equals(uid, Pair.UserData.Alias, StringComparison.Ordinal) || string.Equals(uid, Pair.UserData.UID, StringComparison.Ordinal)))
        {
            return CompressedAlternateUsage.AlwaysSourceQuality;
        }

        // TODO: Implement finer-grained rules around whether this pair should use compressed alternate files
        return _performanceConfig.Current.TextureCompressionModeOrDefault;
    }

    // Do not call this from a RunOnFramwork Task!
    private async Task RevertCustomizationDataAsync(ObjectKind objectKind, string name, Guid applicationId, CancellationToken cancelToken)
    {
        Logger.LogDebug("[{applicationId}] Reverting all Customization for {alias}/{name} {objectKind}", applicationId, Pair.UserData.AliasOrUID, name, objectKind);

        if (_customizeIds.TryGetValue(objectKind, out var customizeId))
        {
            _customizeIds.Remove(objectKind);
        }

        await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            if (!_dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(Pair.ContendId, out var playerAddress, out _))
            {
                Logger.LogWarning("[{applicationId}] Reverting of {kind} for {pair} failed, no target address", applicationId, objectKind, Pair.PairUIDName);

                return;
            }

            if (objectKind == ObjectKind.Player)
            {
                Stopwatch stopwatch = Stopwatch.StartNew();
                Logger.LogDebug("[{applicationId}] Starting revert player for {name} on the framework thread.", applicationId, name);

                try
                {
                    _ipcManager.Glamourer.RevertOnFramework(Logger, applicationId, playerAddress);
                    _ipcManager.Heels.RestoreOffsetForPlayerFromFramework(playerAddress);
                    _ipcManager.CustomizePlus.RevertByIdFromFramework(customizeId);
                    _ipcManager.Honorific.ClearTitleFromFramework(playerAddress);
                    _ipcManager.Moodles.RevertStatusOnFramework(playerAddress);
                    _ipcManager.PetNames.ClearPlayerDataOnFramework(playerAddress);
                    _ipcManager.Loci.UnregisterActorFromFramework(playerAddress);
                    _ipcManager.Penumbra.RedrawOnFramework(Logger, applicationId, playerAddress);
                }
                finally
                {
                    stopwatch.Stop();
                    Logger.LogDebug("[{applicationId}] Finished revert player for {name} on the framework thread in {ms}ms", applicationId, name, stopwatch.ElapsedMilliseconds);
                }
            }
            else if (objectKind == ObjectKind.MinionOrMount)
            {
                var minionOrMount = _dalamudUtil.GetMinionOrMountPtrFromFramework(playerAddress);
                if (minionOrMount != nint.Zero)
                {
                    _ipcManager.CustomizePlus.RevertByIdFromFramework(customizeId);
                    _ipcManager.Loci.UnregisterBuddyFromFramework(name, minionOrMount);
                    _ipcManager.Glamourer.RevertOnFramework(Logger, applicationId, minionOrMount);
                    _ipcManager.Penumbra.RedrawOnFramework(Logger, applicationId, minionOrMount);
                }
            }
            else if (objectKind == ObjectKind.Pet)
            {
                var pet = _dalamudUtil.GetPetPtrFromFramework(playerAddress);
                if (pet != nint.Zero)
                {
                    _ipcManager.CustomizePlus.RevertByIdFromFramework(customizeId);
                    _ipcManager.Loci.UnregisterBuddyFromFramework(name, pet);
                    _ipcManager.Glamourer.RevertOnFramework(Logger, applicationId, pet);
                    _ipcManager.Penumbra.RedrawOnFramework(Logger, applicationId, pet);
                }
            }
            else if (objectKind == ObjectKind.Companion)
            {
                var companion = _dalamudUtil.GetCompanionPtrFromFramework(playerAddress);
                if (companion != nint.Zero)
                {
                    _ipcManager.CustomizePlus.RevertByIdFromFramework(customizeId);
                    _ipcManager.Loci.UnregisterBuddyFromFramework(name, companion);
                    _ipcManager.Glamourer.RevertOnFramework(Logger, applicationId, companion);
                    _ipcManager.Penumbra.RedrawOnFramework(Logger, applicationId, companion);
                }
            }

        }).ConfigureAwait(false);

        Pair.LastLoadedSoundSinceRedrawTime = null;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        Stopwatch stopwatch = Stopwatch.StartNew();
        SetUploading(isUploading: false);
        var name = Pair.PlayerName;
        Logger.LogDebug("Disposing {name} ({user})", name, Pair);
        try
        {
            Guid applicationId = Guid.NewGuid();
            _psyncDisposed = true; // 1.15.6.415 (414 audit L-2)
            // 1.15.6.442: pair handler disposed (offline/removed/unload/disconnect); prune live texture-cap stats.
            MareSynchronos.Services.TextureCap.TextureCapService.Instance?.OnPairUnloaded(Pair.UserData.UID);
            SoundOnlyVerifier.Shared.Supersede(Pair.ContendId); // 415 (L-2): end a sound-only wait so it cannot reapply after dispose
            PSyncSupersedeSoundOnlyFallback();
            PSyncCancelAutoHeal(); // 1.15.6.215
            _dataApplicationCancellationTokenSource?.CancelDispose();
            _dataApplicationCancellationTokenSource = null;
            _downloadManager.Dispose();

            if (!string.IsNullOrEmpty(name))
            {
                Mediator.Publish(new EventMessage(new Event(name, Pair.UserData, nameof(PairDataApplicationHandler), EventSeverity.Informational, "Disposing User")));
            }

            // THIS IS REQUIRED else the plugin unload will lock the game (feel free to fix)
            if (_lifetime.ApplicationStopping.IsCancellationRequested) return;

            if (_dalamudUtil is { IsZoning: false, IsInCutscene: false } && !string.IsNullOrEmpty(name))
            {
                Logger.LogTrace("[{applicationId}] Restoring state for {name} ({OnlineUser})", applicationId, name, Pair.UserPair);

                if (_penumbraCollection != null)
                {
                    Logger.LogDebug("[{applicationId}] Removing Temp Collection for {name} ({user})", applicationId, name, Pair.UserPair);
                    _dalamudUtil.RunOnFrameworkThread(() =>
                    {
                        _ipcManager.Penumbra.RemoveTemporaryCollectionOnFramework(Logger, applicationId, _penumbraCollection.Value);

                    }).GetAwaiter().GetResult();
                }

                if (!Pair.IsVisible)
                {
                    Logger.LogDebug("[{applicationId}] Restoring Glamourer for {name} ({user})", applicationId, name, Pair.UserPair);
                    _dalamudUtil.RunOnFrameworkThread(() =>
                    {
                        _ipcManager.Glamourer.RevertByNameOnFramework(Logger, name, applicationId);

                    }).GetAwaiter().GetResult();
                }
                else
                {
                    using var cts = new CancellationTokenSource();
                    cts.CancelAfter(TimeSpan.FromSeconds(60));

                    Logger.LogInformation("[{applicationId}] CachedData is null {isNull}, contains things: {contains}",
                        applicationId, _cachedData == null, _cachedData?.FileReplacements.Any() ?? false);

                    foreach (KeyValuePair<ObjectKind, List<FileReplacementData>> item in _cachedData?.FileReplacements ?? _pendingData?.FileReplacements ?? [])
                    {
                        try
                        {
                            // NOTE: THIS CAN FREEZE THE GAME - Archon, can you give me any details on this comment?
                            RevertCustomizationDataAsync(item.Key, name, applicationId, cts.Token).GetAwaiter().GetResult();
                        }
                        catch (InvalidOperationException ex)
                        {
                            Logger.LogWarning(ex, "Failed disposing player (not present anymore?)");
                            // TODO: a tracking service to try and revert these players again once seen
                            break;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error on disposal of {name}", name);
            // TODO: a tracking service to try and revert these players again once seen
        }
        finally
        {
            _penumbraCollection = null;
            SetPairCharacterData(null);
            stopwatch.Stop();
            Logger.LogDebug("Disposing {name} complete in {elapsedMs}ms", name, stopwatch.ElapsedMilliseconds);
        }
    }

    private async Task ReloadAndLockVanillaState(Guid applicationBase)
    {
        if (Interlocked.Exchange(ref _isRedrawVanillaRunning, 1) == 1)
        {
            return;
        }

        await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            try
            {
                if (!_dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(Pair.ContendId, out var address, out var index))
                {
                    return;
                }
                _ipcManager.Glamourer.RevertOnFramework(Logger, applicationBase, address);
                var charState = _ipcManager.Glamourer.GetCharacterCustomizationOnFramework(index);
                _ipcManager.Glamourer.ApplyAllOnFramework(index, charState, Guid.NewGuid());
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "[BASE-{appbase}] Filter task failed for {player}", applicationBase, this);
            }
            finally
            {
                Interlocked.Exchange(ref _isRedrawVanillaRunning, 0);
            }
        }).ConfigureAwait(false);
    }

    // this is old and needs updating
    private void CheckForVanillaLoadingOfPair()
    {
        if (!Pair.IsVisible)
        {
            Logger.LogTrace("Vanilla check pair not visible");
        }

        var applicationBase = Guid.NewGuid();

        Logger.LogInformation("[BASE-{appbase}] Filtering enabled; scheduling penumbra/glamourer apply for {player}", applicationBase, this);

        _ = ReloadAndLockVanillaState(applicationBase);
    }

    private bool IsVanillaEnforced()
    {
        bool filterBiDiPairs = _configService.Current.DoFilteringBidirectionDirectPairs;
        bool isDirectPaired = Pair.IndividualPairStatus == IndividualPairStatus.Bidirectional;
        bool overrideFilterPair = !filterBiDiPairs && isDirectPaired;

        bool overrideFilterUid = _configService.Current.UIDsToOverrideFilter.Contains(Pair.UserData.UID, StringComparer.OrdinalIgnoreCase)
            || _configService.Current.UIDsToOverrideFilter.Contains(Pair.UserData.Alias, StringComparer.OrdinalIgnoreCase);

        return (_configService.Current.FilterMods && !overrideFilterPair && !overrideFilterUid);
    }

    private void UpdateCachedAddonData(AddonPlugin addonPlugin, CharacterData characterData)
    {
        lock (_cachedDataLock)
        {
            if (addonPlugin == AddonPlugin.Heels)
            {
                _cachedData!.HeelsData = characterData.HeelsData;
            }
            else if (addonPlugin == AddonPlugin.Honorific)
            {
                _cachedData!.HonorificData = characterData.HonorificData;
            }
            else if (addonPlugin == AddonPlugin.Moodles)
            {
                _cachedData!.MoodlesData = characterData.MoodlesData;
            }
            else if (addonPlugin == AddonPlugin.Loci)
            {
                _cachedData!.LociData = characterData.LociData;
            }
            else if (addonPlugin == AddonPlugin.PetNames)
            {
                _cachedData!.PetNamesData = characterData.PetNamesData;
            }
            else
            {
                throw new InvalidDataException("Got an unknown AddonPlugin type!");
            }
            PSyncCachedDataChanged();
        }
    }

    /// <summary>1.15.6.210: drops every .scd entry except the whitelisted game paths (an entry keeps only those paths).</summary>
    private static List<FileReplacementData> PSyncKeepWhitelistedSounds(List<FileReplacementData> list)
    {
        var result = new List<FileReplacementData>(list.Count);
        foreach (var f in list)
        {
            if (!f.GamePaths.Any(p => p.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))) { result.Add(f); continue; }
            var kept = f.GamePaths.Where(p => p.EndsWith(".scd", StringComparison.OrdinalIgnoreCase) && NoiseFilter.IsWhitelisted(p)).ToArray();
            if (kept.Length == 0) continue;
            f.GamePaths = kept; // data is a deep clone of the received data
            result.Add(f);
        }
        return result;
    }

    private CharacterData? RemoveNotSyncedFiles(CharacterData? data)
    {
        Logger.LogTrace("Removing not synced files");
        if (data == null)
        {
            Logger.LogTrace("Nothing to remove");
            return data;
        }

        // permissions
        bool disableIndividualAnimations = Pair.UserPair.OtherPermissions.IsDisableAnimations() || Pair.UserPair.OwnPermissions.IsDisableAnimations();
        bool disableIndividualVFX = Pair.UserPair.OtherPermissions.IsDisableVFX() || Pair.UserPair.OwnPermissions.IsDisableVFX();
        bool disableIndividualSounds = Pair.UserPair.OtherPermissions.IsDisableSounds() || Pair.UserPair.OwnPermissions.IsDisableSounds();

        // global filtering
        bool filterBiDiPairs = _configService.Current.DoFilteringBidirectionDirectPairs;
        bool isDirectPaired = Pair.UserPair.IndividualPairStatus == IndividualPairStatus.Bidirectional;
        bool overrideFilterPair = !filterBiDiPairs && isDirectPaired;

        bool overrideFilterUid = _configService.Current.UIDsToOverrideFilter.Contains(Pair.UserPair.User.UID, StringComparer.OrdinalIgnoreCase)
            || _configService.Current.UIDsToOverrideFilter.Contains(Pair.UserPair.User.Alias, StringComparer.OrdinalIgnoreCase);

        Logger.LogTrace("Disable: Sounds: {disableIndividualSounds}, Anims: {disableIndividualAnims}; " +
            "VFX: {disableGroupSounds}", disableIndividualSounds, disableIndividualAnimations, disableIndividualVFX);

        // global filtering
        bool filterAnimations = _configService.Current.FilterAnimations;
        bool filterSounds = _configService.Current.FilterSounds;
        bool filterVfx = _configService.Current.FilterVfx;
        bool filterMinionsMounts = _configService.Current.FilterMinionsAndMounts;
        bool filterPets = _configService.Current.FilterPets;

        // zonesync filtering
        bool filterZoneSyncAnimations = _zoneSyncConfig.Current.ZoneSyncFilterAnimations;
        bool filterZoneSyncSounds = _zoneSyncConfig.Current.ZoneSyncFilterSounds;
        bool filterZoneSyncVfx = _zoneSyncConfig.Current.ZoneSyncFilterVfx;

        bool zoneSyncFiltering = Pair.IsZoneSyncOnlyPair && (filterZoneSyncAnimations || filterZoneSyncSounds || filterZoneSyncVfx);
        bool hasDisabledIndevidual = disableIndividualAnimations || disableIndividualSounds || disableIndividualVFX;
        bool hasDisabledViaFilter = filterAnimations || filterSounds || filterVfx || filterMinionsMounts || filterPets;
        bool filterUserPerms = hasDisabledViaFilter && !overrideFilterUid && !overrideFilterPair;
        if (filterUserPerms || hasDisabledIndevidual || zoneSyncFiltering)
        {
            Logger.LogTrace("Data cleaned up: Animations disabled: {disableAnimations}, Sounds disabled: {disableSounds}, VFX disabled: {disableVFX}",
                disableIndividualAnimations, disableIndividualSounds, disableIndividualVFX);
            foreach (var objectKind in data.FileReplacements.Select(k => k.Key))
            {
                // 1.15.6.210: a sounds-only mute YOU set (direct, syncshell (the server folds it into your pair permissions) or the
                // blacklist auto-mute) keeps .scd files matching the Noises whitelist. Their own "disable sounds", the global sound
                // filter and the zone-sync sound filter still strip every sound. A full pause applies nothing at all.
                bool stripAllSounds = (filterUserPerms && filterSounds) || Pair.UserPair.OtherPermissions.IsDisableSounds()
                    || (zoneSyncFiltering && filterZoneSyncSounds);
                if (stripAllSounds)
                    data.FileReplacements[objectKind] = data.FileReplacements[objectKind]
                        .Where(f => !f.GamePaths.Any(p => p.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))) // 1.15.6.211 (Q4)
                        .ToList();
                else if (disableIndividualSounds)
                    data.FileReplacements[objectKind] = PSyncKeepWhitelistedSounds(data.FileReplacements[objectKind]);
                if (((filterUserPerms && filterAnimations) || disableIndividualAnimations || (zoneSyncFiltering && filterZoneSyncAnimations)) && objectKind != ObjectKind.MinionOrMount)
                    data.FileReplacements[objectKind] = data.FileReplacements[objectKind]
                        .Where(f => !f.GamePaths.Any(p => p.EndsWith("tmb", StringComparison.OrdinalIgnoreCase) || p.EndsWith("pap", StringComparison.OrdinalIgnoreCase)))
                        .ToList();
                if ((filterUserPerms && filterVfx) || disableIndividualVFX || (zoneSyncFiltering && filterZoneSyncVfx))
                    data.FileReplacements[objectKind] = data.FileReplacements[objectKind]
                        .Where(f => !f.GamePaths.Any(p => p.EndsWith("atex", StringComparison.OrdinalIgnoreCase) || p.EndsWith("avfx", StringComparison.OrdinalIgnoreCase)))
                        .ToList();
                if (filterUserPerms && filterMinionsMounts && objectKind == ObjectKind.MinionOrMount)
                    data.FileReplacements[objectKind] = [];
                if (filterUserPerms && filterPets && (objectKind == ObjectKind.Pet || objectKind == ObjectKind.Companion))
                    data.FileReplacements[objectKind] = [];
            }
        }

        PSyncStripBlacklistedSounds(data); // 1.15.6.217: auto-mute blacklisted on = blacklisted .scd files are not applied
        return data;
    }
}
