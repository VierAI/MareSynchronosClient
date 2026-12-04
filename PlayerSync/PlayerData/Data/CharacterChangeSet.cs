﻿using System.Collections.Generic;
using System.Linq;

namespace MareSynchronos.PlayerData.Pairs;

/// <summary>
/// Helpers for the live <see cref="PlayerChanges"/> set of an apply.
/// <see cref="PairDataApplicationHandler"/> may add <see cref="PlayerChanges.ForcedRedraw"/>
/// after the ordered snapshot is first taken (sound-only promotion, 407 M1).
/// The post-redraw wait, the IPC redraw-flag reset, and the Customize+/Heels reapply
/// must inspect the live set, or a snapshot refreshed after that promotion — never a
/// snapshot taken before it.
/// </summary>
internal static class CharacterChangeSet
{
    public static PlayerChanges[] Order(ICollection<PlayerChanges> characterChanges)
        => characterChanges.OrderBy(change => (int)change).ToArray();

    // 1.15.6.410 (409 L1): these take the live HashSet on purpose. The ordered snapshot from Order() is an array, so passing
    // it (the 407 bug) no longer compiles.
    public static bool NeedsPostRedrawFollowUp(HashSet<PlayerChanges> liveChanges)
        => liveChanges.Contains(PlayerChanges.ForcedRedraw);

    /// <summary>The one decision the apply handler uses before it holds a redraw and again to wait for the character to draw after it.</summary>
    public static bool ShouldWaitAfterRedraw(bool isPlayer, HashSet<PlayerChanges> liveChanges)
        => isPlayer && NeedsPostRedrawFollowUp(liveChanges);

    /// <summary>
    /// 1.15.6.409 (408 I2): true when a sound-only change still has to decide between an emote restart and a redraw.
    /// </summary>
    public static bool NeedsSoundOnlyPromotionCheck(HashSet<PlayerChanges> characterChanges)
        => characterChanges.Contains(PlayerChanges.SoundOnlyRefresh) && !characterChanges.Contains(PlayerChanges.ForcedRedraw);

    /// <summary>
    /// 1.15.6.409 (408 I2): the promotion step the apply handler runs. Without a looping emote to restart, a sound-only
    /// change becomes a ForcedRedraw and the redraw group is set to it. Returns true when it promoted.
    /// </summary>
    public static bool PromoteSoundOnlyRefresh(HashSet<PlayerChanges> characterChanges, PlayerChanges[][] changeGroup, bool loopingEmote)
    {
        if (!NeedsSoundOnlyPromotionCheck(characterChanges) || loopingEmote)
        {
            return false;
        }

        characterChanges.Add(PlayerChanges.ForcedRedraw);
        if (changeGroup.Length > 0)
        {
            changeGroup[^1] = [PlayerChanges.ForcedRedraw];
        }

        return true;
    }
}
