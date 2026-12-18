using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.TextureCap;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.PlayerData.Pairs;

/// <summary>
/// 1.15.6.426 (PFAF-26): fewer redraws.
///  - Light reapplies (visibility return, crowd-hold lift, sweep): with the same data and the character still drawn with the pair's
///    temp collection, only Glamourer/Customize+/heels/... are sent again; no mods and no redraw (ReapplyModeRule.IsLight).
///  - Texture cap refresh: the temp mod is set with the capped paths and the meta mod re-sent (counter bump); Glamourer then
///    re-flags the gear slots by itself (its PenumbraAutoRedraw), so gear switches to the smaller copies without a redraw. Body
///    caps ("Gear and bodies") reload only on a redraw: one, coalesced, and never for a settings change.
///  - Visibility flaps: at most one visibility reapply per pair per 2.5 s; a return inside the window gets one at its end.
/// </summary>
public sealed partial class PairDataApplicationHandler
{
    private int _psyncReapplyMode; // PSyncReapplyMode bits, Interlocked
    // 1.15.6.427 (426 audit M-1): what a light reapply needs to know about the pair's files.
    private readonly FilesDirtyTracker _psyncFilesTracker = new();
    private volatile string[] _psyncAppliedFiles = [];
    private readonly object _psyncVisibilityLock = new();
    private DateTime? _psyncLastVisibilityReapplyUtc;
    private bool _psyncVisibilityReapplyDelayed;
    private int _psyncSilenceRedrawOnce; // 1.15.6.426 (425 audit I-3): blacklist silence redraw, cleared with the user flags
    private int _psyncReapplyRedrawOnce; // 1.15.6.440 (V3): one-shot reapply redraw (sound-only fallbacks & auto-heal), cleared if reapply is dropped

    /// <summary>Record what a reapply request asks for (called when the request is received).</summary>
    public void PSyncNoteReapplyRequest(bool force, bool light, bool capRefresh)
    {
        int current, next;
        do
        {
            current = Volatile.Read(ref _psyncReapplyMode);
            next = (int)ReapplyModeRule.Merge((PSyncReapplyMode)current, force, light, capRefresh);
        } while (Interlocked.CompareExchange(ref _psyncReapplyMode, next, current) != current);
    }

    private PSyncReapplyMode PSyncTakeReapplyMode() => (PSyncReapplyMode)Interlocked.Exchange(ref _psyncReapplyMode, 0);

    private void PSyncRestoreReapplyMode(PSyncReapplyMode taken)
    {
        int current, next;
        do
        {
            current = Volatile.Read(ref _psyncReapplyMode);
            next = (int)ReapplyModeRule.RestoreAfterFailure((PSyncReapplyMode)current, taken);
        } while (Interlocked.CompareExchange(ref _psyncReapplyMode, next, current) != current);
    }

    /// <summary>1.15.6.427 (426 audit M-1): the pair has no recorded missing files, nothing marked its files dirty, and every file path its last
    /// apply set exists. Runs off the framework thread (a File.Exists per applied file).</summary>
    private async Task<bool> PSyncFilesIntactAsync()
    {
        if (!MissingFiles.IsEmpty || _psyncFilesTracker.IsDirty) return false;
        var files = _psyncAppliedFiles;
        try
        {
            var allExist = await Task.Run(() => ReapplyModeRule.AppliedFilesExist(files, File.Exists)).ConfigureAwait(false);
            return ReapplyModeRule.FilesIntact(MissingFiles.IsEmpty, _psyncFilesTracker.IsDirty, allExist);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "File check failed for {pair}", Pair.UserData.AliasOrUID);
            return false;
        }
    }

    /// <summary>True when the pair's character is drawn with its temp collection right now (Penumbra assigns it by identity, so a
    /// character that respawned is already drawn modded). False when unknown.</summary>
    private async Task<bool> PSyncCollectionIsOursAsync()
    {
        var collection = _penumbraCollection;
        if (collection == null || !_ipcManager.Penumbra.APIAvailable) return false;
        try
        {
            return await _dalamudUtil.RunOnFrameworkThread(() =>
            {
                var ours = false;
                _dalamudUtil.TryActOnFramework(Pair.ContendId, (chara, _) =>
                {
                    ours = _ipcManager.Penumbra.GetEffectiveCollectionOnFramework(chara.ObjectIndex) == collection.Value;
                }, out _);
                return ours;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Collection check failed for {pair}", Pair.PairUIDName);
            return false;
        }
    }

    /// <summary>The pair came back into view: one light reapply, coalesced over <see cref="ReapplyModeRule.VisibilityWindow"/>.</summary>
    private void PSyncRequestVisibilityReapply()
    {
        TimeSpan delay;
        lock (_psyncVisibilityLock)
        {
            var now = DateTime.UtcNow;
            var (action, wait) = TextureCapRules.Coalesce(_psyncLastVisibilityReapplyUtc, now, ReapplyModeRule.VisibilityWindow, _psyncVisibilityReapplyDelayed);
            if (action == CoalesceAction.Drop) return;
            if (action == CoalesceAction.Fire)
            {
                _psyncLastVisibilityReapplyUtc = now;
                Mediator.Publish(new ReapplyCachedPairDataMessage(Pair, Force: true, Caller: "VisibilityReturn", Light: true));
                return;
            }
            _psyncVisibilityReapplyDelayed = true;
            delay = wait;
        }
        Logger.LogDebug("Pair {pair} came back into view again within {s} s; one reapply at the end of the window", Pair.PairUIDName, ReapplyModeRule.VisibilityWindow.TotalSeconds);
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(delay).ConfigureAwait(false); } catch { /* none */ }
            lock (_psyncVisibilityLock)
            {
                _psyncVisibilityReapplyDelayed = false;
                if (_psyncDisposed || !_isPairValid || !HasCachedData) return;
                _psyncLastVisibilityReapplyUtc = DateTime.UtcNow;
            }
            Mediator.Publish(new ReapplyCachedPairDataMessage(Pair, Force: true, Caller: "VisibilityReturn (flap)", Light: true));
        });
    }

    /// <summary>The texture cap job changed this pair's caps. Gear: refresh the files in place (no redraw). Body, with "Gear and bodies"
    /// and not from a settings change: one forced redraw (body textures only reload on a redraw).</summary>
    public void PSyncTextureCapRefresh(bool gearChanged, bool bodyChanged, bool fromSettings)
    {
        if (!HasCachedData || _psyncDisposed) return;
        var plan = TextureCapRules.Plan(gearChanged, bodyChanged, VierAIConfigStore.Current.TextureCapScope, allowBodyRedraw: !fromSettings);
        switch (plan)
        {
            case CapRefreshPlan.Redraw:
                Logger.LogInformation("Texture cap: {pair} body textures changed (Gear and bodies); one redraw so they reload", Pair.UserData.AliasOrUID);
                Mediator.Publish(new ReapplyCachedPairDataMessage(Pair, Force: true, Caller: "TextureCapBody"));
                break;
            case CapRefreshPlan.TextureRefresh:
                Logger.LogDebug("Texture cap: refreshing {pair}'s textures in place (gear {gear}, body {body}{settings}); no redraw",
                    Pair.UserData.AliasOrUID, gearChanged, bodyChanged, fromSettings ? ", settings change" : string.Empty);
                Mediator.Publish(new ReapplyCachedPairDataMessage(Pair, Force: false, Caller: "TextureCapRefresh", CapRefresh: true));
                break;
        }
    }
}
