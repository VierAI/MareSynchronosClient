using System;

namespace MareSynchronos.PlayerData.Pairs;

/// <summary>1.15.6.426 (PFAF-26): what a reapply request asks for. Bits; Full wins over the others.</summary>
[Flags]
public enum PSyncReapplyMode
{
    None = 0,
    /// <summary>Visibility return, crowd-hold lift, sweep: re-send Glamourer/Customize+/heels/... but no mods and no redraw, when
    /// the data is unchanged and the character is still drawn with the pair's temp collection.</summary>
    Light = 1,
    /// <summary>Texture cap: set the temp mod with the capped paths only (re-send the meta mod), no redraw.</summary>
    CapRefresh = 2,
    /// <summary>A forced reapply that must stay full (eviction, user reapply, blacklist silence...).</summary>
    Full = 4,
}

/// <summary>1.15.6.426: pure rules for the light and cap-refresh reapplies (tested).</summary>
public static class ReapplyModeRule
{
    /// <summary>Visibility flaps: one visibility reapply per pair per this window; a return inside it is folded into one at the end.</summary>
    public static readonly TimeSpan VisibilityWindow = TimeSpan.FromSeconds(2.5);

    /// <summary>Add a request to the pending bits. A forced request that is not light makes the next apply full.</summary>
    public static PSyncReapplyMode Merge(PSyncReapplyMode pending, bool force, bool light, bool capRefresh)
    {
        if (force && !light) pending |= PSyncReapplyMode.Full;
        if (light) pending |= PSyncReapplyMode.Light;
        if (capRefresh) pending |= PSyncReapplyMode.CapRefresh;
        return pending;
    }

    /// <summary>A light reapply is only light when nothing else needs the full path: same data as applied, no filter change, no armed
    /// redraw or forced mods, and the character is still drawn with the pair's temp collection (else it is a full forced apply).</summary>
    public static bool IsLight(PSyncReapplyMode mode, bool sameHash, bool filterChanged, bool redrawArmed, bool forceModsPending, bool collectionOurs, bool filesIntact)
        => (mode & PSyncReapplyMode.Full) == 0 && (mode & PSyncReapplyMode.Light) != 0
           && sameHash && !filterChanged && !redrawArmed && !forceModsPending && collectionOurs && filesIntact;

    /// <summary>1.15.6.427 (426 audit M-1): a light reapply sends no mods, so it also never refetches a missing file. It is only light
    /// when the pair has no recorded missing files, nothing marked its files dirty (eviction, ClearAll, cache cleanup), and every file
    /// path its last apply set still exists. Else the full reapply runs, which checks and downloads.</summary>
    public static bool FilesIntact(bool missingFilesEmpty, bool filesDirty, bool allAppliedPathsExist)
        => missingFilesEmpty && !filesDirty && allAppliedPathsExist;

    /// <summary>Every file path the last apply set still exists (an empty list is fine: the pair has no files).</summary>
    public static bool AppliedFilesExist(System.Collections.Generic.IEnumerable<string> paths, Func<string, bool> exists)
    {
        foreach (var path in paths)
            if (!exists(path)) return false;
        return true;
    }

    /// <summary>A redraw is armed for the next apply: a class/job change redraw, the blacklist silence redraw (426 audit I-3), or a one-shot reapply redraw (440 V3).</summary>
    public static bool RedrawArmed(bool redrawOnNextApplication, bool silenceRedrawOnce, bool reapplyRedrawOnce = false)
        => redrawOnNextApplication || silenceRedrawOnce || reapplyRedrawOnce;

    /// <summary>A cap refresh only sets the files mod: same data, not forced, no filter change, no forced mods pending.</summary>
    public static bool IsCapRefresh(PSyncReapplyMode mode, bool forced, bool sameHash, bool filterChanged, bool forceModsPending)
        => (mode & PSyncReapplyMode.Full) == 0 && (mode & PSyncReapplyMode.CapRefresh) != 0
           && !forced && sameHash && !filterChanged && !forceModsPending;

    /// <summary>After the capped files mod, re-send the meta mod (bumps Penumbra's change counter so the re-flagged slots load the
    /// capped textures). Without a manipulation string there is nothing to re-send: the caps show on the next natural load.</summary>
    public static bool ResendMetaForCapRefresh(bool isPlayer, bool capRefresh, bool filesSet, bool manipSent, bool manipEmpty)
        => isPlayer && capRefresh && filesSet && !manipSent && !manipEmpty;

    /// <summary>An apply that took Full and then failed or was cancelled puts Full back, so a later weaker request can't drop it.</summary>
    public static PSyncReapplyMode RestoreAfterFailure(PSyncReapplyMode pending, PSyncReapplyMode taken)
        => (taken & PSyncReapplyMode.Full) != 0 ? pending | PSyncReapplyMode.Full : pending;
}

/// <summary>1.15.6.426: a manipulation diff does not redraw by itself for gear meta (Glamourer re-flags the gear slots after a meta change).
/// 1.15.6.427 (audit M-2): it does when the diff touches RSP, EST, GMP, ATCH, SHP or ATR, or cannot be decoded (ManipDiffRule).</summary>
public static class ManipRedrawRule
{
    public static bool Redraw(bool forceApplyMods, string? oldManipulation, string? newManipulation)
        => forceApplyMods || ManipDiffRule.NeedsRedraw(oldManipulation, newManipulation);
}
