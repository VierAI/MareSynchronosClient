namespace MareSynchronos.Services;

/// <summary>
/// 1.15.6.424 (VierAI): pure rules for sounds that the blacklist auto-mute removed from a pair's applied data ("stripped").
/// A load of a stripped path plays nothing, so it must not count as noise: it never restarts a Noises fade timer and never records
/// a failed load. A Noises row whose every recently loaded sound is now stripped is shown as blocked and dropped after
/// <see cref="BlockedLingerSeconds"/>. No config, permission or apply code lives here.
/// </summary>
public static class StrippedSounds
{
    /// <summary>How long a row whose sounds are all stripped stays listed (dimmed, "blocked") before it is dropped.</summary>
    public const double BlockedLingerSeconds = 8;

    /// <summary>Tooltip first lines for a blocked row.</summary>
    public const string BlockedTitle = "Blocked (blacklisted)";
    public const string BlockedDetail = "Sound removed, not playing";

    /// <summary>True when <paramref name="gamePath"/> is in the applied strip signature (lower-case paths joined with '|').
    /// A null signature (nothing applied yet) or an empty one (stripping off) never blocks.</summary>
    public static bool IsStripped(string? appliedSignature, string? gamePath)
    {
        if (string.IsNullOrEmpty(appliedSignature) || string.IsNullOrEmpty(gamePath)) return false;
        var lower = gamePath.ToLowerInvariant();
        foreach (var part in appliedSignature.Split('|'))
            if (string.Equals(part, lower, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>True when there is at least one flagged sound and every one of them is stripped.</summary>
    public static bool AllStripped(IReadOnlyCollection<string> flaggedGamePaths, string? appliedSignature)
    {
        if (flaggedGamePaths.Count == 0 || string.IsNullOrEmpty(appliedSignature)) return false;
        foreach (var p in flaggedGamePaths)
            if (!IsStripped(appliedSignature, p)) return false;
        return true;
    }

    /// <summary>The flagged paths of a row: the newest sound, plus every sound loaded since the current sound state began
    /// (minus a small grace for a loop that starts just after its sound), or in the last <paramref name="recentSeconds"/> seconds.</summary>
    public static List<string> FlaggedPaths(IReadOnlyList<(string GamePath, DateTimeOffset At)> newestFirst, DateTimeOffset? stateSince,
        DateTimeOffset now, double graceSeconds, double recentSeconds)
    {
        var result = new List<string>();
        for (var i = 0; i < newestFirst.Count; i++)
        {
            var (path, at) = newestFirst[i];
            var inState = stateSince != null && at >= stateSince.Value.AddSeconds(-graceSeconds);
            if (i == 0 || inState || (now - at).TotalSeconds <= recentSeconds) result.Add(path);
        }
        return result;
    }

    /// <summary>1.15.6.425 (424 audit I-4): forget the "blocked since" time of every row that was not blocked this frame, so a row that
    /// unblocks and later blocks again starts a fresh linger time. Returns how many were removed.</summary>
    public static int PruneUnseen<T>(Dictionary<string, T> since, IReadOnlySet<string> seenThisFrame, List<string> scratch)
    {
        if (since.Count == 0) return 0;
        scratch.Clear();
        foreach (var key in since.Keys) if (!seenThisFrame.Contains(key)) scratch.Add(key);
        foreach (var key in scratch) since.Remove(key);
        return scratch.Count;
    }

    /// <summary>1.15.6.425: the Noises filter as the blacklist strip sees it: auto-mute blacklisted on/off and both word lists.</summary>
    public readonly record struct FilterState(bool AutoMuteOn, IReadOnlyList<string> White, IReadOnlyList<string> Black);

    /// <summary>1.15.6.425: a sound is blocked (stripped from applied data, or redirected to silence) under this state: auto-mute
    /// blacklisted on, an .scd file, no whitelist word in the file name (the whitelist wins) and a blacklist word in it. Same rule as
    /// NoiseFilter.Match (file name only, not case-sensitive).</summary>
    public static bool IsBlockedUnder(FilterState state, string? gamePath)
    {
        if (!state.AutoMuteOn || string.IsNullOrEmpty(gamePath) || !gamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)) return false;
        var file = Path.GetFileName(gamePath);
        foreach (var w in state.White) if (!string.IsNullOrEmpty(w) && file.Contains(w, StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var b in state.Black) if (!string.IsNullOrEmpty(b) && file.Contains(b, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>1.15.6.425: the sounds of a player that a filter edit newly blocks (blocked now, not blocked before). A player with any
    /// such sound may be playing it right now, so it is silenced at once (forced reapply with a redraw); the others are left alone.</summary>
    public static List<string> NewlyBlocked(IEnumerable<string>? gamePaths, FilterState before, FilterState after)
    {
        var result = new List<string>();
        if (gamePaths == null) return result;
        foreach (var p in gamePaths)
            if (IsBlockedUnder(after, p) && !IsBlockedUnder(before, p)) result.Add(p);
        return result;
    }

    /// <summary>A blocked row is dropped once it has been blocked for <see cref="BlockedLingerSeconds"/>.</summary>
    public static bool ShouldDrop(DateTimeOffset blockedSince, DateTimeOffset now)
        => (now - blockedSince).TotalSeconds >= BlockedLingerSeconds;
}

/// <summary>
/// 1.15.6.440 (V2): pure gating rules separating blacklisted-sound removal (strip + per-path redirects, default on)
/// from opt-in whole-player muting (default off, requires both flags).
/// </summary>
public static class NoiseBlacklistPolicy
{
    public const bool DefaultRemoveBlacklistedSounds = true;
    public const bool DefaultMutePlayerOnBlacklisted = false;

    /// <summary>1.15.6.440 (V2): true when blacklisted .scd files should be stripped and per-path silenced.</summary>
    public static bool ShouldRemoveBlacklistedSounds(bool removeBlacklistedSounds, bool manuallyOverridden = false)
        => removeBlacklistedSounds && !manuallyOverridden;

    /// <summary>1.15.6.440 (V2): true when a blacklisted sound load should also mute the whole player server-side (opt-in, requires both flags).</summary>
    public static bool ShouldMutePlayerOnBlacklisted(bool removeBlacklistedSounds, bool mutePlayerOnBlacklisted)
        => removeBlacklistedSounds && mutePlayerOnBlacklisted;
}
