namespace MareSynchronos.WebAPI.Files;

/// <summary>
/// 1.15.6.424: "Prioritize players playing a whitelisted sound". Pure helper. Remembers, per player, the .scd game paths in the
/// last data they sent (the unfiltered copy, before any mute strips sounds) and answers whether one of them is on the Noises
/// whitelist. The download queue then puts that player's SOUND files in the top tier (<see cref="PriorityTiers.Listed"/>);
/// 1.15.6.425 (424 audit L-2): only the .scd files are boosted, the rest of their files keep the player's normal tier.
/// Priority only: nothing here touches mutes, permissions or what is applied.
/// Thread-safe: the data application thread writes, download threads read; state is an immutable record swapped atomically.
/// </summary>
public sealed class WhitelistedSoundPriority
{
    private sealed record State(IReadOnlySet<string>? Paths, IReadOnlySet<string>? SoundHashes, string Signature, bool Hit);
    private State _state = new(null, null, string.Empty, false);

    /// <summary>1.15.6.425: the file hashes of the .scd replacements.
    /// 1.15.6.426 (425 audit L-1): only hashes whose game paths are ALL .scd (over every entry with that hash); a file that is also
    /// used under another extension keeps the player's normal tier.</summary>
    public static HashSet<string> ScdHashesOf(IEnumerable<(IEnumerable<string>? GamePaths, string? Hash)> replacements)
    {
        var scd = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var other = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (paths, hash) in replacements)
        {
            if (string.IsNullOrEmpty(hash) || paths == null) continue;
            foreach (var p in paths)
            {
                if (string.IsNullOrEmpty(p)) continue;
                if (p.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)) scd.Add(hash); else other.Add(hash);
            }
        }
        scd.ExceptWith(other);
        return scd;
    }

    /// <summary>1.15.6.425: this file hash is one of the player's sound files (from the last data they sent).</summary>
    public bool IsSoundFile(string? hash)
    {
        if (string.IsNullOrEmpty(hash)) return false;
        var s = Volatile.Read(ref _state);
        return s.SoundHashes != null && s.SoundHashes.Contains(hash);
    }

    /// <summary>The sound game paths from a data set's file replacements (any case of .scd).</summary>
    public static HashSet<string> ScdPathsOf(IEnumerable<IEnumerable<string>?> gamePathLists)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var list in gamePathLists)
        {
            if (list == null) continue;
            foreach (var p in list)
                if (!string.IsNullOrEmpty(p) && p.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)) set.Add(p);
        }
        return set;
    }

    /// <summary>True when at least one path is whitelisted.</summary>
    public static bool AnyWhitelisted(IReadOnlySet<string>? scdPaths, Func<string, bool> isWhitelisted)
    {
        if (scdPaths == null) return false;
        foreach (var p in scdPaths)
            if (isWhitelisted(p)) return true;
        return false;
    }

    /// <summary>Replaces the remembered paths with the ones from newly received data (null = no data). Returns true when the
    /// whitelisted-sound answer changed, so waiting downloads must be re-tiered.</summary>
    public bool Set(IReadOnlySet<string>? scdPaths, string whitelistSignature, Func<string, bool> isWhitelisted, IReadOnlySet<string>? soundHashes = null)
    {
        var hit = AnyWhitelisted(scdPaths, isWhitelisted);
        var next = new State(scdPaths, soundHashes, whitelistSignature, hit);
        var before = Interlocked.Exchange(ref _state, next);
        // 1.15.6.425: compare with the old paths under the CURRENT whitelist, not a hit cached under an older one.
        var beforeHit = string.Equals(before.Signature, whitelistSignature, StringComparison.Ordinal) ? before.Hit : AnyWhitelisted(before.Paths, isWhitelisted);
        return beforeHit != hit;
    }

    /// <summary>The player's last data holds a whitelisted sound right now. The answer is cached per whitelist signature, so an
    /// edit of the whitelist words is picked up on the next call.</summary>
    public bool Has(string whitelistSignature, Func<string, bool> isWhitelisted)
    {
        // 1.15.6.425 (424 audit I-1): the re-match is published with CompareExchange, so a Set() that ran in between (new data on
        // the apply thread) is never overwritten with the old paths; on a lost race the newer state is evaluated instead.
        while (true)
        {
            var s = Volatile.Read(ref _state);
            if (s.Paths == null) return false;
            if (string.Equals(s.Signature, whitelistSignature, StringComparison.Ordinal)) return s.Hit;
            var hit = AnyWhitelisted(s.Paths, isWhitelisted);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _state, new State(s.Paths, s.SoundHashes, whitelistSignature, hit), s), s)) return hit;
        }
    }

    public void Clear() => Volatile.Write(ref _state, new State(null, null, string.Empty, false));

    /// <summary>1.15.6.429: the last remembered .scd paths (unfiltered), used by download-priority and Noises.</summary>
    public IReadOnlySet<string>? Paths => Volatile.Read(ref _state).Paths;
}
