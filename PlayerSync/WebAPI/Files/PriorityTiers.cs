namespace MareSynchronos.WebAPI.Files;

/// <summary>
/// The five download priority tiers. A lower number downloads first. A player's tier is the best (lowest)
/// tier they match. All tiers are always on.
/// </summary>
public static class PriorityTiers
{
    /// <summary>Players explicitly in the priority list (UID or vanity ID). Always enabled.</summary>
    public const int Listed = 0;
    /// <summary>People on the in-game (FFXIV) friends list.</summary>
    public const int InGameFriend = 1;
    /// <summary>Members of your party (normal or cross-world).</summary>
    public const int PartyMember = 2;
    /// <summary>Direct syncs: players you and they have paired with (both sides).</summary>
    public const int DirectSync = 3;
    /// <summary>Everyone else.</summary>
    public const int Everyone = 4;

    /// <param name="whitelistedSound">1.15.6.424: "Prioritize players playing a whitelisted sound" is on and the player's data holds a
    /// whitelisted sound. They download in the top tier (the listed tier: the existing top tier already has the whole slot budget
    /// first and no new tier is needed, so the per-tier slot shares stay as they were).</param>
    public static int Classify(bool listed, bool inGameFriend, bool partyMember, bool directSync, bool whitelistedSound = false)
    {
        if (listed || whitelistedSound) return Listed;
        if (inGameFriend) return InGameFriend;
        if (partyMember) return PartyMember;
        if (directSync) return DirectSync;
        return Everyone;
    }

    /// <summary>1.15.6.425 (424 audit L-2): the whitelisted-sound boost applies to a file only when the option is on, the file is one
    /// of the player's sound files and their data holds a whitelisted sound. Checked in that order (cheap first; the whitelist
    /// match runs only for sound files with the option on).</summary>
    public static bool SoundBoost(bool optionOn, Func<bool> isSoundFile, Func<bool> hasWhitelistedSound)
        => optionOn && isSoundFile() && hasWhitelistedSound();

    /// <summary>1.15.6.443: pair-level whitelisted-sound boost (crowd tier, memory budget, not-drawn defer, apply/batch tiering, status display).</summary>
    public static bool PairSoundBoost(bool optionOn, Func<bool> hasWhitelistedSound)
        => optionOn && hasWhitelistedSound();

    /// <summary>1.15.6.443: pair-level tier classification including the whitelisted-sound pair boost.</summary>
    public static int PairTier(bool listed, bool inGameFriend, bool partyMember, bool directSync, bool prioritizeWhitelistedSound, Func<bool> hasWhitelistedSound)
        => Classify(listed, inGameFriend, partyMember, directSync, PairSoundBoost(prioritizeWhitelistedSound, hasWhitelistedSound));

    /// <summary>1.15.6.443: not-drawn deferral rule: tiers 3-4 defer while not drawn; tiers 0-2 pre-fetch.</summary>
    public static bool DefersForNotDrawn(bool isNotDrawn, int tier)
        => isNotDrawn && tier >= DirectSync;

    /// <summary>1.15.6.424: the best (lowest) tier among the players that need one file. Everyone when there is nobody.</summary>
    public static int BestOf<T>(IEnumerable<T> players, Func<T, int> tierOf)
    {
        var best = Everyone;
        foreach (var p in players)
        {
            var t = tierOf(p);
            if (t < best) best = t;
        }
        return best;
    }

    public static string Name(int tier) => tier switch
    {
        Listed => "listed",
        InGameFriend => "in-game friend",
        PartyMember => "party/alliance member",
        DirectSync => "direct sync",
        _ => "everyone else",
    };

    /// <summary>1.15.6.441: concise single-token tier label for finalize timing logs (no names or UIDs).</summary>
    public static string ShortName(int tier) => tier switch
    {
        Listed => "listed",
        InGameFriend => "friend",
        PartyMember => "party",
        DirectSync => "direct",
        _ => "other",
    };
}