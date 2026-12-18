using FFXIVClientStructs.FFXIV.Client.Game.Character;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using MareSynchronos.PlayerData.Pairs;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.Services;

/// <summary>
/// Bug fix helper: after a pair's character was redrawn (unmute, "Reload last data", visibility), the looping emote keeps
/// playing but its sound is not started again, because the sound is triggered by the emote's start, not by the loop.
/// This replays the character's current looping emote (same id, same target, no sit-down animation) so the sound starts again.
///
/// LIMITATIONS (need in-game verification):
/// - <c>EmoteController.PlayEmote</c> is the game's own "play emote on a non-local character" function; whether it restarts an
///   emote that is already playing (and so re-triggers the sound) was not verified in game.
/// - Only EmoteLoop / InPositionLoop with a non-zero emote id are handled. Performance (instruments) is never touched.
/// </summary>
public static class EmoteSoundRestart
{
    // Compile-time check that EmotePoseGuard's pose numbers are the game's (a mismatch is a division by zero here).
    private const int PoseSitCheck = 1 / ((byte)EmoteController.PoseType.Sit == EmotePoseGuard.SitPose ? 1 : 0);
    private const int PoseGroundSitCheck = 1 / ((byte)EmoteController.PoseType.GroundSit == EmotePoseGuard.GroundSitPose ? 1 : 0);
    private const int PoseDozeCheck = 1 / ((byte)EmoteController.PoseType.Doze == EmotePoseGuard.DozePose ? 1 : 0);

    // ---- seated / lying emotes (1.15.6.412), derived from the game's Emote sheet (EmoteMode.ConditionMode) ----
    private static IDataManager? _gameData;
    private static Dictionary<ushort, byte>? _conditionModes;
    private static HashSet<byte> _seatedModes = new();
    private static readonly object _sheetLock = new();

    /// <summary>Gives the helper the game data, so seated / lying emotes can be told from the Emote sheet.</summary>
    public static void Initialize(IDataManager gameData) => _gameData = gameData;

    private static Dictionary<ushort, byte> ConditionModes()
    {
        var known = _conditionModes;
        if (known != null) return known;
        lock (_sheetLock)
        {
            if (_conditionModes != null) return _conditionModes;
            if (_gameData == null) return new Dictionary<ushort, byte>(); // not initialised yet: do not cache an empty sheet
            var map = new Dictionary<ushort, byte>();
            try
            {
                var sheet = _gameData?.GetExcelSheet<Lumina.Excel.Sheets.Emote>();
                if (sheet != null)
                {
                    foreach (var row in sheet)
                    {
                        if (row.RowId == 0 || row.RowId > ushort.MaxValue) continue;
                        if (row.EmoteMode.ValueNullable is { } mode) map[(ushort)row.RowId] = mode.ConditionMode;
                    }
                }
            }
            catch
            {
                // sheet unreadable: only the reference emotes and the game's in-position mode are used
            }
            _seatedModes = SeatedEmoteRule.DeriveSeatedModes(map);
            _conditionModes = map;
            return map;
        }
    }

    /// <summary>True when the emote is /sit, /groundsit, /doze or has the same EmoteMode ConditionMode as one of them.</summary>
    public static bool IsSeatedEmote(ushort emoteId)
    {
        var map = ConditionModes();
        return SeatedEmoteRule.IsSeated(emoteId, map, _seatedModes);
    }

    /// <summary>
    /// The pose guard: true when the character is sitting, on the ground, dozing, lounging or lying (current emote is a seated one,
    /// the game's in-position mode, or a sit / ground sit / doze pose type). PlayEmote (and the stop before it) resets that to the
    /// default pose, so the emote is not touched. <paramref name="emoteOverride"/> is the emote a restart is about to play.
    /// </summary>
    private static unsafe bool PoseBlocked(Character* chara, ushort emoteOverride = 0)
    {
        var emote = emoteOverride != 0 ? emoteOverride : chara->EmoteController.EmoteId;
        return EmoteRestartPolicy.SkipForPose(chara->EmoteController.CPoseState, (byte)chara->EmoteController.CurrentPoseType,
            IsSeatedEmote(emote), chara->Mode == CharacterModes.InPositionLoop);
    }

    /// <summary>
    /// 1.15.6.413 (412 audit INFO-3): true when the character is the local player. The restart is for other players' characters; the
    /// own character is never stopped or replayed (the pair lookup should not return it, this makes sure).
    /// </summary>
    private static unsafe bool IsLocalPlayer(Character* chara)
    {
        var local = Control.GetLocalPlayer();
        return local != null && (nint)local == (nint)chara;
    }

    /// <summary>Mode, ModeParam, cpose and pose type of a character, saved before a stop / PlayEmote and restored after.</summary>
    public readonly record struct PoseSnapshot(CharacterModes Mode, byte ModeParam, byte CPoseState, EmoteController.PoseType PoseType);

    private static unsafe PoseSnapshot SavePose(Character* chara)
        => new(chara->Mode, chara->ModeParam, chara->EmoteController.CPoseState, chara->EmoteController.CurrentPoseType);

    /// <summary>
    /// Puts the saved pose state back after a stop / PlayEmote: cpose, pose type and ModeParam when they changed.
    /// 1.15.6.413 (412 audit LOW-1): when the emote did not start (<paramref name="playFailed"/>) and the character is left in normal
    /// mode, the mode is NOT set back to the looping one (a looping mode without a running emote is a broken state); the situation
    /// is only logged, as before 412.
    /// </summary>
    private static unsafe void RestorePose(ILogger logger, Character* chara, PoseSnapshot saved, bool playFailed, string who, ushort emoteId)
    {
        if (chara->EmoteController.CPoseState != saved.CPoseState) chara->EmoteController.CPoseState = saved.CPoseState;
        if (chara->EmoteController.CurrentPoseType != saved.PoseType) chara->EmoteController.CurrentPoseType = saved.PoseType;
        if (playFailed && chara->Mode == CharacterModes.Normal && saved.Mode != CharacterModes.Normal)
        {
            logger.LogDebug("Emote sound restart for {who}: emote {emote} did not start, mode stays normal (was {mode}); not set back", who, emoteId, saved.Mode);
        }
        else if (chara->Mode == saved.Mode && chara->ModeParam != saved.ModeParam)
        {
            chara->ModeParam = saved.ModeParam;
        }
    }

#if PSYNC_INTERNAL
    /// <summary>
    /// Internal builds only: one greppable "PoseDiag" line with the pose state of the character at <paramref name="address"/>
    /// (mode, ModeParam, CPoseState, CurrentPoseType, emote id, its Emote sheet ConditionMode, and the seated verdict).
    /// Call on the framework thread.
    /// </summary>
    public static unsafe void LogPoseDiag(ILogger logger, string stage, nint address, string who)
    {
        try
        {
            if (address == nint.Zero)
            {
                logger.LogInformation("PoseDiag {stage} {who}: no character", stage, who);
                return;
            }
            var chara = (Character*)address;
            var emote = chara->EmoteController.EmoteId;
            var map = ConditionModes();
            var cond = map.TryGetValue(emote, out var c) ? c.ToString() : "?";
            logger.LogInformation("PoseDiag {stage} {who}: mode={mode}({modeNum}) modeParam={modeParam} cpose={cpose} poseType={poseType}({poseNum}) emote={emote} cond={cond} seatedEmote={seated} seatedModes=[{seatedModes}] blocked={blocked}",
                stage, who, chara->Mode, (int)chara->Mode, chara->ModeParam, chara->EmoteController.CPoseState, chara->EmoteController.CurrentPoseType,
                (byte)chara->EmoteController.CurrentPoseType, emote, cond, IsSeatedEmote(emote), string.Join(",", _seatedModes), PoseBlocked(chara));
        }
        catch (Exception ex)
        {
            logger.LogInformation(ex, "PoseDiag {stage} {who}: failed", stage, who);
        }
    }
#endif

    /// <summary>Wait after the redraw so the game has restored the emote before it is replayed.</summary>
    public const int SettleDelayMs = 400;

    /// <summary>Gap between stopping the emote and playing it again in a full restart (a few frames).</summary>
    public const int StopToPlayDelayMs = 150;

    /// <summary>Replays the looping emote of the character at <paramref name="address"/>. Call on the framework thread.</summary>
    /// <summary>True when the character is in a looping emote that <see cref="PlayEmoteFromStart"/> can restart.</summary>
    public static unsafe bool IsLoopingEmote(nint address)
    {
        if (address == nint.Zero) return false;
        var chara = (Character*)address;
        if (IsLocalPlayer(chara)) return false;
        return chara->Mode is (CharacterModes.EmoteLoop or CharacterModes.InPositionLoop) && chara->EmoteController.EmoteId != 0
            && !PoseBlocked(chara); // a sitting or posed character is not "restartable": a sound-only change redraws them instead
    }

    /// <summary>1.15.6.427 (PFAF-27): the character's current mode name (for the sound-only logs). Call on the framework thread.</summary>
    public static unsafe string ReadMode(nint address)
        => address == nint.Zero ? "-" : ((Character*)address)->Mode.ToString();

    public static unsafe bool TryReplayEmote(ILogger logger, nint address, string who)
    {
        if (address == nint.Zero) return false;

        var chara = (Character*)address;
        if (IsLocalPlayer(chara))
        {
            logger.LogDebug("Emote sound restart for {who}: skipped, this is the local player", who);
            return false;
        }
        var mode = chara->Mode;
        var emoteId = chara->EmoteController.EmoteId;
        if (mode is not (CharacterModes.EmoteLoop or CharacterModes.InPositionLoop) || emoteId == 0)
        {
            logger.LogDebug("Emote sound restart for {who}: skipped (mode {mode}, emote {emote})", who, mode, emoteId);
            return false;
        }

        if (PoseBlocked(chara))
        {
            logger.LogDebug("Emote sound restart for {who}: skipped replay of emote {emote}, pose {pose} / cpose {cpose} would be reset", who, emoteId, chara->EmoteController.CurrentPoseType, chara->EmoteController.CPoseState);
            return false;
        }

        var saved = SavePose(chara);
        var option = new EmoteController.PlayEmoteOption
        {
            TargetId = chara->EmoteController.Target,
            DisableLogMessage = true,
            DisableSitDownAnimation = true,
        };
        option.VirtualTable = EmoteController.PlayEmoteOption.StaticVirtualTablePointer;
        var ok = chara->EmoteController.PlayEmote(emoteId, &option);
        RestorePose(logger, chara, saved, !ok, who, emoteId);
        logger.LogInformation("Emote sound restart for {who}: replayed emote {emote} (mode {mode}), result {ok}", who, emoteId, mode, ok);
        return ok;
    }

    /// <summary>
    /// Full restart, step 1: stops the looping emote (back to normal mode) and returns its id and target, or 0 when the character
    /// is not in a looping emote. Replaying the same emote while it still runs can keep the current timeline, so sounds started by
    /// the emote's VFX (C012 keys spawning an .avfx that plays the .scd) are not spawned again. Call on the framework thread.
    /// </summary>
    public static unsafe ushort TryStopLoopingEmote(ILogger logger, nint address, string who, out ulong target, out bool poseSkipped, out PoseSnapshot saved)
    {
        target = 0;
        poseSkipped = false;
        saved = default;
        if (address == nint.Zero) return 0;
        var chara = (Character*)address;
        if (IsLocalPlayer(chara)) return 0;
        var mode = chara->Mode;
        var emoteId = chara->EmoteController.EmoteId;
        if (mode is not (CharacterModes.EmoteLoop or CharacterModes.InPositionLoop) || emoteId == 0) return 0;
        if (PoseBlocked(chara))
        {
            poseSkipped = true;
            logger.LogDebug("Emote sound restart for {who}: skipped restart of emote {emote}, pose {pose} / cpose {cpose} / mode {mode} would be reset", who, emoteId, chara->EmoteController.CurrentPoseType, chara->EmoteController.CPoseState, mode);
            return 0;
        }
        target = chara->EmoteController.Target;
        saved = SavePose(chara); // before the stop: SetMode(Normal, 0) drops ModeParam and may reset the pose
        chara->SetMode(CharacterModes.Normal, 0);
        logger.LogDebug("Emote sound restart for {who}: stopped emote {emote} (mode {mode}) for a full restart", who, emoteId, mode);
        return emoteId;
    }

    /// <summary>
    /// Full restart, step 2: plays the emote from the start (intro included, so its VFX and sounds spawn again).
    /// <paramref name="poseSkipped"/> is true when the guard after the stop skipped the play (1.15.6.413, 412 audit INFO-1).
    /// </summary>
    public static unsafe bool PlayEmoteFromStart(ILogger logger, nint address, string who, ushort emoteId, ulong target, PoseSnapshot saved, out bool poseSkipped)
    {
        poseSkipped = false;
        if (address == nint.Zero || emoteId == 0) return false;
        var chara = (Character*)address;
        if (IsLocalPlayer(chara)) return false;
        // 1.15.6.412: the guard again, after the gap since the stop (a pose or an in-position mode set by the game meanwhile).
        if (PoseBlocked(chara, emoteId))
        {
            poseSkipped = true;
            logger.LogDebug("Emote sound restart for {who}: skipped playing emote {emote} after the stop, pose {pose} / cpose {cpose} / mode {mode} would be reset", who, emoteId, chara->EmoteController.CurrentPoseType, chara->EmoteController.CPoseState, chara->Mode);
            return false;
        }
        var option = new EmoteController.PlayEmoteOption
        {
            TargetId = target,
            DisableLogMessage = true,
            DisableSitDownAnimation = true,
        };
        option.VirtualTable = EmoteController.PlayEmoteOption.StaticVirtualTablePointer;
        var ok = chara->EmoteController.PlayEmote(emoteId, &option);
        RestorePose(logger, chara, saved, !ok, who, emoteId);
        logger.LogInformation("Emote sound restart for {who}: restarted emote {emote} from the start, result {ok}", who, emoteId, ok);
        return ok;
    }
}
