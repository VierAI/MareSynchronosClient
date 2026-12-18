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
    private volatile bool _psyncDisposed; // 1.15.6.415 (414 audit L-2)

    /// <summary>User clicked Reapply Last Data: the next apply always runs (no duplicate-apply debounce).</summary>
    public void ForkBypassDebounceOnce() { PSyncSupersedeSoundOnlyFallback(); Interlocked.Exchange(ref _forkBypassDebounceOnce, 1); Interlocked.Exchange(ref _forkUserReapplyPending, 1); }

    /// <summary>1.15.6.424 (423 audit I-2): a user reapply that stops early (the pair left view, or was held) must not leave its flags armed
    /// for the next unrelated apply.</summary>
    /// 1.15.6.426 (425 audit I-3): also the blacklist silence redraw.
    // 1.15.6.440 (V3): also clears _psyncReapplyRedrawOnce so dropped sound-only fallback or auto-heal reapplies never leak a forced redraw.
    public void ForkClearUserReapplyFlags() { Interlocked.Exchange(ref _forkBypassDebounceOnce, 0); Interlocked.Exchange(ref _forkUserReapplyPending, 0); Interlocked.Exchange(ref _psyncSilenceRedrawOnce, 0); Interlocked.Exchange(ref _psyncReapplyRedrawOnce, 0); }

    // Reapply Last Data clicked: the next sound restart is a full stop and replay (not just a replay of the running emote).
    private int _forkUserReapplyPending;

    // 1.15.6.422 (421 audit F-1): hash of the received (unfiltered) data that was applied, for ForkAppliedBaseline.
    private string? _forkAppliedReceivedHash;

    private void ForkSetApplied(CharacterData? applied, CharacterData? received)
    {
        var copy = applied?.DeepClone();
        var receivedHash = applied == null ? null : (received ?? applied).DataHash.Value;
        lock (_forkDebounceLock)
        {
            _forkAppliedData = copy;
            _forkAppliedReceivedHash = receivedHash;
            _forkAppliedSig = applied == null ? null : _forkValidateSig;
            _psyncStripSigApplied = applied == null ? null : _psyncStripSigPending; // 1.15.6.217
        }
    }

    /// <summary>The cached data with the file list that was actually applied (same hash only), for the diff.</summary>
    private CharacterData? ForkAppliedBaseline(CharacterData? cached)
    {
        CharacterData? applied;
        string? appliedReceivedHash;
        lock (_forkDebounceLock) { applied = _forkAppliedData; appliedReceivedHash = _forkAppliedReceivedHash; }
        return SoundOnlyRefreshRule.AppliedBaseline(cached, cached?.DataHash.Value, applied, appliedReceivedHash, static (c, a) =>
        {
            c.FileReplacements = a.DeepClone().FileReplacements;
            return c;
        });
    }

    // 1.15.5.1204: mute/unmute detection is by the filter settings (permissions + filter options) the data was applied with,
    // never by file counts, so ordinary applies (file drops, validation) can't look like an unmute.
    private string? _forkAppliedSig;
    private string _forkValidateSig = string.Empty;
    private int _forkSoundRestorePending;

    // 1.15.6.414 (DJ sound-only fix): set when the meta mod was re-sent after a sound-only files change, and the new .scd
    // files (game path -> hash) the watchdog waits for after the emote restart. Both are taken by OnForkDataApplied.
    private int _psyncSoundOnlyMetaResent;
    private Dictionary<string, string>? _psyncSoundOnlyExpected;

    // 1.15.6.443: pending sound-only fallback redraw (after Attempt 1 timeout). Late matching .scd load cancels it before
    // redraw starts; any unrelated redraw request supersedes it so cancellation never suppresses an unrelated redraw.
    private SoundOnlyVerifier.PendingFallback? _psyncSoundOnlyFallback;
    private static readonly AsyncLocal<SoundOnlyVerifier.PendingFallback?> s_psyncActiveSoundOnlyFallback = new();

    /// <summary>1.15.6.443: tracks incoming .scd paths for whitelisted-sound priority before not-drawn deferral runs.</summary>
    public void PSyncTrackWhitelistedSounds(CharacterData? data) => PSyncNoteIncomingSounds(data);

    public void PSyncSupersedeSoundOnlyFallback()
    {
        var prev = Interlocked.Exchange(ref _psyncSoundOnlyFallback, null);
        if (prev != null) SoundOnlyVerifier.Shared.SupersedeFallback(prev);
    }

    private void PSyncSetPendingSoundOnlyFallback(SoundOnlyVerifier.PendingFallback fallback)
    {
        var prev = Interlocked.Exchange(ref _psyncSoundOnlyFallback, fallback);
        if (prev != null && !ReferenceEquals(prev, fallback)) SoundOnlyVerifier.Shared.SupersedeFallback(prev);
    }

    private SoundOnlyVerifier.PendingFallback? PSyncTakePendingSoundOnlyFallback()
        => Interlocked.Exchange(ref _psyncSoundOnlyFallback, null);

    private void PSyncNoteSoundOnlyExpected(CharacterData? oldData, CharacterData newData, Dictionary<ObjectKind, HashSet<PlayerChanges>> toUpdate)
    {
        Dictionary<string, string>? expected = null;
        if (toUpdate.TryGetValue(ObjectKind.Player, out var playerChanges) && playerChanges.Contains(PlayerChanges.SoundOnlyRefresh))
        {
            static IEnumerable<(IEnumerable<string> GamePaths, string? Hash)>? Entries(CharacterData? data)
                => data != null && data.FileReplacements.TryGetValue(ObjectKind.Player, out var list) && list != null
                    ? list.Select(r => ((IEnumerable<string>)(r.GamePaths ?? []), (string?)r.Hash))
                    : null;
            expected = SoundOnlyRefreshRule.ChangedScd(Entries(oldData), Entries(newData));
        }
        Interlocked.Exchange(ref _psyncSoundOnlyExpected, expected);
        Interlocked.Exchange(ref _psyncSoundOnlyMetaResent, 0);
    }

    /// <summary>1.15.6.443: true when any mute or sound filter is active for this pair (sounds disabled, auto-muted, global or zone-sync sound filter).</summary>
    private bool PSyncSoundsMutedOrFiltered()
    {
        if (PSyncSoundsDisabled() || MareSynchronos.UI.Components.NoiseAutoMute.IsTracked(Pair.UserData.UID)) return true;
        if (Pair.IsZoneSyncOnlyPair && _zoneSyncConfig.Current.ZoneSyncFilterSounds) return true;
        if (_configService.Current.FilterSounds)
        {
            var isDirect = Pair.UserPair.IndividualPairStatus == IndividualPairStatus.Bidirectional;
            var overridePair = !_configService.Current.DoFilteringBidirectionDirectPairs && isDirect;
            var overrideUid = _configService.Current.UIDsToOverrideFilter.Contains(Pair.UserPair.User.UID, StringComparer.OrdinalIgnoreCase)
                || _configService.Current.UIDsToOverrideFilter.Contains(Pair.UserPair.User.Alias, StringComparer.OrdinalIgnoreCase);
            if (!overridePair && !overrideUid) return true;
        }
        return false;
    }

    /// <summary>1.15.6.443: distinguishes a sender-driven mid-loop .scd drop from our own mute, blacklist, or sound-filter removal.</summary>
    private bool PSyncIsSenderOnlyNetSoundRemoval(CharacterData? oldApplied, CharacterData newApplied, CharacterData? newReceived, bool filterChanged)
    {
        if (oldApplied == null || newReceived == null) return false;
        static IEnumerable<IEnumerable<string>?>? PlayerPaths(CharacterData data)
            => data.FileReplacements.TryGetValue(ObjectKind.Player, out var list) && list != null
                ? list.Select(r => (IEnumerable<string>?)r.GamePaths)
                : null;
        var silenceArmed = Volatile.Read(ref _psyncSilenceRedrawOnce) != 0;
        var blacklistActive = PSyncBlacklistStripActive();
        var muteRedirects = PSyncMuteRedirectPaths;
        return SoundOnlyRefreshRule.IsSenderOnlyNetSoundRemoval(
            PlayerPaths(oldApplied),
            PlayerPaths(newApplied),
            PlayerPaths(newReceived),
            filterChanged,
            silenceArmed,
            PSyncSoundsMutedOrFiltered(),
            isRemovedPathBlockedByUs: p => (blacklistActive && PSyncIsBlacklistedScd(p))
                || (muteRedirects.Count > 0 && muteRedirects.Contains(p, StringComparer.OrdinalIgnoreCase)));
    }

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

    /// <summary>Applied under different filter settings (mute/unmute and similar): must re-apply with a redraw.</summary>
    private bool ForkFilterChanged(CharacterData filtered, CharacterData? baseline)
    {
        var sig = ForkFilterSignature();
        string? appliedSig;
        lock (_forkDebounceLock)
        {
            _forkValidateSig = sig;
            appliedSig = _forkAppliedSig;
        }
        // 1.15.6.421 (mute fix): by the filter signature alone. The filtered copy's hash never equals the baseline once files
        // were stripped from it, so the old hash test hid every mute and the ForcedRedraw below it never ran.
        var changed = SoundOnlyRefreshRule.FilterChanged(baseline != null, appliedSig, sig);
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
        if (Volatile.Read(ref _redrawOnNextApplication) != 0 || Volatile.Read(ref _psyncSilenceRedrawOnce) != 0 || Volatile.Read(ref _psyncReapplyRedrawOnce) != 0) return false;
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
    private async Task MaybePromoteSoundOnlyRefreshAsync(Guid applicationId, HashSet<PlayerChanges> characterChanges, PlayerChanges[][] changeGroup, ObjectKind objectKind, string? manipulationData, CancellationToken cancellationToken)
    {
        if (objectKind != ObjectKind.Player) return;
        if (!CharacterChangeSet.NeedsSoundOnlyPromotionCheck(characterChanges)) return;

        cancellationToken.ThrowIfCancellationRequested();
        var emoteReadFailed = false;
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
            emoteReadFailed = true;
            Logger.LogDebug(ex, "Could not read emote state for a sound-only change; falling back to ForcedRedraw");
        }

        // 1.15.6.414: the sound-only path also needs a manipulation string to re-send (that is what makes Penumbra load the
        // new .scd for the restarted emote); without one it falls back to ForcedRedraw like a Normal-mode DJ.
        var decision = SoundOnlyRefreshRule.Decide(looping, emoteReadFailed, string.IsNullOrEmpty(manipulationData));
        if (!decision.Promote)
        {
            Logger.LogDebug("Sound-only change for {pair}: looping emote will be restarted from the start without a redraw", Pair.PairUIDName);
            PSyncRedrawDiagPromote(applicationId, looping, promoted: false, reason: decision.Reason);
            return;
        }

        Logger.LogDebug("Sound-only change for {pair}: {reason}, falling back to ForcedRedraw", Pair.PairUIDName, decision.Reason);
        CharacterChangeSet.PromoteSoundOnlyRefresh(characterChanges, changeGroup, loopingEmote: false);
        PSyncRedrawDiagPromote(applicationId, looping, promoted: true, reason: decision.Reason);
    }

    /// <summary>
    /// 1.15.6.412: internal builds log one "PoseDiag" line for the pair's character. 1.15.6.413 (412 audit INFO-2): a partial method,
    /// so in a public build the compiler drops the method and every call with its argument text (nothing is left in the DLL).
    /// </summary>
    partial void PSyncPoseDiag(string stage, ulong contentId, string who);

    /// <summary>
    /// 1.15.6.413: internal diagnostics for the sound-only promotion step (public build drops the method and the call).
    /// </summary>
    partial void PSyncRedrawDiagPromote(Guid applicationId, bool looping, bool promoted, string reason);

    /// <summary>
    /// 1.15.6.414: internal diagnostics for the sound-only watchdog (ok, timeout or superseded; public build drops it).
    /// </summary>
    partial void PSyncRedrawDiagVerify(Guid applicationId, ulong contentId, string result, string gamePath, bool redraw, bool poseSkipped, string preMode, IReadOnlyDictionary<string, string> expected, string resolvedFile);

    /// <summary>
    /// 1.15.6.443: internal-only trace handler for .scd loads while a verify ticket is armed (public build drops it).
    /// </summary>
    partial void PSyncGetSoundSwitchTraceHandler(Guid applicationId, ref Action<SoundOnlyVerifier.Ticket, bool, string?, string?, bool, long>? handler);

    /// <summary>
    /// 1.15.6.443: internal-only diagnostic when a whitelisted-sound player drops or regains .scd entries (public build drops it).
    /// </summary>
    partial void PSyncDiagWhitelistedScdPresence(bool isWhitelistedNow, int scdCount);

    /// <summary>
    /// 1.15.6.443: internal-only diagnostic when a referenced .scd is not mapped in applied files (public build drops it).
    /// </summary>
    partial void PSyncDiagUnmappedReferencedScds(IReadOnlySet<string> referenced, IReadOnlyDictionary<string, string> applied);

#if PSYNC_INTERNAL
    partial void PSyncPoseDiag(string stage, ulong contentId, string who)
    {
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
    }

    partial void PSyncRedrawDiagPromote(Guid applicationId, bool looping, bool promoted, string reason)
    {
        try
        {
            Logger.LogInformation("RedrawDiag promote {app} looping={looping} decision={decision} reason={reason}",
                applicationId, looping ? "yes" : "no",
                promoted ? "ForcedRedraw" : "SoundOnlyRefresh",
                reason);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "RedrawDiag promote failed");
        }
    }

    partial void PSyncRedrawDiagVerify(Guid applicationId, ulong contentId, string result, string gamePath, bool redraw, bool poseSkipped, string preMode, IReadOnlyDictionary<string, string> expected, string resolvedFile)
    {
        try
        {
            var path = ApplyChangeSummary.TruncateGamePath(gamePath);
            // 1.15.6.427 (PFAF-27): every expected .scd (not just the first), the file the matched one resolved to and its header check.
            // The SCD bus/channel is not read: it is not in the file header in a form that is cheap and reliable to parse here.
            var allScd = string.Join(",", expected.Keys.Select(ApplyChangeSummary.TruncateGamePath));
            var resolved = string.IsNullOrEmpty(resolvedFile) ? "none" : System.IO.Path.GetFileName(resolvedFile) + " " + SoundOnlyRefreshRule.DescribeScdFile(resolvedFile);
            _ = _dalamudUtil.RunOnFrameworkThread(() =>
            {
                var obj = _dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(contentId, out _, out var index) ? index.ToString(System.Globalization.CultureInfo.InvariantCulture) : "-";
                Logger.LogInformation("RedrawDiag soundonly-verify {result} {app} kind=Player obj={obj} scd={path} mode={mode} scds[{count}]={all} resolved={resolved} poseSkipped={pose} redraw={redraw}",
                    result, applicationId, obj, path, preMode, expected.Count, allScd, resolved, poseSkipped ? "yes" : "no", redraw ? "ForcedRedraw" : "none");
            });
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "RedrawDiag soundonly-verify failed");
        }
    }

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

    private readonly WhitelistedScdPresenceTracker _psyncScdPresenceTracker = new();
    private readonly ConcurrentDictionary<string, byte> _psyncLoggedUnmappedRefs = new(StringComparer.OrdinalIgnoreCase);
    private const int PSyncMaxLoggedUnmappedRefsPerPair = 64;

    partial void PSyncGetSoundSwitchTraceHandler(Guid applicationId, ref Action<SoundOnlyVerifier.Ticket, bool, string?, string?, bool, long>? handler)
    {
        var who = Pair.UserData.AliasOrUID;
        handler = (ticket, raw, gamePath, filePath, attached, msSinceRestart) =>
        {
            try
            {
                Logger.LogInformation(
                    "SoundSwitchDiag scd-load app={app} pair={pair} attempt={attempt} kind={kind} attached={attached} ms={ms} gamePath={gamePath} resolved={resolved}",
                    applicationId,
                    who,
                    ticket.Attempt,
                    raw ? "raw" : "redirected",
                    attached ? "yes" : "no",
                    msSinceRestart,
                    ApplyChangeSummary.TruncateGamePath(gamePath),
                    SoundRefreshFormat.SafeResolvedName(filePath));
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "SoundSwitchDiag scd-load failed");
            }
        };
    }

    partial void PSyncDiagWhitelistedScdPresence(bool isWhitelistedNow, int scdCount)
    {
        try
        {
            if (scdCount < 0)
            {
                _psyncScdPresenceTracker.Reset();
                return;
            }
            var tr = _psyncScdPresenceTracker.Observe(isWhitelistedNow, scdCount, Environment.TickCount64);
            if (tr is { } t)
            {
                Logger.LogInformation(
                    "SoundSwitchDiag scd-presence pair={pair} event={ev} prev={prev} now={now} elapsedMs={elapsed}",
                    Pair.UserData.AliasOrUID, t.Event, t.PreviousCount, t.CurrentCount, t.ElapsedSinceLastTrackMs);
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "SoundSwitchDiag scd-presence failed");
        }
    }

    partial void PSyncDiagUnmappedReferencedScds(IReadOnlySet<string> referenced, IReadOnlyDictionary<string, string> applied)
    {
        try
        {
            if (referenced.Count == 0 || _psyncLoggedUnmappedRefs.Count >= PSyncMaxLoggedUnmappedRefsPerPair) return;
            var received = PSyncReceivedScdPaths;
            var isWhitelistedPlayer = PSyncHasWhitelistedSound;
            foreach (var path in referenced)
            {
                if (applied.ContainsKey(path)) continue;
                if (_psyncLoggedUnmappedRefs.Count >= PSyncMaxLoggedUnmappedRefsPerPair) break;
                if (!_psyncLoggedUnmappedRefs.TryAdd(path, 0)) continue;
                var cause = SoundRefreshFormat.ClassifyUnmappedRef(path, received);
                var inGameData = false;
                try { inGameData = _dataManager.FileExists(path); } catch { /* ignore */ }
                var safePath = ApplyChangeSummary.TruncateGamePath(path);
                if (cause == "stripped-by-us" || !inGameData || isWhitelistedPlayer)
                {
                    Logger.LogInformation(
                        "SoundSwitchDiag unmapped-ref pair={pair} path={path} cause={cause} inGameData={inGame}",
                        Pair.UserData.AliasOrUID, safePath, cause, inGameData ? "yes" : "no");
                }
                else
                {
                    Logger.LogDebug(
                        "SoundSwitchDiag unmapped-ref pair={pair} path={path} cause={cause} inGameData={inGame}",
                        Pair.UserData.AliasOrUID, safePath, cause, inGameData ? "yes" : "no");
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "SoundSwitchDiag unmapped-ref failed");
        }
    }
#endif

    /// <summary>Sound activity state and the emote sound restart after a redraw (fork features).</summary>
    private void OnForkDataApplied(Guid applicationId, CharacterData charaData, Dictionary<ObjectKind, HashSet<PlayerChanges>> updatedData,
        SoundOnlyVerifier.PendingFallback? soundOnlyFallback = null, bool soundOnlyRemovalOnly = false)
    {
        ForkRecordApplied(charaData);
        PSyncScheduleAutoHeal(applicationId, charaData); // 1.15.6.215
        var soundRestore = Interlocked.Exchange(ref _forkSoundRestorePending, 0) == 1;
        // Full restart only when the user asked for the sound back (unmute or Reapply Last Data), when a sound-only
        // change skipped the redraw and left a looping emote running, or when a sound-only fallback forced redraw just ran.
        // Replaying that emote in place can keep the current timeline, so the VFX that play the .scd would not spawn again;
        // stop and play from the start instead. Pure mid-loop sender sound removal leaves the emote and actor alone.
        var soundOnlyNoRedraw = updatedData.TryGetValue(ObjectKind.Player, out var soundOnlyChanges)
            && soundOnlyChanges.Contains(PlayerChanges.SoundOnlyRefresh)
            && !soundOnlyChanges.Contains(PlayerChanges.ForcedRedraw);
        var userReapply = Interlocked.Exchange(ref _forkUserReapplyPending, 0) == 1;
        // 1.15.6.414: taken for every apply so a flag never carries over to a later one.
        var soundOnlyMetaResent = Interlocked.Exchange(ref _psyncSoundOnlyMetaResent, 0) == 1;
        var soundOnlyExpected = Interlocked.Exchange(ref _psyncSoundOnlyExpected, null);
        if (SoundActivity.OnDataApplied(Pair, charaData)) Mediator.Publish(new PairSoundActiveChangedMessage(Pair));

        var redrawn = updatedData.TryGetValue(ObjectKind.Player, out var changes) && changes.Contains(PlayerChanges.ForcedRedraw);
        var soundOnlyFallbackRedraw = redrawn && soundOnlyFallback is { IsStarted: true };
        // 1.15.6.411 (PFAF-12): one decision (EmoteRestartPolicy, covered by the tests). Whatever it picks, EmoteSoundRestart
        // leaves a sitting, ground-sitting, dozing or posed character alone, so the redraw of a seated friend keeps their pose.
        // 1.15.6.443: a pure sender-driven mid-loop sound removal leaves the emote alone; a sound-only fallback redraw does FullRestart.
        var restart = EmoteRestartPolicy.Decide(redrawn, userReapply, soundRestore, soundOnlyNoRedraw && !soundOnlyRemovalOnly,
            SoundActivity.ContainsSound(charaData), soundOnlyFallbackRedraw);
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
        // 1.15.6.414 (DJ sound-only fix): the watchdog is armed before the restart so an early load of the new .scd counts.
        var soundsMuted = (Pair.UserPair != null && Pair.UserPair.OwnPermissions.IsDisableSounds())
            || MareSynchronos.UI.Components.NoiseAutoMute.IsTracked(Pair.UserData.UID);
        // 1.15.6.415 (414 audit L-1): only with a sound router handler for this pair, else no load can ever match.
        var hasSoundHandler = MareSynchronos.PlayerData.Handlers.PairSoundRouter.HasHandler(contentId);
        Action<SoundOnlyVerifier.Ticket, bool, string?, string?, bool, long>? traceHandler = null;
        PSyncGetSoundSwitchTraceHandler(applicationId, ref traceHandler);
        SoundOnlyVerifier.Ticket? verifyTicket = null;
        if (fullRestart && SoundOnlyRefreshRule.ShouldArmWatchdog(soundOnlyNoRedraw, soundOnlyMetaResent, soundOnlyExpected?.Count ?? 0, soundsMuted, hasSoundHandler))
        {
            verifyTicket = SoundOnlyVerifier.Shared.Arm(contentId, soundOnlyExpected!, charaData.DataHash.Value, attempt: 1, traceHandler: traceHandler);
        }
        else if (fullRestart && SoundOnlyRefreshRule.ShouldArmFallbackWatchdog(soundOnlyFallbackRedraw, soundOnlyFallback!.Expected.Count, soundsMuted, hasSoundHandler))
        {
            // 1.15.6.443: second verify check after the fallback forced redraw settles and does a full emote restart (attempt 2, no further retry).
            verifyTicket = SoundOnlyVerifier.Shared.Arm(contentId, soundOnlyFallback.Expected, charaData.DataHash.Value, attempt: 2, traceHandler: traceHandler);
        }
        if (verifyTicket == null && fullRestart && !hasSoundHandler && soundOnlyNoRedraw && (soundOnlyExpected?.Count ?? 0) > 0)
            Logger.LogDebug("[{applicationId}] Sound-only watchdog not armed for {pair}: no sound handler", applicationId, Pair.PairUIDName);
        _ = Task.Run(async () =>
        {
            try
            {
                // A redraw leaves a looping emote running without its sound; replay the emote once the model settled.
                await Task.Delay(EmoteSoundRestart.SettleDelayMs).ConfigureAwait(false);
                PSyncPoseDiag("settle", contentId, who);
                bool replayed;
                var poseSkipped = false;
                var preMode = "-";
                if (fullRestart && soundOnlyNoRedraw)
                {
                    // 1.15.6.427 (PFAF-27): the promotion check at apply time can be stale. Read the emote state again right before the
                    // restart; a pair that is no longer in a restartable looping emote gets one forced redraw instead of a restart.
                    var settle = (Found: false, Looping: false, Mode: "-");
                    try
                    {
                        settle = await _dalamudUtil.RunOnFrameworkThread(() =>
                        {
                            if (!_dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(contentId, out var address, out _) || !_dalamudUtil.IsLiveObject(address))
                                return (false, false, "-");
                            return (true, EmoteSoundRestart.IsLoopingEmote(address), EmoteSoundRestart.ReadMode(address));
                        }).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        settle = (true, false, "unreadable");
                        Logger.LogDebug(ex, "Could not read emote state at the settle for {pair}", who);
                    }
                    preMode = settle.Mode;
                    if (SoundOnlyRefreshRule.PromoteAtSettle(soundOnlyNoRedraw, settle.Found, settle.Looping))
                    {
                        Logger.LogInformation("[{applicationId}] Sound-only change for {pair}: not in a looping emote at the settle (mode {mode}); redrawing once instead of a restart",
                            applicationId, who, settle.Mode);
                        if (verifyTicket != null) SoundOnlyVerifier.Shared.Disarm(verifyTicket);
                        if (_psyncDisposed || !Pair.HasCachedData) return;
                        // 1.15.6.440 (V3): full redraw is required here (pair left looping emote so new .scd cannot reload via light reapply),
                        // but arm the reapply-scoped flag so a dropped reapply clears it instead of leaking to a later unrelated apply.
                        PSyncSupersedeSoundOnlyFallback();
                        Interlocked.Exchange(ref _forkBypassDebounceOnce, 1);
                        Interlocked.Exchange(ref _psyncReapplyRedrawOnce, 1);
                        Pair.ReapplyCachedData(forced: true);
                        return;
                    }
                }
                if (fullRestart)
                {
                    // Stop, let the game drop the running timeline (and the VFX that carried the sound), then play from the start.
                    ulong target = 0;
                    var savedPose = default(EmoteSoundRestart.PoseSnapshot);
                    var skipped = false;
                    var playSkipped = false;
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
                        return _dalamudUtil.IsLiveObject(address) && EmoteSoundRestart.PlayEmoteFromStart(Logger, address, who, emoteId, target, savedPose, out playSkipped);
                    }).ConfigureAwait(false);
                    verifyTicket?.MarkRestarted();
                    // 1.15.6.413 (412 audit INFO-1): the second pose guard (after the gap) also counts as "restart skipped".
                    poseSkipped |= playSkipped;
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
                if (verifyTicket != null)
                {
                    var skippedForPose = poseSkipped;
                    var modeBefore = preMode;
                    _ = Task.Run(async () => await PSyncSoundOnlyVerifyAsync(applicationId, verifyTicket, skippedForPose, modeBefore).ConfigureAwait(false));
                }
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
                if (verifyTicket != null) SoundOnlyVerifier.Shared.Disarm(verifyTicket);
                Logger.LogWarning(ex, "[{applicationId}] Emote sound restart failed", applicationId);
            }
        });
    }

    /// <summary>
    /// 1.15.6.414 (DJ sound-only fix): after the emote restart, wait up to <see cref="SoundOnlyRefreshRule.VerifyTimeoutMs"/> for the
    /// pair's changed .scd to resolve to its new file. If it does not, redraw once (same path as the auto-fix: one forced
    /// reapply with a redraw). A newer apply supersedes the wait, and a restart skipped for a seated pose never redraws.
    /// </summary>
    private async Task PSyncSoundOnlyVerifyAsync(Guid applicationId, SoundOnlyVerifier.Ticket ticket, bool poseSkipped, string preMode)
    {
        try
        {
            var result = await SoundOnlyVerifier.Shared.WaitAsync(ticket, SoundOnlyRefreshRule.VerifyTimeoutMs).ConfigureAwait(false);
            // 1.15.6.415 (414 audit L-2): a handler disposed during the wait never reapplies.
            if (_psyncDisposed) result = SoundOnlyVerifyResult.Superseded;
            var redraw = SoundOnlyRefreshRule.CanRetry(ticket.Attempt) && SoundOnlyRefreshRule.ShouldRedraw(result, poseSkipped) && ticket.TakeRedraw();
            var path = result == SoundOnlyVerifyResult.Ok ? ticket.MatchedGamePath : ticket.Expected.Keys.FirstOrDefault() ?? string.Empty;
            PSyncRedrawDiagVerify(applicationId, ticket.ContentId, SoundOnlyRefreshRule.Word(result), path, redraw, poseSkipped, preMode, ticket.Expected, ticket.MatchedFilePath);
            if (!redraw)
            {
                if (result == SoundOnlyVerifyResult.Timeout && !SoundOnlyRefreshRule.CanRetry(ticket.Attempt))
                {
                    Logger.LogInformation("[{applicationId}] Sound-only change for {pair}: second verify after fallback redraw timed out; stopping (no further retry)",
                        applicationId, Pair.UserData.AliasOrUID);
                }
                return;
            }
            Logger.LogDebug("[{applicationId}] Sound-only change for {pair}: the new sound did not load after the emote restart; redrawing once",
                applicationId, Pair.PairUIDName);
            if (_psyncDisposed || !Pair.HasCachedData) return; // 415 (L-2); 440 (V3): do not arm redraw if no cached data
            // 1.15.6.443: register a pending fallback redraw so a late matching .scd load can cancel it before it starts,
            // and if it does run, OnForkDataApplied will do a full emote restart and arm the second verify check (at most 1 retry).
            var fallback = SoundOnlyVerifier.Shared.ArmFallback(ticket.ContentId, applicationId, ticket.Expected, ticket.DataHash);
            PSyncSetPendingSoundOnlyFallback(fallback);
            // 1.15.6.440 (V3): full redraw is required here (new .scd did not resolve after emote restart),
            // using the reapply-scoped flag so a dropped reapply clears it cleanly.
            Interlocked.Exchange(ref _forkBypassDebounceOnce, 1);
            Interlocked.Exchange(ref _psyncReapplyRedrawOnce, 1);
            Pair.ReapplyCachedData(forced: true);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "[{applicationId}] Sound-only watchdog failed", applicationId);
        }
    }
}
