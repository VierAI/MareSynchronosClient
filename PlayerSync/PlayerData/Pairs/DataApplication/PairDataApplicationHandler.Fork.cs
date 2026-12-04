using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.FileCache;
using MareSynchronos.Utils;
using MareSynchronos.Services;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace MareSynchronos.PlayerData.Pairs;

// Fork additions (VierAI-fied) for the upstream data application handler. Hooks: validation read, end of a successful application.
public sealed partial class PairDataApplicationHandler
{
    private static readonly ConcurrentDictionary<string, byte> s_validationReadFailLogged = new(StringComparer.OrdinalIgnoreCase);

    // 1.15.5.1202 duplicate-apply debounce: a forced re-apply of the exact same data hash within this window of the last
    // finished apply is skipped (suspected Glamourer/Penumbra redraw loop on Mac). Never skips changed data, a pending
    // job-change redraw, or the first apply after the pair left view (UpdateVisibility(false) resets it).
    private const long ForkDuplicateApplyWindowMs = 3000;
    private readonly object _forkDebounceLock = new();
    private string? _forkLastAppliedHash;
    private long _forkLastAppliedTicks;
    // 1225: the character object and draw object the last finished apply landed on. A forced re-apply of the same hash on
    // the very same, still-drawn object (no redraw, no recreate, never out of view since) has nothing to redo and is skipped.
    // Cleared when the pair leaves view, on Penumbra re-init, and at cutscene/GPose end; the user's Reapply always runs.
    private string? _forkDrawAppliedHash;
    private nint _forkDrawAppliedAddress;
    private nint _forkDrawAppliedDrawObject;

    // Frame-time audit item 1: split apply. Only one player's Penumbra stage runs per frame (shared by all pairs). The gate is
    // held for one extra framework tick after the stage so the next player's Penumbra change lands on a later frame.
    private static readonly SemaphoreSlim s_forkPenumbraFrameGate = new(1, 1);

    /// <summary>
    /// Runs the change groups (Penumbra stage, Glamourer, the rest, redraw) in separate framework calls, in order. New data
    /// for this pair cancels the token, which stops before the next stage; the redraw stage is last, so a partly applied
    /// apply is never redrawn. Returns the same result the single-frame path would.
    /// </summary>
    private async Task<bool> ForkApplyChangeGroupsSplitAsync(PlayerChanges[][] changeGroup, bool needsPenumbraStage,
        Func<PlayerChanges[], bool?> runGroup, CancellationToken cancellationToken)
    {
        // Audit fix: RunOnFrameworkThread runs inline when the continuation is already on the framework thread, so two
        // groups could land in the same frame. Every group after the first now waits for a real framework tick first
        // (IFramework.DelayTicks), and the Penumbra gate is held across one real tick.
        int stagesDone = 0;
        try
        {
            for (int i = 0; i < changeGroup.Length; i++)
            {
                var changes = changeGroup[i];
                bool penumbraStage = i == 0;
                if (changes.Length == 0 && !(penumbraStage && needsPenumbraStage))
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (stagesDone > 0)
                {
                    await _dalamudUtil.WaitFrameworkTicksAsync(1, cancellationToken).ConfigureAwait(false);
                }

                bool? result;
                if (penumbraStage)
                {
                    await s_forkPenumbraFrameGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        result = await _dalamudUtil.RunOnFrameworkThread(() => runGroup(changes)).ConfigureAwait(false);
                        // hold the gate through one more real framework tick so the next player's Penumbra change lands later
                        await _dalamudUtil.WaitFrameworkTicksAsync(1, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        s_forkPenumbraFrameGate.Release();
                    }
                }
                else
                {
                    result = await _dalamudUtil.RunOnFrameworkThread(() => runGroup(changes)).ConfigureAwait(false);
                }

                stagesDone++;
                if (result.HasValue)
                {
                    return result.Value;
                }
            }
        }
        catch (OperationCanceledException) when (stagesDone > 0)
        {
            // By design (audit item 4): a cancel between groups can leave the earlier groups applied (for example Penumbra
            // mods without the Glamourer state) until the newer apply that caused the cancel runs. No redraw has happened
            // yet, so Penumbra's changes are not shown; Glamourer's are. The newer apply redoes every group.
            Logger.LogDebug("Split apply for {pair} cancelled after {stages} group(s); the newer apply will redo them", Pair.PairUIDName, stagesDone);
            throw;
        }

        return true;
    }

    private void ForkRecordApplied(CharacterData charaData)
    {
        lock (_forkDebounceLock)
        {
            _forkLastAppliedHash = charaData.DataHash.Value;
            _forkLastAppliedTicks = Environment.TickCount64;
            var handler = _charaHandler;
            _forkDrawAppliedHash = handler == null ? null : charaData.DataHash.Value;
            _forkDrawAppliedAddress = handler?.Address ?? nint.Zero;
            _forkDrawAppliedDrawObject = handler?.DrawObjectAddress ?? nint.Zero;
        }
    }

    // Mute/unmute fix: the data as last applied (after the sound/animation/VFX filter). The cache keeps the unfiltered data.
    private CharacterData? _forkAppliedData;
    private int _forkBypassDebounceOnce;

    /// <summary>User clicked Reapply Last Data: the next apply always runs (no duplicate-apply debounce).</summary>
    public void ForkBypassDebounceOnce() { Interlocked.Exchange(ref _forkBypassDebounceOnce, 1); Interlocked.Exchange(ref _forkUserReapplyPending, 1); }

    // Reapply Last Data clicked: the next sound restart is a full stop and replay (not just a replay of the running emote).
    private int _forkUserReapplyPending;

    private void ForkSetApplied(CharacterData? applied)
    {
        var copy = applied?.DeepClone();
        lock (_forkDebounceLock)
        {
            _forkAppliedData = copy;
            _forkAppliedSig = applied == null ? null : _forkValidateSig;
            _psyncStripSigApplied = applied == null ? null : _psyncStripSigPending; // 1.15.6.217
        }
    }

    /// <summary>The cached data with the file list that was actually applied (same hash only), for the diff.</summary>
    private CharacterData? ForkAppliedBaseline(CharacterData? cached)
    {
        CharacterData? applied;
        lock (_forkDebounceLock) applied = _forkAppliedData;
        if (cached == null || applied == null || !string.Equals(cached.DataHash.Value, applied.DataHash.Value, StringComparison.Ordinal)) return cached;
        cached.FileReplacements = applied.DeepClone().FileReplacements;
        return cached;
    }

    // 1.15.5.1204: mute/unmute detection is by the filter settings (permissions + filter options) the data was applied with,
    // never by file counts, so ordinary applies (file drops, validation) can't look like an unmute.
    private string? _forkAppliedSig;
    private string _forkValidateSig = string.Empty;
    private int _forkSoundRestorePending;

    private string ForkFilterSignature()
    {
        var own = Pair.UserPair.OwnPermissions;
        var other = Pair.UserPair.OtherPermissions;
        var c = _configService.Current;
        return string.Join('|', own.IsDisableSounds(), own.IsDisableAnimations(), own.IsDisableVFX(),
            other.IsDisableSounds(), other.IsDisableAnimations(), other.IsDisableVFX(),
            c.FilterSounds, c.FilterAnimations, c.FilterVfx, c.FilterMinionsAndMounts, c.FilterPets, c.DoFilteringBidirectionDirectPairs,
            Pair.UserPair.IndividualPairStatus, c.UIDsToOverrideFilter.Count,
            // 1.15.6.210: the whitelist decides which sounds a mute you set keeps, so an edit must re-apply those pairs.
            own.IsDisableSounds() && !other.IsDisableSounds() ? NoiseFilter.WhitelistSignature() : string.Empty,
            // 1.15.6.217: the blacklisted sounds stripped at apply (auto-mute blacklisted on), so a list edit re-applies the pair.
            PSyncStripSigPendingLocked());
    }

    private string PSyncStripSigPendingLocked()
    {
        lock (_forkDebounceLock) return _psyncStripSigPending;
    }

    /// <summary>Same data hash, but applied under different filter settings (mute/unmute and similar): must re-apply.</summary>
    private bool ForkFilterChanged(CharacterData filtered, CharacterData? baseline)
    {
        var sig = ForkFilterSignature();
        string? appliedSig;
        lock (_forkDebounceLock)
        {
            _forkValidateSig = sig;
            appliedSig = _forkAppliedSig;
        }
        var changed = baseline != null && appliedSig != null
            && string.Equals(filtered.DataHash.Value, baseline.DataHash.Value, StringComparison.Ordinal)
            && !string.Equals(sig, appliedSig, StringComparison.Ordinal);
        // An unmute restore: the next finished apply may mark the player noisy again (only if they were noisy when muted).
        Interlocked.Exchange(ref _forkSoundRestorePending, changed && SoundActivity.ContainsSound(filtered) ? 1 : 0);
        return changed;
    }

    private void ForkResetDebounce()
    {
        lock (_forkDebounceLock)
        {
            _forkLastAppliedHash = null;
            _forkDrawAppliedHash = null;
        }
    }

    /// <summary>1225: forget the "already applied to this draw object" state, so the next forced re-apply runs in full.</summary>
    private void ForkForgetDrawApplied()
    {
        lock (_forkDebounceLock) _forkDrawAppliedHash = null;
    }

    private bool ForkIsDuplicateApply(string newHash, string? cachedHash, bool force)
    {
        if (Interlocked.Exchange(ref _forkBypassDebounceOnce, 0) == 1) return false;
        if (!force || string.IsNullOrEmpty(newHash) || !string.Equals(newHash, cachedHash, StringComparison.Ordinal)) return false;
        if (Volatile.Read(ref _redrawOnNextApplication) != 0) return false;
        var handler = _charaHandler;
        lock (_forkDebounceLock)
        {
            if (string.Equals(_forkLastAppliedHash, newHash, StringComparison.Ordinal)
                && Environment.TickCount64 - _forkLastAppliedTicks < ForkDuplicateApplyWindowMs)
                return true;

            // 1.15.5.1412: ReapplySkip reverted to upstream behavior: only the short duplicate window above, no same-draw-object skip.
            return false;
#pragma warning disable CS0162
            // 1225: same hash on the same character and the same draw object as the last finished apply.
            return handler != null
                && string.Equals(_forkDrawAppliedHash, newHash, StringComparison.Ordinal)
                && _forkDrawAppliedDrawObject != nint.Zero
                && handler.Address == _forkDrawAppliedAddress
                && handler.DrawObjectAddress == _forkDrawAppliedDrawObject
                && handler.CurrentDrawCondition == MareSynchronos.PlayerData.DrawCondition.None;
        }
    }

    /// <summary>
    /// Reads a file for validation with low I/O priority and one retry (Wine file I/O fix, 1.15.5.910).
    /// Returns null if it can't be read; the caller drops the file under Wine or when it is missing (fail closed), otherwise uses it unchecked.
    /// </summary>
    private async Task<byte[]?> ReadForValidationAsync(string hash, string filePath, CancellationToken token)
    {
        Exception? failure = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                return await LowPriorityFile.ReadAllBytesAsync(filePath, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failure = ex;
                if (attempt == 0) await Task.Delay(250, token).ConfigureAwait(false);
            }
        }

        var gone = failure is FileNotFoundException or DirectoryNotFoundException;
        var drop = LowPriorityFile.IsWine || gone;
        if (s_validationReadFailLogged.TryAdd(hash, 0))
        {
            Logger.LogWarning(failure, "Couldn't read downloaded file {filePath} for validation ({kind}); {action}", filePath,
                gone ? "file missing" : "read error", drop ? "skipping this file for the pair" : "using it anyway");
        }
        return null;
    }

    /// <summary>
    /// 1.15.6.407: after a sound-only file change, keep the ForcedRedraw skip only when a looping emote
    /// can be restarted from the start. A Normal-mode DJ (or any other setup that is not a looping emote)
    /// still needs a redraw or the next track will not start after the current song ends.
    /// </summary>
    private async Task MaybePromoteSoundOnlyRefreshAsync(HashSet<PlayerChanges> characterChanges, PlayerChanges[][] changeGroup, ObjectKind objectKind, CancellationToken cancellationToken)
    {
        if (objectKind != ObjectKind.Player) return;
        if (!CharacterChangeSet.NeedsSoundOnlyPromotionCheck(characterChanges)) return;

        cancellationToken.ThrowIfCancellationRequested();
        var looping = false;
        try
        {
            looping = await _dalamudUtil.RunOnFrameworkThread(() =>
            {
                if (!_dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(Pair.ContendId, out var address, out _))
                {
                    return false;
                }

                return _dalamudUtil.IsLiveObject(address) && EmoteSoundRestart.IsLoopingEmote(address);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Could not read emote state for a sound-only change; falling back to ForcedRedraw");
        }

        if (looping)
        {
            Logger.LogDebug("Sound-only change for {pair}: looping emote will be restarted from the start without a redraw", Pair.PairUIDName);
            return;
        }

        Logger.LogDebug("Sound-only change for {pair}: no looping emote to restart, falling back to ForcedRedraw", Pair.PairUIDName);
        CharacterChangeSet.PromoteSoundOnlyRefresh(characterChanges, changeGroup, loopingEmote: false);
    }

    /// <summary>1.15.6.412: internal builds log one "PoseDiag" line for the pair's character (no-op in the public build).</summary>
    private void PSyncPoseDiag(string stage, ulong contentId, string who)
    {
#if PSYNC_INTERNAL
        try
        {
            _ = _dalamudUtil.RunOnFrameworkThread(() =>
            {
                _dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(contentId, out var address, out _);
                EmoteSoundRestart.LogPoseDiag(Logger, stage, address, who);
            });
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "PoseDiag {stage} failed", stage);
        }
#endif
    }

#if PSYNC_INTERNAL
    private async Task PSyncPoseDiagAfterNoRestartAsync(ulong contentId, string who)
    {
        try
        {
            await Task.Delay(EmoteSoundRestart.SettleDelayMs).ConfigureAwait(false);
            PSyncPoseDiag("settle (no restart)", contentId, who);
            await Task.Delay(1500).ConfigureAwait(false);
            PSyncPoseDiag("late+1.5s (no restart)", contentId, who);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "PoseDiag no-restart lines failed");
        }
    }
#endif

    /// <summary>Sound activity state and the emote sound restart after a redraw (fork features).</summary>
    private void OnForkDataApplied(Guid applicationId, CharacterData charaData, Dictionary<ObjectKind, HashSet<PlayerChanges>> updatedData)
    {
        ForkRecordApplied(charaData);
        PSyncScheduleAutoHeal(applicationId, charaData); // 1.15.6.215
        var soundRestore = Interlocked.Exchange(ref _forkSoundRestorePending, 0) == 1;
        // Full restart only when the user asked for the sound back (unmute or Reapply Last Data), or when a sound-only
        // change skipped the redraw and left a looping emote running. Replaying that emote in place can keep the current
        // timeline, so the VFX that play the .scd would not spawn again; stop and play from the start instead.
        // An ordinary redraw (including a sound-only fallback redraw) still uses the plain replay so the dance is not cut off.
        var soundOnlyNoRedraw = updatedData.TryGetValue(ObjectKind.Player, out var soundOnlyChanges)
            && soundOnlyChanges.Contains(PlayerChanges.SoundOnlyRefresh)
            && !soundOnlyChanges.Contains(PlayerChanges.ForcedRedraw);
        var userReapply = Interlocked.Exchange(ref _forkUserReapplyPending, 0) == 1;
        if (SoundActivity.OnDataApplied(Pair, charaData)) Mediator.Publish(new PairSoundActiveChangedMessage(Pair));

        var redrawn = updatedData.TryGetValue(ObjectKind.Player, out var changes) && changes.Contains(PlayerChanges.ForcedRedraw);
        // 1.15.6.411 (PFAF-12): one decision (EmoteRestartPolicy, covered by the tests). Whatever it picks, EmoteSoundRestart
        // leaves a sitting, ground-sitting, dozing or posed character alone, so the redraw of a seated friend keeps their pose.
        var restart = EmoteRestartPolicy.Decide(redrawn, userReapply, soundRestore, soundOnlyNoRedraw, SoundActivity.ContainsSound(charaData));
        var contentId = Pair.ContendId;
        var who = Pair.UserData.AliasOrUID;
        if (restart == EmoteRestartKind.None)
        {
#if PSYNC_INTERNAL
            if (redrawn) _ = Task.Run(async () => await PSyncPoseDiagAfterNoRestartAsync(contentId, who).ConfigureAwait(false));
#endif
            return;
        }
        var fullRestart = restart == EmoteRestartKind.FullRestart;
        _ = Task.Run(async () =>
        {
            try
            {
                // A redraw leaves a looping emote running without its sound; replay the emote once the model settled.
                await Task.Delay(EmoteSoundRestart.SettleDelayMs).ConfigureAwait(false);
                PSyncPoseDiag("settle", contentId, who);
                bool replayed;
                var poseSkipped = false;
                if (fullRestart)
                {
                    // Stop, let the game drop the running timeline (and the VFX that carried the sound), then play from the start.
                    ulong target = 0;
                    var savedPose = default(EmoteSoundRestart.PoseSnapshot);
                    var skipped = false;
                    var emoteId = await _dalamudUtil.RunOnFrameworkThread(() =>
                    {
                        if (!_dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(contentId, out var address, out _)) return (ushort)0;
                        return _dalamudUtil.IsLiveObject(address) ? EmoteSoundRestart.TryStopLoopingEmote(Logger, address, who, out target, out skipped, out savedPose) : (ushort)0;
                    }).ConfigureAwait(false);
                    poseSkipped = skipped;
                    if (emoteId != 0) await Task.Delay(EmoteSoundRestart.StopToPlayDelayMs).ConfigureAwait(false);
                    replayed = emoteId != 0 && await _dalamudUtil.RunOnFrameworkThread(() =>
                    {
                        if (!_dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(contentId, out var address, out _)) return false;
                        return _dalamudUtil.IsLiveObject(address) && EmoteSoundRestart.PlayEmoteFromStart(Logger, address, who, emoteId, target, savedPose);
                    }).ConfigureAwait(false);
                }
                else
                {
                    replayed = await _dalamudUtil.RunOnFrameworkThread(() =>
                    {
                        if (!_dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(contentId, out var address, out _)) return false;
                        return _dalamudUtil.IsLiveObject(address) && EmoteSoundRestart.TryReplayEmote(Logger, address, who);
                    }).ConfigureAwait(false);
                }
                PSyncPoseDiag($"after-decision kind={restart} replayed={replayed} poseSkipped={poseSkipped}", contentId, who);
#if PSYNC_INTERNAL
                _ = Task.Run(async () =>
                {
                    await Task.Delay(1500).ConfigureAwait(false);
                    PSyncPoseDiag("late+1.5s", contentId, who);
                });
#endif
                // Unmute fix: count the replayed sound right away (Penumbra may not report a new .scd load for an already loaded file),
                // so the Noises list shows the player as making noise again without waiting for a new sound file.
                // 1.15.5.1204: only for an unmute restore of a player who was noisy when muted; any other replay waits for a real .scd load.
                // Next build: also when the emote could not be restarted (sound not carried by a looping emote, e.g. a DJ setup) and when
                // the unmute came through the full user-style reapply; the noisy-at-mute flag alone marks it as an unmute restore.
                // 1.15.6.206: only with a known sound, and that sound is recorded for the Noises tooltip. Before, the restore set
                // ACTIVE (sustained, so it lasted the whole emote loop) without recording any file: the row looked like it was
                // playing while its tooltip said no sound files were recorded.
                // 1.15.6.412 (411 INFO): a seated / lying friend whose restart was skipped is not marked noisy again (nothing was restarted).
                // 1.15.6.207: one atomic read of the record, and only while that sound is still in their received data or referenced
                // by their applied files (a sound from older data is not shown again).
                if ((replayed || ((soundRestore || fullRestart) && !poseSkipped)) && SoundActivity.TakeNoisyAtMute(Pair) && Pair.SoundLastSustained is { } restored
                    && ((Pair.PSyncReceivedScdPaths?.Contains(restored.GamePath) ?? false) || (Pair.PSyncReferencedScdPaths?.Contains(restored.GamePath) ?? false)))
                {
                    var changed = SoundActivity.OnSoundLoaded(Pair, DateTimeOffset.UtcNow, sustained: true);
                    Mediator.Publish(new PairSoundLoadedMessage(Pair, restored.GamePath, restored.FilePath, Sustained: true, Restored: true));
                    if (changed) Mediator.Publish(new PairSoundActiveChangedMessage(Pair));
                }
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "[{applicationId}] Emote sound restart failed", applicationId);
            }
        });
    }
}
