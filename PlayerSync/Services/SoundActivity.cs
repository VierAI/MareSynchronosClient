using Dalamud.Game.Text.SeStringHandling;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Configurations;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services.Mediator;
using MareSynchronos.UI;
using MareSynchronos.UI.Components;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Numerics;
using CharacterData = MareSynchronos.API.Data.CharacterData;

namespace MareSynchronos.Services;

/// <summary>Raised by <c>PairHandler</c> whenever a sound file (.scd) is loaded for one of a pair's objects.
/// 1.15.6.206: <paramref name="Sustained"/> = looping or long (the sound keeps playing while the pair is ACTIVE);
/// <paramref name="Restored"/> = re-counted by an unmute restore (no new load), never triggers the blacklist auto-mute.</summary>
public record PairSoundLoadedMessage(Pair Pair, string GamePath, string FilePath, SoundChannels Channels = SoundChannels.None, int UnmappedBus = -1,
    bool Sustained = false, bool Restored = false) : SameThreadMessage;

/// <summary>1.15.6.207: the last sustained sound of a pair, game and file path together (one reference: read and written atomically).</summary>
public sealed record SustainedSound(string GamePath, string FilePath);

/// <summary>Raised when a pair's sound state enters or leaves <see cref="SoundState.Active"/> (name tags need a redraw).</summary>
public record PairSoundActiveChangedMessage(Pair Pair) : SameThreadMessage;

/// <summary>1.15.6.204: a pair whose sounds you muted just requested one of their synced sounds (stripped .scd or a mute-redirected
/// path) on their character: the play is seen even though it is silent.</summary>
public record PairMutedSoundPlayedMessage(Pair Pair, string GamePath) : SameThreadMessage;

/// <summary>Asks the Noise makers window to re-read its on/off setting.</summary>
public record NoiseMakersSettingChangedMessage : MessageBase;

/// <summary>Sound activity of a pair, see <see cref="SoundActivity"/>.</summary>
public enum SoundState
{
    /// <summary>No recent sound.</summary>
    None,
    /// <summary>Looping emote plus a modded sound file: "making noise now".</summary>
    Active,
    /// <summary>Stopped (or one-shot): icon starts at <see cref="SoundActivity.StoppedAlpha"/> and fades.</summary>
    Fading,
}

/// <summary>
/// Shared "is this pair making noise" rules for the main window speaker, the name-tag speaker and the Noise makers window.
///
/// State machine (state lives on <see cref="Pair"/>):
/// - ACTIVE: the character is in a looping state (<see cref="IsLoopingMode"/>) AND a .scd sound file was loaded via Penumbra.
///   Either order works: a sound that loads while already looping, or a loop that starts within
///   <see cref="LoopStartGraceSeconds"/> after the sound load. A loop alone (sit/doze with no sound file) is never ACTIVE.
/// - ACTIVE -> FADING when the loop ends (or the pair stops being visible), or when the pair's data is re-applied and
///   no longer contains any .scd replacement.
/// - Any .scd load while NOT in a looping state goes straight to FADING (never ACTIVE).
/// - FADING starts at <see cref="StoppedAlpha"/>; a one-shot load during a fade extends it, capped at one extra fade length.
///
/// LIMITATIONS (need in-game verification):
/// - The only sound signal is Penumbra's resource-load event for .scd files, so vanilla (unmodded) sounds are never seen.
/// - There is no emote start/stop event; the loop state is polled (<see cref="PollIntervalMs"/>) from <c>Character.Mode</c>.
///   Whether <c>EmoteLoop</c>/<c>InPositionLoop</c>/<c>Performance</c> match the emotes you care about is unverified.
/// - A one-shot sound played while the character happens to be in a silent looping pose (e.g. sitting) counts as ACTIVE
///   until the pose ends.
/// </summary>
public static class SoundActivity
{
    /// <summary>Icon alpha when the player stops making noise (start of the fade).</summary>
    public const float StoppedAlpha = 0.75f;

    /// <summary>Icon alpha at the end of the fade.</summary>
    public const float FadeEndAlpha = 0.15f;

    /// <summary>Seconds over which a fading icon goes from <see cref="StoppedAlpha"/> to <see cref="FadeEndAlpha"/> and then drops
    /// from the Noises lists. Fork setting VierAIConfig.NoisesFadeSeconds (10-300, default 60).</summary>
    public static double FadeSeconds => Math.Clamp(VierAIConfigStore.Current.NoisesFadeSeconds, 10, 300);

    /// <summary>How often (ms) the loop state of a visible pair is read.</summary>
    public const long PollIntervalMs = 250;

    /// <summary>A loop that starts within this many seconds after a sound load counts as "sound loaded while looping".</summary>
    public const double LoopStartGraceSeconds = 1.5;

    /// <summary>Private-use game glyph for the name tag speaker. Change here if it is not the speaker glyph in game.</summary>
    public const string NamePlateSpeakerGlyph = "\uE039";

    public static readonly SeStringTextColors NamePlateSpeakerColors = new(Foreground: 0x00FF00u, Glow: 0x010101u);

    /// <summary>Character modes treated as "looping" (a sound while in one of these is ACTIVE).</summary>
    public static bool IsLoopingMode(CharacterModes mode)
        => mode is CharacterModes.EmoteLoop or CharacterModes.InPositionLoop or CharacterModes.Performance;

    public static bool IsActive(Pair pair) => pair.SoundState == SoundState.Active;

    /// <summary>
    /// Speaker glyph for the main window, Noises and analysis viewer: a plain speaker while fading, the speaker with a
    /// wave crescent coming out of it while ACTIVE (1.15.5.910). The name-tag glyph is separate.
    /// </summary>
    public static Dalamud.Interface.FontAwesomeIcon SpeakerIcon(Pair pair)
        => IsActive(pair) ? Dalamud.Interface.FontAwesomeIcon.VolumeDown : Dalamud.Interface.FontAwesomeIcon.VolumeOff;

    /// <summary>Speaker icon color: full brightness while ACTIVE, otherwise fading from 75% by time since the fade started.</summary>
    public static Vector4 IconColor(Pair pair, TimeSpan sinceFadeStart)
    {
        var green = Dalamud.Interface.Colors.ImGuiColors.HealerGreen;
        if (pair.SoundState == SoundState.Active) return green;

        var fade = (float)Math.Clamp(sinceFadeStart.TotalSeconds / FadeSeconds, 0d, 1d);
        var alpha = StoppedAlpha - ((StoppedAlpha - FadeEndAlpha) * fade);
        return new Vector4(green.X, green.Y, green.Z, alpha);
    }

    /// <summary>Tooltip text for the speaker icon.</summary>
    public static string Describe(Pair pair, TimeSpan since)
    {
        var text = pair.SoundState == SoundState.Active
            ? $"Making noise now (modded sound in a looping emote), started {UiSharedService.ApproxElapsedTimeToString(since)}."
            : $"Last made modded noise {UiSharedService.ApproxElapsedTimeToString(since)}.";
        // 1210: failed .scd loads are ignored for the state; mention a recent one.
        var failed = pair.SoundLastFailedAt;
        if (failed != null && (DateTimeOffset.UtcNow - failed.Value).TotalSeconds <= FadeSeconds) text += "\nA sound file failed to load.";
        return text;
    }

    /// <summary>1211: short state for tooltips and sorting: ACTIVE, FADING, failed (only a failed load recently), or none.</summary>
    public static string StateLabel(Pair pair, DateTimeOffset now)
    {
        if (pair.SoundState == SoundState.Active) return "ACTIVE";
        if (IsListed(pair, now)) return "FADING";
        if (pair.SoundLastFailedAt != null && (now - pair.SoundLastFailedAt.Value).TotalSeconds <= FadeSeconds) return "failed";
        return "none";
    }

    /// <summary>1211: sort rank for the state (higher = more relevant): ACTIVE 3, FADING 2, failed 1, none 0.</summary>
    public static int StateRank(Pair pair, DateTimeOffset now) => StateLabel(pair, now) switch
    {
        "ACTIVE" => 3,
        "FADING" => 2,
        "failed" => 1,
        _ => 0,
    };

    /// <summary>True while the pair should still be listed (ACTIVE, or FADING and not fully faded).</summary>
    public static bool IsListed(Pair pair, DateTimeOffset now)
        => pair.SoundState == SoundState.Active
            || (pair.SoundState == SoundState.Fading && pair.SoundStateSince != null
                && (now - pair.SoundStateSince.Value).TotalSeconds <= FadeSeconds);

    /// <summary>Listed in Noises: the normal rule, or muted by you after making noise (stays listed as muted while visible).</summary>
    public static bool IsListedOrMuted(Pair pair, DateTimeOffset now)
        => IsListed(pair, now) || (pair.SoundStateSince != null && (pair.UserPair?.OwnPermissions.IsDisableSounds() ?? false));

    /// <summary>
    /// Main-window Noises section: anyone who recently played a sound, with the same fade and the same game-channel hiding as the Noises window;
    /// plus anyone you muted after they were heard making noise (with the mute reason).
    /// A muted play is redirected and is not IsListed noise, so those people are kept while you still have their sounds muted,
    /// but only after they actually played (or were heard while muted). People who only have .scd files are not included.
    /// </summary>
    public static bool IsListedInMainWindow(Pair pair, DateTimeOffset now)
        // 1.15.6.436: the same game-channel hiding as the standalone window (was: a hidden row was shown here with the mute reason).
        => SoundListingRules.MainWindowListed(IsListed(pair, now), SoundChannelLog.HiddenByGameMute(pair.UserData.UID, now),
            pair.UserPair?.OwnPermissions.IsDisableSounds() ?? false, pair.SoundStateSince != null || pair.SoundMutedPlayAt != null);

    /// <summary>A request redirected to the mute target: no sound plays (not a noise), but they did try to play while muted.</summary>
    public static void OnMutedPlaySeen(Pair pair, DateTimeOffset now)
    {
        lock (pair)
        {
            pair.SoundMutedPlayAt = now;
        }
    }

    /// <summary>Someone the main-window Noises list should show: they have synced sounds, or have been heard this session.</summary>
    public static bool IsSoundMaker(Pair pair)
        => pair.SoundStateSince != null
            || (pair.PSyncReceivedScdPaths is { Count: > 0 })
            || (pair.SoundOwnScdPaths is { Count: > 0 });

    /// <summary>Why this pair's sounds are silent, or null if they would be heard. Pause always blocks; a whitelist can beat sound-only mutes.</summary>
    public static string? MuteReason(Pair pair, DateTimeOffset now)
    {
        if (pair.IsPaused)
        {
            var why = pair.GetPauseReason();
            return string.IsNullOrWhiteSpace(why) ? "paused" : "paused (" + why + ")";
        }
        if (NoiseAutoMute.IsTracked(pair.UserData.UID))
            return "blacklist auto-mute";
        if (pair.UserPair?.OwnPermissions.IsDisableSounds() ?? false)
            return "you muted sounds";
        if (pair.UserPair?.OtherPermissions.IsDisableSounds() ?? false)
            return "they disabled sound sync";
        if (SoundChannelLog.HiddenByGameMute(pair.UserData.UID, now))
            return "game sound channel is muted";
        return null;
    }

    /// <summary>Hover text for a Noises row: the latest sound and, if muted, why.</summary>
    public static string HoverDetails(Pair pair, DateTimeOffset now, IReadOnlyList<(string GamePath, DateTimeOffset At, bool Playing)>? recent)
    {
        var lines = new List<string>();
        var playing = recent?.FirstOrDefault(s => s.Playing).GamePath;
        var latest = playing ?? recent?.FirstOrDefault().GamePath ?? pair.SoundLastSustained?.GamePath;
        if (!string.IsNullOrEmpty(latest))
            lines.Add((playing != null ? "Playing: " : "Last sound: ") + latest);
        else if (pair.PSyncReceivedScdPaths is { Count: > 0 } || pair.SoundOwnScdPaths is { Count: > 0 })
            lines.Add("Has synced sounds (none recorded recently).");
        else
            lines.Add("No recent sound recorded.");

        var reason = MuteReason(pair, now);
        if (reason != null)
            lines.Add("Muted: " + reason);
        else
            lines.Add(Describe(pair, now - (pair.SoundStateSince ?? now)));

        // Whitelist only keeps files audible for your own mute and the blacklist auto-mute, not for
        // "they disabled sound sync" or "game sound channel is muted".
        if ((reason == "you muted sounds" || reason == "blacklist auto-mute") && recent != null
            && recent.Any(s => NoiseFilter.Match(s.GamePath) == NoiseFilterMatch.Whitelist))
            lines.Add("A whitelisted sound is still heard (whitelist beats sound-only mutes).");
        return string.Join("\n", lines);
    }

    /// <summary>Appends the green name-tag speaker if the option is on and the pair is ACTIVE.</summary>
    public static void AppendNamePlateSpeaker(SeStringBuilder builder, Pair pair, MareConfig config)
    {
        if (!config.NamePlatePairedSoundIndicator) return;
        if (!IsActive(pair)) return;

        builder.AddText(" ");
        builder.AddColoredText(NamePlateSpeakerGlyph, NamePlateSpeakerColors);
    }

    // All transitions return true when the ACTIVE flag changed (callers publish PairSoundActiveChangedMessage).

    /// <summary>1.15.5.1210: a short sound keeps ACTIVE this long after its last successful load (each new load restarts it);
    /// looping and long sounds last while emoting. Was 15 s in 1205; live tests showed short repeats need 20 s or more.</summary>
    public const double OneShotActiveSeconds = 20;

    /// <summary>A .scd file was loaded for the pair (any of its objects). <paramref name="sustained"/>: looping or long (see <see cref="ScdInfo"/>).</summary>
    public static bool OnSoundLoaded(Pair pair, DateTimeOffset now, bool sustained = false)
        => OnSoundLoaded(pair, now, new ScdClass(true, sustained, 0));

    /// <summary>
    /// 1.15.5.1210: a successfully loaded .scd (failed loads never get here). Rules:
    /// - In a loop: ACTIVE. Looping or long sounds stay ACTIVE while the loop runs; short ones for <see cref="OneShotActiveSeconds"/>
    ///   after the last load.
    /// - Not in a loop: a long non-looping sound (a song) is ACTIVE for its length; anything else only (re)starts the fade.
    /// </summary>
    public static bool OnSoundLoaded(Pair pair, DateTimeOffset now, ScdClass info)
    {
        var sustained = info.Sustained;
        lock (pair)
        {
            pair.SoundLastLoadAt = now;
            pair.SoundLastLoadSustained = sustained;
            pair.SoundLastLoadSeconds = info.Seconds;
            pair.SoundLastLoadLooped = info.Looped;
            pair.SoundLastLoadInLoop = pair.SoundInLoop;
            if (!pair.SoundInLoop) pair.SoundSongPos = null; // set by the next poll
            if (pair.SoundInLoop)
            {
                pair.SoundLoopHasSound = true;
                if (pair.SoundState == SoundState.Active)
                {
                    // Sustained wins; a one-shot extends a one-shot window but never shortens a sustained one.
                    if (sustained) pair.SoundActiveUntil = null;
                    else if (pair.SoundActiveUntil != null) pair.SoundActiveUntil = Later(pair.SoundActiveUntil.Value, now.AddSeconds(OneShotActiveSeconds));
                    return false;
                }
                pair.SoundState = SoundState.Active;
                pair.SoundStateSince = now;
                pair.SoundActiveUntil = sustained ? null : now.AddSeconds(OneShotActiveSeconds);
                return true;
            }

            // A song played outside a loop (not necessarily looping): ACTIVE for its length.
            if (info.Long && !info.Looped)
            {
                var until = now.AddSeconds(info.Seconds);
                var was = pair.SoundState == SoundState.Active;
                if (!was) pair.SoundStateSince = now;
                pair.SoundState = SoundState.Active;
                pair.SoundActiveUntil = pair.SoundActiveUntil == null && was ? null : Later(pair.SoundActiveUntil ?? until, until);
                return !was;
            }

            // One-shot: never ACTIVE, (re)start the fade.
            var wasActive = pair.SoundState == SoundState.Active;
            if (wasActive && pair.SoundActiveUntil != null && now < pair.SoundActiveUntil.Value) return false; // a song is still playing
            // Next build: a fade that is already running is not restarted. A repeating effect sound (a VFX that reloads its
            // .scd every few seconds) restarted it forever, so the state never reached none. It may only be extended, and the
            // fade start never moves past one fade length after the first start (the fade ends at most two fade lengths in).
            if (!wasActive && IsListed(pair, now) && pair.SoundStateSince != null)
            {
                var first = pair.SoundFadeFirstStart ?? pair.SoundStateSince.Value;
                var capped = Earlier(now, first.AddSeconds(FadeSeconds));
                pair.SoundStateSince = Later(pair.SoundStateSince.Value, capped);
                return false;
            }
            StartFade(pair, "oneShot");
            pair.SoundStateSince = now;
            pair.SoundActiveUntil = null;
            return wasActive;
        }
    }

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static DateTimeOffset Earlier(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    /// <summary>Next build: a sound path that fails this many times in a row is ignored for the pair for <see cref="FailedPathIgnoreSeconds"/>.</summary>
    public const int FailedPathIgnoreAfter = 3;

    /// <summary>Next build: how long a repeatedly failing sound path is ignored for the pair.</summary>
    public const double FailedPathIgnoreSeconds = 600;

    /// <summary>
    /// Next build: a .scd load for the pair failed (file missing or unreadable). It never counts as noise, never replaces an
    /// ACTIVE or FADING state (the 'failed' mark is only recorded while the pair has no current sound state), and a path that
    /// fails <see cref="FailedPathIgnoreAfter"/> times in a row is ignored for a while. Returns true if the failure was recorded.
    /// </summary>
    public static bool OnSoundLoadFailed(Pair pair, string gamePath, DateTimeOffset now)
    {
        lock (pair)
        {
            var key = gamePath ?? string.Empty;
            pair.SoundFailedPaths.TryGetValue(key, out var entry);
            if (entry.IgnoredUntil is { } until)
            {
                if (now < until) return false;
                entry = (0, null);
            }
            entry.Count++;
            if (entry.Count >= FailedPathIgnoreAfter) entry.IgnoredUntil = now.AddSeconds(FailedPathIgnoreSeconds);
            pair.SoundFailedPaths[key] = entry;
            if (pair.SoundState == SoundState.Active || IsListed(pair, now)) return false;
            pair.SoundLastFailedAt = now;
            return true;
        }
    }

    /// <summary>Next build: a successful load of this path ends its failure streak.</summary>
    public static void OnSoundLoadSucceeded(Pair pair, string gamePath)
    {
        lock (pair)
        {
            pair.SoundFailedPaths.Remove(gamePath ?? string.Empty);
        }
    }

    /// <summary>A song outside an emote ends when the player moves more than this (meters).</summary>
    public const float SongMoveEndMeters = 0.3f;

    /// <summary>Starts a fade now with its reason (call inside lock (pair)).</summary>
    private static void StartFade(Pair pair, string reason)
    {
        pair.SoundState = SoundState.Fading;
        pair.SoundEndReason = reason;
        pair.SoundFadeFirstStart = DateTimeOffset.UtcNow;
        pair.SoundSongPos = null;
    }

    /// <summary>End time of the last long, non-looping sound (a song) if it is still playing.</summary>
    private static DateTimeOffset? SongEnd(Pair pair, DateTimeOffset now)
    {
        if (pair.SoundLastLoadAt == null || pair.SoundLastLoadLooped || pair.SoundLastLoadSeconds < ScdInfo.SustainedSeconds) return null;
        var end = pair.SoundLastLoadAt.Value.AddSeconds(pair.SoundLastLoadSeconds);
        return end > now ? end : null;
    }

    /// <summary>Loop state of the pair's character, from a poll.</summary>
    public static bool OnLoopPolled(Pair pair, bool inLoop, DateTimeOffset now)
    {
        lock (pair)
        {
            if (inLoop == pair.SoundInLoop) return false;
            pair.SoundInLoop = inLoop;

            if (inLoop)
            {
                pair.SoundLoopHasSound = false;
                // The sound file loads at about the same time the loop starts; accept it if it was just before this poll.
                if (pair.SoundLastLoadAt != null && (now - pair.SoundLastLoadAt.Value).TotalSeconds <= LoopStartGraceSeconds)
                {
                    pair.SoundLoopHasSound = true;
                    pair.SoundLastLoadInLoop = true; // loaded with the loop start: tied to this emote
                    var wasActive = pair.SoundState == SoundState.Active;
                    pair.SoundState = SoundState.Active;
                    pair.SoundStateSince = pair.SoundLastLoadAt;
                    pair.SoundActiveUntil = pair.SoundLastLoadSustained ? null : pair.SoundLastLoadAt.Value.AddSeconds(OneShotActiveSeconds);
                    return !wasActive;
                }
                return false;
            }

            pair.SoundLoopHasSound = false;
            if (pair.SoundState != SoundState.Active) return false;
            // 1210: a song keeps playing for its length after the loop/performance ends.
            // Steering 2026-10-25: a song that loaded during this emote ends with the emote; only a song that
            // started outside an emote (bard performance, DJ music) keeps playing for its length. Every fade uses NoisesFadeSeconds.
            var songEnd = pair.SoundLastLoadInLoop ? null : SongEnd(pair, now);
            if (songEnd != null)
            {
                pair.SoundActiveUntil = songEnd;
                return false;
            }
            StartFade(pair, "loopEnded");
            pair.SoundStateSince = now;
            pair.SoundActiveUntil = null;
            return true;
        }
    }

    /// <summary>Reads the loop state for a visible pair (throttled). Pass <see cref="nint.Zero"/> if the pair is not visible.</summary>
    public static unsafe bool Poll(Pair pair, nint characterAddress, long nowTick, DalamudUtilService dalamudUtil)
    {
        if (characterAddress == nint.Zero)
        {
            // Not visible: treat as "loop ended" (ACTIVE -> FADING).
            return pair.SoundInLoop && OnLoopPolled(pair, false, DateTimeOffset.UtcNow);
        }

        if (nowTick < pair.SoundNextPollTick) return false;
        pair.SoundNextPollTick = nowTick + PollIntervalMs;

        // 1.15.5.1205: a one-shot sound only keeps ACTIVE for a short while, even if the player keeps emoting.
        if (EndOneShot(pair, DateTimeOffset.UtcNow)) return true;

        // A saved address stays non-zero after a despawn; only read it while it is still in the live object table.
        if (!dalamudUtil.IsLiveObject(characterAddress))
            return pair.SoundInLoop && OnLoopPolled(pair, false, DateTimeOffset.UtcNow);

        // Fork: ACTIVE also needs the character to be emoting right now: a looping mode AND a current emote id on its
        // EmoteController (Performance has no emote id and counts as is). Two field reads per poll, visible pairs only.
        var chara = (Character*)characterAddress;
        // Steering 2026-10-25: a song that started outside an emote ends when the player walks away (> 0.3 m).
        if (EndSongOnMove(pair, chara->Position, DateTimeOffset.UtcNow)) return true;
        var mode = chara->Mode;
        var emoteId = chara->EmoteController.EmoteId;
        var inLoop = IsLoopingMode(mode) && (mode == CharacterModes.Performance || emoteId != 0);
        var now = DateTimeOffset.UtcNow;
        // 1210 'still noisy' signal: ACTIVE belongs to the loop it started in. Switching straight to another loop or emote
        // (no idle poll in between) ends it and starts the check over for the new loop.
        var key = inLoop ? ((int)mode << 16) | emoteId : 0;
        var changed = false;
        if (inLoop && pair.SoundInLoop && key != pair.SoundLoopKey)
            changed = OnLoopPolled(pair, false, now);
        pair.SoundLoopKey = key;
        return OnLoopPolled(pair, inLoop, now) | changed;
    }

    /// <summary>
    /// The pair's character unloaded (out of range, zone change, logout) or its handler is going away. Ends ACTIVE and the
    /// loop state right away, so the row fades from the unload time and a reappearing player does not start out as
    /// 'making noise now' with a stale loop flag. Mute is a server-side pair permission and is not touched.
    /// </summary>
    /// <summary>The pair's character (re)appeared: forget any prior loop state and re-check emote + sound on the next poll.</summary>
    public static void OnBecameVisible(Pair pair)
    {
        lock (pair)
        {
            pair.SoundNextPollTick = 0;
            pair.SoundInLoop = false;
            pair.SoundLoopHasSound = false;
        }
    }

    /// <remarks>1.15.5.1210 (leave-clears): the Noises entry ends right away instead of fading for NoisesFadeSeconds.</remarks>
    public static bool OnUnloaded(Pair pair)
    {
        lock (pair)
        {
            pair.SoundNextPollTick = 0;
            var wasActive = pair.SoundState == SoundState.Active;
            pair.SoundInLoop = false;
            pair.SoundLoopHasSound = false;
            pair.SoundLoopKey = 0;
            pair.SoundActiveUntil = null;
            pair.SoundState = SoundState.None;
            pair.SoundStateSince = null;
            pair.SoundFadeFirstStart = null;
            pair.SoundMutedPlayAt = null;
            return wasActive;
        }
    }

    /// <summary>The pair's data was (re)applied. If the sound files are gone from it, ACTIVE ends.</summary>
    public static bool OnDataApplied(Pair pair, CharacterData data)
    {
        // Next build: remember which sound files are the pair's own (their applied mod files), see IsOwnSound.
        pair.SoundOwnScdPaths = new HashSet<string>(data.FileReplacements.Values.SelectMany(l => l).SelectMany(r => r.GamePaths)
            .Where(p => p.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase);
        if (pair.SoundState != SoundState.Active) return false;
        if (ContainsSound(data)) return false;

        lock (pair)
        {
            if (pair.SoundState != SoundState.Active) return false;
            StartFade(pair, "soundRemoved");
            pair.SoundLoopHasSound = false;
            pair.SoundStateSince = DateTimeOffset.UtcNow;
            // Muted while noisy: an unmute restore may mark them noisy again right away (see TakeNoisyAtMute). Only for a
            // sustained sound (1205), and kept across the redraw/unload that a mute or unmute can cause.
            // Next build: no longer also requires the mute permission to still be set when this apply runs. A quick mute then
            // unmute could flip it back before the mute's apply finished, so the flag was never set and the icon never came back.
            // The flag is only read by an unmute/user restore (TakeNoisyAtMute) and cleared on unload.
            pair.SoundNoisyAtMute = pair.SoundActiveUntil == null;
            pair.SoundActiveUntil = null;
            return true;
        }
    }

    private static bool EndSongOnMove(Pair pair, Vector3 pos, DateTimeOffset now)
    {
        lock (pair)
        {
            if (pair.SoundState != SoundState.Active || pair.SoundInLoop || pair.SoundLastLoadInLoop || pair.SoundActiveUntil == null) return false;
            if (pair.SoundSongPos is not Vector3 start) { pair.SoundSongPos = pos; return false; }
            if (Vector3.Distance(start, pos) <= SongMoveEndMeters) return false;
            StartFade(pair, "moved");
            pair.SoundStateSince = now;
            pair.SoundActiveUntil = null;
            return true;
        }
    }

    private static bool EndOneShot(Pair pair, DateTimeOffset now)
    {
        lock (pair)
        {
            if (pair.SoundState != SoundState.Active || pair.SoundActiveUntil == null || now < pair.SoundActiveUntil.Value) return false;
            StartFade(pair, "timeEnded");
            pair.SoundStateSince = now;
            pair.SoundActiveUntil = null;
            return true;
        }
    }

    /// <summary>True once if the pair was making noise when you muted them (cleared on read and on unload).</summary>
    public static bool TakeNoisyAtMute(Pair pair)
    {
        lock (pair)
        {
            var was = pair.SoundNoisyAtMute;
            pair.SoundNoisyAtMute = false;
            return was;
        }
    }

    /// <summary>Next build: true if this .scd game path is one of the pair's own synced sound files. A load that Penumbra
    /// attributes to the pair but that is not in their mod files (vanilla, or another actor's sound resolved in their context)
    /// does not count as them making noise.</summary>
    public static bool IsOwnSound(Pair pair, string gamePath)
    {
        var own = pair.SoundOwnScdPaths;
        return own == null || string.IsNullOrEmpty(gamePath) || own.Contains(gamePath);
    }

    public static bool ContainsSound(CharacterData data)
        => data.FileReplacements.Values.Any(list => list.Any(r => r.GamePaths.Any(p => p.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))));
}

/// <summary>
/// Remembers the most recent sound files per pair (for the Noise makers tooltip) and asks for a name tag redraw
/// when a pair enters or leaves the ACTIVE state, so the name tag speaker appears and disappears.
/// </summary>
public sealed class SoundActivityTracker : DisposableMediatorSubscriberBase, IHostedService
{
    private const int MaxRecentSoundsPerPair = 32; // 1.15.6.203: was 4; a DJ effect can load more sounds than that at once

    private readonly MareConfigService _configService;
    private readonly ConcurrentDictionary<string, List<RecentSound>> _recent = new(StringComparer.Ordinal);

    /// <summary>1.15.6.206: one recent sound. <see cref="PlayingSeen"/> = last time it was found still playing (expiry counts from
    /// the later of that and the load).</summary>
    private sealed class RecentSound(string gamePath, DateTimeOffset at, bool sustained)
    {
        public string GamePath { get; } = gamePath;
        public DateTimeOffset At { get; } = at;
        public bool Sustained { get; } = sustained;
        public DateTimeOffset? PlayingSeen { get; set; }
    }

    /// <summary>1.15.6.206: sustained sounds loaded this close to the newest one (a DJ setup loads its track and loop together)
    /// count as playing with it.</summary>
    private const double PlayingGroupSeconds = 10;

    public SoundActivityTracker(ILogger<SoundActivityTracker> logger, MareMediator mediator, MareConfigService configService) : base(logger, mediator)
    {
        _configService = configService;
        Mediator.Subscribe<PairSoundLoadedMessage>(this, OnSoundLoaded);
        Mediator.Subscribe<PairSoundActiveChangedMessage>(this, (_) =>
        {
            if (_configService.Current.NamePlatePairedSoundIndicator) Mediator.Publish(new RedrawNameplateMessage());
        });
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>The newest sound files loaded for this pair, newest first. <c>Playing</c>: still playing now.</summary>
    /// <remarks>
    /// 1.15.6.203: entries expire after NoisesRecentExpireMinutes (default 5) instead of showing "48 min ago".
    /// 1.15.6.206: there is no per-voice play/stop hook (the only sound signal is Penumbra's resource load), so "still playing"
    /// is the pair's ACTIVE state: the newest sustained (looping or long) sound loaded in the current ACTIVE period, plus any
    /// sustained sound loaded within <see cref="PlayingGroupSeconds"/> of it, is exempt from expiry until ACTIVE ends (the
    /// emote loop ends, the song's length runs out, the player walks off or unloads). A DJ track that plays longer than the
    /// expiry therefore stays listed, and an ACTIVE row never shows "no sound files". After it stops it expires
    /// RecentExpireMinutes after it was last seen playing.
    /// </remarks>
    public IReadOnlyList<(string GamePath, DateTimeOffset At, bool Playing)> GetRecentSounds(Pair pair)
    {
        if (!_recent.TryGetValue(pair.UserData.UID, out var list)) return [];
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddMinutes(-RecentExpireMinutes);
        var activeSince = SoundActivity.IsActive(pair) ? pair.SoundStateSince : null;
        lock (list)
        {
            DateTimeOffset? newestSustained = null;
            if (activeSince != null)
            {
                var from = activeSince.Value.AddSeconds(-SoundActivity.LoopStartGraceSeconds);
                foreach (var e in list)
                    if (e.Sustained && e.At >= from) { newestSustained = e.At; break; }
            }
            var result = new List<(string GamePath, DateTimeOffset At, bool Playing)>(list.Count);
            list.RemoveAll(e =>
            {
                var playing = newestSustained != null && e.Sustained && e.At >= newestSustained.Value.AddSeconds(-PlayingGroupSeconds);
                if (playing) e.PlayingSeen = now;
                var last = e.PlayingSeen is { } seen && seen > e.At ? seen : e.At;
                return last < cutoff;
            });
            foreach (var e in list) result.Add((e.GamePath, e.At, e.PlayingSeen == now));
            return result;
        }
    }

    /// <summary>1.15.6.203: minutes a recently played sound stays listed (1-60, default 5).</summary>
    public static int RecentExpireMinutes => Math.Clamp(VierAIConfigStore.Current.NoisesRecentExpireMinutes, 1, 60);

    private void OnSoundLoaded(PairSoundLoadedMessage msg)
    {
        var uid = msg.Pair.UserData.UID;
        var now = DateTimeOffset.UtcNow;
        SoundChannelLog.Record(uid, msg.GamePath, now, msg.Channels == SoundChannels.None ? SoundChannelMap.FromGamePath(msg.GamePath) : msg.Channels); // 1.15.6.202
        // 1.15.6.205: a bus number we have not mapped yet: shown as "bus N", logged once per number so it can be mapped.
        if (SoundChannelMap.NoteUnmappedBus(msg.GamePath, msg.UnmappedBus))
            Logger.LogInformation("Noises: sound {path} uses SCD bus {bus}, which has no known game volume channel yet", msg.GamePath, msg.UnmappedBus);

        var list = _recent.GetOrAdd(uid, _ => []);
        lock (list)
        {
            list.RemoveAll(e => string.Equals(e.GamePath, msg.GamePath, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, new RecentSound(msg.GamePath, now, msg.Sustained));
            if (list.Count > MaxRecentSoundsPerPair) list.RemoveRange(MaxRecentSoundsPerPair, list.Count - MaxRecentSoundsPerPair);
        }
    }
}
