using MareSynchronos.API.Data.Extensions;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Configurations;
using MareSynchronos.PlayerData.Factories;
using MareSynchronos.PlayerData.Handlers;
using MareSynchronos.Services;
using MareSynchronos.Services.Events;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.ServerConfiguration;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.PlayerData.Pairs;

public sealed class PairHandler : DisposableMediatorSubscriberBase
{
    private readonly DalamudUtilService _dalamudUtil;
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly ServerConfigurationManager _serverConfigManager;

    private GameObjectHandler? _charaHandler;
    private volatile bool _isVisible;

    public PairHandler(ILogger<PairHandler> logger, Pair pair,
        GameObjectHandlerFactory gameObjectHandlerFactory,
        DalamudUtilService dalamudUtil, MareMediator mediator,
        ServerConfigurationManager serverConfigManager, MareConfigService configService
        ) : base(logger, mediator)
    {
        Pair = pair;
        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        _dalamudUtil = dalamudUtil;
        _serverConfigManager = serverConfigManager;

        if (!configService.Current.DebugDisableSoundIndicators)
        {
            // Fork perf: registered with PairSoundRouter in Initialize (one lookup per sound load instead of a broadcast).
            _soundHandler = OnPenumbraResourceLoaded;
        }

        // Fork: poll the emote loop state of visible pairs for the sound activity indicator (throttled inside).
        Mediator.Subscribe<FrameworkUpdateMessage>(this, (_) =>
        {
            var nowTick = Environment.TickCount64;
            bool visible = IsVisible && _charaHandler != null;
            // Fork perf: check the poll throttle before the object table lookup (PlayerCharacter) so throttled frames cost nothing.
            // Not-visible pairs still go through Poll every frame so an active loop ends as soon as they leave view.
            if (visible && nowTick < Pair.SoundNextPollTick) return;
            if (SoundActivity.Poll(Pair, visible ? PlayerCharacter : nint.Zero, nowTick, _dalamudUtil))
                Mediator.Publish(new PairSoundActiveChangedMessage(Pair));
        });
    }

    public bool IsVisible
    {
        get => _isVisible;
        private set
        {
            if (_isVisible != value)
            {
                _isVisible = value;
                // Fork: end the sound ACTIVE/loop state as soon as the character unloads.
                if (!value && SoundActivity.OnUnloaded(Pair)) Mediator.Publish(new PairSoundActiveChangedMessage(Pair));
                if (value) SoundActivity.OnBecameVisible(Pair);
                string text = "User Visibility Changed, now: " + (_isVisible ? "Is Visible" : "Is not Visible");
                Mediator.Publish(new EventMessage(new Event(PlayerName, Pair.UserData, nameof(PairHandler), EventSeverity.Informational, text)));
                Mediator.Publish(new RefreshUiMessage());
            }
        }
    }
    public bool IsModelReady => IsVisible && (_charaHandler?.ModelReady ?? false);
    public Pair Pair { get; private set; }
    public GameObjectHandler? CharacterHandler => _charaHandler;
    public nint PlayerCharacter => _dalamudUtil.IsOnFrameworkThread && IsVisible && _dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(Pair.ContendId, out var address, out _) ? address : nint.Zero;
    public ulong PlayerCharacterId => _charaHandler?.PlayerCharacterId ?? 0;
    public string? PlayerName { get; private set; }
    public ulong ContentId => _charaHandler?.ContentId ?? 0;
    public string PlayerNameHash => Pair.HashedCID;
    public override string ToString()
    {
        return Pair == null ? base.ToString() ?? string.Empty : Pair.UserData.AliasOrUID + ":" + PlayerName + ":" + (IsVisible ? "HasChar" : "NoChar");
    }

    // Fork: sound load callback registered with PairSoundRouter (null when sound indicators are disabled).
    private readonly Action<PenumbraSoundResourceLoadMessage>? _soundHandler;
    private ulong _soundContentId;

    public async Task Initialize(string name, ulong contendId)
    {
        if (_soundHandler != null) { _soundContentId = contendId; PairSoundRouter.Register(contendId, _soundHandler); }
        _charaHandler = await _gameObjectHandlerFactory.Create(ObjectKind.Player, () =>
        {
            _dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(contendId, out var address, out _);

            return address;
        }, contendId, isOwnObject: false).ConfigureAwait(false);
        PlayerName = name;
        _serverConfigManager.AutoPopulateNoteForUid(Pair.UserData.UID, name);
    }

    public void UpdateVisibility(bool visible)
    {
        IsVisible = visible;
    }

    private void OnPenumbraResourceLoaded(PenumbraSoundResourceLoadMessage resourceLoad)
    {
        if (!_dalamudUtil.IsOnFrameworkThread || !IsVisible || resourceLoad.ContentId != Pair.ContendId)
        {
            return;
        }
        // 1.15.6.204: while you muted this pair, their sound requests still arrive (raw for a stripped .scd, redirected to the
        // mute target for VFX-bound ones). Report them for the opt-in auto-unmute on a whitelisted sound.
        // 1.15.6.205: also for pairs the blacklist auto-mute muted, so their quiet timer sees banned sounds still playing.
        if (Pair.UserPair != null && Pair.UserPair.OwnPermissions.IsDisableSounds()
            && (MareSynchronos.Services.VierAIConfigStore.Current.NoisesAutoUnmuteWhitelisted
                || MareSynchronos.UI.Components.NoiseAutoMute.IsTracked(Pair.UserData.UID))
            && PSyncForeignSounds.IsMutedPairSound(Pair, resourceLoad.GamePath, resourceLoad.FilePath))
        {
            Mediator.Publish(new PairMutedSoundPlayedMessage(Pair, resourceLoad.GamePath));
        }
        // 1.15.6.206: a request redirected to the mute target (blacklist silencing or a mute) plays nothing: not a noise.
        // Record it so the main-window Noises list can still show them with the mute reason.
        if (PSyncForeignSounds.IsMuteTarget(resourceLoad.FilePath))
        {
            SoundActivity.OnMutedPlaySeen(Pair, DateTimeOffset.UtcNow);
            return;
        }
        // Next build: only the pair's own synced sound files count (see SoundActivity.IsOwnSound).
        // 1.15.5.1704: other .scd loads on this object count too when PSyncForeignSounds says so (referenced by the pair's
        // applied .tmb/.pap/.avfx, or a redirected .scd under vfx/); they also feed the pair's mute redirects.
        var own = !resourceLoad.Raw && SoundActivity.IsOwnSound(Pair, resourceLoad.GamePath);
        if (!own)
        {
            if (!PSyncForeignSounds.Counts(Pair, resourceLoad.GamePath, resourceLoad.FilePath, resourceLoad.Raw)) return;
            Pair.PSyncObserveForeignSound(resourceLoad.GamePath);
            if (!PSyncForeignSounds.IsDiskPath(resourceLoad.FilePath))
            {
                // 1.15.6.205: not on disk. Checked against the game data: missing = a failed load that plays nothing (custom
                // paths their data does not contain) and is not a noise; present = a game file, channel from its real bus.
                var gameSrc = string.IsNullOrEmpty(resourceLoad.FilePath) ? resourceLoad.GamePath : ScdInfo.NormalizePath(resourceLoad.FilePath);
                var gameGamePath = resourceLoad.GamePath;
                var gameFilePath = resourceLoad.FilePath;
                var gameAt = DateTimeOffset.UtcNow;
                var known = ScdInfo.TryGetGameInfo(gameSrc);
                if (known != null)
                {
                    ApplySoundLoad(gameGamePath, gameFilePath, gameAt, known.Value);
                    return;
                }
                _ = ScdInfo.ClassifyGameFileAsync(gameSrc).ContinueWith(t =>
                {
                    var result = t.Status == TaskStatus.RanToCompletion ? t.Result : new ScdClass(true, false, 0);
                    _ = _dalamudUtil.RunOnFrameworkThread(() =>
                    {
                        if (_charaHandler == null || !IsVisible) return;
                        ApplySoundLoad(gameGamePath, gameFilePath, gameAt, result);
                    });
                }, TaskScheduler.Default);
                return;
            }
        }

        // Fork: sound activity state machine and Noise makers window.
        // 1210: the SCD header decides failed / short / looping / long (cached; read off the game thread the first time).
        // A failed load (file missing or unreadable) never counts as noise; it is only remembered for the tooltip.
        var filePath = resourceLoad.FilePath;
        var gamePath = resourceLoad.GamePath;
        var loadedAt = DateTimeOffset.UtcNow;
        var info = ScdInfo.TryGetInfo(filePath);
        if (info != null)
        {
            ApplySoundLoad(gamePath, filePath, loadedAt, info.Value);
            return;
        }
        _ = ScdInfo.ClassifyInfoAsync(filePath).ContinueWith(t =>
        {
            var result = t.Status == TaskStatus.RanToCompletion ? t.Result : ScdClass.Failed;
            _ = _dalamudUtil.RunOnFrameworkThread(() =>
            {
                if (_charaHandler == null || !IsVisible) return;
                ApplySoundLoad(gamePath, filePath, loadedAt, result);
            });
        }, TaskScheduler.Default);
    }

    private void ApplySoundLoad(string gamePath, string filePath, DateTimeOffset loadedAt, ScdClass info)
    {
        if (!info.Valid)
        {
            // Next build: never replaces ACTIVE/FADING; a path failing repeatedly is ignored for a while (SoundActivity).
            var recorded = SoundActivity.OnSoundLoadFailed(Pair, gamePath, loadedAt);
            Logger.LogDebug("Sound load for {pair} ignored as failed{rec}: {gamePath} -> {filePath}", Pair.UserData.AliasOrUID,
                recorded ? string.Empty : " (not recorded)", gamePath, filePath);
            return;
        }
        SoundActivity.OnSoundLoadSucceeded(Pair, gamePath);
        Pair.LastLoadedSoundSinceRedrawTime = loadedAt;
        Pair.LastLoadedSoundSinceRedraw = filePath;
        if (info.Sustained) Pair.SoundLastSustained = new SustainedSound(gamePath, filePath); // 1.15.6.206: unmute restore (207: one record)
        var activeChanged = SoundActivity.OnSoundLoaded(Pair, loadedAt, info);
        Mediator.Publish(new PairSoundLoadedMessage(Pair, gamePath, filePath, info.Channels, info.UnmappedBus, info.Sustained)); // 1.15.6.202: None -> by game path
        if (activeChanged) Mediator.Publish(new PairSoundActiveChangedMessage(Pair));
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        Mediator.Publish(new PairOfflineMessage(Pair));
        if (_soundHandler != null) PairSoundRouter.Unregister(_soundContentId, _soundHandler);
        // Fork: the Pair outlives this handler; don't leave it stuck in ACTIVE/looping (the poll stops with the handler).
        if (SoundActivity.OnUnloaded(Pair)) Mediator.Publish(new PairSoundActiveChangedMessage(Pair));

        var name = PlayerName;
        Logger.LogDebug("Disposing {name} ({user})", name, Pair);
        try
        {
            _charaHandler?.Dispose();
            _charaHandler = null;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error on disposal of {name}", name);
        }
        finally
        {
            PlayerName = null;
        }
    }
}
