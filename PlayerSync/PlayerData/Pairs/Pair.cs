using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.API.Dto.User;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.PlayerData.Factories;
using MareSynchronos.Services.Events;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.ServerConfiguration;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace MareSynchronos.PlayerData.Pairs;

public class Pair
{
    private readonly ILogger<Pair> _logger;
    private readonly PairHandlerFactory _cachedPlayerFactory;
    private readonly PairDataApplicationHandlerFactory _pairDataApplicationHandlerFactory;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly MareConfigService _configService;
    private readonly MareMediator _mediator;

    private readonly SemaphoreSlim _creationSemaphore = new(1);

    private OnlineUserIdentDto? _onlineUserIdentDto = null;
    private bool? _hasProfile = null;

    public Pair(ILogger<Pair> logger, UserFullPairDto userPair, PairHandlerFactory cachedPlayerFactory, PairDataApplicationHandlerFactory pairDataApplicationHandlerFactory,
        MareMediator mediator, ServerConfigurationManager serverConfigurationManager, MareConfigService mareConfigService)
    {
        _logger = logger;
        UserPair = userPair;
        _cachedPlayerFactory = cachedPlayerFactory;
        _pairDataApplicationHandlerFactory = pairDataApplicationHandlerFactory;
        _serverConfigurationManager = serverConfigurationManager;
        _configService = mareConfigService;
        _mediator = mediator;
    }

    public bool HasCachedPlayer => CachedPlayer != null && !string.IsNullOrEmpty(CachedPlayer.PlayerName) && _onlineUserIdentDto != null;
    public bool HasDataHandler => DataHandler != null;
    public bool HasCachedData => DataHandler?.HasCachedData ?? false;
    public IndividualPairStatus IndividualPairStatus => UserPair.IndividualPairStatus;
    public bool IsDirectlyPaired => IndividualPairStatus != IndividualPairStatus.None;
    public bool IsOneSidedPair => IndividualPairStatus == IndividualPairStatus.OneSided;
    public bool IsOnline { get; set; } = false;
    public bool IsModelReady => CachedPlayer?.IsModelReady ?? false;
    public bool IsPaired => IndividualPairStatus == IndividualPairStatus.Bidirectional || UserPair.Groups.Any();
    public bool IsZoneSyncOnlyPair => IndividualPairStatus != IndividualPairStatus.Bidirectional && UserPair.Groups.All(g => g.StartsWith(Constants.GroupZoneSyncPrefix));
    public bool IsPaused => UserPair.OwnPermissions.IsPaused();

    public bool IsVisible => CachedPlayer?.IsVisible ?? false;
    public bool CanApplyModdedData => HasCachedPlayer && HasDataHandler && IsVisible && IsModelReady && !HasDataApplicationTaskRunning &&
        DateTimeOffset.UtcNow - LastDataApplicationTime > TimeSpan.FromMilliseconds(250) && !MareSynchronos.Services.PSyncCrowd.HoldsApply(this);
    public string? PlayerName => CachedPlayer?.PlayerName ?? string.Empty;
    public string PairUIDName => $"{UserData.UID}:{(string.IsNullOrWhiteSpace(PlayerName) ? "NULLPLAYER" : PlayerName)}";
    public ConcurrentDictionary<string, string> ActiveCompressionRedirects => DataHandler?.ActiveCompressionRedirects ?? [];
    public bool HasDataApplicationTaskRunning => DataHandler?.HasDataApplicationTaskRunning ?? false;
    public long PendingDataSequenceNumber => DataHandler?.PendingDataSequenceNumber ?? 0;
    public long LastAppliedDataBytes => DataHandler?.LastAppliedDataBytes ?? -1;
    public DateTimeOffset LastDataApplicationTime => DataHandler?.LastDataApplicationTime ?? DateTimeOffset.MinValue;
    public IReadOnlyDictionary<ObjectKind, ConcurrentDictionary<PlayerChanges, double>>? DataApplicationTiming => DataHandler?.DataApplicationTiming;
    public ConcurrentDictionary<string, string> MissingFiles => DataHandler?.MissingFiles ?? [];
    // 1.15.5.1703: last mod-file apply (game path -> file), for the sync info dump.
    public IReadOnlyDictionary<string, string>? PSyncLastAppliedModPaths => DataHandler?.PSyncLastAppliedModPaths;
    public IReadOnlySet<string>? PSyncLastAppliedSwapPaths => DataHandler?.PSyncLastAppliedSwapPaths;
    public DateTimeOffset? PSyncLastAppliedModPathsAt => DataHandler?.PSyncLastAppliedModPathsAt;
    // 1.15.5.1704: non-own sounds (PSyncForeignSounds)
    public IReadOnlySet<string>? PSyncReferencedScdPaths => DataHandler?.PSyncReferencedScdPaths;
    public IReadOnlySet<string>? PSyncReceivedScdPaths => DataHandler?.PSyncReceivedScdPaths; // 1.15.6.204
    /// <summary>1.15.6.424: the last data this player sent holds a sound on the Noises whitelist (for the download priority option).</summary>
    public bool PSyncHasWhitelistedSound => DataHandler?.PSyncHasWhitelistedSound ?? false;
    /// <summary>1.15.6.443: track incoming .scd paths early (before not-drawn deferral checks) so whitelisted-sound pairs get tier 0 immediately.</summary>
    public void PSyncTrackWhitelistedSounds(CharacterData? data) => DataHandler?.PSyncTrackWhitelistedSounds(data);
    /// <summary>1.15.6.425: this download hash is one of the pair's sound files.</summary>
    public bool PSyncIsSoundFile(string hash) => DataHandler?.PSyncIsSoundFile(hash) ?? false;
    public IReadOnlyCollection<string> PSyncMuteRedirectPaths => DataHandler?.PSyncMuteRedirectPaths ?? [];
    public void PSyncObserveForeignSound(string gamePath) => DataHandler?.PSyncObserveForeignSound(gamePath);
    public void PSyncUpdateMuteRedirects() => DataHandler?.PSyncUpdateMuteRedirects();
    public bool PSyncTryUpdateMuteRedirectsNow() => DataHandler?.PSyncTryUpdateMuteRedirectsNow() ?? true; // 1.15.6.207
    public long LastAppliedDataTris { get; set; } = -1;
    public long LastAppliedApproximateVRAMBytes { get; set; } = -1;
    public int LastAppliedCompressedAlternates { get; set; } = -1;
    /// <summary>Base height in cm from customize + RSP, the same source the height auto-pause filter uses. Null if unknown.</summary>
    public float? LastAppliedBaseHeightCm { get; set; }
    /// <summary>SimpleHeels DefaultOffset converted to cm. Null if heels data is missing or unreadable.</summary>
    public float? LastAppliedHeelsOffsetCm { get; set; }
    public DateTimeOffset? LastLoadedSoundSinceRedrawTime { get; set; } = null;
    public string LastLoadedSoundSinceRedraw { get; set; } = string.Empty;
    public string HashedCID => _onlineUserIdentDto?.Ident ?? string.Empty;
    // 1.15.5.1410: kept after MarkOffline (a paused pair goes offline and loses its ident and cached player), so the
    // right-click auto-pause override can still find a paused pair by the clicked character's hashed content id or name.
    public string LastKnownHashedCID { get; private set; } = string.Empty;
    public string LastKnownPlayerName { get; private set; } = string.Empty;

    /// <summary>1.15.5.1411: forget the remembered identity once the pause is lifted (auto-unpause on expiry or any unpause
    /// confirmed by the server), at the same moment the pause reason and expiry are removed.</summary>
    public void ClearLastKnownIdentity()
    {
        LastKnownHashedCID = string.Empty;
        LastKnownPlayerName = string.Empty;
        MareSynchronos.Services.VierAITempPauses.Remove(UserData.UID);
    }
    public ulong ContendId => CachedPlayer?.ContentId ?? 0;

    // Fork: sound activity state machine, see Services/SoundActivity.cs.
    private DateTimeOffset? _soundStateSince;
    /// <summary>When the current sound state began: sound load while ACTIVE, or the start of the fade. Setting null resets the sound state.</summary>
    public DateTimeOffset? SoundStateSince
    {
        get => _soundStateSince;
        set
        {
            _soundStateSince = value;
            if (value == null)
            {
                SoundState = MareSynchronos.Services.SoundState.None;
                SoundLoopHasSound = false;
                SoundLastLoadAt = null;
                SoundMutedPlayAt = null;
            }
        }
    }
    public MareSynchronos.Services.SoundState SoundState { get; set; } = MareSynchronos.Services.SoundState.None;
    public bool SoundInLoop { get; set; }
    public bool SoundLoopHasSound { get; set; }
    /// <summary>Fork: was making noise when muted (for the unmute restore mark).</summary>
    public bool SoundNoisyAtMute { get; set; }
    /// <summary>Last time a muted, mute-target-redirected sound request was seen for this pair. Not a noise (no sound plays), but the main-window Noises list can show them with the mute reason.</summary>
    public DateTimeOffset? SoundMutedPlayAt { get; set; }
    /// <summary>1.15.6.206: game/file path of the last sustained (looping or long) sound loaded for the pair, re-recorded by an
    /// unmute restore so the Noises tooltip shows the sound the restored ACTIVE state stands for.
    /// 1.15.6.207: one immutable record (was two separately written strings that a background read could tear).</summary>
    public MareSynchronos.Services.SustainedSound? SoundLastSustained { get => Volatile.Read(ref _soundLastSustained); set => Volatile.Write(ref _soundLastSustained, value); }
    private MareSynchronos.Services.SustainedSound? _soundLastSustained;
    /// <summary>Fork: .scd game paths in the pair's last applied data; loads outside it are not their own sound (null = nothing applied yet).</summary>
    public HashSet<string>? SoundOwnScdPaths { get; set; }
    public DateTimeOffset? SoundLastLoadAt { get; set; }
    /// <summary>Fork 1205: last loaded sound was sustained (looping or long).</summary>
    public bool SoundLastLoadSustained { get; set; }
    /// <summary>Fork 1205: ACTIVE from one-shot sounds ends at this time (null = sustained, lasts while emoting).</summary>
    public DateTimeOffset? SoundActiveUntil { get; set; }
    public long SoundNextPollTick { get; set; }
    /// <summary>Fork 1210: estimated length (s) of the last successfully loaded sound and whether it has loop points.</summary>
    public double SoundLastLoadSeconds { get; set; }
    public bool SoundLastLoadLooped { get; set; }
    /// <summary>The last sound loaded while the character was in an emote loop (a song tied to that emote).</summary>
    public bool SoundLastLoadInLoop { get; set; }
    /// <summary>Why the current fade started (loopEnded, oneShot, timeEnded, soundRemoved, moved), or null.</summary>
    public string? SoundEndReason { get; set; }
    /// <summary>Position when a song outside an emote started (a move ends it), or null.</summary>
    public System.Numerics.Vector3? SoundSongPos { get; set; }
    /// <summary>Fork 1210: mode + emote id of the loop the pair is in (a different loop starts the sound check over).</summary>
    public int SoundLoopKey { get; set; }
    /// <summary>Fork 1210: last time one of the pair's sound files failed to load (ignored for ACTIVE; tooltip only).</summary>
    public DateTimeOffset? SoundLastFailedAt { get; set; }
    /// <summary>Next build: when the current fade first started (a repeating one-shot may extend the fade only up to one extra fade length past this).</summary>
    public DateTimeOffset? SoundFadeFirstStart { get; set; }
    /// <summary>Next build: consecutive failed loads per sound game path, and until when a repeatedly failing path is ignored.</summary>
    public Dictionary<string, (int Count, DateTimeOffset? IgnoredUntil)> SoundFailedPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    public nint Address => CachedPlayer?.PlayerCharacter ?? nint.Zero;
    public UserData UserData => UserPair.User;
    public ulong PlayerCharacterId => CachedPlayer?.PlayerCharacterId ?? ulong.MaxValue;
    public UserFullPairDto UserPair { get; set; }
    public PairHandler? CachedPlayer { get; private set; }
    private PairDataApplicationHandler? DataHandler { get; set; }

    public bool HasProfile
    {
        get
        {
            if (_hasProfile == null)
                return UserPair.User.HasProfile ?? false;

            return _hasProfile.Value;
        }
        set
        {
            _hasProfile = value;
        }
    }

    public override string ToString()
    {
        return UserData.AliasOrUID + ":" + PlayerName + ":" + (IsVisible ? "HasChar" : "NoChar");
    }

    public void UpdateVisibility(bool visible)
    {
        CachedPlayer?.UpdateVisibility(visible);
        DataHandler?.UpdateVisibility(visible);
    }

    public async Task Initialize(string playerName, ulong contendId)
    {
        await _creationSemaphore.WaitAsync().ConfigureAwait(false);
        bool hadErrors = false;
        try
        {
            CreateCachedPlayer();
            CreateDataHandler();
            var cachedPlayer = CachedPlayer;
            if (cachedPlayer != null && !string.IsNullOrEmpty(playerName))
            {
                await cachedPlayer.Initialize(playerName, contendId).ConfigureAwait(false);
                var dataHandler = DataHandler;
                if (dataHandler != null)
                {
                    var handler = cachedPlayer.CharacterHandler;
                    if (handler != null)
                    {
                        await dataHandler.Initialize(handler).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to Initialize pair!");
            hadErrors = true;
            try
            {
                DataHandler?.Dispose();
                CachedPlayer?.Dispose();
            }
            finally
            {
                DataHandler = null;
                CachedPlayer = null;
            }

            throw;
        }
        finally
        {
            _creationSemaphore.Release();
        }
        if (!hadErrors)
        {
            _mediator.Publish(new EventMessage(new DataApplicationEvent(Guid.Empty, DataApplicationStatus.Waiting, PlayerName, UserData,
                nameof(Initialize), EventSeverity.Informational, $"Initialized {PairUIDName}, waiting for data from pair...")));
        }
    }

    public Dictionary<PlayerChanges, bool> GetPairPlayerChanges()
    {
        return DataHandler?.GetPairPlayerChanges() ?? [];
    }

    public CharacterData? GetCopyOfPairCharacterData()
    {
        return DataHandler?.GetCopyOfPairCharacterData();
    }

    /// <summary>1.15.5.1226: hash of the cached data, without copying it (worked out once per data change).</summary>
    public string? PSyncGetCachedDataHash()
    {
        return DataHandler?.PSyncGetCachedDataHash();
    }

    public Task<Dictionary<ObjectKind, List<FileReplacementData>>?> TryGetMissingFileReplacementData()
    {
        return DataHandler!.TryGetMissingFileReplacementData();
    }

    public bool TryStartFullDataApplication(Guid applId, bool overwriteRunningApplication = false)
    {
        return DataHandler?.TryStartDataApplication(applId, overwriteRunningApplication) ?? false;
    }

    public void EndDataApplication(Guid appId)
    {
        if (DataHandler != null)
        {
            DataHandler.EndDataApplcation(appId);
        }
    }

    public void ApplyAddonPluginUpdate(OnlineUserCharaDataDto data)
    {
        //if (CachedPlayer == null || DataHandler == null || _configService.Current.FilterMods) // don't try and apply addon data since the cachedData will be null (and we don't want to anyway)
        if (CachedPlayer == null || DataHandler == null)
        {
            return;
        }

        _ = DataHandler.HandleOptionalPluginDataAsync(data.AddonPlugin!.Value, data.CharaData);
    }

    public Task ApplyDataAsync(Guid applicationBase, OnlineUserCharaDataDto data, long sequence, CancellationToken topLevelToken, bool forced = false)
    {
        if (CachedPlayer == null || DataHandler == null)
        {
            _logger.LogDebug("Called to apply player data but CachedPlayer is null: {player} or DataHandler is null: {hanlder}", CachedPlayer == null, DataHandler == null);

            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, $"Cannot apply data for {PairUIDName}, no cached player exists!");
        }

        return DataHandler.ApplyCharacterDataAsync(applicationBase, data.CharaData, sequence, topLevelToken, forced);
    }

    /// <summary>
    /// Reapply Last Data from a menu or button: forced, and never skipped by the duplicate-apply debounce.
    /// 1.15.6.423: while another application for this pair runs, the reapply is queued for when it ends (not dropped).
    /// Returns false only when there is nothing to reapply.
    /// </summary>
    public bool ReapplyCachedDataByUser()
    {
        if (!HasCachedData) return false;
        DataHandler?.ForkBypassDebounceOnce();
        if (DataHandler?.PSyncQueueReapplyIfBusy(byUser: true) == true) return true;
        ReapplyCachedData(forced: true);
        return true;
    }

    /// <summary>1.15.6.423: queue a cached reapply for when the running application ends (forced if any queued request was); false when none is running.
    /// 1.15.6.440 (B1): preserves Light and CapRefresh flags (Full wins over Light).</summary>
    public bool QueueReapplyIfBusy(bool force = true, bool light = false, bool capRefresh = false)
        => DataHandler?.PSyncQueueReapplyIfBusy(force: force, light: light, capRefresh: capRefresh) ?? false;

    /// <summary>1.15.6.424 (423 audit I-2): drop the user-reapply flags when a queued or started reapply stops without applying.</summary>
    public void ClearUserReapplyFlags() => DataHandler?.ForkClearUserReapplyFlags();
    /// <summary>1.15.6.443: supersede any pending sound-only fallback redraw when a reapply is dropped.</summary>
    public void PSyncSupersedeSoundOnlyFallback() => DataHandler?.PSyncSupersedeSoundOnlyFallback();

    /// <summary>1.15.5.1217: revert this pair's applied mods (budget hold / block) but keep their data for a later reapply.</summary>
    public async Task ReleaseAppliedDataAsync(string why)
    {
        await _creationSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            var old = DataHandler;
            if (old == null) return;
            var data = old.PSyncGetAnyData();
            _logger.LogInformation("PSync: reverting {pair} ({why})", PairUIDName, why);
            if (_onlineUserIdentDto == null) return;
            // Audit L3: build the replacement first and swap it in, so DataHandler is never null for other callers.
            var dataHandler = _pairDataApplicationHandlerFactory.Create(this);
            DataHandler = dataHandler;
            old.Dispose();
            var charaHandler = CachedPlayer?.CharacterHandler;
            if (dataHandler != null && charaHandler != null)
            {
                await dataHandler.Initialize(charaHandler).ConfigureAwait(false);
            }
            if (data != null) dataHandler?.PSyncSeedPendingData(data);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PSync: failed to revert {pair}", PairUIDName);
        }
        finally
        {
            _creationSemaphore.Release();
        }
    }

    /// <summary>1.15.5.1217: drop this pair's files from the PSync cache and download + apply them again.</summary>
    public async Task<int> ForceRedownloadAsync()
    {
        var handler = DataHandler;
        if (handler == null) return 0;
        var removed = await handler.PSyncForceRedownloadAsync().ConfigureAwait(false);
        ReapplyCachedDataByUser();
        return removed;
    }

    /// <summary>1.15.5.1218: hashes this pair currently uses (cached or pending data), for shared-file checks.</summary>
    /// <summary>1.15.6.217: a Noises list edit or the blacklist auto-mute option changed which of this pair's sounds are stripped.</summary>
    public bool PSyncBlacklistStripOutdated() => DataHandler?.PSyncBlacklistStripOutdated() ?? false;

    /// <summary>1.15.6.425: the blacklist strip applies to this pair (auto-mute blacklisted on, no hand unmute override).</summary>
    public bool PSyncBlacklistStripIsActive() => DataHandler?.PSyncBlacklistStripIsActive() ?? false;

    /// <summary>1.15.6.425: own, referenced and observed sound paths of this pair (framework thread).</summary>
    public List<string> PSyncSoundPathsForBlacklist() => DataHandler?.PSyncSoundPathsForBlacklist() ?? [];

    /// <summary>1.15.6.425: a blacklist edit newly blocks a sound this pair may be playing: forced reapply with a redraw now, so a sound
    /// that is already playing stops (the strip and the redirects alone only affect the next load). Queued if an apply is running.</summary>
    public void PSyncSilenceBlacklistedNow()
    {
        if (!HasCachedData) return;
        DataHandler?.PSyncArmBlacklistSilence();
        ReapplyCachedData(forced: true);
    }

    /// <summary>1.15.6.424: the strip signature of the applied data (blacklisted sounds removed), null before the first apply.</summary>
    public string? PSyncAppliedStripSignature => DataHandler?.PSyncAppliedStripSignature;

    /// <summary>1.15.6.424: a load of this sound plays nothing because the blacklist auto-mute removed it from the applied data.</summary>
    public bool PSyncIsStrippedPath(string gamePath) => DataHandler?.PSyncIsStrippedPath(gamePath) ?? false;

    /// <summary>1.15.6.215: files skipped on this pair's last apply because they are blocked (hash -> game path).</summary>
    public IReadOnlyCollection<KeyValuePair<string, string>> PSyncGetSkippedBadFiles() => DataHandler?.PSyncGetSkippedBadFiles() ?? [];

    public IEnumerable<string> PSyncGetFileHashes()
    {
        var data = DataHandler?.PSyncGetAnyData();
        if (data == null) return Array.Empty<string>();
        return data.FileReplacements.SelectMany(k => k.Value).Select(r => r.Hash).Where(h => !string.IsNullOrWhiteSpace(h));
    }

    /// <summary>1.15.6.426: <paramref name="caller"/> is logged (INF) for a forced reapply, so every redraw source shows in the log.</summary>
    public void ReapplyCachedData(bool forced = false, [CallerMemberName] string caller = "")
    {
        if (HasCachedData)
        {
            _mediator.Publish(new ReapplyCachedPairDataMessage(this, forced, caller));
        }
        else
        {
            // 1.15.6.440 (V3): if dropped before publishing, clear any armed one-shot reapply flags.
            ClearUserReapplyFlags();
            PSyncSupersedeSoundOnlyFallback();
        }
    }

    /// <summary>1.15.6.426 (PFAF-26): a forced reapply that is "light" when nothing changed (visibility return, crowd-hold lift,
    /// sweep): Glamourer, Customize+, heels and the other plugin data are sent again, but no mods and no redraw, as long as the data
    /// is the applied data and the character is still drawn with the pair's temp collection. Otherwise it is a full forced reapply.</summary>
    public void ReapplyCachedDataLight([CallerMemberName] string caller = "")
    {
        if (HasCachedData)
        {
            _mediator.Publish(new ReapplyCachedPairDataMessage(this, Force: true, Caller: caller, Light: true));
        }
    }

    /// <summary>1.15.6.426: remember what a reapply request asks for (light, cap refresh, full) until the next cached apply.</summary>
    public void PSyncNoteReapplyRequest(bool force, bool light, bool capRefresh) => DataHandler?.PSyncNoteReapplyRequest(force, light, capRefresh);

    /// <summary>1.15.6.426: the texture cap job changed this pair's caps (see PairDataApplicationHandler.PSyncTextureCapRefresh).</summary>
    public void PSyncTextureCapRefresh(bool gearChanged, bool bodyChanged, bool fromSettings)
        => DataHandler?.PSyncTextureCapRefresh(gearChanged, bodyChanged, fromSettings);

    public Task ApplyCachedDataAync(Guid applicationBase, CancellationToken topLevelToken, bool forceApplyCustomization = false)
    {
        if (CachedPlayer == null || DataHandler == null)
        {
            _logger.LogDebug("Called to apply player data but CachedPlayer is null: {player} or DataHandler is null: {hanlder}", CachedPlayer == null, DataHandler == null);

            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Pair was in an invalid state during cached data application");
        }

        return DataHandler.ApplyCachedCharacterDataASync(applicationBase, topLevelToken, forceApplyCustomization);
    }

    public bool SetOnlinePlayerDto(OnlineUserIdentDto? dto = null)
    {
        _creationSemaphore.Wait();

        try
        {
            if (CachedPlayer != null)
            {
                return true;
            }

            if (dto == null && _onlineUserIdentDto == null)
            {
                CachedPlayer?.Dispose();
                CachedPlayer = null;
                DataHandler?.Dispose();
                DataHandler = null;

                return false;
            }
            if (dto != null)
            {
                _onlineUserIdentDto = dto;
                if (!string.IsNullOrEmpty(dto.Ident)) LastKnownHashedCID = dto.Ident;
            }
        }
        finally
        {
            _creationSemaphore.Release();
        }

        return true;
    }

    public string? GetNote()
    {
        return _serverConfigurationManager.GetNoteForUid(UserData.UID);
    }

    public string GetPauseReason()
    {
        return PauseReasonText.FromPauseReason(_serverConfigurationManager.GetPauseReasonForUid(UserData.UID));
    }

    public string GetPlayerNameHash()
    {
        return CachedPlayer != null ? CachedPlayer.PlayerNameHash : HashedCID ?? string.Empty;
    }

    public bool HasAnyConnection()
    {
        return UserPair.Groups.Any() || UserPair.IndividualPairStatus != IndividualPairStatus.None;
    }

    public void MarkOffline(bool wait = true)
    {
        if (wait)
            _creationSemaphore.Wait();

        try
        {
            var dataHandler = DataHandler;
            DataHandler = null;
            dataHandler?.Dispose();

            var player = CachedPlayer;
            if (!string.IsNullOrEmpty(_onlineUserIdentDto?.Ident)) LastKnownHashedCID = _onlineUserIdentDto!.Ident;
            if (!string.IsNullOrEmpty(player?.PlayerName)) LastKnownPlayerName = player!.PlayerName!;
            CachedPlayer = null;
            player?.Dispose();

            _onlineUserIdentDto = null;
            IsOnline = false;
        }
        finally
        {
            if (wait)
                _creationSemaphore.Release();
        }
    }

    public void SetNote(string note)
    {
        _serverConfigurationManager.SetNoteForUid(UserData.UID, note);
    }

    internal void SetIsUploading()
    {
        DataHandler?.SetUploading();
    }

    private void CreateCachedPlayer()
    {
        if (CachedPlayer != null || _onlineUserIdentDto == null)
        {
            return;
        }

        CachedPlayer?.Dispose();
        _logger.LogTrace("Creating cached player for {pair}", HashedCID);
        CachedPlayer = _cachedPlayerFactory.Create(this);
    }

    private void CreateDataHandler()
    {
        if (DataHandler != null || _onlineUserIdentDto == null)
        {
            return;
        }

        DataHandler?.Dispose();
        _logger.LogTrace("Creating data handler for {pair}", HashedCID);
        DataHandler = _pairDataApplicationHandlerFactory.Create(this);
    }
}
