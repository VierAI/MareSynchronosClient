using Dalamud.Plugin;
using Dalamud.Plugin.Ipc.Exceptions;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.PlayerData.Handlers;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using Penumbra.Api.Helpers;
using Penumbra.Api.IpcSubscribers;

namespace MareSynchronos.Interop.Ipc;

public sealed class IpcCallerPenumbra : DisposableMediatorSubscriberBase, IIpcCaller
{
    private readonly IDalamudPluginInterface _pi;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly MareMediator _mareMediator;
    private bool _shownPenumbraUnavailable = false;
    private string? _penumbraModDirectory;
    public string? ModDirectory
    {
        get => _penumbraModDirectory;
        private set
        {
            if (!string.Equals(_penumbraModDirectory, value, StringComparison.Ordinal))
            {
                _penumbraModDirectory = value;
                _mareMediator.Publish(new PenumbraDirectoryChangedMessage(_penumbraModDirectory));
            }
        }
    }

    private readonly EventSubscriber _penumbraDispose;
    private readonly EventSubscriber<nint, string, string> _penumbraGameObjectResourcePathResolved;
    private readonly EventSubscriber _penumbraInit;
    private readonly EventSubscriber<ModSettingChange, Guid, string, bool> _penumbraModSettingChanged;
    private readonly EventSubscriber<nint, int> _penumbraObjectIsRedrawn;
    private readonly AddTemporaryMod _penumbraAddTemporaryMod;
    private readonly AssignTemporaryCollection _penumbraAssignTemporaryCollection;
    private readonly GetCollectionForObject _penumbraGetCollectionForObject; // 1.15.6.426
    private readonly ConvertTextureFile _penumbraConvertTextureFile;
    private readonly CreateTemporaryCollection _penumbraCreateNamedTemporaryCollection;
    private readonly GetEnabledState _penumbraEnabled;
    private readonly GetPlayerMetaManipulations _penumbraGetMetaManipulations;
    private readonly RedrawObject _penumbraRedraw;
    private readonly DeleteTemporaryCollection _penumbraRemoveTemporaryCollection;
    private readonly RemoveTemporaryMod _penumbraRemoveTemporaryMod;
    private readonly GetModDirectory _penumbraResolveModDir;
    private readonly GetModPath _penumbraGetModPath;
    private readonly GetModList _penumbraGetModList;
    private readonly ResolvePlayerPathsAsync _penumbraResolvePaths;
    private readonly GetGameObjectResourcePaths _penumbraResourcePaths;

    public IpcCallerPenumbra(ILogger<IpcCallerPenumbra> logger, IDalamudPluginInterface pi, DalamudUtilService dalamudUtil, MareMediator mareMediator) : base(logger, mareMediator)
    {
        _pi = pi;
        _dalamudUtil = dalamudUtil;
        _mareMediator = mareMediator;
        _penumbraInit = Initialized.Subscriber(pi, PenumbraInit);
        _penumbraDispose = Disposed.Subscriber(pi, PenumbraDispose);
        _penumbraResolveModDir = new GetModDirectory(pi);
        _penumbraGetModList = new GetModList(pi);
        _penumbraGetModPath = new GetModPath(pi);
        _penumbraRedraw = new RedrawObject(pi);
        _penumbraObjectIsRedrawn = GameObjectRedrawn.Subscriber(pi, RedrawEvent);
        _penumbraGetMetaManipulations = new GetPlayerMetaManipulations(pi);
        _penumbraRemoveTemporaryMod = new RemoveTemporaryMod(pi);
        _penumbraAddTemporaryMod = new AddTemporaryMod(pi);
        _penumbraCreateNamedTemporaryCollection = new CreateTemporaryCollection(pi);
        _penumbraRemoveTemporaryCollection = new DeleteTemporaryCollection(pi);
        _penumbraAssignTemporaryCollection = new AssignTemporaryCollection(pi);
        _penumbraGetCollectionForObject = new GetCollectionForObject(pi);
        _penumbraResolvePaths = new ResolvePlayerPathsAsync(pi);
        _penumbraEnabled = new GetEnabledState(pi);
        _penumbraModSettingChanged = ModSettingChanged.Subscriber(pi, (change, arg1, arg, b) =>
        {
            if (change == ModSettingChange.EnableState)
                _mareMediator.Publish(new PenumbraModSettingChangedMessage());
        });
        _penumbraConvertTextureFile = new ConvertTextureFile(pi);
        _penumbraResourcePaths = new GetGameObjectResourcePaths(pi);
        _penumbraGameObjectResourcePathResolved = GameObjectResourcePathResolved.Subscriber(pi, ResourceLoaded);

        CheckAPI();
        CheckModDirectory();

        Mediator.Subscribe<FrameworkUpdateMessage>(this, (_) => { _redrawsThisFrame = 0; if (!_pendingSoundLoads.IsEmpty) DrainPendingSoundLoads(); PSyncRefreshSoundAddressMap(); if (!_pendingRawSoundLoads.IsEmpty) DrainPendingRawSoundLoads(); ProcessDeferredRedraws(); });

        Mediator.Subscribe<PenumbraRedrawCharacterMessage>(this, (msg) =>
        {
            _penumbraRedraw.Invoke(msg.Character.ObjectIndex, RedrawType.AfterGPose);
        });

        Mediator.Subscribe<DalamudLoginMessage>(this, (msg) => _shownPenumbraUnavailable = false);
    }

    public bool APIAvailable { get; private set; } = false;

    public void CheckAPI()
    {
        bool penumbraAvailable = false;
        try
        {
            var penumbraVersion = (_pi.InstalledPlugins
                .FirstOrDefault(p => string.Equals(p.InternalName, "Penumbra", StringComparison.OrdinalIgnoreCase))
                ?.Version ?? new Version(0, 0, 0, 0));
            penumbraAvailable = penumbraVersion >= new Version(1, 2, 0, 22);
            try
            {
                penumbraAvailable &= _penumbraEnabled.Invoke();
            }
            catch
            {
                penumbraAvailable = false;
            }
            _shownPenumbraUnavailable = _shownPenumbraUnavailable && !penumbraAvailable;
            APIAvailable = penumbraAvailable;
        }
        catch
        {
            APIAvailable = penumbraAvailable;
        }
        finally
        {
            if (!penumbraAvailable && !_shownPenumbraUnavailable)
            {
                _shownPenumbraUnavailable = true;
                _mareMediator.Publish(new NotificationMessage("Penumbra inactive",
                    "Your Penumbra installation is not active or out of date. Update Penumbra and/or the Enable Mods setting in Penumbra to continue to use PlayerSync. If you just updated Penumbra, ignore this message.",
                    NotificationType.Error));
            }
        }
    }

    public IReadOnlyDictionary<string, string> GetMods()
    {
        if (!APIAvailable) return new Dictionary<string, string>(StringComparer.Ordinal);

        try
        {
            return _penumbraGetModList.Invoke();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not read the Penumbra mod list");
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    public void CheckModDirectory()
    {
        string? modDirectory;
        try
        {
            modDirectory = _penumbraResolveModDir.Invoke();
        }
        catch (IpcNotReadyError)
        {
            modDirectory = null;
        }

        ModDirectory = modDirectory?.ToLowerInvariant() ?? string.Empty;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        //_redrawManager.Cancel();

        _penumbraModSettingChanged.Dispose();
        _penumbraGameObjectResourcePathResolved.Dispose();
        _penumbraDispose.Dispose();
        _penumbraInit.Dispose();
        _penumbraObjectIsRedrawn.Dispose();
    }

    public Guid? AssignTemporaryCollection(ILogger logger, Guid collName, int idx)
    {
        if (!APIAvailable)
        {
            return null;
        }

        var retAssign = _penumbraAssignTemporaryCollection.Invoke(collName, idx, forceAssignment: true);
        logger.LogTrace("Assigning Temp Collection {collName} to index {idx}, Success: {ret}", collName, idx, retAssign);

        return collName;
    }

    /// <summary>1.15.6.426: the collection Penumbra draws this object with right now (temporary collections included), or null
    /// when the object is not valid or Penumbra can't be asked. Used to tell whether a pair that came back into view is still drawn
    /// with its temp collection, so its reapply can skip the redraw.</summary>
    public Guid? GetEffectiveCollectionOnFramework(int index)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!APIAvailable) return null;
        try
        {
            var (valid, _, effective) = _penumbraGetCollectionForObject.Invoke(index);
            return valid ? effective.Id : null;
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Penumbra GetCollectionForObject failed for index {idx}", index);
            return null;
        }
    }

    public bool AssignTemporaryCollectionOnFramework(Guid collId, ushort index)
    {
        _dalamudUtil.EnsureIsOnFramework();

        return APIAvailable && _penumbraAssignTemporaryCollection.Invoke(collId, index, forceAssignment: true) == PenumbraApiEc.Success;
    }

    public async Task ConvertTextureFiles(ILogger logger, Dictionary<string, string[]> textures, IProgress<(string, int)> progress, CancellationToken token)
    {
        if (!APIAvailable) return;

        _mareMediator.Publish(new HaltScanMessage(nameof(ConvertTextureFiles)));
        int currentTexture = 0;
        foreach (var texture in textures)
        {
            if (token.IsCancellationRequested) break;

            progress.Report((texture.Key, ++currentTexture));

            logger.LogInformation("Converting Texture {path} to {type}", texture.Key, TextureType.Bc7Tex);
            var convertTask = _penumbraConvertTextureFile.Invoke(texture.Key, texture.Key, TextureType.Bc7Tex, mipMaps: true);
            await convertTask.ConfigureAwait(false);
            if (convertTask.IsCompletedSuccessfully && texture.Value.Any())
            {
                foreach (var duplicatedTexture in texture.Value)
                {
                    logger.LogInformation("Migrating duplicate {dup}", duplicatedTexture);
                    try
                    {
                        File.Copy(texture.Key, duplicatedTexture, overwrite: true);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Failed to copy duplicate {dup}", duplicatedTexture);
                    }
                }
            }
        }
        _mareMediator.Publish(new ResumeScanMessage(nameof(ConvertTextureFiles)));

        await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            var player = _dalamudUtil.GetPlayerCharacter();
            if (player != null)
            {
                _penumbraRedraw.Invoke(player.ObjectIndex, setting: RedrawType.Redraw);
            }
        }).ConfigureAwait(false);
    }

    public async Task<Guid> CreateTemporaryCollectionAsync(ILogger logger, string uid)
    {
        if (!APIAvailable) return Guid.Empty;

        return await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            var collectionName = $"Mare_{uid}";

            // New requirement in API6: provide an identity string.
            var identity = "PlayerSync";

            var ec = _penumbraCreateNamedTemporaryCollection.Invoke(identity, collectionName, out var collId);

            if (ec != PenumbraApiEc.Success || collId == Guid.Empty)
            {
                logger.LogError("CreateTemporaryCollection failed: {Ec} (identity: {Identity}, name: {Name})",
                    ec, identity, collectionName);
                return Guid.Empty;
            }

            logger.LogTrace("Created Temp Collection {Name}, GUID: {Id}", collectionName, collId);
            return collId;
        }).ConfigureAwait(false);
    }

    public Guid CreateTemporaryCollectionOnFramework(ILogger logger, string uid)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!APIAvailable)
        {
            return Guid.Empty;
        }
        var ec = _penumbraCreateNamedTemporaryCollection.Invoke("PlayerSync", $"Mare_{uid}", out var collId);
        if (ec != PenumbraApiEc.Success || collId == Guid.Empty)
        {
            logger.LogError("CreateTemporaryCollection failed: {Ec} for {Uid}", ec, uid);

            return Guid.Empty;
        }

        return collId;
    }

    public Dictionary<string, HashSet<string>>? GetCharacterDataOnFramework(ushort index)
    {
        _dalamudUtil.EnsureIsOnFramework();

        return APIAvailable ? _penumbraResourcePaths.Invoke(index)[0] : null;
    }


    public string GetMetaManipulationsOnFramework()
    {
        if (!APIAvailable)
        {
            return string.Empty;
        }

        try
        {
            return _penumbraGetMetaManipulations.Invoke();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Penumbra IPC failed!");

            return string.Empty;
        }
    }

    // Fork crash guard: redraw requests by object address. Pending = sent to Penumbra, waiting for GameObjectRedrawn.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, DateTime> _pendingRedraws = new();
    // Deferred = skipped because the object was mid-draw; retried on the framework thread until it is drawn.
    // 1.15.6.409 (PFAF-10): each queued redraw remembers which object it was queued for (EntityId + ObjectIndex). The game
    // reuses object addresses, so a redraw queued for a player who despawned must not go to whoever spawns at that address.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, (Guid ApplicationId, DateTime Since, uint EntityId, ushort ObjectIndex)> _deferredRedraws = new();
    private static readonly TimeSpan PendingRedrawTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DeferredRedrawTimeout = TimeSpan.FromSeconds(10);
    // 1.15.5.1414: at most one follow-up (deferred) redraw per character per window. Later requests in the window are
    // merged into one that goes out when the window ends, so the newest state still gets drawn but redraws cannot storm.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, DateTime> _lastFollowUpRedraw = new();
    private static readonly TimeSpan FollowUpRedrawWindow = TimeSpan.FromSeconds(3);

    private static unsafe CharacterRedrawBlock GetRedrawBlock(nint address)
    {
        var gameObject = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)address;
        if (gameObject->DrawObject == null) return CharacterRedrawBlock.NoDrawObject;
        var model = gameObject->GetCharacterBase();
        if (model == null) return CharacterRedrawBlock.NoDrawObject;
        if (model->HasModelInSlotLoaded != 0 || model->HasModelFilesInSlotLoaded != 0) return CharacterRedrawBlock.Loading;
        return CharacterRedrawBlock.None;
    }

    private enum CharacterRedrawBlock { None, NoDrawObject, Loading }

    private static unsafe bool IsQueuedObjectStillThere(nint address, uint entityId, ushort objectIndex)
    {
        var gameObject = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)address;
        return RedrawTargetCheck.IsSameObject(entityId, objectIndex, gameObject->EntityId, gameObject->ObjectIndex);
    }

    public unsafe bool RedrawOnFramework(ILogger logger, Guid applicationId, nint address)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!APIAvailable || _dalamudUtil.IsZoning || address == nint.Zero)
        {
            return false;
        }

        if (_pendingRedraws.TryGetValue(address, out var sentAt) && DateTime.UtcNow - sentAt < PendingRedrawTimeout)
        {
            // The earlier redraw may already be loading files from the previous collection state (e.g. mid outfit change), so folding into it can leave stale or missing parts. Queue one follow-up redraw for after it completes.
            logger.LogDebug("[{applicationId}] Redraw for object {address:X} queued, previous redraw still pending", applicationId, address);
            QueueDeferredRedraw(address, applicationId);
            return true;
        }

        var block = GetRedrawBlock(address);
        if (block != CharacterRedrawBlock.None)
        {
            logger.LogDebug("[{applicationId}] Redraw for object {address:X} deferred, object is {block}", applicationId, address, block);
            QueueDeferredRedraw(address, applicationId);
            return true;
        }

        if (RedrawCapReached)
        {
            // 1225: redraw cap per frame; the rest go out on the next frames (deferred queue, sent first next frame).
            logger.LogDebug("[{applicationId}] Redraw for object {address:X} moved to the next frame (per-frame redraw cap)", applicationId, address);
            QueueDeferredRedraw(address, applicationId);
            return true;
        }

        _deferredRedraws.TryRemove(address, out _);
        SendRedraw(address);
        return true;
    }

    // 1225: at most this many Penumbra redraws are sent per framework frame (1 under Wine, 2 elsewhere). A redraw makes the
    // game rebuild the character and load its files; a mass re-apply used to send them all in the same frame.
    private static readonly int MaxRedrawsPerFrame = MareSynchronos.FileCache.LowPriorityFile.IsWine ? 1 : 2;
    private int _redrawsThisFrame;
    // 1228 RedrawCap legacy (pre-1225): no per-frame cap, every redraw goes out in the frame it is asked for.
    private bool RedrawCapReached => false; // 1.15.5.1412: per-frame redraw cap reverted to upstream (no cap; Penumbra semaphore of 4 stays)

    private unsafe void QueueDeferredRedraw(nint address, Guid applicationId)
    {
        var gameObject = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)address;
        var entityId = gameObject->EntityId;
        var objectIndex = gameObject->ObjectIndex;
        _deferredRedraws.AddOrUpdate(address, (applicationId, DateTime.UtcNow, entityId, objectIndex),
            (_, old) => RedrawTargetCheck.IsSameObject(old.EntityId, old.ObjectIndex, entityId, objectIndex)
                ? (applicationId, old.Since, entityId, objectIndex)
                : (applicationId, DateTime.UtcNow, entityId, objectIndex));
    }

    /// <summary>1.15.6.409 (PFAF-10): drop queued redraws of an application that failed or was abandoned (for example the
    /// player despawned mid-apply). The retry queues its own redraw for the right object.</summary>
    public int CancelDeferredRedraws(Guid applicationId)
    {
        if (applicationId == Guid.Empty || _deferredRedraws.IsEmpty) return 0;
        var removed = 0;
        foreach (var entry in _deferredRedraws)
        {
            if (entry.Value.ApplicationId == applicationId && _deferredRedraws.TryRemove(entry))
            {
                removed++;
                Logger.LogDebug("[{applicationId}] Deferred redraw for {address:X} dropped, its application did not finish", applicationId, entry.Key);
            }
        }
        return removed;
    }

    private unsafe void SendRedraw(nint address)
    {
        var idx = ((Character*)address)->ObjectIndex;
        _pendingRedraws[address] = DateTime.UtcNow;
        _redrawsThisFrame++;
        _penumbraRedraw!.Invoke(idx, setting: RedrawType.Redraw);
    }

    private void ProcessDeferredRedraws()
    {
        if (_deferredRedraws.IsEmpty || !APIAvailable || _dalamudUtil.IsZoning) return;
        foreach (var (address, entry) in _deferredRedraws)
        {
            // The object may have despawned or the slot been reused; only act on an address still in the object table.
            if (_dalamudUtil.GetCharacterFromObjectTableByAddressWhenAlreadyOnFrameworkThread(address) == null)
            {
                _deferredRedraws.TryRemove(address, out _);
                _lastFollowUpRedraw.TryRemove(address, out _);
                Logger.LogDebug("[{applicationId}] Deferred redraw for {address:X} dropped, object gone", entry.ApplicationId, address);
                continue;
            }
            if (!IsQueuedObjectStillThere(address, entry.EntityId, entry.ObjectIndex))
            {
                // 1.15.6.409 (PFAF-10): the address now holds a different object (slot reused after a despawn).
                _deferredRedraws.TryRemove(address, out _);
                _lastFollowUpRedraw.TryRemove(address, out _);
                Logger.LogDebug("[{applicationId}] Deferred redraw for {address:X} dropped, a different object is at that address now", entry.ApplicationId, address);
                continue;
            }
            if (_pendingRedraws.TryGetValue(address, out var sentAt) && DateTime.UtcNow - sentAt < PendingRedrawTimeout) continue;
            if (_lastFollowUpRedraw.TryGetValue(address, out var lastFollowUp) && DateTime.UtcNow - lastFollowUp < FollowUpRedrawWindow) continue;

            var block = GetRedrawBlock(address);
            var timedOut = DateTime.UtcNow - entry.Since > DeferredRedrawTimeout;
            if (block == CharacterRedrawBlock.None || (timedOut && block == CharacterRedrawBlock.Loading))
            {
                if (RedrawCapReached) return; // 1225: per-frame cap, the rest next frame
                // Drawn now (or stuck loading too long): send it so no stale mods stay on screen.
                _deferredRedraws.TryRemove(address, out _);
                Logger.LogDebug("[{applicationId}] Sending deferred redraw for {address:X} ({block})", entry.ApplicationId, address, block);
                if (_lastFollowUpRedraw.Count > 512) _lastFollowUpRedraw.Clear();
                _lastFollowUpRedraw[address] = DateTime.UtcNow;
                SendRedraw(address);
            }
            else if (timedOut)
            {
                // Still no draw object: its next draw loads from the current collection anyway, nothing stale to clear.
                _deferredRedraws.TryRemove(address, out _);
                Logger.LogDebug("[{applicationId}] Deferred redraw for {address:X} dropped, no draw object", entry.ApplicationId, address);
            }
        }
    }

    public void RemoveTemporaryCollectionOnFramework(ILogger logger, Guid applicationId, Guid collId)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!APIAvailable || collId == Guid.Empty)
        {
            return;
        }
        var result = _penumbraRemoveTemporaryCollection.Invoke(collId);
        logger.LogTrace("[{applicationId}] RemoveTemporaryCollection: {result}", applicationId, result);
    }

    public void SetTemporaryModsOnFramework(ILogger logger, Guid applicationId, Guid collId, Dictionary<string, string> modPaths, string? uid = null)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!APIAvailable)
        {
            return;
        }
        string modKey = uid == null ? "MareChara_Files" : $"PS_{uid}_Files";
        _penumbraRemoveTemporaryMod.Invoke(modKey, collId, 0);
        var result = _penumbraAddTemporaryMod.Invoke(modKey, collId, modPaths, string.Empty, 0);
        logger.LogTrace("[{applicationId}] Setting temp files mod for {collId}, Success: {result}", applicationId, collId, result);
    }

    public async Task<(string[] forward, string[][] reverse)> ResolvePathsAsync(string[] forward, string[] reverse)
    {
        return await _penumbraResolvePaths.Invoke(forward, reverse).ConfigureAwait(false);
    }

    public void SetManipulationDataOnFramework(ILogger logger, Guid applicationId, Guid collId, string manipulationData, string? uid = null)
    {
        if (!APIAvailable)
        {
            return;
        }

        string modKey = uid == null ? "MareChara_Meta" : $"PS_{uid}_Meta";

        var retAdd = _penumbraAddTemporaryMod.Invoke(modKey, collId, [], manipulationData, 0);
        logger.LogTrace("[{applicationId}] Setting temp meta mod for {collId}, Success: {ret}", applicationId, collId, retAdd);
    }

    private void RedrawEvent(IntPtr objectAddress, int objectTableIndex)
    {
        _pendingRedraws.TryRemove(objectAddress, out _);
        _mareMediator.Publish(new PenumbraRedrawMessage(objectAddress, objectTableIndex, false));
    }

    private void ResourceLoaded(IntPtr ptr, string arg1, string arg2)
    {
        // 1.15.5.1703: keep recent .scd/.avfx/.tmb/.pap loads (raw and modded, with or without an object) for the sync info dump.
        PSyncResourceLoadLog.Record(ptr, arg1, arg2, _dalamudUtil.IsOnFrameworkThread);
        // Fork perf: this fires for every redirected file load. Cheap checks first, ordinal compare instead of culture-aware.
        if (ptr == IntPtr.Zero)
        {
#if PSYNC_INTERNAL
            // 1.15.6.443: while a sound-only verify ticket is armed, trace unattached .scd loads matching an expected path (rate-limited).
            if (MareSynchronos.PlayerData.Pairs.SoundOnlyVerifier.Shared.HasArmed && arg1.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))
            {
                MareSynchronos.PlayerData.Pairs.SoundOnlyVerifier.Shared.TraceUnattachedLoad(
                    raw: string.Equals(arg1, arg2, StringComparison.OrdinalIgnoreCase), arg1, arg2);
            }
#endif
            return;
        }

        if (string.Equals(arg1, arg2, StringComparison.OrdinalIgnoreCase))
        {
            // 1.15.5.1704: a raw (not redirected) .scd load on a paired player's object is queued for Noises and mute
            // (PSyncForeignSounds). Hook-thread cost: a suffix check, a lookup in a prebuilt address map, a bounded enqueue.
            if (arg1.EndsWith(".scd", StringComparison.OrdinalIgnoreCase) && PairSoundRouter.TryGetContentIdForAddress(ptr, out _)
                && _pendingRawSoundLoads.Count < 128)
            {
                _pendingRawSoundLoads.Enqueue((ptr, arg1, arg2));
            }
            return;
        }

        {
            _mareMediator.Publish(new PenumbraResourceLoadMessage(ptr, arg1, arg2));
            bool isSound = arg1.EndsWith(".scd", StringComparison.OrdinalIgnoreCase);
            if (!isSound)
            {
                return;
            }

            if (!_dalamudUtil.IsOnFrameworkThread)
            {
                // Bug fix: sounds embedded in a VFX (.avfx sub-files) are loaded off the game thread; they used to be dropped,
                // so a DJ whose music is played by a VFX never showed up in Noises. Queue them for the next framework tick.
                if (PairSoundRouter.HasAnyHandler && _pendingSoundLoads.Count < 256) _pendingSoundLoads.Enqueue((ptr, arg1, arg2));
            }
            else if (PairSoundRouter.HasAnyHandler)
            {
                ulong contentId = _dalamudUtil.GetContentIdForObjectAddressOnFramework(ptr);
                // Fork perf: straight to that player's PairHandler (if any) instead of every PairHandler.
                if (contentId != 0 && PairSoundRouter.HasHandler(contentId))
                {
                    PairSoundRouter.Dispatch(new PenumbraSoundResourceLoadMessage(contentId, arg2, arg1));
                }
            }
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentQueue<(nint Ptr, string GamePath, string FilePath)> _pendingSoundLoads = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<(nint Ptr, string GamePath, string FilePath)> _pendingRawSoundLoads = new(); // 1704
    private long _soundAddressMapNextTick;

    /// <summary>1.15.5.1704: rebuilds the address map the hook uses for raw .scd loads (every 500 ms, framework thread).</summary>
    private void PSyncRefreshSoundAddressMap()
    {
        var now = Environment.TickCount64;
        if (now < _soundAddressMapNextTick) return;
        _soundAddressMapNextTick = now + 500;
        PairSoundRouter.SetAddressMap(PairSoundRouter.HasAnyHandler ? _dalamudUtil.GetSoundHandledPlayerAddressesOnFramework() : null);
    }

    /// <summary>1.15.5.1704: hands queued raw .scd loads to the pair's handler (at most 256 per frame).</summary>
    private void DrainPendingRawSoundLoads()
    {
        int n = 0;
        while (n++ < 256 && _pendingRawSoundLoads.TryDequeue(out var load))
        {
            if (PairSoundRouter.TryGetContentIdForAddress(load.Ptr, out var contentId) && PairSoundRouter.HasHandler(contentId))
                PairSoundRouter.Dispatch(new PenumbraSoundResourceLoadMessage(contentId, load.FilePath, load.GamePath, Raw: true));
        }
    }

    /// <summary>1.15.5.1704: sets (or with null clears) the pair's mute redirects as a separate temporary mod above their files mod.</summary>
    public bool SetMuteRedirectsOnFramework(ILogger logger, Guid collId, string uid, Dictionary<string, string>? redirects)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!APIAvailable) return false;
        string modKey = $"PS_{uid}_Mute";
        _penumbraRemoveTemporaryMod.Invoke(modKey, collId, 1);
        if (redirects == null || redirects.Count == 0) return true;
        var result = _penumbraAddTemporaryMod.Invoke(modKey, collId, redirects, string.Empty, 1);
        logger.LogTrace("Setting mute redirects ({count}) for {collId}: {result}", redirects.Count, collId, result);
        return result == PenumbraApiEc.Success;
    }

    /// <summary>Attributes queued off-thread .scd loads on the framework thread (no work when the queue is empty).</summary>
    private void DrainPendingSoundLoads()
    {
        while (_pendingSoundLoads.TryDequeue(out var load))
        {
            // A stale address simply matches no visible player (the lookup compares against the live object table).
            ulong contentId = _dalamudUtil.GetContentIdForObjectAddressOnFramework(load.Ptr);
            if (contentId != 0 && PairSoundRouter.HasHandler(contentId))
                PairSoundRouter.Dispatch(new PenumbraSoundResourceLoadMessage(contentId, load.FilePath, load.GamePath));
        }
    }

    private void PenumbraDispose()
    {
        ModDirectory = string.Empty;
        _mareMediator.Publish(new PenumbraDisposedMessage());
    }

    private void PenumbraInit()
    {
        APIAvailable = true;
        ModDirectory = _penumbraResolveModDir.Invoke();
        _mareMediator.Publish(new PenumbraInitializedMessage());
        _penumbraRedraw!.Invoke(0, setting: RedrawType.Redraw);
    }
}
