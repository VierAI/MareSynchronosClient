namespace MareSynchronos.Services;

/// <summary>
/// 1.15.6.436 (VierAI): pure rules for what the Noises lists may show. A row is a player who actually played a custom sound,
/// meaning a modded file on disk. A sound the game resolves from its own data (footsteps, weapon and ability sounds, a swap to a
/// game file) is not a custom sound, and a file that was only loaded or referenced by the player's data is not a play.
/// No config, permission, mute or apply code lives here: it never mutes or strips anything.
/// </summary>
public static class SoundListingRules
{
    private static readonly string[] DefaultGamePrefixes = ["sound/foot/", "sound/battle/"];

    /// <summary>True if the resolved path is a file on disk (not a game path). Pass the path with any Penumbra prefix removed.</summary>
    public static bool IsDiskPath(string? normalizedFilePath)
    {
        if (string.IsNullOrEmpty(normalizedFilePath)) return false;
        var p = normalizedFilePath;
        return p.Length > 2 && (p[1] == ':' || p.StartsWith("\\\\", StringComparison.Ordinal) || p.StartsWith('/'));
    }

    /// <summary>A game sound path that is the game's own footsteps or battle sounds, never listed as a player's noise on its own.</summary>
    public static bool IsDefaultGameSoundPath(string? gamePath)
    {
        if (string.IsNullOrEmpty(gamePath)) return false;
        var p = gamePath.Replace('\\', '/');
        foreach (var prefix in DefaultGamePrefixes)
            if (p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>A .scd load counts as a played custom sound only when it was redirected (not raw), is not the mute target, and
    /// resolves to a modded file on disk.</summary>
    public static bool CountsAsPlayedSound(bool raw, bool isMuteTarget, string? normalizedFilePath)
        => !raw && !isMuteTarget && IsDiskPath(normalizedFilePath);

    /// <summary>A request that was redirected to the mute target on a pair you muted counts as "tried to play while muted" only when
    /// it is one of the pair's own synced sounds, or at least not a default game sound (a muted player's footsteps are not noise).</summary>
    public static bool CountsAsMutedPlay(bool knownOwnSound, string? gamePath)
        => knownOwnSound || !IsDefaultGameSoundPath(gamePath);

    /// <summary>Main-window Noises section, the same rule as the standalone window: a row whose sounds are all on game channels you
    /// muted is hidden. Otherwise it is listed while it plays or fades, or while you have muted a player who was heard making noise.</summary>
    public static bool MainWindowListed(bool listed, bool hiddenByGameMute, bool mutedByYou, bool heardOrTriedWhileMuted)
    {
        if (hiddenByGameMute) return false;
        if (listed) return true;
        return mutedByYou && heardOrTriedWhileMuted;
    }
}
