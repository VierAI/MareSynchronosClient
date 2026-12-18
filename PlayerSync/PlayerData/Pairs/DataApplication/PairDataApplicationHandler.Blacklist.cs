using MareSynchronos.API.Data;
using MareSynchronos.Services;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.PlayerData.Pairs;

/// <summary>
/// 1.15.6.217 (VierAI): with "Auto-mute players playing blacklisted sounds" on, blacklisted .scd files (file name contains a
/// blacklisted word, NoiseFilter.Match) are removed from the pair's applied copy, so they are never downloaded or redirected and
/// even their first play is silent. A whitelisted file is kept (the whitelist wins, NoiseFilter.Match checks it first). A hand
/// unmute turns the blacklist off for that pair (NoiseAutoMute.IsManuallyOverridden), same as the per-path silencing. The
/// received data keeps every file, so turning auto-mute off or editing the lists restores them on the next reapply.
/// </summary>
public sealed partial class PairDataApplicationHandler
{
    private string _psyncStripSigPending = string.Empty; // guarded by _forkDebounceLock
    private string? _psyncStripSigApplied;               // guarded by _forkDebounceLock

    private bool PSyncBlacklistStripActive()
        => VierAIConfigStore.Current.NoisesAutoMuteBlacklisted
           && !MareSynchronos.UI.Components.NoiseAutoMute.IsManuallyOverridden(Pair.UserData.UID);

    private static bool PSyncIsBlacklistedScd(string gamePath)
        => gamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase) && NoiseFilter.Match(gamePath) == NoiseFilterMatch.Blacklist;

    /// <summary>The blacklisted .scd paths that would be stripped from these paths right now ("" when stripping is off).</summary>
    private string PSyncStripSignatureFor(IEnumerable<string>? gamePaths)
    {
        if (gamePaths == null || !PSyncBlacklistStripActive()) return string.Empty;
        return string.Join('|', gamePaths.Where(PSyncIsBlacklistedScd).Select(p => p.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal));
    }

    /// <summary>Called with the incoming (unfiltered) data before it is filtered; part of the filter signature.</summary>
    private void PSyncNoteStripSignature(CharacterData received)
    {
        var sig = PSyncStripSignatureFor(received.FileReplacements.Values.SelectMany(l => l).SelectMany(r => r.GamePaths));
        lock (_forkDebounceLock) _psyncStripSigPending = sig;
    }

    /// <summary>1.15.6.425: the blacklist strip applies to this pair (auto-mute blacklisted on, not overridden by a hand unmute).</summary>
    public bool PSyncBlacklistStripIsActive() => PSyncBlacklistStripActive();

    /// <summary>1.15.6.425: every sound this pair can play: their own synced .scd files (received data), the ones their .tmb/.pap/.avfx
    /// reference, and observed VFX sounds. Framework thread (the observed set is framework-thread only).</summary>
    public List<string> PSyncSoundPathsForBlacklist()
    {
        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (PSyncReceivedScdPaths is { } received) all.UnionWith(received);
        if (PSyncReferencedScdPaths is { } referenced) all.UnionWith(referenced);
        all.UnionWith(_psyncObservedForeignScd);
        return [.. all];
    }

    /// <summary>1.15.6.425: a blacklist edit newly blocks a sound this pair may be playing. A redirect or a strip only affects the next
    /// load; a sound that is already playing (a loop) keeps going until the character is redrawn. Arms a full forced reapply
    /// (no duplicate-apply skip) that ends in a redraw, so the playing sound stops now.
    /// 1.15.6.426 (425 audit I-3): its own redraw flag, cleared with the user reapply flags when the reapply stops early.</summary>
    public void PSyncArmBlacklistSilence()
    {
        PSyncSupersedeSoundOnlyFallback();
        Interlocked.Exchange(ref _forkBypassDebounceOnce, 1);
        Interlocked.Exchange(ref _psyncSilenceRedrawOnce, 1);
    }

    /// <summary>1.15.6.424: the strip signature of the data that is applied now (null before the first apply).</summary>
    public string? PSyncAppliedStripSignature
    {
        get { lock (_forkDebounceLock) return _psyncStripSigApplied; }
    }

    /// <summary>1.15.6.424: this path was removed from the applied data and is still blacklisted under the current filter and
    /// option (a whitelist edit or a hand unmute not yet reapplied does not count): a load of it plays nothing.</summary>
    public bool PSyncIsStrippedPath(string gamePath)
        => PSyncBlacklistStripActive() && PSyncIsBlacklistedScd(gamePath) && StrippedSounds.IsStripped(PSyncAppliedStripSignature, gamePath);

    /// <summary>True when a blacklist/whitelist edit or the auto-mute option changed which of this pair's sounds are stripped.</summary>
    public bool PSyncBlacklistStripOutdated()
    {
        string? applied;
        lock (_forkDebounceLock) applied = _psyncStripSigApplied;
        if (applied == null) return false;
        return !string.Equals(applied, PSyncStripSignatureFor(PSyncReceivedScdPaths), StringComparison.Ordinal);
    }

    /// <summary>Removes blacklisted .scd game paths from the (already cloned) data; an entry left without paths is dropped.</summary>
    private void PSyncStripBlacklistedSounds(CharacterData data)
    {
        if (!PSyncBlacklistStripActive()) return;
        var removed = 0;
        foreach (var kind in data.FileReplacements.Keys.ToList())
        {
            var list = data.FileReplacements[kind];
            if (!list.Any(f => f.GamePaths.Any(PSyncIsBlacklistedScd))) continue;
            var result = new List<FileReplacementData>(list.Count);
            foreach (var f in list)
            {
                if (!f.GamePaths.Any(PSyncIsBlacklistedScd)) { result.Add(f); continue; }
                var kept = f.GamePaths.Where(p => !PSyncIsBlacklistedScd(p)).ToArray();
                removed += f.GamePaths.Length - kept.Length;
                if (kept.Length == 0) continue;
                f.GamePaths = kept;
                result.Add(f);
            }
            data.FileReplacements[kind] = result;
        }
        if (removed > 0) Logger.LogDebug("{pair}: {count} blacklisted sound path(s) not applied (auto-mute blacklisted on)", Pair.UserData.AliasOrUID, removed);
    }
}
