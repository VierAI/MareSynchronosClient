namespace MareSynchronos.WebAPI.Files;

/// <summary>
/// 1.15.6.213: per-tier slot split for transfers and pair loading (owner's design) over the five priority tiers
/// (<see cref="PriorityTiers"/>: listed, in-game friend, party/alliance, direct sync, everyone else). The first design gave each tier
/// floor(total / 5) base slots and lent half of the idle slots down (20 slots: 2 / 3 / 4 / 4 / 7).
/// A tier with more work than its share claws back as many slots as it needs from the tiers below it (top tier first).
/// 1.15.6.427 (PFAF-28): the idle shares above are no longer kept back (that left slots unused, and with an all-"everyone else" crowd
/// the queue sat at "+N waiting" with free slots). Only a small reserve (<see cref="Reserve"/>) stays for the upper tiers so a newly
/// arrived listed, friend or party player starts at once; every other slot is lent down to the tiers that have work.
/// Running work is never interrupted: a tier over its allowance just starts nothing new until its running work drops below it. The
/// allowances always add up to the total. Below 5 slots there is no split: every slot goes to the best waiting tier (the old strict order).
/// </summary>
public static class TierSlots
{
    public const int Tiers = 5;

    /// <summary>The idle shares after lending (null when total &lt; 5: no split).</summary>
    public static int[]? Shares(int total)
    {
        if (total < Tiers) return null;
        var b = total / Tiers;
        var cur = b + (total - (b * Tiers));
        var keep = new int[Tiers];
        for (var i = 0; i < Tiers - 1; i++)
        {
            var lend = cur / 2;
            keep[i] = cur - lend;
            cur = b + lend;
        }
        keep[Tiers - 1] = cur;
        return keep;
    }

    /// <summary>
    /// 1.15.6.427 (PFAF-28): the slots held back for the upper tiers (listed, friend, party, direct) while they are idle: a small pool of
    /// <c>clamp(total / 6, 3, 5)</c> slots spread top-down one each (the top tier first gets the extra), so a newly arrived top-tier
    /// player still starts at once. Everything else is lent down to the tier(s) that have work (null when total &lt; 5: no split).
    /// </summary>
    public static int[]? Reserve(int total)
    {
        if (total < Tiers) return null;
        var pool = Math.Clamp(total / 6, 3, 5);
        var reserve = new int[Tiers];
        for (var i = 0; pool > 0; i = (i + 1) % (Tiers - 1), pool--) reserve[i]++;
        return reserve;
    }

    /// <summary>
    /// Slots each tier may hold right now, given its demand (running + waiting). Null when total &lt; 5.
    /// 1.15.6.427 (PFAF-28): an upper tier holds what it has demand for, or its small reserve (<see cref="Reserve"/>) when that is more; its
    /// idle share is no longer kept back, so an "everyone else" crowd can use every slot except the reserve. The last tier gets what is left.
    /// The allowances add up to the total.
    /// </summary>
    public static int[]? Allowances(int total, ReadOnlySpan<int> demand)
    {
        var reserve = Reserve(total);
        if (reserve == null) return null;
        var allow = new int[Tiers];
        var remaining = total;
        for (var i = 0; i < Tiers - 1; i++)
        {
            var want = Math.Max(reserve[i], i < demand.Length ? demand[i] : 0);
            allow[i] = Math.Min(remaining, want);
            remaining -= allow[i];
        }
        allow[Tiers - 1] = remaining;
        return allow;
    }

    public static int Clamp(int tier) => Math.Clamp(tier, 0, Tiers - 1);

    /// <summary>Short text for logs and tooltips, e.g. "reserve 1/1/1/0 for the upper tiers, the rest goes to whoever has work".</summary>
    public static string Describe(int total)
    {
        var r = Reserve(total);
        return r == null ? "no split (fewer than 5)" : "reserve " + string.Join('/', r.Take(Tiers - 1)) + " for the upper tiers when idle; the rest goes to whoever has work";
    }
}
