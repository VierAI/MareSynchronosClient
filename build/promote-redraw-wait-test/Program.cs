using PlayerSync.FileCache;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.TextureCap;
using MareSynchronos.Services.Usage;
using MareSynchronos.WebAPI.Files;
using MareSynchronos.Utils;

var failed = 0;
var passed = 0;

void Expect(bool condition, string name)
{
    if (condition)
    {
        passed++;
        return;
    }
    failed++;
    Console.Error.WriteLine("FAIL: " + name);
}

// 407 M1: a sound-only apply that is promoted to ForcedRedraw after the ordered
// snapshot is taken must still take the post-redraw wait branch.
{
    var characterChanges = new HashSet<PlayerChanges> { PlayerChanges.ModFiles, PlayerChanges.SoundOnlyRefresh };
    var orderedCharacterChanges = CharacterChangeSet.Order(characterChanges);
    Expect(!orderedCharacterChanges.Contains(PlayerChanges.ForcedRedraw),
        "pre-promotion snapshot does not contain ForcedRedraw");
    // 410 (409 L1): the helpers take the live HashSet, so the stale array snapshot can no longer be passed to them.
    Expect(!CharacterChangeSet.ShouldWaitAfterRedraw(true, new HashSet<PlayerChanges>(orderedCharacterChanges)),
        "pre-promotion snapshot would skip the wait (the 407 bug)");

    // 409 (408 I2): the same helper MaybePromoteSoundOnlyRefreshAsync calls.
    var changeGroup = new[] { Array.Empty<PlayerChanges>(), Array.Empty<PlayerChanges>(), new[] { PlayerChanges.ModFiles }, Array.Empty<PlayerChanges>() };
    Expect(CharacterChangeSet.NeedsSoundOnlyPromotionCheck(characterChanges), "sound-only set needs the promotion check");
    Expect(CharacterChangeSet.PromoteSoundOnlyRefresh(characterChanges, changeGroup, loopingEmote: false), "no looping emote promotes");
    Expect(changeGroup[^1].Length == 1 && changeGroup[^1][0] == PlayerChanges.ForcedRedraw, "promotion sets the redraw group");
    Expect(changeGroup[2].Length == 1 && changeGroup[2][0] == PlayerChanges.ModFiles, "promotion leaves the other groups alone");
    Expect(!CharacterChangeSet.NeedsSoundOnlyPromotionCheck(characterChanges), "promoted set does not need the check again");
    Expect(!CharacterChangeSet.PromoteSoundOnlyRefresh(characterChanges, changeGroup, loopingEmote: false), "second promotion is a no-op");

    Expect(!orderedCharacterChanges.Contains(PlayerChanges.ForcedRedraw),
        "stale snapshot still does not contain ForcedRedraw after promotion");
    Expect(CharacterChangeSet.NeedsPostRedrawFollowUp(characterChanges),
        "live set after promotion takes the wait branch");

    orderedCharacterChanges = CharacterChangeSet.Order(characterChanges);
    Expect(orderedCharacterChanges.Contains(PlayerChanges.ForcedRedraw),
        "snapshot refreshed after promotion contains ForcedRedraw");
    Expect(CharacterChangeSet.NeedsPostRedrawFollowUp(characterChanges),
        "live set still takes the wait branch after the snapshot is refreshed");
}

// A ForcedRedraw that was already in the set before the snapshot (job change, mute)
// still takes the wait branch.
{
    var characterChanges = new HashSet<PlayerChanges> { PlayerChanges.ModFiles, PlayerChanges.ForcedRedraw };
    var ordered = CharacterChangeSet.Order(characterChanges);
    Expect(CharacterChangeSet.NeedsPostRedrawFollowUp(characterChanges),
        "pre-existing ForcedRedraw takes the wait branch");
    Expect(ordered.Contains(PlayerChanges.ForcedRedraw),
        "pre-existing ForcedRedraw is in the snapshot");
}

// A looping-emote sound-only change is not promoted and must not wait for a redraw.
{
    var characterChanges = new HashSet<PlayerChanges> { PlayerChanges.ModFiles, PlayerChanges.SoundOnlyRefresh };
    var changeGroup = new[] { Array.Empty<PlayerChanges>(), Array.Empty<PlayerChanges>(), Array.Empty<PlayerChanges>(), Array.Empty<PlayerChanges>() };
    Expect(!CharacterChangeSet.PromoteSoundOnlyRefresh(characterChanges, changeGroup, loopingEmote: true), "looping emote is not promoted");
    Expect(changeGroup[^1].Length == 0, "looping emote leaves the redraw group empty");
    var ordered = CharacterChangeSet.Order(characterChanges);
    Expect(!CharacterChangeSet.NeedsPostRedrawFollowUp(characterChanges),
        "looping-emote skip does not take the wait branch");
    Expect(!ordered.Contains(PlayerChanges.ForcedRedraw),
        "looping-emote skip snapshot has no ForcedRedraw");
}

// Empty set and unrelated changes do not take the wait branch.
{
    Expect(!CharacterChangeSet.NeedsPostRedrawFollowUp(new HashSet<PlayerChanges>()),
        "empty set does not take the wait branch");
    Expect(!CharacterChangeSet.NeedsPostRedrawFollowUp(new HashSet<PlayerChanges> { PlayerChanges.Glamourer, PlayerChanges.Heels }),
        "appearance-only changes do not take the wait branch");
}

// No promotion check without a sound-only change.
{
    var characterChanges = new HashSet<PlayerChanges> { PlayerChanges.ModFiles };
    var changeGroup = new[] { Array.Empty<PlayerChanges>() };
    Expect(!CharacterChangeSet.PromoteSoundOnlyRefresh(characterChanges, changeGroup, loopingEmote: false), "no sound-only change, no promotion");
    Expect(!characterChanges.Contains(PlayerChanges.ForcedRedraw), "no sound-only change keeps the set");
}

// 409 PFAF-10: a queued redraw only goes to the object it was queued for (slot reuse after a despawn).
{
    Expect(RedrawTargetCheck.IsSameObject(0x1012ABCDu, 70, 0x1012ABCDu, 70), "same object keeps its queued redraw");
    Expect(!RedrawTargetCheck.IsSameObject(0x1012ABCDu, 70, 0x1012FFFFu, 70), "different player at the same address drops it");
    Expect(!RedrawTargetCheck.IsSameObject(0x1012ABCDu, 70, 0x1012ABCDu, 72), "different object index drops it");
}

// 409 PFAF-10: hold an apply while files can still arrive, at most MaxHolds times.
{
    Expect(DownloadGate.ShouldHold(3, 0), "missing fetchable files hold the first time");
    Expect(DownloadGate.ShouldHold(1, DownloadGate.MaxHolds - 1), "hold until the cap");
    Expect(!DownloadGate.ShouldHold(1, DownloadGate.MaxHolds), "apply what is there after the cap");
    Expect(!DownloadGate.ShouldHold(0, 0), "nothing missing, no hold");
}

// 409 PFAF-10: broken cache file detection.
{
    Expect(CacheFileCheck.LooksBroken(-1, 0), "empty file is broken");
    Expect(CacheFileCheck.LooksBroken(1000, 999), "truncated file is broken");
    Expect(!CacheFileCheck.LooksBroken(1000, 1000), "same size is fine");
    Expect(!CacheFileCheck.LooksBroken(-1, 512), "unknown expected size and non-empty is fine");
    Expect(!CacheFileCheck.LooksBroken(0, 512), "zero expected size counts as unknown");
}

// 409 PFAF-10: per-file retry cap.
{
    var budget = new FileRetryBudget(2);
    Expect(budget.TryConsume("AAA"), "first retry allowed");
    Expect(budget.TryConsume("aaa"), "second retry allowed (hash is case-insensitive)");
    Expect(!budget.TryConsume("AAA"), "third retry refused");
    Expect(budget.Used("AAA") == 2, "refused retry is not counted");
    Expect(budget.TryConsume("BBB"), "other files have their own budget");
}

// 409 PFAF-10: back off longer when the draw object is gone or mid-rebuild.
{
    Expect(ApplyRetryDelay.FirstDelay("InvalidCharacterState: Draw wait for Player ended with Missing") == ApplyRetryDelay.DrawObjectInTransition,
        "draw wait Missing starts at the longer delay");
    Expect(ApplyRetryDelay.FirstDelay("InvalidCharacterState: Character data application deferred because the player draw wait ended with Missing") == ApplyRetryDelay.DrawObjectInTransition,
        "pre-apply draw wait Missing starts at the longer delay");
    Expect(ApplyRetryDelay.FirstDelay("IpcInvocationError: Penumbra redraw request failed") == ApplyRetryDelay.Default, "other failures keep 1 s");
    Expect(ApplyRetryDelay.FirstDelay(null) == ApplyRetryDelay.Default, "no reason keeps 1 s");
}

// 410 (409 L1): the wait decision only waits for players, and takes the live set.
{
    var live = new HashSet<PlayerChanges> { PlayerChanges.ModFiles };
    Expect(!CharacterChangeSet.ShouldWaitAfterRedraw(true, live), "no redraw, no wait");
    live.Add(PlayerChanges.ForcedRedraw);
    Expect(CharacterChangeSet.ShouldWaitAfterRedraw(true, live), "redraw on a player waits");
    Expect(!CharacterChangeSet.ShouldWaitAfterRedraw(false, live), "redraw on a non-player object does not wait");
}

// 410 (409 L1): source check, so a revert to the stale snapshot at the call site fails the build even if the types are loosened.
{
    var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
    string? handler = null;
    for (var d = dir; d != null && handler == null; d = d.Parent)
    {
        var candidate = Path.Combine(d.FullName, "PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs");
        if (File.Exists(candidate)) handler = candidate;
    }
    Expect(handler != null, "handler source found for the call-site check");
    if (handler != null)
    {
        var text = File.ReadAllText(handler);
        Expect(!System.Text.RegularExpressions.Regex.IsMatch(text, @"CharacterChangeSet\.(ShouldWaitAfterRedraw|NeedsPostRedrawFollowUp)\([^)]*orderedCharacterChanges"),
            "no wait decision uses the ordered snapshot");
        Expect(System.Text.RegularExpressions.Regex.Matches(text, @"ShouldWaitAfterRedraw\(objectKind == ObjectKind\.Player, characterChanges\)").Count >= 2,
            "hold and wait both use the live set");
    }
}

// 410 (409 L3): the redraw hold has a time limit.
{
    var now = DateTime.UtcNow;
    Expect(RedrawHoldGate.ShouldHold(null, now), "first hold is allowed");
    Expect(RedrawHoldGate.ShouldHold(now - TimeSpan.FromSeconds(30), now), "hold inside the limit");
    Expect(!RedrawHoldGate.ShouldHold(now - RedrawHoldGate.MaxHold - TimeSpan.FromSeconds(1), now), "hold ends after the limit");
}

// 410 (409 L5): truncated cached textures and empty files are caught.
{
    var dir = Path.Combine(Path.GetTempPath(), "psync-trunc-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var tex = new byte[144];
        BitConverter.TryWriteBytes(tex.AsSpan(0), 0x800000u);   // plain 2D
        BitConverter.TryWriteBytes(tex.AsSpan(4), 0x3431u);     // BC3
        BitConverter.TryWriteBytes(tex.AsSpan(8), (ushort)8);
        BitConverter.TryWriteBytes(tex.AsSpan(10), (ushort)8);
        BitConverter.TryWriteBytes(tex.AsSpan(12), (ushort)1);
        tex[14] = 1; tex[15] = 1;
        BitConverter.TryWriteBytes(tex.AsSpan(28), 80u);        // mip 0 at 80, 64 bytes
        var full = Path.Combine(dir, "full.tex"); File.WriteAllBytes(full, tex);
        var cut = Path.Combine(dir, "cut"); File.WriteAllBytes(cut, tex.AsSpan(0, 100).ToArray());
        var empty = Path.Combine(dir, "empty"); File.WriteAllBytes(empty, []);
        var other = Path.Combine(dir, "other"); File.WriteAllBytes(other, new byte[200]);
        Expect(!CacheTruncationCheck.LooksTruncated(full), "complete texture is fine");
        Expect(CacheTruncationCheck.LooksTruncated(cut), "texture cut inside its last mip is truncated");
        Expect(CacheTruncationCheck.LooksTruncated(empty), "empty file is truncated");
        Expect(!CacheTruncationCheck.LooksTruncated(other), "a non-texture file is not guessed at");
        Expect(!CacheTruncationCheck.LooksTruncated(Path.Combine(dir, "missing")), "an unreadable file is not called truncated");
    }
    finally
    {
        foreach (var f in Directory.GetFiles(dir)) Console.WriteLine("removed test file " + Path.GetFileName(f));
        Directory.Delete(dir, true);
        Console.WriteLine("removed test directory " + Path.GetFileName(dir));
    }
}

// 410 PFAF-11: four independent texture cap tiers.
{
    TextureCapTiers.Tier[] Mock() =>
    [
        new(256, true, 1.0f), new(512, true, 40f), new(1024, true, 15.0f), new(2048, true, 40.0f),
    ];
    Expect(TextureCapTiers.PickCap(0.5f, Mock()) == 256, "tiny model matches every tier, smallest px wins");
    Expect(TextureCapTiers.PickCap(1.0f, Mock()) == 256, "model exactly at the number matches (up to)");
    Expect(TextureCapTiers.PickCap(10f, Mock()) == 512, "model above the 256 tier but under 512/1024/2048 gets 512");
    Expect(TextureCapTiers.PickCap(40f, Mock()) == 512, "model at 40 cm gets 512");
    Expect(TextureCapTiers.PickCap(40.1f, Mock()) == 0, "model above every number is not capped");
    var off = Mock(); off[0] = off[0] with { Enabled = false };
    Expect(TextureCapTiers.PickCap(0.5f, off) == 512, "a tier that is off is skipped");
    Expect(TextureCapTiers.PickCap(0.5f, off.Select(t => t with { Enabled = false })) == 0, "all tiers off = no cap");
    Expect(TextureCapTiers.PickCap(3f, [new(1024, true, 5f), new(2048, true, 20f)]) == 1024, "monotone tiers pick the tighter px");
    Expect(TextureCapTiers.PickCap(12f, [new(1024, true, 5f), new(2048, true, 20f)]) == 2048, "larger model falls to the larger tier");

    Expect(TextureCapTiers.ReducedSize(512, 256, 256) == (256, 128), "512x256 on a tiny object drops to 256x128");
    Expect(TextureCapTiers.ReducedSize(1024, 256, 512) == (512, 128), "aspect ratio kept for 1024x256 at 512");
    Expect(TextureCapTiers.ReducedSize(4096, 4096, 2048) == (2048, 2048), "4096 square drops to 2048");
    Expect(TextureCapTiers.ReducedSize(128, 64, 256) == (128, 64), "never upscaled");
    Expect(!TextureCapTiers.NeedsReduction(256, 256, 256), "already at the cap is left alone");
    Expect(!TextureCapTiers.NeedsReduction(128, 512, 512), "longest side at the cap is left alone");
    Expect(TextureCapTiers.NeedsReduction(512, 256, 256), "longest side above the cap is reduced");
    Expect(!TextureCapTiers.NeedsReduction(2048, 2048, 0), "no cap, no reduction");

    // migration from the Tiny/Small/Medium rules
    var def = TextureCapTiers.FromLegacy([new(1f, 512, [1024, 2048]), new(5f, 1024, [2048]), new(20f, 2048, [2048])]);
    Expect(!def[0].Enabled && def[0].Px == 256, "default migration: 256 off");
    Expect(def[1] == new TextureCapTiers.Tier(512, true, 1f), "default migration: 512 on at 1 cm");
    Expect(def[2] == new TextureCapTiers.Tier(1024, true, 5f), "default migration: 1024 on at 5 cm");
    Expect(def[3] == new TextureCapTiers.Tier(2048, true, 20f), "default migration: 2048 on at 20 cm");
    var custom = TextureCapTiers.FromLegacy([new(2f, 256, [512, 1024, 2048]), new(8f, 256, [512]), new(30f, 1024, [])]);
    Expect(custom[0] == new TextureCapTiers.Tier(256, true, 8f), "two rules on one px keep the larger cm");
    Expect(!custom[2].Enabled, "a rule with no ticked sizes is dropped");
    var noop = TextureCapTiers.FromLegacy([new(5f, 1024, [256, 512])]);
    Expect(noop.All(t => !t.Enabled), "a rule that shrank nothing is dropped");
    Expect(noop[2].MaxModelCm == TextureCapTiers.DefaultCm(1024), "off tiers keep their default cm");
    Expect(TextureCapTiers.SnapPx(300) == 256 && TextureCapTiers.SnapPx(4096) == 2048 && TextureCapTiers.SnapPx(100) == 256, "odd legacy px snaps to a tier");
    Expect(TextureCapTiers.ClampCm(0f) == TextureCapTiers.MinCm && TextureCapTiers.ClampCm(9999f) == TextureCapTiers.MaxCm, "cm is clamped");
}

// 411 PFAF-12: the emote sound restart never touches a sitting, ground-sitting, dozing or posed character.
{
    Expect(!EmotePoseGuard.ShouldSkip(0, 0), "idle, default pose: restart allowed");
    Expect(!EmotePoseGuard.ShouldSkip(0, 1), "weapon drawn, no cpose: restart allowed");
    Expect(EmotePoseGuard.ShouldSkip(0, EmotePoseGuard.SitPose), "sitting: skipped");
    Expect(EmotePoseGuard.ShouldSkip(0, EmotePoseGuard.GroundSitPose), "ground sit: skipped");
    Expect(EmotePoseGuard.ShouldSkip(0, EmotePoseGuard.DozePose), "doze: skipped");
    Expect(!EmotePoseGuard.ShouldSkip(1, 0), "412 LOW-1: cpose alone does not block a standing dancer (the pose is saved and restored)");
    Expect(!EmotePoseGuard.ShouldSkip(2, 0, seatedEmote: false, inPositionMode: false), "412 LOW-1: changed idle pose, standing loop: restart allowed");
    Expect(EmotePoseGuard.ShouldSkip(2, EmotePoseGuard.SitPose), "changed sit pose: skipped");
    Expect(EmotePoseGuard.ShouldSkip(0, 0, seatedEmote: true), "412: a seated emote is skipped even when the pose fields read as default");
    Expect(EmotePoseGuard.ShouldSkip(0, 0, inPositionMode: true), "412: the game's in-position mode is skipped even when the pose fields read as default");
    Expect(EmotePoseGuard.ShouldSkip(0, 0, seatedEmote: true, inPositionMode: true), "412: seated emote in in-position mode: skipped");
    Expect(EmoteRestartPolicy.SkipForPose(0, EmotePoseGuard.SitPose), "policy skips a sitting character");
    Expect(EmoteRestartPolicy.SkipForPose(0, 0, seatedEmote: true), "policy skips a seated emote");
    Expect(!EmoteRestartPolicy.SkipForPose(0, 5), "umbrella pose with no cpose is not skipped");

    // 412: seated / lying emotes derived from the Emote sheet's ConditionMode (reference emotes /sit 50, /groundsit 52, /doze 88)
    {
        var sheet = new Dictionary<ushort, byte> { [50] = 3, [52] = 3, [88] = 3, [95] = 3 /* lounge-like, same class */, [6] = 1, [7] = 1, [10] = 0 };
        var modes = SeatedEmoteRule.DeriveSeatedModes(sheet);
        Expect(modes.Count == 1 && modes.Contains(3), "seated class derived from the reference emotes");
        Expect(SeatedEmoteRule.IsSeated(50, sheet, modes) && SeatedEmoteRule.IsSeated(52, sheet, modes) && SeatedEmoteRule.IsSeated(88, sheet, modes), "sit, groundsit, doze are seated");
        Expect(SeatedEmoteRule.IsSeated(95, sheet, modes), "another emote with the seated ConditionMode is seated");
        Expect(!SeatedEmoteRule.IsSeated(6, sheet, modes) && !SeatedEmoteRule.IsSeated(10, sheet, modes) && !SeatedEmoteRule.IsSeated(0, sheet, modes), "standing emotes and id 0 are not seated");
        Expect(!SeatedEmoteRule.IsSeated(9999, sheet, modes), "an emote that is not in the sheet is not seated");
        Expect(SeatedEmoteRule.IsSeated(50, new Dictionary<ushort, byte>(), new HashSet<byte>()), "without a sheet the reference emotes are still seated");

        // a wrong guess: the reference emotes share the ConditionMode of the whole standing set -> not accepted
        var common = new Dictionary<ushort, byte> { [50] = 1, [52] = 1, [88] = 1 };
        for (ushort i = 100; i < 100 + SeatedEmoteRule.MaxSeatedModeEmotes + 5; i++) common[i] = 1;
        var commonModes = SeatedEmoteRule.DeriveSeatedModes(common);
        Expect(commonModes.Count == 0, "a ConditionMode shared by many emotes is not a seated class");
        Expect(!SeatedEmoteRule.IsSeated(100, common, commonModes), "standing dances are not turned into seated emotes");
        var zero = new Dictionary<ushort, byte> { [50] = 0, [52] = 0, [88] = 0, [6] = 0 };
        Expect(SeatedEmoteRule.DeriveSeatedModes(zero).Count == 0, "ConditionMode 0 is never a seated class");
    }

    // who restarts: the decision the handler uses
    Expect(EmoteRestartPolicy.Decide(true, false, false, false, true) == EmoteRestartKind.Replay, "ordinary redraw with sound: plain replay");
    Expect(EmoteRestartPolicy.Decide(true, true, false, false, true) == EmoteRestartKind.FullRestart, "user reapply: full restart");
    Expect(EmoteRestartPolicy.Decide(true, false, true, false, true) == EmoteRestartKind.FullRestart, "unmute restore: full restart");
    Expect(EmoteRestartPolicy.Decide(false, false, false, true, true) == EmoteRestartKind.FullRestart, "sound-only change without redraw: full restart");
    Expect(EmoteRestartPolicy.Decide(false, false, false, false, true) == EmoteRestartKind.None, "no redraw, nothing asked: nothing");
    Expect(EmoteRestartPolicy.Decide(true, true, true, true, false) == EmoteRestartKind.None, "no sound in the data: nothing");

    // source checks: the handler uses the policy; every PlayEmote / stop in EmoteSoundRestart sits behind the pose guard
    string? Find(params string[] parts)
    {
        for (var d = new DirectoryInfo(Directory.GetCurrentDirectory()); d != null; d = d.Parent)
        {
            var c = Path.Combine(new[] { d.FullName }.Concat(parts).ToArray());
            if (File.Exists(c)) return c;
        }
        return null;
    }
    var fork = Find("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Fork.cs");
    var restart = Find("PlayerSync", "Services", "EmoteSoundRestart.cs");
    Expect(fork != null && restart != null, "emote sources found");
    if (fork != null)
    {
        var text = File.ReadAllText(fork);
        Expect(text.Contains("EmoteRestartPolicy.Decide("), "OnForkDataApplied decides through EmoteRestartPolicy");
        Expect(text.Contains("!poseSkipped") && text.Contains("\"settle\"") && text.Contains("after-decision"), "412: skipped seated friend is not marked noisy again; settle and after-decision PoseDiag points");
    }
    if (restart != null)
    {
        var text = File.ReadAllText(restart);
        Expect(System.Text.RegularExpressions.Regex.Matches(text, @"PoseBlocked\(chara\)").Count >= 3, "IsLoopingEmote, TryReplayEmote and TryStopLoopingEmote check the pose");
        Expect(System.Text.RegularExpressions.Regex.Matches(text, @"RestorePose\(logger, chara,").Count >= 2, "both PlayEmote calls restore the pose after");
        Expect(text.Contains("PoseBlocked(chara, emoteId)") && text.Contains("SavePose(chara)"), "412: PlayEmoteFromStart checks the guard again after the stop gap, and the pose is saved before the stop");
        Expect(text.Contains("ModeParam") && text.Contains("IsSeatedEmote") && text.Contains("CharacterModes.InPositionLoop"), "412: guard uses emote, in-position mode, and Mode/ModeParam are saved");
        Expect(text.Contains("LogPoseDiag") && System.Text.RegularExpressions.Regex.IsMatch(text, @"#if PSYNC_INTERNAL[\s\S]*LogPoseDiag[\s\S]*#endif"), "412: PoseDiag line is internal-only");
        // the PlayEmote calls in TryReplayEmote must come after its PoseBlocked check
        var replay = text.IndexOf("public static unsafe bool TryReplayEmote", StringComparison.Ordinal);
        Expect(replay >= 0 && text.IndexOf("PoseBlocked(chara)", replay, StringComparison.Ordinal) is var g && g > 0 && g < text.IndexOf("PlayEmote(emoteId", replay, StringComparison.Ordinal),
            "TryReplayEmote checks the pose before PlayEmote");
    }
}

// 411 (410 L1): the redraw hold timer is keyed by the download and does not go stale.
{
    var t0 = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    var tracker = new RedrawHoldTracker();
    var dl1 = new object();
    var dl2 = new object();
    Expect(tracker.ShouldHold(dl1, t0), "first hold for a download");
    Expect(tracker.ShouldHold(dl1, t0 + TimeSpan.FromSeconds(30)), "still held inside the limit");
    Expect(!tracker.ShouldHold(dl1, t0 + TimeSpan.FromSeconds(61)), "hold ends after 60 s");
    Expect(tracker.TakeExpiredNotice() && !tracker.TakeExpiredNotice(), "the expiry is announced once");
    Expect(!tracker.ShouldHold(dl1, t0 + TimeSpan.FromSeconds(62)), "an expired download is not held again");
    // the stale case: the old timestamp must not skip the hold of a later download
    Expect(tracker.ShouldHold(dl2, t0 + TimeSpan.FromMinutes(10)), "a new download starts a new timer (stale timestamp ignored)");
    Expect(tracker.ShouldHold(dl2, t0 + TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(59)), "and holds for its own 60 s");
    Expect(!tracker.ShouldHold(null, t0 + TimeSpan.FromMinutes(11)), "no download, no hold");
    Expect(tracker.ShouldHold(dl2, t0 + TimeSpan.FromMinutes(12)), "after the download is gone the next hold starts fresh");
    tracker.Reset();
    Expect(tracker.HeldFor(t0 + TimeSpan.FromMinutes(20)) == TimeSpan.Zero, "reset clears the timer");

    // thread safety: many threads asking at once end with a consistent answer
    var shared = new RedrawHoldTracker();
    var key = new object();
    var now = DateTime.UtcNow;
    var holds = 0;
    Parallel.For(0, 2000, _ => { if (shared.ShouldHold(key, now)) Interlocked.Increment(ref holds); });
    Expect(holds == 2000, "concurrent callers all see the hold inside the limit");

    // source check: the handler uses the tracker, the old nullable timestamp is gone
    string? ps = null;
    for (var d = new DirectoryInfo(Directory.GetCurrentDirectory()); d != null && ps == null; d = d.Parent)
    {
        var c = Path.Combine(d.FullName, "PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.PSync.cs");
        if (File.Exists(c)) ps = c;
    }
    Expect(ps != null, "PSync partial found");
    if (ps != null)
    {
        var text = File.ReadAllText(ps);
        Expect(!text.Contains("_psyncRedrawHeldSince"), "the unsynchronized timestamp field is gone");
        Expect(text.Contains("_psyncRedrawHold.ShouldHold("), "the hold uses the tracker");
        Expect(!text.Contains("PSyncHashMismatchAsync"), "no SHA1 inside the apply any more");
        Expect(text.Contains("PSyncQueueHashCheck("), "the SHA1 check is queued to the background");
    }
}

// 411 (410 INFO): a held apply publishes its Failed event once a minute.
{
    var t0 = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    var throttle = new HeldEventThrottle(TimeSpan.FromSeconds(60));
    var pairA = new object();
    var pairB = new object();
    var published = 0;
    for (var s = 0; s < 60; s++) if (throttle.ShouldPublish(pairA, t0 + TimeSpan.FromSeconds(s))) published++;
    Expect(published == 1, "60 one-second retries publish one event");
    Expect(throttle.ShouldPublish(pairA, t0 + TimeSpan.FromSeconds(60)), "next event after a minute");
    Expect(throttle.ShouldPublish(pairB, t0 + TimeSpan.FromSeconds(1)), "another pair has its own clock");
    throttle.Forget(pairA);
    Expect(throttle.ShouldPublish(pairA, t0 + TimeSpan.FromSeconds(61)), "forgotten key publishes again");
}

// 412: the de676922 header (64x128 BC1, 8 mips, length 5560) is a valid texture; real cuts are still caught.
{
    var dir = Path.Combine(Path.GetTempPath(), "psync-trunc412-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var header = new byte[80];
        BitConverter.TryWriteBytes(header.AsSpan(0), 0x800000u);
        BitConverter.TryWriteBytes(header.AsSpan(4), 0x3420u);
        BitConverter.TryWriteBytes(header.AsSpan(8), (ushort)64);
        BitConverter.TryWriteBytes(header.AsSpan(10), (ushort)128);
        BitConverter.TryWriteBytes(header.AsSpan(12), (ushort)1);
        header[14] = 8; header[15] = 1;
        var offsets = new uint[] { 80, 4176, 5200, 5456, 5520, 5536, 5552, 5568 };
        for (var i = 0; i < offsets.Length; i++) BitConverter.TryWriteBytes(header.AsSpan(28 + 4 * i), offsets[i]);
        Expect(!CacheTruncationCheck.LooksTruncatedTexHeader(header, 5560), "de676922 header with length 5560 is not truncated");
        Expect(!CacheTruncationCheck.LooksTruncatedTexHeader(header, 5545), "tiny tail mips (<64 bytes) are ignored");
        Expect(CacheTruncationCheck.LooksTruncatedTexHeader(header, 5519), "a cut inside the 64-byte mip 3 is truncated");
        Expect(CacheTruncationCheck.LooksTruncatedTexHeader(header, 5000), "a cut inside mip 2 is truncated");
        Expect(CacheTruncationCheck.LooksTruncatedTexHeader(header, 4000), "a cut inside the largest mip is truncated");
        Expect(CacheTruncationCheck.LooksTruncatedTexHeader(header, 80), "header only is truncated");

        var file = new byte[5560];
        header.CopyTo(file, 0);
        var whole = Path.Combine(dir, "de676922.atex"); File.WriteAllBytes(whole, file);
        var cutPath = Path.Combine(dir, "de676922_cut"); File.WriteAllBytes(cutPath, file.AsSpan(0, 5100).ToArray());
        Expect(!CacheTruncationCheck.LooksTruncated(whole), "the de676922 file is not flagged");
        Expect(!CacheTruncationCheck.LooksTruncatedMemoized(whole), "and not flagged by the memoized check");
        Expect(CacheTruncationCheck.LooksTruncated(cutPath), "the same texture cut at 5100 bytes is flagged");
    }
    finally
    {
        foreach (var f in Directory.GetFiles(dir)) Console.WriteLine("removed test file " + Path.GetFileName(f));
        Directory.Delete(dir, true);
        Console.WriteLine("removed test directory " + Path.GetFileName(dir));
    }
}

// 412 (411 LOW-2): eviction deletes the file first and forgets the database entry only after the delete worked; a background
// eviction requests one cached reapply.
{
    string? psync = null;
    for (var d = new DirectoryInfo(Directory.GetCurrentDirectory()); d != null && psync == null; d = d.Parent)
    {
        var c = Path.Combine(d.FullName, "PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.PSync.cs");
        if (File.Exists(c)) psync = c;
    }
    Expect(psync != null, "PSync handler source found");
    if (psync != null)
    {
        var text = File.ReadAllText(psync);
        var evictStart = text.IndexOf("private void PSyncQueueHashCheck", StringComparison.Ordinal);
        var applyStart = text.IndexOf("private async Task PSyncEvictBrokenCacheFilesAsync", StringComparison.Ordinal);
        Expect(evictStart > 0 && applyStart > evictStart, "eviction sections found");
        var bg = text.Substring(evictStart, applyStart - evictStart);
        var ap = text.Substring(applyStart);
        Expect(bg.IndexOf("File.Delete(path)", StringComparison.Ordinal) is var a1 && a1 > 0 && a1 < bg.IndexOf("RemoveFileCacheEntity(entry", StringComparison.Ordinal), "background eviction deletes before removing the entry");
        Expect(ap.IndexOf("File.Delete(entry.ResolvedFilepath)", StringComparison.Ordinal) is var a2 && a2 > 0 && a2 < ap.IndexOf("RemoveFileCacheEntity(entry", StringComparison.Ordinal), "apply eviction deletes before removing the entry");
        Expect(bg.Contains("PSyncRequestReapplyAfterEviction(hash)") && text.Contains("new ReapplyCachedPairDataMessage(Pair, Force: true, Caller: \"FileEviction\")"), "background eviction requests one cached reapply");
    }
}

// 411 (410 L3): the structure check is remembered per file state.
{
    var dir = Path.Combine(Path.GetTempPath(), "psync-memo-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var tex = new byte[144];
        BitConverter.TryWriteBytes(tex.AsSpan(0), 0x800000u);
        BitConverter.TryWriteBytes(tex.AsSpan(4), 0x3431u);
        BitConverter.TryWriteBytes(tex.AsSpan(8), (ushort)8);
        BitConverter.TryWriteBytes(tex.AsSpan(10), (ushort)8);
        BitConverter.TryWriteBytes(tex.AsSpan(12), (ushort)1);
        tex[14] = 1; tex[15] = 1;
        BitConverter.TryWriteBytes(tex.AsSpan(28), 80u);
        var path = Path.Combine(dir, "memo.tex");
        File.WriteAllBytes(path, tex);
        var before = CacheTruncationCheck.Reads;
        Expect(!CacheTruncationCheck.LooksTruncatedMemoized(path), "complete texture passes");
        Expect(!CacheTruncationCheck.LooksTruncatedMemoized(path), "and passes again");
        Expect(!CacheTruncationCheck.LooksTruncatedMemoized(path), "and again");
        Expect(CacheTruncationCheck.Reads - before == 1, "three applies open the file once");
        File.WriteAllBytes(path, tex.AsSpan(0, 100).ToArray()); // cut: length and write time change
        Expect(CacheTruncationCheck.LooksTruncatedMemoized(path), "a file that changed is looked at again and found truncated");
        Expect(CacheTruncationCheck.Reads - before == 2, "the changed file was read once more");
        Expect(CacheTruncationCheck.LooksTruncatedMemoized(path), "a truncated result is not remembered as fine");
        Expect(!CacheTruncationCheck.LooksTruncatedMemoized(Path.Combine(dir, "missing")), "a missing file is not called truncated");
    }
    finally
    {
        foreach (var f in Directory.GetFiles(dir)) Console.WriteLine("removed test file " + Path.GetFileName(f));
        Directory.Delete(dir, true);
        Console.WriteLine("removed test directory " + Path.GetFileName(dir));
    }
}

// 411 (410 L2): migration says when the tiers shrink more than the old rules did.
{
    // the 410 audit example: Tiny rule with no ticked sizes, Small 5 cm / 1024 px
    var rules = new[]
    {
        new TextureCapTiers.LegacyRule(0.5f, 512, []),
        new TextureCapTiers.LegacyRule(5f, 1024, [2048]),
        new TextureCapTiers.LegacyRule(20f, 2048, [2048]),
    };
    var tiers = TextureCapTiers.FromLegacy(rules);
    var said = TextureCapTiers.DescribeStrengthening(rules, tiers);
    Expect(said != null && said.Contains("1024"), "audit example is reported as stronger");

    var defaults = new[]
    {
        new TextureCapTiers.LegacyRule(1f, 512, [1024, 2048]),
        new TextureCapTiers.LegacyRule(5f, 1024, [2048]),
        new TextureCapTiers.LegacyRule(20f, 2048, [2048]),
    };
    Expect(TextureCapTiers.DescribeStrengthening(defaults, TextureCapTiers.FromLegacy(defaults)) == null, "default settings migrate with no change in behavior");

    var plain = new[] { new TextureCapTiers.LegacyRule(1f, 512, [512, 1024, 2048]) };
    Expect(TextureCapTiers.DescribeStrengthening(plain, TextureCapTiers.FromLegacy(plain)) == null, "a single rule migrates unchanged");
}

// ---- 1.15.6.413 ----

string? FindSource(params string[] parts)
{
    for (var d = new DirectoryInfo(Directory.GetCurrentDirectory()); d != null; d = d.Parent)
    {
        var c = Path.Combine(new[] { d.FullName }.Concat(parts).ToArray());
        if (File.Exists(c)) return c;
    }
    return null;
}

// 413: upload stats show how many files the server already had (distinct files, once per month and per session).
{
    var dir = Path.Combine(Path.GetTempPath(), "psync-usage-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        TransferUsage.Init(dir);
        TransferUsage.Reset();
        var hashesA = Enumerable.Range(0, 148).Select(i => (i.ToString("X8") + "ABCDEF0123456789")).ToList();

        Expect(TransferUsage.AddSkippedUploads(hashesA), "148 verified hashes are counted");
        Expect(TransferUsage.SessionSkippedFiles == 148, "session shows 148 files already on server");
        Expect(TransferUsage.SessionUploaded == 0, "skipped files add no uploaded bytes");
        // the check repeats about every 10 minutes: the same files must not be counted again
        for (var i = 0; i < 5; i++) TransferUsage.AddSkippedUploads(hashesA);
        Expect(TransferUsage.SessionSkippedFiles == 148, "repeated checks of the same files do not inflate the session count");
        Expect(!TransferUsage.AddSkippedUploads(hashesA.Select(h => h.ToLowerInvariant())), "the same hash in lower case is the same file");
        Expect(!TransferUsage.AddSkippedUploads(new[] { "", "  ", null! }), "empty hashes are ignored");
        Expect(TransferUsage.SkippedKey("abcdef0123456789ff") == "ABCDEF012345" && TransferUsage.SkippedKey(" ab ") == "AB", "stored key is the first 12 characters, upper case");

        var down = new long[12]; var up = new long[12]; var skipped = new int[12]; var months = new DateTime[12];
        TransferUsage.CopyMonths(down, up, skipped, months, 12);
        Expect(skipped[11] == 148 && skipped.Take(11).All(x => x == 0), "this month shows 148, earlier months 0");
        Expect(up[11] == 0, "this month's uploaded bytes stay 0");
        TransferUsage.CopyMonths(down, up, months, 12); // old signature still works
        Expect(up[11] == 0, "CopyMonths without the skipped array still works");

        // a file that is really uploaded is not "already on server"
        TransferUsage.NoteUploaded(hashesA[0]);
        Expect(TransferUsage.SessionSkippedFiles == 147, "a file that was uploaded is taken out of the session count");
        Expect(!TransferUsage.AddSkippedUploads(new[] { hashesA[0] }), "and is not counted as skipped again this session");
        TransferUsage.CopyMonths(down, up, skipped, months, 12);
        Expect(skipped[11] == 147, "and out of the month count");
        TransferUsage.NoteUploaded("");
        TransferUsage.NoteUploaded("never-seen-hash");
        Expect(TransferUsage.SessionSkippedFiles == 147, "uploading an unknown file changes nothing");

        // suffix text
        Expect(TransferUsage.SkippedSuffix(0) == "" && TransferUsage.SkippedSuffix(-3) == "", "no suffix without skipped files");
        Expect(TransferUsage.SkippedSuffix(1) == " (1 file already on server)", "suffix for one file");
        Expect(TransferUsage.SkippedSuffix(148) == " (148 files already on server)", "suffix for 148 files");
        Expect(TransferUsage.SkippedSuffix(1234) == $" ({1234:N0} files already on server)", "suffix uses a thousands separator");

        // the current session shows it, and it is saved with the session and the month
        var list = new List<UsageSession>();
        TransferUsage.CopySessions(list);
        Expect(list.Count == 1 && list[0].SkippedFiles == 147 && list[0].Uploaded == 0, "current session row carries the count");
        TransferUsage.Save();
        var text = File.ReadAllText(Path.Combine(dir, "transfer-usage.json"));
        Expect(text.Contains("SkippedKeys") && text.Contains("SkippedFiles"), "the count is written to transfer-usage.json");
        Expect(!text.Contains(hashesA[1]), "only the short key is stored, not the full hash");

        // next start: the month keeps its files, the session starts at zero, the old session keeps its number
        TransferUsage.Init(dir);
        Expect(TransferUsage.SessionSkippedFiles == 0, "a new session starts at 0 files");
        TransferUsage.CopyMonths(down, up, skipped, months, 12);
        Expect(skipped[11] == 147, "the month count survives a restart");
        TransferUsage.CopySessions(list);
        Expect(list.Count == 2 && list[1].SkippedFiles == 147, "the old session row keeps its number after a restart");
        TransferUsage.AddSkippedUploads(hashesA.Skip(1).Take(10));
        TransferUsage.CopyMonths(down, up, skipped, months, 12);
        Expect(TransferUsage.SessionSkippedFiles == 10 && skipped[11] == 147, "after a restart the same files count for the new session but not twice for the month");
        TransferUsage.AddSkippedUploads(new[] { "FFFFFFFFFFFF0001" });
        TransferUsage.CopyMonths(down, up, skipped, months, 12);
        Expect(skipped[11] == 148, "a new file adds one to the month");

        // cap: a month never keeps more than the limit
        TransferUsage.Reset();
        TransferUsage.AddSkippedUploads(Enumerable.Range(0, TransferUsage.MaxSkippedKeysPerMonth + 25).Select(i => i.ToString("X12")));
        TransferUsage.CopyMonths(down, up, skipped, months, 12);
        Expect(TransferUsage.MaxSkippedKeysPerMonth == 20000, "limit is 20000 files per month");
        Expect(skipped[11] == TransferUsage.MaxSkippedKeysPerMonth, "the month count stops at the limit");
        Expect(TransferUsage.SessionSkippedFiles <= TransferUsage.MaxSkippedKeysPerMonth, "and so does the session count");
        TransferUsage.Reset();
        Expect(TransferUsage.SessionSkippedFiles == 0, "reset clears the session count");
        TransferUsage.CopyMonths(down, up, skipped, months, 12);
        Expect(skipped.All(x => x == 0), "and the month counts");

        // old files: a version 2 file without the new fields, with null / empty fields, and the pre-monthly bare list
        var month = DateTime.Now.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
        var file = Path.Combine(dir, "transfer-usage.json");
        File.WriteAllText(file, "{\"Version\":2,\"Sessions\":[{\"StartUtc\":\"2026-12-01T10:00:00+00:00\",\"DurationSeconds\":60,\"Downloaded\":1000,\"Uploaded\":500}],\"Months\":[{\"Month\":\"" + month + "\",\"Downloaded\":2000,\"Uploaded\":700}]}");
        TransferUsage.Init(dir);
        TransferUsage.CopyMonths(down, up, skipped, months, 12);
        TransferUsage.CopySessions(list);
        Expect(down[11] == 2000 && up[11] == 700 && skipped[11] == 0, "a file from before 413 loads with 0 skipped files and the same bytes");
        Expect(list.Count == 2 && list[1].Uploaded == 500 && list[1].SkippedFiles == 0, "old session rows load with 0 skipped files");
        File.WriteAllText(file, "{\"Version\":2,\"Sessions\":null,\"Months\":[{\"Month\":\"" + month + "\",\"Downloaded\":5,\"Uploaded\":6,\"SkippedKeys\":null}]}");
        TransferUsage.Init(dir);
        TransferUsage.CopyMonths(down, up, skipped, months, 12);
        Expect(down[11] == 5 && up[11] == 6 && skipped[11] == 0, "a null key list is read as empty");
        File.WriteAllText(file, "[{\"StartUtc\":\"2026-12-01T10:00:00+00:00\",\"DurationSeconds\":60,\"Downloaded\":1000,\"Uploaded\":500}]");
        TransferUsage.Init(dir);
        TransferUsage.CopySessions(list);
        Expect(list.Count == 2 && list[1].Downloaded == 1000 && list[1].SkippedFiles == 0, "the oldest bare-list format still loads");
        File.WriteAllText(file, "{ not json");
        TransferUsage.Init(dir);
        TransferUsage.CopySessions(list);
        Expect(list.Count == 1, "a broken file starts a new history");
        // a file written by 413 and read by an older build: unknown properties are ignored by System.Text.Json
        TransferUsage.Reset();
        TransferUsage.AddSkippedUploads(new[] { "AAAAAAAAAAAA" });
        TransferUsage.Save();
        using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file)))
            Expect(doc.RootElement.GetProperty("Version").GetInt32() == 2, "the file is still version 2, so 412 can read it");
    }
    finally
    {
        foreach (var f in Directory.GetFiles(dir)) Console.WriteLine("removed test file " + Path.GetFileName(f));
        Directory.Delete(dir, true);
        Console.WriteLine("removed test directory " + Path.GetFileName(dir));
    }
}

// 413: call sites of the skipped-file count (source checks: the upload manager needs the whole client to compile)
{
    var fum = FindSource("PlayerSync", "WebAPI", "Files", "FileUploadManager.cs");
    var view = FindSource("PlayerSync", "UI", "Components", "TransferUsageView.cs");
    Expect(fum != null && view != null, "usage sources found");
    if (fum != null)
    {
        var text = File.ReadAllText(fum);
        Expect(System.Text.RegularExpressions.Regex.Matches(text, @"TransferUsage\.AddSkippedUploads\(").Count == 2, "both upload checks report the files the server already has");
        Expect(System.Text.RegularExpressions.Regex.IsMatch(text, @"AddSkippedUploads\(hashesNotNeedingUpload\.Where\(h => !forbiddenHashes\.Contains\(h\)\)\)"), "verified hashes exclude forbidden files");
        Expect(System.Text.RegularExpressions.Regex.IsMatch(text, @"AddSkippedUploads\(filesPresentLocally\.Where\(h => !serverAsked\.Contains\(h\)\)\)"), "files the server asked for are not counted as already there");
        Expect(text.IndexOf("UploadFileStream(compressedFile", StringComparison.Ordinal) is var u && u > 0 && text.IndexOf("TransferUsage.NoteUploaded(fileHash)", u, StringComparison.Ordinal) > u, "a real upload is noted after it succeeded");
    }
    if (view != null)
    {
        var text = File.ReadAllText(view);
        Expect(System.Text.RegularExpressions.Regex.Matches(text, @"SkippedSuffix\(").Count >= 3, "header, month line and session rows show the suffix");
        Expect(text.Contains("_monthSkipped") && text.Contains("already had"), "month tooltip shows the count");
    }
}

// 413 (412 audit G1): the seated-mode cap is pinned at 60: 60 emotes under one mode is seated, 61 is not.
{
    Expect(SeatedEmoteRule.MaxSeatedModeEmotes == 60, "cap is 60");
    for (var count = 59; count <= 62; count++)
    {
        var sheet = new Dictionary<ushort, byte> { [50] = 7, [52] = 7, [88] = 7 };
        for (ushort i = 0; sheet.Values.Count(m => m == 7) < count; i++) sheet[(ushort)(200 + i)] = 7;
        var seated = SeatedEmoteRule.DeriveSeatedModes(sheet).Contains(7);
        Expect(seated == (count <= 60), $"mode shared by {count} emotes is {(count <= 60 ? "" : "not ")}seated");
    }
}

// 413 (412 audit G2): the 64-byte mip threshold is pinned.
{
    Expect(CacheTruncationCheck.MinCheckedMipBytes == 64, "minimum checked mip is 64 bytes");
    byte[] Header(ushort w, ushort h, uint offset)
    {
        var b = new byte[80];
        BitConverter.TryWriteBytes(b.AsSpan(0), 0x800000u);
        BitConverter.TryWriteBytes(b.AsSpan(4), 0x3431u); // BC3: 16 bytes per 4x4 block
        BitConverter.TryWriteBytes(b.AsSpan(8), w);
        BitConverter.TryWriteBytes(b.AsSpan(10), h);
        BitConverter.TryWriteBytes(b.AsSpan(12), (ushort)1);
        b[14] = 1; b[15] = 1;
        BitConverter.TryWriteBytes(b.AsSpan(28), offset);
        return b;
    }
    // 4x8 BC3 = 32 bytes: ends at 112; a 100-byte file is not flagged (tail too small to check)
    Expect(!CacheTruncationCheck.LooksTruncatedTexHeader(Header(4, 8, 80), 100), "a 32-byte mip past the end is not checked");
    // 4x12 BC3 = 48 bytes: ends at 128; 16..63 bytes are never checked
    Expect(!CacheTruncationCheck.LooksTruncatedTexHeader(Header(4, 12, 80), 100), "a 48-byte mip past the end is not checked");
    // 4x15 BC3 = 64 bytes: ends at 144: the boundary is checked
    Expect(CacheTruncationCheck.LooksTruncatedTexHeader(Header(4, 16, 80), 143), "a 64-byte mip one byte short is flagged");
    Expect(!CacheTruncationCheck.LooksTruncatedTexHeader(Header(4, 16, 80), 144), "a 64-byte mip that ends exactly at the end is fine");
    Expect(CacheTruncationCheck.LooksTruncatedTexHeader(Header(8, 8, 80), 143) && !CacheTruncationCheck.LooksTruncatedTexHeader(Header(8, 8, 80), 144), "8x8 BC3 (64 bytes) boundary");
}

// 413 (412 audit G3 / G4): source checks for code that cannot be compiled here.
{
    var restart = FindSource("PlayerSync", "Services", "EmoteSoundRestart.cs");
    var fork = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Fork.cs");
    var psync = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.PSync.cs");
    Expect(restart != null && fork != null && psync != null, "413 source-check files found");
    if (restart != null)
    {
        var t = File.ReadAllText(restart);
        // M7: the guard after the stop must be unconditional
        Expect(System.Text.RegularExpressions.Regex.IsMatch(t, @"\n\s*if \(PoseBlocked\(chara, emoteId\)\)\s*\n\s*\{\s*\n\s*poseSkipped = true;"), "the guard after the stop is a plain if and reports poseSkipped");
        Expect(!t.Contains("false &&") && !t.Contains("true ||"), "no disabled guards");
        // M8: RestorePose writes cpose, pose type and ModeParam back
        Expect(t.Contains("chara->EmoteController.CPoseState = saved.CPoseState") && t.Contains("chara->EmoteController.CurrentPoseType = saved.PoseType") && t.Contains("chara->ModeParam = saved.ModeParam"), "RestorePose writes cpose, pose type and ModeParam back");
        // M8b / LOW-1: a failed play does not set the looping mode back
        Expect(!t.Contains("SetMode(saved.Mode") && t.Contains("not set back"), "413: a failed play after the stop only logs, it does not set the mode back");
        Expect(System.Text.RegularExpressions.Regex.Matches(t, @"->SetMode\(").Count == 1 && t.Contains("chara->SetMode(CharacterModes.Normal, 0)"), "the only SetMode is the stop");
        // M8c: the pose is saved before the stop
        Expect(t.IndexOf("saved = SavePose(chara)", StringComparison.Ordinal) is var sv && sv > 0 && sv < t.IndexOf("chara->SetMode(CharacterModes.Normal, 0)", StringComparison.Ordinal), "the pose is saved before the stop");
        // INFO-3: the local player is never touched
        Expect(System.Text.RegularExpressions.Regex.Matches(t, @"IsLocalPlayer\(chara\)").Count >= 4 && t.Contains("Control.GetLocalPlayer()"), "413: all four entry points skip the local player");
        // M9: PoseDiag only inside #if PSYNC_INTERNAL
        Expect(!t.Contains("#if true") && System.Text.RegularExpressions.Regex.IsMatch(t, @"#if PSYNC_INTERNAL\s*\n(?:(?!#endif)[\s\S])*LogPoseDiag"), "LogPoseDiag is inside #if PSYNC_INTERNAL");
    }
    if (fork != null)
    {
        var t = File.ReadAllText(fork);
        Expect(!t.Contains("#if true"), "no #if true in the fork handler");
        Expect(System.Text.RegularExpressions.Regex.IsMatch(t, @"partial void PSyncPoseDiag\(string stage, ulong contentId, string who\);"), "413: PoseDiag is a partial method (dropped with its call text in a public build)");
        Expect(System.Text.RegularExpressions.Regex.IsMatch(t, @"#if PSYNC_INTERNAL\s*\n\s*partial void PSyncPoseDiag\(string stage, ulong contentId, string who\)\s*\n"), "413: the PoseDiag body is inside #if PSYNC_INTERNAL");
        Expect(t.Contains("poseSkipped |= playSkipped") && t.Contains("out playSkipped"), "413: the second pose guard also sets poseSkipped");
        Expect(!System.Text.RegularExpressions.Regex.IsMatch(t, @"private void PSyncPoseDiag\("), "no PoseDiag method outside the partial declaration");
    }
    if (psync != null)
    {
        var t = File.ReadAllText(psync);
        // M6: a file that could not be deleted keeps its entry
        Expect(System.Text.RegularExpressions.Regex.IsMatch(t, @"could not delete mismatching cached file[^\n]*\n\s*return;"), "background eviction returns when the delete failed");
        Expect(System.Text.RegularExpressions.Regex.IsMatch(t, @"could not delete broken cached file[^\n]*\n\s*continue;"), "apply eviction continues (keeps the entry) when the delete failed");
        // M10: one reapply for several evictions
        Expect(System.Text.RegularExpressions.Regex.IsMatch(t, @"Interlocked\.Exchange\(ref _psyncEvictReapplyPending, 1\) == 1\) return;") && System.Text.RegularExpressions.Regex.IsMatch(t, @"Interlocked\.Exchange\(ref _psyncEvictReapplyPending, 0\);"), "reapply requests are coalesced and the flag is released");
    }
}

// 413: apply-change summary helpers (path-safe, short hash, extension counts)
{
    Expect(!ApplyChangeSummary.IsSafeGamePath(null) && !ApplyChangeSummary.IsSafeGamePath("") && !ApplyChangeSummary.IsSafeGamePath("  "), "empty paths are not safe");
    Expect(!ApplyChangeSummary.IsSafeGamePath(@"C:\Users\someone\mods\foo.scd") && !ApplyChangeSummary.IsSafeGamePath("D:/mods/foo.scd"), "drive paths are not safe");
    Expect(!ApplyChangeSummary.IsSafeGamePath("/home/someone/foo.scd") && !ApplyChangeSummary.IsSafeGamePath(@"\\server\share\foo.scd") && !ApplyChangeSummary.IsSafeGamePath(@"chara\human\foo.scd"), "unix, UNC and backslash paths are not safe");
    Expect(ApplyChangeSummary.IsSafeGamePath("chara/human/animation/w/w/emote/dance01.scd"), "a game path is safe");
    Expect(ApplyChangeSummary.TruncateGamePath(@"C:\Users\someone\mods\foo.scd") == "-" && ApplyChangeSummary.TruncateGamePath("/tmp/foo.scd") == "-", "local paths are omitted from the example");
    var game = "chara/human/animation/w/w/emote/dance01.scd";
    Expect(ApplyChangeSummary.TruncateGamePath(game) == game, "a short game path is kept");
    var longPath = "chara/human/animation/" + new string('x', 100) + "/sound/next.scd";
    var truncated = ApplyChangeSummary.TruncateGamePath(longPath);
    Expect(truncated.Length == ApplyChangeSummary.MaxPathChars && truncated.StartsWith("…") && truncated.EndsWith("next.scd"), "a long game path is truncated from the end");
    Expect(ApplyChangeSummary.ExtensionKey("chara/human/foo.SCD") == "scd" && ApplyChangeSummary.ExtensionKey("noext") == "none" && ApplyChangeSummary.ExtensionKey("foo.") == "none", "extension key is lower-case or none");
    Expect(ApplyChangeSummary.ExtensionKey("chara/a.verylongext") == "verylong", "extensions longer than 8 characters are cut");
    var formatted = ApplyChangeSummary.FormatExtCounts(new[]
    {
        "chara/human/animation/w/w/emote/a.scd",
        "chara/human/animation/w/w/emote/b.scd",
        "chara/human/model/c.tex",
        @"C:\local\secret.scd",
        "chara/human/animation/w/w/emote/a.scd",
    });
    Expect(formatted.Contains("scd:3:chara/human/animation/w/w/emote/a.scd") && formatted.Contains("tex:1:chara/human/model/c.tex") && !formatted.Contains("secret") && !formatted.Contains("C:"), "counts are per extension, one safe example each, local paths omitted");
    Expect(ApplyChangeSummary.FormatExtCounts(Array.Empty<string>()) == "-" && ApplyChangeSummary.FormatExtCounts(new[] { @"C:\x.scd" }) == "-", "no safe paths formats as a dash");
    var many = Enumerable.Range(0, ApplyChangeSummary.MaxExtensions + 3).Select(i => $"chara/file.{(char)('a' + i)}");
    Expect(ApplyChangeSummary.FormatExtCounts(many).Split(',').Length == ApplyChangeSummary.MaxExtensions, "the extension list is capped");
    Expect(ApplyChangeSummary.ShortHash("") == "0" && ApplyChangeSummary.ShortHash(null) == "0", "empty text hashes to 0");
    Expect(ApplyChangeSummary.ShortHash("abc") == "BA7816BF" && ApplyChangeSummary.ShortHash("abc") == ApplyChangeSummary.ShortHash("abc") && ApplyChangeSummary.ShortHash("abd") != "BA7816BF", "short hash is the first 8 hex characters of SHA-256, stable, and changes with the text");
    Expect(ApplyChangeSummary.DiffWord(null) == "n/a" && ApplyChangeSummary.DiffWord(false) == "same" && ApplyChangeSummary.DiffWord(true) == "diff", "diff words");
}

// 413: RedrawDiag is a partial method, internal-only, called from CheckUpdatedData and the promotion step
{
    var ext = FindSource("PlayerSync", "Utils", "VariousExtensions.cs");
    var redraw = FindSource("PlayerSync", "Utils", "VariousExtensions.Redraw.cs");
    var fork = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Fork.cs");
    Expect(ext != null && redraw != null && fork != null, "RedrawDiag sources found");
    if (ext != null)
    {
        var t = File.ReadAllText(ext);
        Expect(t.Contains("public static partial class VariousExtensions"), "VariousExtensions is partial");
        Expect(System.Text.RegularExpressions.Regex.IsMatch(t, @"static partial void PSyncRedrawDiagApply\("), "CheckUpdatedData declares a partial PSyncRedrawDiagApply");
        Expect(t.Contains("PSyncRedrawDiagApply(logger, applicationBase, objectKind,"), "CheckUpdatedData calls it after the Player changes are known");
        Expect(!t.Contains("#if true"), "no #if true in VariousExtensions");
    }
    if (redraw != null)
    {
        var t = File.ReadAllText(redraw);
        Expect(System.Text.RegularExpressions.Regex.IsMatch(t, @"#if PSYNC_INTERNAL\s*\n(?:(?!#endif)[\s\S])*static partial void PSyncRedrawDiagApply\("), "the apply log body is inside #if PSYNC_INTERNAL");
        Expect(t.Contains("RedrawDiag apply") && t.Contains("logger.LogInformation"), "the apply line is tagged RedrawDiag and is Information");
        Expect(!t.Contains("PairUIDName") && !t.Contains("cachedPlayer") && !t.Contains("FileSwapPath"), "the apply log does not include the pair name, the player object, or file-swap paths");
        Expect(t.Contains("ApplyChangeSummary.FormatExtCounts") && t.Contains("FormatBlob") && t.Contains("ShortHash"), "it reports extension counts and manip lengths/hashes");
        Expect(t.Contains("RedrawDiag rate-limited") && t.Contains("RedrawDiagLimit = 30;"), "the apply log is rate-limited to 30 lines a minute");
        Expect(!t.Contains("#if true"), "no #if true in the RedrawDiag implementation");
    }
    if (fork != null)
    {
        var t = File.ReadAllText(fork);
        Expect(System.Text.RegularExpressions.Regex.IsMatch(t, @"partial void PSyncRedrawDiagPromote\(Guid applicationId, bool looping, bool promoted, string reason\);"), "the promotion step declares a partial PSyncRedrawDiagPromote");
        Expect(System.Text.RegularExpressions.Regex.IsMatch(t, @"#if PSYNC_INTERNAL\s*\n(?:(?!#endif)[\s\S])*partial void PSyncRedrawDiagPromote\("), "the promotion log body is inside #if PSYNC_INTERNAL");
        Expect(t.Contains("RedrawDiag promote") && t.Contains("reason: decision.Reason"), "the promotion line is tagged RedrawDiag and logs the decision's reason (reasons tested in the 414 block)");
        Expect(t.Contains("PSyncRedrawDiagPromote(applicationId, looping, promoted: false, reason: decision.Reason)"), "a kept sound-only path logs SoundOnlyRefresh with the reason");
        Expect(t.Contains("PSyncRedrawDiagPromote(applicationId, looping, promoted: true, reason: decision.Reason)"), "a promotion logs ForcedRedraw with the reason");
        Expect(!t.Contains("#if true"), "no #if true in the fork handler (413 RedrawDiag)");
    }
}

// 414: DJ sound-only fix (meta re-send after the files mod, emote restart, watchdog with one fallback redraw)
{
    // decision
    var keep = SoundOnlyRefreshRule.Decide(looping: true, emoteReadFailed: false, manipEmpty: false);
    Expect(!keep.Promote && keep.Reason == "looping-emote", "looping emote with a manipulation string keeps the sound-only path");
    var noLoop = SoundOnlyRefreshRule.Decide(looping: false, emoteReadFailed: false, manipEmpty: false);
    Expect(noLoop.Promote && noLoop.Reason == "no-looping-emote", "no looping emote (Normal-mode DJ) still promotes to ForcedRedraw");
    var readFail = SoundOnlyRefreshRule.Decide(looping: false, emoteReadFailed: true, manipEmpty: false);
    Expect(readFail.Promote && readFail.Reason == "emote-read-failed", "an emote read failure promotes");
    // empty-manip fallback
    var empty = SoundOnlyRefreshRule.Decide(looping: true, emoteReadFailed: false, manipEmpty: true);
    Expect(empty.Promote && empty.Reason == "empty-manip", "an empty manipulation string falls back to ForcedRedraw");
    var emptySet = new HashSet<PlayerChanges> { PlayerChanges.ModFiles, PlayerChanges.SoundOnlyRefresh };
    var emptyGroup = new[] { Array.Empty<PlayerChanges>(), Array.Empty<PlayerChanges>(), new[] { PlayerChanges.ModFiles }, Array.Empty<PlayerChanges>() };
    Expect(CharacterChangeSet.PromoteSoundOnlyRefresh(emptySet, emptyGroup, loopingEmote: !empty.Promote) && emptySet.Contains(PlayerChanges.ForcedRedraw)
        && emptyGroup[^1].Length == 1 && emptyGroup[^1][0] == PlayerChanges.ForcedRedraw, "the empty-manip fallback sets ForcedRedraw and the redraw group");
    Expect(!SoundOnlyRefreshRule.ShouldResendMeta(true, true, false, true, new HashSet<PlayerChanges> { PlayerChanges.ModFiles, PlayerChanges.SoundOnlyRefresh }),
        "an empty manipulation string is never re-sent");

    // meta re-send rule
    var live = new HashSet<PlayerChanges> { PlayerChanges.ModFiles, PlayerChanges.SoundOnlyRefresh };
    Expect(SoundOnlyRefreshRule.ShouldResendMeta(isPlayer: true, filesSet: true, manipSent: false, manipEmpty: false, live), "sound-only files change re-sends the meta mod");
    Expect(!SoundOnlyRefreshRule.ShouldResendMeta(true, true, manipSent: true, false, live), "no re-send when the meta mod was already sent in this apply");
    Expect(!SoundOnlyRefreshRule.ShouldResendMeta(true, filesSet: false, false, false, live), "no re-send without a files mod update");
    Expect(!SoundOnlyRefreshRule.ShouldResendMeta(isPlayer: false, true, false, false, live), "no re-send without Player changes");
    Expect(!SoundOnlyRefreshRule.ShouldResendMeta(true, true, false, false, new HashSet<PlayerChanges> { PlayerChanges.ModFiles, PlayerChanges.SoundOnlyRefresh, PlayerChanges.ForcedRedraw }),
        "no re-send once the change was promoted to ForcedRedraw");
    Expect(!SoundOnlyRefreshRule.ShouldResendMeta(true, true, false, false, new HashSet<PlayerChanges> { PlayerChanges.ModFiles }), "no re-send for an ordinary files change");

    // changed .scd set
    var oldE = new (IEnumerable<string>, string?)[] { (new[] { "sound/bpmloop.scd" }, "AAAA1111"), (new[] { "sound/same.scd" }, "BBBB2222"), (new[] { "sound/gone.scd" }, "CCCC3333"), (new[] { "chara/x.tex" }, "DDDD4444") };
    var newE = new (IEnumerable<string>, string?)[] { (new[] { "sound/BPMLOOP.scd" }, "EEEE5555"), (new[] { "sound/same.scd" }, "bbbb2222"), (new[] { "sound/new.scd" }, "FFFF6666"), (new[] { "chara/x.tex" }, "9999AAAA") };
    var changed = SoundOnlyRefreshRule.ChangedScd(oldE, newE);
    Expect(changed.Count == 2 && changed.TryGetValue("sound/bpmloop.scd", out var h1) && h1 == "EEEE5555" && changed.ContainsKey("sound/new.scd"),
        "changed and new .scd paths are listed with the new hash (path case ignored)");
    Expect(!changed.ContainsKey("sound/same.scd") && !changed.ContainsKey("sound/gone.scd") && !changed.ContainsKey("chara/x.tex"),
        "unchanged (hash case ignored), removed and non-.scd paths are not listed");
    Expect(SoundOnlyRefreshRule.ChangedScd(null, null).Count == 0, "no data, nothing to wait for");
    Expect(SoundOnlyRefreshRule.IsExpectedFile(@"D:\cache\eeee5555.scd", "EEEE5555") && !SoundOnlyRefreshRule.IsExpectedFile(@"D:\cache\aaaa1111.scd", "EEEE5555")
        && !SoundOnlyRefreshRule.IsExpectedFile(null, "EEEE5555") && !SoundOnlyRefreshRule.IsExpectedFile("x", ""), "the new file is recognised by its hash");

    // arming
    Expect(SoundOnlyRefreshRule.ShouldArmWatchdog(soundOnlyNoRedraw: true, metaResent: true, expectedCount: 1, soundsMuted: false), "the watchdog arms on the sound-only path");
    Expect(!SoundOnlyRefreshRule.ShouldArmWatchdog(false, true, 1, false), "no watchdog after a redraw");
    Expect(!SoundOnlyRefreshRule.ShouldArmWatchdog(true, false, 1, false), "no watchdog without the meta re-send");
    Expect(!SoundOnlyRefreshRule.ShouldArmWatchdog(true, true, 0, false), "no watchdog without a new .scd");
    Expect(!SoundOnlyRefreshRule.ShouldArmWatchdog(true, true, 1, true), "no watchdog for a muted pair");

    var expected = new Dictionary<string, string> { ["sound/bpmloop.scd"] = "EEEE5555" };
    var v = new SoundOnlyVerifier();

    // watchdog ok
    var okTicket = v.Arm(101, expected);
    Expect(v.HasArmed, "armed");
    Expect(!v.Observe(101, "sound/other.scd", @"D:\cache\eeee5555.scd"), "another game path does not verify");
    Expect(!v.Observe(101, "sound/bpmloop.scd", @"D:\cache\aaaa1111.scd"), "the old file (cached handle) does not verify");
    Expect(!v.Observe(202, "sound/bpmloop.scd", @"D:\cache\eeee5555.scd"), "another player does not verify");
    Expect(v.Observe(101, "SOUND/bpmloop.scd", @"D:\cache\eeee5555.scd"), "the changed path resolving to the new file verifies");
    Expect(!v.Observe(101, "sound/bpmloop.scd", @"D:\cache\eeee5555.scd"), "a second load does not complete it again");
    var okResult = v.WaitAsync(okTicket, 2000).GetAwaiter().GetResult();
    var muteTicket = v.Arm(303, expected);
    Expect(!v.Observe(303, "sound/other.scd", "mute", muteTarget: true) && v.Observe(303, "sound/bpmloop.scd", "mute", muteTarget: true)
        && v.WaitAsync(muteTicket, 2000).GetAwaiter().GetResult() == SoundOnlyVerifyResult.Ok, "a changed path redirected to the mute target (blacklisted) counts as reloaded");
    Expect(okResult == SoundOnlyVerifyResult.Ok && okTicket.MatchedGamePath == "SOUND/bpmloop.scd" && SoundOnlyRefreshRule.Word(okResult) == "ok", "watchdog ok");
    Expect(!SoundOnlyRefreshRule.ShouldRedraw(okResult, poseSkipped: false), "watchdog ok does not redraw");
    Expect(!v.HasArmed, "the wait disarms when it ends");

    // watchdog timeout, one redraw only
    var toTicket = v.Arm(101, expected);
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var toResult = v.WaitAsync(toTicket, 60).GetAwaiter().GetResult();
    Expect(toResult == SoundOnlyVerifyResult.Timeout && SoundOnlyRefreshRule.Word(toResult) == "timeout" && sw.ElapsedMilliseconds >= 50, "watchdog timeout");
    Expect(SoundOnlyRefreshRule.ShouldRedraw(toResult, poseSkipped: false), "a timeout redraws");
    Expect(!SoundOnlyRefreshRule.ShouldRedraw(toResult, poseSkipped: true), "a timeout after a pose-skipped restart does not redraw a seated pair");
    Expect(toTicket.TakeRedraw() && !toTicket.TakeRedraw() && !toTicket.TakeRedraw(), "no double redraw: the fallback redraw is taken once per wait");
    Expect(!v.Observe(101, "sound/bpmloop.scd", @"D:\cache\eeee5555.scd"), "a late load after the timeout does nothing");
    Expect(!v.HasArmed, "the timed-out wait is disarmed");
    Expect(SoundOnlyRefreshRule.VerifyTimeoutMs == 8000, "the watchdog waits 8 s (raised from 3 s in 1.15.6.443)");

    // a newer apply supersedes (no redraw from the old wait)
    var first = v.Arm(101, expected);
    var second = v.Arm(101, expected);
    Expect(first.Completion.IsCompleted && first.Completion.Result == SoundOnlyVerifyResult.Superseded, "re-arming supersedes the older wait");
    Expect(!SoundOnlyRefreshRule.ShouldRedraw(SoundOnlyVerifyResult.Superseded, false), "a superseded wait never redraws");
    v.Supersede(101);
    Expect(second.Completion.IsCompleted && second.Completion.Result == SoundOnlyVerifyResult.Superseded && !v.HasArmed, "a new apply supersedes the armed wait");
    var third = v.Arm(101, expected);
    v.Disarm(first);
    Expect(v.HasArmed && !third.Completion.IsCompleted, "disarming an old ticket leaves the newer one armed");
    v.Disarm(third);
    Expect(!v.HasArmed && third.Completion.Result == SoundOnlyVerifyResult.Superseded, "disarm ends the wait without a redraw");

    var handler = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs");
    var fork = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Fork.cs");
    var router = FindSource("PlayerSync", "PlayerData", "Handlers", "PairSoundRouter.cs");
    var cfg = FindSource("PlayerSync", "Services", "VierAIConfig.cs");
    Expect(handler != null && fork != null && router != null && cfg != null, "414 sources found");
    if (handler != null)
    {
        var t = File.ReadAllText(handler);
        var files = t.IndexOf("_ipcManager.Penumbra.SetTemporaryModsOnFramework(", StringComparison.Ordinal);
        var resend = t.IndexOf("SoundOnlyRefreshRule.ShouldResendMeta(", StringComparison.Ordinal);
        var applied = t.IndexOf("penumbraApplied = true;", files < 0 ? 0 : files, StringComparison.Ordinal);
        Expect(files > 0 && resend > files && applied > resend, "the meta re-send runs after the files mod, in the same Penumbra stage");
        var block = resend > 0 && applied > resend ? t.Substring(resend, applied - resend) : string.Empty;
        Expect(block.Contains("_ipcManager.Penumbra.SetManipulationDataOnFramework(Logger, applicationId, penumbraCollection,") && block.Contains("charaData.ManipulationData, Pair.UserData.UID)")
            && block.Contains("Interlocked.Exchange(ref _psyncSoundOnlyMetaResent, 1)"), "it re-sends the same manipulation string for the pair's meta mod and notes it");
        Expect(t.Contains("MaybePromoteSoundOnlyRefreshAsync(applicationId, characterChanges, changeGroup, objectKind, charaData.ManipulationData, cancellationToken)"), "the promotion step gets the manipulation string");
        Expect(t.Contains("SoundOnlyVerifier.Shared.Supersede(Pair.ContendId);"), "a new apply supersedes an older wait");
        Expect(t.Contains("forceApplyMods: false, diag: false)"), "L-2: the invalid-state precheck does not log a RedrawDiag apply line");
    }
    if (fork != null)
    {
        var t = File.ReadAllText(fork);
        Expect(t.Contains("SoundOnlyRefreshRule.Decide(looping, emoteReadFailed, string.IsNullOrEmpty(manipulationData))"), "the promotion uses the tested decision");
        Expect(t.Contains("CharacterChangeSet.PromoteSoundOnlyRefresh(characterChanges, changeGroup, loopingEmote: false);"), "the Normal-mode / empty-manip fallback still promotes to ForcedRedraw");
        Expect(System.Text.RegularExpressions.Regex.IsMatch(t, @"partial void PSyncRedrawDiagVerify\([^)]*\);"), "the watchdog log is a partial method");
        Expect(System.Text.RegularExpressions.Regex.IsMatch(t, @"#if PSYNC_INTERNAL\s*\n(?:(?!#endif)[\s\S])*partial void PSyncRedrawDiagVerify\([^)]*\)\s*\{"), "the watchdog log body is inside #if PSYNC_INTERNAL");
        Expect(t.Contains("RedrawDiag soundonly-verify {result}") && t.Contains("obj={obj}"), "the watchdog line is tagged and has the object index");
        var redrawCalls = System.Text.RegularExpressions.Regex.Matches(t, @"Pair\.ReapplyCachedData\(forced: true\)").Count;
        // 1.15.6.427 (PFAF-27): the second call is the settle re-check (a sound-only apply whose emote is no longer looping redraws once, never both)
        Expect(redrawCalls == 2 && t.Contains("SoundOnlyRefreshRule.ShouldRedraw(result, poseSkipped) && ticket.TakeRedraw()"), "the watchdog redraws only on its own timeout, once (plus the settle re-check)");
        var arm = t.IndexOf("SoundOnlyVerifier.Shared.Arm(", StringComparison.Ordinal);
        var stop = t.IndexOf("EmoteSoundRestart.TryStopLoopingEmote(", StringComparison.Ordinal);
        Expect(arm > 0 && stop > arm, "the watchdog is armed before the emote restart");
        Expect(t.Contains("if (verifyTicket != null) SoundOnlyVerifier.Shared.Disarm(verifyTicket);"), "a failed restart disarms the wait");
    }
    if (router != null)
    {
        var t = File.ReadAllText(router);
        Expect(t.Contains("SoundOnlyVerifier.Shared.Observe(msg.ContentId, msg.GamePath, msg.FilePath,") && t.Contains("PSyncForeignSounds.IsMuteTarget(msg.FilePath)") && t.Contains("!msg.Raw"), "redirected .scd resolves feed the watchdog");
    }
    if (cfg != null)
    {
        var t = File.ReadAllText(cfg);
        Expect(t.Contains("public bool SkipRedrawOnSoundOnlyChanges { get; set; } = true;") && t.Contains("public bool SkipRedrawOnSoundOnlyChanges { get; set; } = false;"),
            "the setting and its defaults are unchanged (internal on, public off)");
    }
}

// 414 (413 audit L-2): the RedrawDiag apply line is Player-only, after both arrival branches, with kind and object index
{
    var ext = FindSource("PlayerSync", "Utils", "VariousExtensions.cs");
    var redraw = FindSource("PlayerSync", "Utils", "VariousExtensions.Redraw.cs");
    Expect(ext != null && redraw != null, "L-2 sources found");
    if (ext != null)
    {
        var t = File.ReadAllText(ext);
        var loop = t.IndexOf("foreach (var objectKind in objectKinds)", StringComparison.Ordinal);
        var arrival = t.IndexOf("arrivalMismatch = true;", StringComparison.Ordinal);
        var player = t.IndexOf("if (objectKind == ObjectKind.Player)", StringComparison.Ordinal);
        var call = t.IndexOf("PSyncRedrawDiagApply(logger, applicationBase, objectKind,", StringComparison.Ordinal);
        Expect(loop > 0 && arrival > loop && player > arrival && call > player, "the call comes after the arrival-mismatch branch, inside the Player block");
        var depth = 0;
        if (loop > 0 && call > loop)
            foreach (var ch in t.AsSpan(loop, call - loop)) { if (ch == '{') depth++; else if (ch == '}') depth--; }
        Expect(depth == 3, "the call is nested foreach > Player > changes, not inside the arrival if/else (depth " + depth + ")");
        Expect(t.Contains("if (diag && changes.Count > 0)") && t.Contains("bool forceApplyMods, bool diag = true)"), "the precheck can turn the apply line off");
        Expect(t.Contains("cachedPlayer?.CharacterHandler?.PSyncObjectIndex ?? -1"), "the object index is passed");
    }
    if (redraw != null)
    {
        var t = File.ReadAllText(redraw);
        Expect(t.Contains("RedrawDiag apply {app} kind={kind} obj={obj} files="), "the apply line has the kind and object index");
        Expect(t.Contains("private const int RedrawDiagLimit = 30;"), "I-2: the apply log limit is exactly 30 lines a minute");
    }
}

// 414 (413 audit I-3): no personal names or local user folders in the test sources
{
    var dir = FindSource("build", "promote-redraw-wait-test", "Program.cs");
    Expect(dir != null, "test source found");
    if (dir != null)
    {
        var t = File.ReadAllText(dir);
        var bad = new[] { "ja" + "son", "dra" + "gon", "gro" + "k" };
        Expect(!bad.Any(w => System.Text.RegularExpressions.Regex.IsMatch(t, @"(?i)(?<![a-z0-9])" + w + @"(?![a-z0-9])")), "the test source has no personal names");
        Expect(!System.Text.RegularExpressions.Regex.IsMatch(t, @"(?i)[A-Z]:\\Users\\(?!someone\\)"), "user folders in the tests use a neutral name");
    }
}

// ---- 1.15.6.415 ----

// 415 A1: one crash only marks a file suspect; a second crash with the same file in flight blocks it (body model or not)
{
    Expect(CrashQuarantineRule.Decide(null) == CrashQuarantineRule.Action.Suspect, "A1: first crash = suspect");
    Expect(CrashQuarantineRule.Decide(CrashQuarantineRule.SuspectReason) == CrashQuarantineRule.Action.Block, "A1: second crash with a suspect blocks it");
    Expect(CrashQuarantineRule.Decide(CrashQuarantineRule.MigratedSuspectReason) == CrashQuarantineRule.Action.Block, "A1: a migrated suspect is blocked on its next crash");
    Expect(CrashQuarantineRule.Decide("crash suspect: body model was loading when the game closed once; blocked if it happens again") == CrashQuarantineRule.Action.Block,
        "A1: a pre-415 body-model suspect is blocked on its next crash");
    Expect(CrashQuarantineRule.Decide("[MDL001]: bad (Crash)") == CrashQuarantineRule.Action.AlreadyBlocked
        && CrashQuarantineRule.Decide(CrashQuarantineRule.SecondCrashReason) == CrashQuarantineRule.Action.AlreadyBlocked, "A1: an already blocked file is left alone");
    Expect(!CrashQuarantineRule.IsSuspect(CrashQuarantineRule.ReasonFor(CrashQuarantineRule.Action.Block))
        && CrashQuarantineRule.IsSuspect(CrashQuarantineRule.ReasonFor(CrashQuarantineRule.Action.Suspect)), "A1: the block reason is not a suspect reason and vice versa");
    Expect(CrashQuarantineRule.NormalizeMarkerHash("~ab12") == "AB12" && CrashQuarantineRule.NormalizeMarkerHash("cd34") == "CD34",
        "A1: the old body marker is ignored, every model is handled the same");
    // two crashes in a row: suspect, then block
    string? row = null;
    var first = CrashQuarantineRule.Decide(row);
    row = CrashQuarantineRule.ReasonFor(first);
    var second = CrashQuarantineRule.Decide(row);
    Expect(first == CrashQuarantineRule.Action.Suspect && second == CrashQuarantineRule.Action.Block, "A1: crash, crash = suspect, then blocked");

    var store = FindSource("PlayerSync", "FileCache", "PSyncFileSafetyStore.cs");
    Expect(store != null, "415 store source found");
    if (store != null)
    {
        var t = File.ReadAllText(store);
        Expect(t.Contains("CrashQuarantineRule.Decide(existingReason)") && t.Contains("CrashQuarantineRule.ReasonFor(action)") && !t.Contains("var block = !isBody"),
            "A1: the startup uses the tested decision (no single-crash block)");
        // A2 wiring: foreign crash skips the quarantine, before any row is written
        var blame = t.IndexOf("var blame = markers.Count > 0 ? ReadCrashBlame(newestMarkerTicks) : default;", StringComparison.Ordinal);
        var foreign = t.IndexOf("if (markers.Count > 0 && blame.Foreign)", StringComparison.Ordinal);
        var upsert = t.IndexOf("INSERT OR REPLACE INTO PSyncBadFiles", StringComparison.Ordinal);
        Expect(blame > 0 && foreign > blame && upsert > foreign && t.Contains("crash quarantine skipped ({reason})"), "A2: a foreign crash skips the quarantine and logs why");
        Expect(t.Contains("\"dalamud_appcrash_*.log\"") && t.Contains("_pi.ConfigDirectory.Parent?.Parent"), "A2: the Dalamud crash logs are read from the launcher folder");
        // A5 migration
        var migrate = t.IndexOf("UPDATE PSyncBadFiles SET Reason = $n WHERE Reason = $o;", StringComparison.Ordinal);
        var load = t.IndexOf("// 2) load all known-bad hashes", StringComparison.Ordinal);
        Expect(migrate > 0 && load > migrate && t.Contains("CrashQuarantineRule.MigratedSuspectReason") && t.Contains("CrashQuarantineRule.LegacySingleCrashReason"),
            "A5: legacy single-crash rows become suspects before the blocked list is loaded");
        Expect(t.Contains("if (reason.StartsWith(SuspectReasonPrefix, StringComparison.Ordinal)) continue;"), "A5: suspects (migrated ones too) are not loaded as blocked");
        // A3 wiring: every unblock path bumps the generation
        Expect(System.Text.RegularExpressions.Regex.Matches(t, @"OnUnblocked\(\);").Count >= 5 && t.Contains("BlockedListGeneration.Bump();"),
            "A3: unblock, clear, expiry (both) and migration bump the blocked-list generation");
        var clear = t.IndexOf("public async Task<int> ClearBadAsync()", StringComparison.Ordinal);
        Expect(clear > 0 && t.IndexOf("pair.ReapplyCachedDataByUser();", clear, StringComparison.Ordinal) > clear, "A3: clearing reapplies the pairs that skipped files");
    }
}

// 415 A5: migration predicate
{
    Expect(CrashQuarantineRule.IsLegacySingleCrashBlock("crash quarantine: the game closed while this file was being applied"), "A5: a pre-415 single-crash block is migrated");
    Expect(!CrashQuarantineRule.IsLegacySingleCrashBlock(CrashQuarantineRule.LegacyBodySecondCrashReason), "A5: a pre-415 second-crash block stays blocked");
    Expect(!CrashQuarantineRule.IsLegacySingleCrashBlock(CrashQuarantineRule.SecondCrashReason) && !CrashQuarantineRule.IsLegacySingleCrashBlock("[MDL001]: bad (Crash)")
        && !CrashQuarantineRule.IsLegacySingleCrashBlock(null), "A5: 415 blocks and validation blocks are not migrated");
    Expect(CrashQuarantineRule.IsSuspect(CrashQuarantineRule.MigratedSuspectReason), "A5: a migrated row is a suspect");
}

// 415 A2: crash log blame
{
    const string foreignLog = """
        CLR error occurred
        System Time: 2026-01-01 00:00:00 +00:00
        Additional Information {
        Exception Info: System.AccessViolationException: Attempted to read or write protected memory.
        Stack:
           at System.Runtime.CompilerServices.Unsafe.Read(Void*)
           at PoseTool.Game.Posing.Skeletons.Bone.get_IsHidden()
           at PoseTool.Game.Posing.TimelineDriver.ApplyTimelinePose()
           at Dalamud.Game.Framework.RunFrameworkTick()
        }
        Call Stack {
          [0] ffxiv_dx11.exe+12345
          [1] PoseTool.Game.Posing.Skeletons.Bone.get_IsHidden()
        }
        """;
    var r = CrashBlame.Classify(foreignLog);
    Expect(r.Foreign && r.Culprit == "PoseTool", "A2: a crash in another plugin's managed frames is foreign");
    var ours = foreignLog.Replace("   at Dalamud.Game.Framework.RunFrameworkTick()", "   at MareSynchronos.PlayerData.Handlers.GameObjectHandler.Update()\n   at Dalamud.Game.Framework.RunFrameworkTick()");
    Expect(!CrashBlame.Classify(ours).Foreign, "A2: any PSync frame keeps the quarantine");
    Expect(!CrashBlame.Classify("Stack:\n   at Penumbra.Interop.Hooks.ResourceLoading.Load()\n   at SomePlugin.X.Y()\n").Foreign, "A2: Penumbra model loading keeps the quarantine");
    Expect(!CrashBlame.Classify("Stack:\n   at MareSempiterne.Foo.Bar()\n").Foreign, "A2: MareSempiterne frames keep the quarantine");
    Expect(!CrashBlame.Classify("CLR error\nCall Stack {\n  [0] ffxiv_dx11.exe+12345\n  [1] ntdll.dll+99\n  [2] 0x7FF612340000\n}\n").Foreign, "A2: a native-only crash keeps the quarantine");
    Expect(!CrashBlame.Classify("Stack:\n   at System.Threading.Thread.Run()\n   at Dalamud.Game.Framework.RunFrameworkTick()\n").Foreign, "A2: runtime-only frames keep the quarantine");
    Expect(!CrashBlame.Classify(null).Foreign && !CrashBlame.Classify("").Foreign, "A2: no crash log keeps the quarantine");
    Expect(CrashBlame.Classify("Call Stack {\n  [0] ffxiv_dx11.exe+1\n  [1] OtherTool.Hooks.Draw()\n}\n") is { Foreign: true, Culprit: "OtherTool" }, "A2: the Call Stack block is used when there is no Stack section");
    var markerUtc = new DateTime(2026, 1, 1, 14, 0, 0, DateTimeKind.Utc);
    var logs = new List<(string, DateTime)>
    {
        (@"C:\Users\someone\AppData\Roaming\XIVLauncher\dalamud_appcrash_old.log", markerUtc.AddHours(-20)),
        (@"C:\Users\someone\AppData\Roaming\XIVLauncher\dalamud_appcrash_b.log", markerUtc.AddMinutes(6)),
        (@"C:\Users\someone\AppData\Roaming\XIVLauncher\dalamud_appcrash_a.log", markerUtc.AddSeconds(3)),
        (@"C:\Users\someone\AppData\Roaming\XIVLauncher\dalamud.log", markerUtc.AddSeconds(1)),
    };
    Expect(CrashBlame.PickCrashLog(logs, markerUtc, markerUtc.AddMinutes(10))?.EndsWith("dalamud_appcrash_a.log", StringComparison.Ordinal) == true,
        "A2: the first crash log after the apply is used");
    Expect(CrashBlame.PickCrashLog(logs.Take(1), markerUtc, markerUtc.AddMinutes(10)) == null, "A2: an older crash log is not used");
}

// 415 A3: auto-fix resets after an unblock or clear
{
    long seen = BlockedListGeneration.Current;
    Expect(!BlockedListGeneration.TakeChanged(ref seen), "A3: no change, no reset");
    BlockedListGeneration.Bump();
    Expect(BlockedListGeneration.TakeChanged(ref seen) && !BlockedListGeneration.TakeChanged(ref seen), "A3: an unblock resets once");
    var heal = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.AutoHeal.cs");
    Expect(heal != null, "A3 source found");
    if (heal != null)
    {
        var t = File.ReadAllText(heal);
        var m = t.IndexOf("private void PSyncResetAutoHealIfUnblocked()", StringComparison.Ordinal);
        var body = m > 0 ? t.Substring(m, Math.Min(900, t.Length - m)) : string.Empty;
        Expect(body.Contains("_psyncHealTries = 0;") && body.Contains("_psyncHealStuckDetail = null;"), "A3: the reset clears the tries and the stuck state");
        var sched = t.IndexOf("private void PSyncScheduleAutoHeal(", StringComparison.Ordinal);
        var call = t.IndexOf("PSyncResetAutoHealIfUnblocked(); // 1.15.6.415", StringComparison.Ordinal);
        Expect(sched > 0 && call > sched, "A3: each finished apply checks for an unblock before scheduling the auto-fix");
    }
}

// 415 A4: rate-limited notice when blocked files are skipped
{
    var lim = new BlockedNoticeLimiter(TimeSpan.FromMinutes(30));
    var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    Expect(lim.ShouldNotify("UID1", 3, now), "A4: the first skip is reported");
    Expect(!lim.ShouldNotify("UID1", 3, now.AddMinutes(5)), "A4: not again within 30 minutes");
    Expect(lim.ShouldNotify("UID2", 1, now.AddMinutes(5)), "A4: per pair");
    Expect(lim.ShouldNotify("UID1", 3, now.AddMinutes(31)), "A4: again after 30 minutes");
    Expect(!lim.ShouldNotify("UID3", 0, now), "A4: nothing skipped, no notice");
    lim.Reset();
    Expect(lim.ShouldNotify("UID1", 2, now.AddMinutes(32)), "A4: an unblock lets the next skip be reported");
    Expect(BlockedNoticeLimiter.Text("Someone", 12).Contains("Settings > VierAI > Pairs & Files > Blocked files") && BlockedNoticeLimiter.Text("Someone", 12).Contains("12 blocked"),
        "A4: the notice points at the blocked-files list");
    var handler = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs");
    if (handler != null)
    {
        var t = File.ReadAllText(handler);
        var loopEnd = t.IndexOf("if (_configService.Current.EnableValidationChecks) PSyncNotifySkippedBlocked();", StringComparison.Ordinal);
        var validate = t.IndexOf("private async Task ValidateCharacterModFilesAsync(", StringComparison.Ordinal);
        Expect(validate > 0 && loopEnd > validate, "A4: the notice is sent once after validation, not per file");
    }
}

// 415 B: 414 audit notes
{
    Expect(!SoundOnlyRefreshRule.ShouldArmWatchdog(true, true, 1, false, hasSoundHandler: false) && SoundOnlyRefreshRule.ShouldArmWatchdog(true, true, 1, false, hasSoundHandler: true),
        "L-1: the watchdog arms only with a sound handler");
    Expect(!SoundOnlyRefreshRule.ShouldArmWatchdog(true, true, 1, true, hasSoundHandler: true), "L-1: still not for a muted pair");
    var v = new SoundOnlyVerifier();
    var expected = new Dictionary<string, string> { ["sound/bpmloop.scd"] = "EEEE5555" };
    using (var cts = new CancellationTokenSource())
    {
        cts.Cancel();
        var t = v.Arm(909, expected);
        var res = v.WaitAsync(t, 5000, cts.Token).GetAwaiter().GetResult();
        Expect(res == SoundOnlyVerifyResult.Superseded && !SoundOnlyRefreshRule.ShouldRedraw(res, false) && !v.HasArmed, "info: a cancelled wait is superseded, never a timeout redraw");
    }
    using (var cts = new CancellationTokenSource())
    {
        var t = v.Arm(910, expected);
        var task = v.WaitAsync(t, 5000, cts.Token);
        cts.CancelAfter(30);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var res = task.GetAwaiter().GetResult();
        Expect(res == SoundOnlyVerifyResult.Superseded && sw.ElapsedMilliseconds < 2000, "info: cancelling during the wait ends it as superseded");
    }
    {
        var t = v.Arm(911, expected);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var task = v.WaitAsync(t, 5000);
        v.Observe(911, "sound/bpmloop.scd", @"D:\cache\eeee5555.scd");
        Expect(task.GetAwaiter().GetResult() == SoundOnlyVerifyResult.Ok && sw.ElapsedMilliseconds < 2000, "info: an early match ends the wait right away");
    }
    var handler = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs");
    var fork = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Fork.cs");
    Expect(handler != null && fork != null, "415 B sources found");
    if (handler != null)
    {
        var t = File.ReadAllText(handler);
        var disp = t.IndexOf("protected override void Dispose(bool disposing)", StringComparison.Ordinal);
        var sup = t.IndexOf("SoundOnlyVerifier.Shared.Supersede(Pair.ContendId); // 415 (L-2)", StringComparison.Ordinal);
        var flag = t.IndexOf("_psyncDisposed = true;", StringComparison.Ordinal);
        Expect(disp > 0 && sup > disp && flag > disp, "L-2: dispose supersedes the sound-only wait and marks the handler disposed");
    }
    if (fork != null)
    {
        var t = File.ReadAllText(fork);
        Expect(t.Contains("PairSoundRouter.HasHandler(contentId)") && t.Contains("soundsMuted, hasSoundHandler)"), "L-1: the arm site checks the sound handler");
        var verify = t.IndexOf("private async Task PSyncSoundOnlyVerifyAsync(", StringComparison.Ordinal);
        var check = t.IndexOf("if (_psyncDisposed || !Pair.HasCachedData) return;", verify < 0 ? 0 : verify, StringComparison.Ordinal);
        var reapply = t.IndexOf("Pair.ReapplyCachedData(forced: true);", verify < 0 ? 0 : verify, StringComparison.Ordinal);
        Expect(verify > 0 && check > verify && reapply > check, "L-2: the disposed (and cached-data) check comes right before the reapply");
        // info: skippedForPose wiring and the debounce bypass
        Expect(t.Contains("var skippedForPose = poseSkipped;") && t.Contains("PSyncSoundOnlyVerifyAsync(applicationId, verifyTicket, skippedForPose, modeBefore)"),
            "info: the pose-skipped flag captured after the restart is what the watchdog gets");
        var poseOr = t.IndexOf("poseSkipped |= playSkipped;", StringComparison.Ordinal);
        var capture = t.IndexOf("var skippedForPose = poseSkipped;", StringComparison.Ordinal);
        Expect(poseOr > 0 && capture > poseOr, "info: both pose guards are counted before the capture");
        var bypass = t.IndexOf("Interlocked.Exchange(ref _forkBypassDebounceOnce, 1);", verify < 0 ? 0 : verify, StringComparison.Ordinal);
        Expect(bypass > verify && reapply > bypass && t.IndexOf("Interlocked.Exchange(ref _psyncReapplyRedrawOnce, 1);", bypass, StringComparison.Ordinal) < reapply,
            "info: the watchdog redraw bypasses the debounce and asks for a reapply-scoped redraw before reapplying");
        Expect(t.Contains("if (Interlocked.Exchange(ref _forkBypassDebounceOnce, 0) == 1) return false;"), "info: the debounce bypass is taken once");
    }
}


// ---- 1.15.6.416 ----

static byte[] MakeTestTex(int width, int height, int mipCount, uint format = 0x3420)
{
    var sizes = new long[mipCount];
    long payload = 0;
    for (var i = 0; i < mipCount; i++)
    {
        sizes[i] = TexMipTrimmer.MipSize(format, Math.Max(1, width >> i), Math.Max(1, height >> i));
        if (sizes[i] < 0) throw new InvalidOperationException("unsupported test format");
        payload += sizes[i];
    }
    var data = new byte[TexMipTrimmer.HeaderSize + (int)payload];
    BitConverter.TryWriteBytes(data.AsSpan(0), 0x800000u);
    BitConverter.TryWriteBytes(data.AsSpan(4), format);
    BitConverter.TryWriteBytes(data.AsSpan(8), (ushort)width);
    BitConverter.TryWriteBytes(data.AsSpan(10), (ushort)height);
    BitConverter.TryWriteBytes(data.AsSpan(12), (ushort)1);
    data[14] = (byte)mipCount;
    data[15] = 1;
    long off = TexMipTrimmer.HeaderSize;
    for (var i = 0; i < 13; i++)
    {
        uint v = 0;
        if (i < mipCount)
        {
            v = (uint)off;
            off += sizes[i];
        }
        BitConverter.TryWriteBytes(data.AsSpan(28 + i * 4), v);
    }
    return data;
}

// 416: clamp-above-4K rule, sizes, cache keys, config default, wiring, own files left alone
{
    Expect(TextureCapTiers.Clamp4KPx == 4096, "the 4K clamp is 4096 px");
    Expect(!TextureCapTiers.Sizes.Contains(TextureCapTiers.Clamp4KPx), "the 4K clamp uses a cap distinct from the 256/512/1024/2048 tiers, so cache files cannot collide");
    Expect(TextureCapTiers.ApplyClamp4K(0, false) == 0 && TextureCapTiers.ApplyClamp4K(1024, false) == 1024, "clamp off leaves the tier cap alone");
    Expect(TextureCapTiers.ApplyClamp4K(0, true) == 4096, "clamp on with no tier still caps at 4K");
    Expect(TextureCapTiers.ApplyClamp4K(1024, true) == 1024 && TextureCapTiers.ApplyClamp4K(2048, true) == 2048, "a tighter tier still wins");
    Expect(TextureCapTiers.ApplyClamp4K(0, true) == TextureCapTiers.Clamp4KPx, "no-tier clamp uses Clamp4KPx (the cache key cap)");

    Expect(TextureCapTiers.NeedsReduction(8192, 8192, 4096) && TextureCapTiers.ReducedSize(8192, 8192, 4096) == (4096, 4096), "8192x8192 reduces to 4096x4096");
    Expect(TextureCapTiers.NeedsReduction(8192, 4096, 4096) && TextureCapTiers.ReducedSize(8192, 4096, 4096) == (4096, 2048), "8192x4096 keeps aspect ratio (4096x2048)");
    Expect(!TextureCapTiers.NeedsReduction(4096, 4096, 4096) && TextureCapTiers.ReducedSize(4096, 4096, 4096) == (4096, 4096), "4096x4096 is left alone");
    Expect(TextureCapTiers.NeedsReduction(5000, 3000, 4096) && TextureCapTiers.ReducedSize(5000, 3000, 4096) == (2500, 1500), "non-power-of-two 5000x3000 drops one mip to 2500x1500");
    Expect(TextureCapTiers.NeedsReduction(4097, 64, 4096) && TextureCapTiers.ReducedSize(4097, 64, 4096) == (2048, 32), "either dimension over 4096 is reduced");
    Expect(!TextureCapTiers.NeedsReduction(4096, 1, 4096), "a 4K-wide strip is left alone");

    var dir = Path.Combine(Path.GetTempPath(), "psync-clamp4k-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        bool Trim(string name, int w, int h, int mips, out int nw, out int nh, out string reason, out bool ok)
        {
            var src = Path.Combine(dir, name + ".tex");
            var dst = Path.Combine(dir, name + "-out.tex");
            File.WriteAllBytes(src, MakeTestTex(w, h, mips));
            ok = TexMipTrimmer.TryTrim(src, TextureCapTiers.Clamp4KPx, dst, out _, out nw, out nh, out reason);
            return ok;
        }

        Expect(Trim("sq8k", 8192, 8192, 2, out var w1, out var h1, out _, out var ok1) && ok1 && w1 == 4096 && h1 == 4096, "TryTrim 8192x8192 -> 4096x4096");
        Expect(Trim("rect8k", 8192, 4096, 2, out var w2, out var h2, out _, out var ok2) && ok2 && w2 == 4096 && h2 == 2048, "TryTrim 8192x4096 -> 4096x2048");
        Expect(!Trim("eq4k", 4096, 4096, 1, out _, out _, out var r3, out var ok3) && !ok3 && r3 == "already within cap", "TryTrim 4096x4096 is unchanged");
        Expect(Trim("npot", 5000, 3000, 2, out var w4, out var h4, out _, out var ok4) && ok4 && w4 == 2500 && h4 == 1500, "TryTrim 5000x3000 -> 2500x1500 (same mip path as the tiers)");
    }
    finally
    {
        foreach (var f in Directory.GetFiles(dir)) Console.WriteLine("removed test file " + Path.GetFileName(f));
        Directory.Delete(dir, true);
        Console.WriteLine("removed test directory " + Path.GetFileName(dir));
    }

    var cfg = FindSource("PlayerSync", "Services", "VierAIConfig.cs");
    var ui = FindSource("PlayerSync", "UI", "SettingsUi.TextureCap.cs");
    var service = FindSource("PlayerSync", "Services", "TextureCap", "TextureCapService.cs");
    var classifier = FindSource("PlayerSync", "Services", "TextureCap", "TextureSizeClassifier.cs");
    var cache = FindSource("PlayerSync", "Services", "TextureCap", "DownscaledTextureCache.cs");
    var handler = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs");
    Expect(cfg != null && ui != null && service != null && classifier != null && cache != null && handler != null, "416 sources found");
    if (cfg != null)
    {
        var t = File.ReadAllText(cfg);
        Expect(t.Contains("public bool TextureCapClamp4K { get; set; } = true;"), "config default is on (8K pair textures waste VRAM; own files are never touched; it can be turned off)");
        Expect(t.Contains("Try(nameof(VierAIConfig.TextureCapClamp4K), el => target.TextureCapClamp4K = el.GetBoolean());"), "save/reload reads the new field (RoundTripSelfCheck covers the bool)");
        var tryFn = t.IndexOf("void Try(string name, Action<JsonElement> apply)", StringComparison.Ordinal);
        Expect(tryFn > 0 && t.IndexOf("if (!root.TryGetProperty(name, out var el)) return;", tryFn, StringComparison.Ordinal) > tryFn,
            "a 415 config with no field keeps the default (on) on first load of 416");
    }
    if (ui != null)
    {
        var t = File.ReadAllText(ui);
        // 1.15.6.421: the label is "Clamp max texture size to" + a 1k/2k/4k dropdown (see the 421 block)
        Expect(t.Contains("ImGui.Checkbox(\"Clamp max texture size to##texcapClamp\", ref clampOn)"), "the settings checkbox uses the agreed label (421)");
        Expect(t.Contains("_uiShared.DrawHelpText(\"Other players' textures larger than this size (1k = 1024, 2k = 2048, 4k = 4096 px) on either side are downscaled to it to save VRAM"), "an (i) help icon next to the clamp explains it (same DrawHelpText as the other settings)");
        var enable = t.IndexOf("ImGui.Checkbox(\"Enable texture size cap\"", StringComparison.Ordinal);
        var clamp = t.IndexOf("ImGui.Checkbox(\"Clamp max texture size to##texcapClamp\"", StringComparison.Ordinal);
        var help = t.IndexOf("_uiShared.DrawHelpText(\"Other players' textures larger than this size", StringComparison.Ordinal);
        var disabled = t.IndexOf("using (ImRaii.Disabled(!cfg.TextureCapEnabled))", StringComparison.Ordinal);
        Expect(enable > 0 && clamp > enable && help > clamp && disabled > help, "the 4K checkbox and its help icon are not greyed out when the size cap is off");
        Expect(t.Contains("ImGui.Combo(\"##texcapEyeFloor\", ref eye, CapLabels, CapLabels.Length)")
            && t.Contains("ImGui.TextUnformatted(\"max for eye textures\")")
            && t.Contains("_uiShared.DrawHelpText(\"Other players' eye textures larger than this size on their longest side are reduced to it")
            && !t.Contains("Minimum size for eye textures")
            && t.Contains("private static readonly int[] CapSizes = [256, 512, 1024, 2048];"),
            "eye control is a px dropdown (256px...) plus 'max for eye textures' with an (i) that describes a real maximum");
    }
    if (service != null)
    {
        var t = File.ReadAllText(service);
        Expect(t.Contains("private static bool IsActive => Cfg.TextureCapEnabled || Cfg.TextureCapClamp4K;"), "the 4K clamp runs even when the size cap is off");
        Expect(t.Contains("if (!IsActive || IsExempt(user))") && t.Contains("if (!IsActive) return size;") && t.Contains("if (!IsActive) continue;"),
            "apply, VRAM estimate and the worker all honour the clamp when the tiers are off");
    }
    if (classifier != null)
    {
        var t = File.ReadAllText(classifier);
        Expect(t.Contains("TextureCapTiers.ApplyClamp(cap, clampOn, clampPx)"), "classification uses the tested combine rule (tiers win when lower; 421 clamp size)");
        Expect(t.Contains("var cap = cfg.TextureCapEnabled ? CapFor(largest, cfg) : 0;"), "tiers are not applied when the size cap is off");
        Expect(t.Contains("TextureCapTiers.ClampReason(clampPx), Clamp: true, Part: part)") && t.Contains("if (clampOn)"), "unattached received textures are still clamped; protected maps are not");
    }
    if (cache != null)
    {
        var t = File.ReadAllText(cache);
        Expect(t.Contains("eye ? $\"{hash.ToUpperInvariant()}_eye{cap}\"") && t.Contains(": $\"{hash.ToUpperInvariant()}_{cap}\";")
            && t.Contains("public static string Key(string hash, int cap, bool eye = false, bool clamp = false)"),
            "cache keys include the cap, and eye-capped copies use HASH_eyeN so they cannot collide with a tier copy at the same px");
    }
    if (handler != null)
    {
        var t = File.ReadAllText(handler);
        var calls = System.Text.RegularExpressions.Regex.Matches(t, @"TextureCapService\.Instance\?\.ApplyCaps\(");
        Expect(calls.Count == 1 && t.Contains("ApplyCaps(Pair.UserData, moddedPathsData, dataApplication.UpdateModdedPaths)"),
            "the cap and the 4K clamp only run on a pair's received files, never the local player's own files");
    }
}


// ---- 1.15.6.417 ----

// 417: About tab is last on the VierAI settings page, exact approved copy, not on the main About page
{
    var vierai = FindSource("PlayerSync", "UI", "SettingsUi.VierAI.cs");
    var about = FindSource("PlayerSync", "UI", "SettingsUi.VierAIAbout.cs");
    var mainAbout = FindSource("PlayerSync", "UI", "SettingsUi.About.cs");
    Expect(vierai != null && about != null && mainAbout != null, "417 About sources found");
    if (vierai != null)
    {
        var t = File.ReadAllText(vierai);
        var enumAbout = t.IndexOf("About,", t.IndexOf("private enum VierAITabs", StringComparison.Ordinal), StringComparison.Ordinal);
        var enumDiag = t.IndexOf("Diagnostics,", t.IndexOf("private enum VierAITabs", StringComparison.Ordinal), StringComparison.Ordinal);
        Expect(enumDiag > 0 && enumAbout > enumDiag, "VierAITabs.About is the last tab value");
        var listAbout = t.IndexOf("new(VierAITabs.About, \"About\", DrawVierAIAbout)", StringComparison.Ordinal);
        var listDiag = t.IndexOf("new(VierAITabs.Diagnostics, \"Diagnostics\", DrawVierAIDiagnostics)", StringComparison.Ordinal);
        Expect(listDiag > 0 && listAbout > listDiag && t.IndexOf("new(VierAITabs.", listAbout + 1, StringComparison.Ordinal) < 0,
            "VierAITabsList ends with the About tab");
    }
    if (about != null)
    {
        var t = File.ReadAllText(about);
        Expect(t.Contains("_uiShared.BigText($\"VierAI-fied PlayerSync {_uiShared.Version}\")"), "title uses this build's version");
        Expect(t.Contains("UiSharedService.TextWrapped($\"Based on official PlayerSync {PlayerSyncUpstreamVersion}.\")"), "upstream line uses the official version");
        Expect(t.Contains("This page lists what this VierAI build adds or changes compared with official PlayerSync, including things that run behind the scenes and have no setting of their own."), "intro text is the approved wording");
        var sections = new[] { "Syncing and downloads", "Visuals and redraws", "Sound", "Crash safety", "Uploads and stats", "Performance and crash fixes", "Other" };
        var last = 0;
        var sectionOk = true;
        foreach (var heading in sections)
        {
            var i = t.IndexOf("DrawVierAIAboutSection(\"" + heading + "\"", last, StringComparison.Ordinal);
            if (i < 0) sectionOk = false;
            last = i;
        }
        Expect(sectionOk && sections.Length == 7, "the seven approved section headings appear in order");
        Expect(t.Contains("ImGuiHelpers.ScaledDummy") && t.Contains("_uiShared.BigText(heading)") && t.Contains("UiSharedService.TextWrapped(\"• \" + line)"),
            "the tab uses BigText, TextWrapped and ScaledDummy like the other VierAI tabs");
        Expect(!t.Contains("PSYNC_INTERNAL") && !t.Contains("RedrawDiag") && !t.Contains("PoseDiag") && !t.Contains("Dump all sync info"),
            "the About tab has no internal-only items");
        var lines = new[]
        {
            "Downloads are ordered by priority: listed players, in-game friends, party and alliance, direct pairs, then everyone else, with nearer people first within a tier.",
            "A player the game is not drawing waits for their files, unless they are listed, a friend, or in your party or alliance.",
            "An apply is held until that player's files have finished downloading, and a redraw waits if a download for them is still running.",
            "Cached files that are empty, truncated, or no longer match their hash are removed and fetched again.",
            "Only game mod file types are accepted; files that look like programs or archives are refused, and hashes and paths are checked so files stay in the cache folder.",
            "On Mac and Linux, downloads are limited and spaced out so a burst is less likely to crash the game.",
            "Missing files are not retried automatically; use Force re-download for one player.",
            "A friend's data is applied across several frames instead of all at once, so the game stays smoother.",
            "After a redraw, Customize+ and Heels are applied again once the skeleton is ready, so people are less likely to load half-finished.",
            "A queued redraw is tied to that character, so it is never sent to someone else who appears in the same slot.",
            "Friends who are sitting, lying down, or holding a pose keep that pose when a redraw or reapply would have restarted their emote sound.",
            "When only sound files change, the character can be updated without a full redraw (see Noises); the dance is reloaded so a DJ's next track can start, and if it does not, that player is redrawn once.",
            "Texture Cap can shrink oversized textures on small models, can clamp textures to a chosen maximum (1k, 2k or 4k), and can cap other players' eye textures at a chosen maximum size.", // 1.15.6.421 wording
            "The Memory budget can order people within each priority tier nearest first or cheapest first (lowest VRAM), avoids flicker by favoring people who are already shown, and applies its settings only when you press Apply.",
            "The Noises list and window show people who are actually playing a sound or recently did, including sounds started by their animations or effects, and mute applies to those too.",
            "Unmuting or Reapply Last Data restarts a looping emote so their music comes back, without resetting a sitting friend's pose.",
            "Files that fail the crash checks are skipped and remembered; you can review or clear them under Pairs & Files.",
            "A crash only blocks a file if the same file is loading in a second crash; a crash caused by another plugin is ignored, and older single-crash blocks are lifted automatically.",
            "Missing body parts can be repaired automatically after a load (see Pairs & Files).",
            "Upload totals count the compressed bytes actually sent; files the server already had are shown separately on the usage page.",
            "Many smaller performance and crash fixes, including smoother work in busy areas, retries that back off instead of looping, safer file reads on Mac and Linux, and checks that models and animations are valid before they are applied.",
            "Fork settings are saved in their own file, so they are kept if you switch between this build and official PlayerSync.",
        };
        Expect(lines.Length == 22 && lines.All(t.Contains), "all 21 approved body lines plus the 418 Memory budget line are on the tab");
    }
    if (mainAbout != null)
    {
        var t = File.ReadAllText(mainAbout);
        Expect(!t.Contains("This page lists what this VierAI build adds or changes") && !t.Contains("DrawVierAIAbout"),
            "the main Settings > About page is unchanged");
    }
}

// 417 (415 audit M-1, I-2): classify only the crashing thread; require "   at" after Stack:; read (Managed.Name)
{
    const string nativeCrashOtherThread = """
        CLR error occurred
        Additional Information {
        Exception Info: System.AccessViolationException: boom
         at Evil.Injected.Run()
        Stack:
           at System.Runtime.CompilerServices.Unsafe.Read(Void*)
        }
        Call Stack {
          [0] ffxiv_dx11.exe+12345
          [1] ntdll.dll+99
        }
        ======= All threads follow (except crashing thread) =======
        Call Stack {
          [0] ffxiv_dx11.exe+1
          [1] Brio.Core.Worker.Loop()
        }
        """;
    Expect(!CrashBlame.Classify(nativeCrashOtherThread).Foreign, "M-1: a native crash plus another plugin on a different thread is not foreign");
    const string parenForeign = """
        Call Stack {
          [0] ffxiv_dx11.exe+12345
          [1] PoseTool.dll+99 (PoseTool.Game.Posing.Skeletons.Bone.get_IsHidden)
        }
        ======= All threads follow (except crashing thread) =======
        Call Stack {
          [0] MareSynchronos.PlayerData.Handlers.GameObjectHandler.Update()
        }
        """;
    var r = CrashBlame.Classify(parenForeign);
    Expect(r.Foreign && r.Culprit == "PoseTool", "M-1: a (Managed.Name) frame on the crashing thread is used, and a PSync frame only on another thread is ignored");
    Expect(!CrashBlame.Classify("Exception Info: boom\n at Evil.Thing.Run()\nStack:\n   at System.Threading.Thread.Run()\n").Foreign,
        "I-2: a one-space 'at' in exception text is not a frame");

    var markerUtc = new DateTime(2026, 1, 1, 14, 0, 0, DateTimeKind.Utc);
    var now = markerUtc.AddMinutes(10);
    var slack = new List<(string, DateTime)>
    {
        (@"C:\Users\someone\AppData\Roaming\XIVLauncher\dalamud_appcrash_slack.log", markerUtc.AddSeconds(-5)),
        (@"C:\Users\someone\AppData\Roaming\XIVLauncher\dalamud_appcrash_late.log", markerUtc.AddSeconds(30)),
    };
    Expect(CrashBlame.PickCrashLog(slack, markerUtc, now)?.EndsWith("dalamud_appcrash_slack.log", StringComparison.Ordinal) == true,
        "I-1: a crash log within 10 s before the apply is still used");
    Expect(CrashBlame.PickCrashLog([( @"C:\Users\someone\AppData\Roaming\XIVLauncher\dalamud_appcrash_old.log", markerUtc.AddSeconds(-11) )], markerUtc, now) == null,
        "I-1: a crash log more than 10 s before the apply is not used");
    Expect(CrashBlame.PickCrashLog([( @"C:\Users\someone\AppData\Roaming\XIVLauncher\dalamud_appcrash_future.log", now.AddMinutes(2) )], markerUtc, now) == null,
        "I-1: a crash log more than a minute in the future is not used");

    var store = FindSource("PlayerSync", "FileCache", "PSyncFileSafetyStore.cs");
    Expect(store != null, "417 store source found");
    if (store != null)
    {
        var t = File.ReadAllText(store);
        Expect(t.Contains("return new CrashBlameResult(false, string.Empty, \"crash log folder not found\")")
            && t.Contains("return new CrashBlameResult(false, string.Empty, \"crash log unreadable\")"),
            "I-1: a missing or unreadable crash log keeps the quarantine (Foreign=false)");
        Expect(t.Contains("had files loading when the game last closed, but the crash was in")
            && t.Contains("so their files were not blocked.")
            && t.Contains("_foreignCulprit")
            && t.Contains("pending.Add((marker.Uid, 0))")
            && t.Contains("_foreignCulprit = string.IsNullOrEmpty(blame.Culprit) ? \"another plugin\" : blame.Culprit"),
            "417 I-1 / L-1: a foreign crash records pending with count 0, stores the culprit, and does not write suspects or blocks");
        Expect(t.Contains("return new CrashBlameResult(false, string.Empty, \"crash log folder not found\")")
            && t.IndexOf("Foreign=true", StringComparison.Ordinal) < 0,
            "417 I-1: a missing crash log is not treated as foreign");
    }
    var targets = FindSource("Directory.Build.targets");
    Expect(targets != null, "417 targets found");
    if (targets != null)
    {
        var t = File.ReadAllText(targets);
        Expect(t.Contains("AND Exists('$(MSBuildThisFileDirectory)AUDIT.md')")
            && t.Contains("checker not in this tree; this is the public squash")
            && t.Contains("Exists('$(_PSyncCheckScript)')")
            && t.Contains("Exists('$(_PSyncLeakTest)') AND"),
            "417 L-2: if the checker is missing, a public squash still skips with a message instead of failing the build");
    }
    // 1.15.6.420 (419 audit M-1): the leak-check pair holds the private word list, so it stays out of the public squash.
    // This test must also pass inside the exported public tree (it only reads .gitattributes, which ships).
    var gaPath = FindSource(".gitattributes");
    Expect(gaPath != null, "420: .gitattributes found");
    if (gaPath != null)
    {
        var ga = File.ReadAllText(gaPath);
        Expect(ga.Contains("/build/check-public-artifacts.py export-ignore") && ga.Contains("/build/test-check-public-artifacts.py export-ignore")
            && ga.Contains("/build/test-public-squash-build.sh export-ignore") && ga.Contains("/AUDIT.md export-ignore") && ga.Contains("/TODO.md export-ignore"),
            "420 M-1: the leak-check pair, the squash-build test, AUDIT.md and TODO.md are export-ignored (kept out of the public squash)");
    }
}

// 418: Memory budget sort mode (nearest first / cheapest first inside a priority tier)
{
    const long MB = 1024L * 1024;
    PSyncBudgetOrder.Candidate C(string uid, int tier, float dist, long costMb, bool rendered = false) =>
        new(uid, tier, dist, costMb < 0 ? -1 : costMb * MB, rendered);
    string Names(List<PSyncBudgetOrder.Candidate> l, int mode) => string.Join(",", PSyncBudgetOrder.Order(l, c => c, mode).Select(c => c.Uid));

    // mode values and clamping
    Expect(PSyncBudgetOrder.NearestFirst == 0 && PSyncBudgetOrder.CheapestFirst == 1, "418: nearest first is 0 (default), cheapest first is 1");
    Expect(PSyncBudgetOrder.ClampMode(-3) == 0 && PSyncBudgetOrder.ClampMode(0) == 0 && PSyncBudgetOrder.ClampMode(1) == 1 && PSyncBudgetOrder.ClampMode(7) == 0,
        "418: a bad saved mode falls back to nearest first");

    // nearest first = the pre-418 ordering: tier, then distance, stable for ties
    var list = new List<PSyncBudgetOrder.Candidate>
    {
        C("far4", 4, 50, 10), C("near4", 4, 5, 900), C("friend", 1, 80, 500), C("listed", 0, 99, 700), C("direct", 3, 10, 5),
        C("tieA", 4, 20, 1), C("tieB", 4, 20, 999),
    };
    Expect(Names(list, 0) == "listed,friend,direct,near4,tieA,tieB,far4", "418: nearest first orders by tier then distance, ties keep input order");
    Expect(Names(list, 0) == string.Join(",", list.OrderBy(c => c.Tier).ThenBy(c => c.Distance).Select(c => c.Uid)), "418: nearest first is exactly the old OrderBy(tier).ThenBy(distance)");

    // cheapest first: tier precedence is absolute
    var tiers = new List<PSyncBudgetOrder.Candidate>
    {
        C("everyoneCheap", 4, 1, 1), C("directMid", 3, 90, 300), C("partyBig", 2, 95, 2000), C("friendHuge", 1, 99, 5000), C("listedHuge", 0, 99, 9000),
    };
    Expect(Names(tiers, 1) == "listedHuge,friendHuge,partyBig,directMid,everyoneCheap", "418: priority tiers always come before cost, even when a lower tier is far cheaper");

    // cheapest first inside a tier, ties by distance
    var within = new List<PSyncBudgetOrder.Candidate>
    {
        C("big", 4, 1, 400), C("small", 4, 80, 20), C("mid", 4, 40, 200), C("small2", 4, 30, 20), C("mid2", 4, 10, 200),
    };
    Expect(Names(within, 1) == "small2,small,mid2,mid,big", "418: inside a tier the lowest VRAM comes first and equal costs go to the nearer person");
    var tiePerm = within.AsEnumerable().Reverse().ToList();
    Expect(Names(tiePerm, 1) == Names(within, 1), "418: the cheapest-first order does not depend on the input order");
    var sameAll = new List<PSyncBudgetOrder.Candidate> { C("b", 4, 10, 100), C("a", 4, 10, 100) };
    Expect(Names(sameAll, 1) == "a,b", "418: equal cost and distance fall back to UID so the order is the same every pass");

    // tiny cost differences count as equal (cost groups), so the nearer person wins
    var noise = new List<PSyncBudgetOrder.Candidate> { C("far", 4, 50, 205), C("near", 4, 5, 207) };
    Expect(Names(noise, 1) == "near,far" && Names(new() { C("far", 4, 50, 207), C("near", 4, 5, 205) }, 1) == "near,far",
        "418: a couple of MB of estimate noise does not reorder people (same 16 MB cost group, nearer first)");
    Expect(PSyncBudgetOrder.CostGroup(0, false) == 0 && PSyncBudgetOrder.CostGroup(15 * MB, false) == 0 && PSyncBudgetOrder.CostGroup(16 * MB, false) == 1,
        "418: cost groups are 16 MB wide");

    // unknown costs: sort as the median known cost in the tier (or 0), never ahead of a higher tier
    var unknown = new List<PSyncBudgetOrder.Candidate>
    {
        C("u1", 4, 3, -1), C("known", 4, 90, 5000), C("u2", 4, 1, -1), C("directUnknown", 3, 50, -1), C("friendKnown", 1, 70, 800),
    };
    // 1.15.6.419 (418 audit L-1): unknowns sort as the median known cost in their tier (or 0 if none), not last.
    Expect(PSyncBudgetOrder.SortCost(-1, new long[] { 400 * MB, 400 * MB, 300 * MB }) == 400 * MB, "419: an unknown cost sorts as the median known cost in the tier");
    Expect(PSyncBudgetOrder.SortCost(-1, Array.Empty<long>()) == 0 && PSyncBudgetOrder.SortCost(100 * MB, new long[] { 1 }) == 100 * MB, "419: an unknown in an empty tier sorts as 0; a known cost is unchanged");
    Expect(Names(unknown, 1) == "friendKnown,directUnknown,u2,u1,known", "419: in cheapest first, unknowns sit with typical costs in their tier (by distance), never ahead of a higher tier");
    Expect(Names(unknown, 0) == "friendKnown,directUnknown,u2,u1,known", "418: nearest first ignores cost completely, unknown included");

    // stickiness: someone already shown keeps their place against a slightly cheaper newcomer
    var sticky = new List<PSyncBudgetOrder.Candidate> { C("newcomer", 4, 1, 90), C("shown", 4, 60, 100, rendered: true) };
    Expect(Names(sticky, 1) == "shown,newcomer", "418: a person already shown is not pushed out by a slightly cheaper newcomer");
    Expect(Names(new() { C("newcomer", 4, 1, 40), C("shown", 4, 60, 100, rendered: true) }, 1) == "newcomer,shown", "418: a clearly cheaper newcomer still goes first");
    var stickyTie = new List<PSyncBudgetOrder.Candidate> { C("near", 4, 1, 100), C("shown", 4, 60, 100, rendered: true) };
    Expect(Names(stickyTie, 1) == "shown,near", "418: with the same cost group the one already shown goes before the nearer one");
    Expect(PSyncBudgetOrder.CostGroup(100 * MB, true) == (long)(100 * 0.85) / 16 && PSyncBudgetOrder.CostGroup(100 * MB, true) <= PSyncBudgetOrder.CostGroup(100 * MB, false),
        "418: a shown person counts as 85% of their cost");

    // simulated cheapest-first fill (419 / 418 audit L-1: a later pair that still fits is not cut off)
    (List<string> Shown, List<string> Held) Fill(List<PSyncBudgetOrder.Candidate> cands, long capMb)
    {
        var order = PSyncBudgetOrder.Order(cands, c => c, 1);
        var shown = new List<string>(); var held = new List<string>(); long used = 0;
        foreach (var c in order)
        {
            var cost = Math.Max(0, c.CostBytes);
            if (c.Tier != 0 && used + cost > capMb * MB) held.Add(c.Uid);
            else { used += cost; shown.Add(c.Uid); }
        }
        return (shown, held);
    }
    var crowd = new List<PSyncBudgetOrder.Candidate> { C("a", 4, 10, 100, true), C("b", 4, 20, 150, true) };
    var roomy = Fill(new(crowd) { C("c", 4, 1, 40) }, 400);
    Expect(roomy.Held.Count == 0, "418: a cheaper person walking up drops nobody while the budget has room");
    var tight = Fill(new(crowd) { C("c", 4, 1, 40) }, 260);
    Expect(tight.Shown.SequenceEqual(new[] { "c", "a" }) && tight.Held.SequenceEqual(new[] { "b" }), "418: only when the budget is exceeded is the most expensive person held, not the one already shown that fits");
    var cheapestFits = Fill(new List<PSyncBudgetOrder.Candidate> { C("x1", 4, 5, 300), C("x2", 4, 6, 100), C("x3", 4, 7, 100), C("x4", 4, 8, 100) }, 320);
    Expect(cheapestFits.Shown.Count == 3 && cheapestFits.Held.SequenceEqual(new[] { "x1" }), "418: cheapest first fits the most people (3 small ones instead of 1 big one)");
    // 418 audit L-1: a nearest unknown is not starved by the greedy fill (auditor probe: 400+400+300 vs 1000 MB)
    var starve = new List<PSyncBudgetOrder.Candidate>
    {
        C("a", 4, 80, 400, true), C("b", 4, 70, 400, true), C("c", 4, 60, 300), C("unknownNear", 4, 1, -1),
    };
    var pass1 = Fill(starve, 1000);
    Expect(pass1.Shown.Contains("unknownNear") && pass1.Shown.Count >= 3, "419: in cheapest first the nearest unknown is shown so it can be measured (not held forever)");
    var pass2 = Fill(new List<PSyncBudgetOrder.Candidate>
    {
        C("a", 4, 80, 400, true), C("b", 4, 70, 400, true), C("c", 4, 60, 300), C("unknownNear", 4, 1, 200, true),
    }, 1000);
    Expect(pass2.Shown.Contains("unknownNear"), "419: once measured, the nearest unknown stays shown if they still fit");

    Expect(PSyncBudgetOrder.SortDistance(float.NaN) == float.MaxValue && PSyncBudgetOrder.SortDistance(float.PositiveInfinity) == float.MaxValue && PSyncBudgetOrder.SortDistance(5f) == 5f,
        "418 I-2: a missing or invalid distance sorts last, not first");
    var nanList = new List<PSyncBudgetOrder.Candidate> { C("nan", 4, float.NaN, 10), C("near", 4, 5, 10) };
    Expect(Names(nanList, 0) == "near,nan" && Names(nanList, 1) == "near,nan", "418 I-2: NaN distance is last in both sort modes");
    var nearestFits = PSyncBudgetOrder.Order(new List<PSyncBudgetOrder.Candidate> { C("x1", 4, 5, 300), C("x2", 4, 6, 100), C("x3", 4, 7, 100), C("x4", 4, 8, 100) }, c => c, 0).Select(c => c.Uid).First();
    Expect(nearestFits == "x1", "418: nearest first would have filled the budget with the nearest (big) one first");

    // Apply / Revert: the screen edits a pending copy
    {
        var live = new PSyncBudgetSettings();
        Expect(live.Equals(live.Clone()) && !ReferenceEquals(live, live.Clone()), "418: a clone equals the original but is a separate copy");
        var draft = live.Clone();
        Expect(PSyncBudgetSettings.Settle(live, draft) == null, "418: nothing changed means nothing pending (Apply stays disabled)");
        draft.ManualMiB = 8000;
        var pending = PSyncBudgetSettings.Settle(live, draft);
        Expect(pending != null && ReferenceEquals(pending, draft) && live.ManualMiB == 6144, "418: an edit becomes pending and the live settings are untouched");
        draft.ManualMiB = 6144;
        Expect(PSyncBudgetSettings.Settle(live, draft) == null, "418: editing back to the saved value clears the pending state");
        // every field counts as a change
        var each = new List<Action<PSyncBudgetSettings>>
        {
            d => d.Enabled = !d.Enabled, d => d.Mode = 1, d => d.ManualMiB += 1, d => d.CrowdedMiB += 1, d => d.CrowdedPlayers += 1,
            d => d.HeadroomPercent += 1, d => d.HeadroomMinMiB += 1, d => d.MarginPercent += 1, d => d.MinHoldSeconds += 1, d => d.SortMode = 1,
        };
        Expect(each.Count == 10 && each.All(change => { var d = live.Clone(); change(d); return PSyncBudgetSettings.Settle(live, d) != null; }),
            "418: changing any one of the ten Memory budget fields (including the on/off box and the sort mode) makes Apply available");
        var bad = new PSyncBudgetSettings { Mode = 9, ManualMiB = 1, CrowdedMiB = -5, CrowdedPlayers = 5000, HeadroomPercent = 99, HeadroomMinMiB = 99999, MarginPercent = -1, MinHoldSeconds = 1, SortMode = 5 }.Normalized();
        Expect(bad.Mode == 1 && bad.ManualMiB == 256 && bad.CrowdedMiB == 0 && bad.CrowdedPlayers == 1000 && bad.HeadroomPercent == 50 && bad.HeadroomMinMiB == 16384
            && bad.MarginPercent == 0 && bad.MinHoldSeconds == 10 && bad.SortMode == 0, "418: Apply clamps values to the same limits as the saved config");
    }

    // Auto / Manual option display (greyed fields show what the other mode would use; saved values are kept)
    {
        const long MB2 = 1024L * 1024;
        var m0 = PSyncBudgetDisplay.ManualCap(0, 6144, -1, "");
        Expect(!m0.Disabled && m0.ShownMiB == 6144 && m0.Note == "", "418: Manual selected: the manual cap is editable and shows the saved value");
        var mAuto = PSyncBudgetDisplay.ManualCap(1, 6144, 9000 * MB2 + 12345, "");
        Expect(mAuto.Disabled && mAuto.ShownMiB == 9000 && mAuto.Note.Contains("Auto is using"), "418: Auto selected and running: the manual cap is greyed and shows the cap Auto is using");
        var mUnavail = PSyncBudgetDisplay.ManualCap(1, 6144, -1, "Wine / macOS: unified or shared memory, Manual cap used");
        Expect(!mUnavail.Disabled && mUnavail.ShownMiB == 6144 && mUnavail.Note.Contains("manual cap is the one in use"), "418: Auto selected but unavailable: the manual cap stays editable because it is the one in use");
        var mPending = PSyncBudgetDisplay.ManualCap(1, 6144, -1, "");
        Expect(mPending.Disabled && mPending.ShownMiB == 6144 && mPending.Note.Contains("once Auto is applied"), "418: Auto picked but not applied yet: greyed, saved value shown, with a note that Auto's cap appears after Apply");
        var mZero = PSyncBudgetDisplay.ManualCap(1, 6144, 0, "");
        Expect(mZero.Disabled && mZero.ShownMiB == 0, "418: an Auto cap of 0 is shown as 0, not hidden");
        Expect(PSyncBudgetDisplay.ManualCap(7, 100, 5 * MB2, "").Disabled == false && PSyncBudgetDisplay.ManualCap(-1, 100, 5 * MB2, "").ShownMiB == 100, "418: an unknown mode value behaves like Manual");

        var a1 = PSyncBudgetDisplay.AutoOptions(1, 10, 512);
        Expect(!a1.Disabled && a1.ShownPercent == 10 && a1.ShownMinMiB == 512 && a1.Note == "", "418: Auto selected: the Auto options are editable");
        var a0 = PSyncBudgetDisplay.AutoOptions(0, 15, 768);
        Expect(a0.Disabled && a0.ShownPercent == 15 && a0.ShownMinMiB == 768 && a0.Note.Contains("max(15%") && a0.Note.Contains("768 MB") && a0.Note.Contains("saved Auto options are kept"),
            "418: Manual selected: the Auto options are greyed, show the saved values and what Auto would keep free");

        // greying follows the pending mode, and switching back restores the (untouched) saved values
        var live = new PSyncBudgetSettings { Mode = 0, ManualMiB = 7000, HeadroomPercent = 12, HeadroomMinMiB = 600 };
        var draft = live.Clone();
        draft.Mode = 1;
        var viewAuto = PSyncBudgetDisplay.ManualCap(draft.Mode, draft.ManualMiB, 9000 * MB2, "");
        Expect(viewAuto.Disabled && draft.ManualMiB == 7000 && PSyncBudgetDisplay.AutoOptions(draft.Mode, draft.HeadroomPercent, draft.HeadroomMinMiB).Disabled == false,
            "418: switching the dropdown to Auto greys the manual cap straight away (before Apply) without touching the saved manual value");
        draft.Mode = 0;
        Expect(!PSyncBudgetDisplay.ManualCap(draft.Mode, draft.ManualMiB, 9000 * MB2, "").Disabled && draft.ManualMiB == 7000 && draft.HeadroomPercent == 12 && draft.HeadroomMinMiB == 600
            && PSyncBudgetSettings.Settle(live, draft) == null, "418: switching back to Manual restores the saved manual and Auto values and leaves nothing pending");
    }

    // 416 audit notes (I-1 protected textures stay untouched by the clamp, I-3 temp file)
    var classifierSrc = FindSource("PlayerSync", "Services", "TextureCap", "TextureSizeClassifier.cs");
    var trimmerSrc = FindSource("PlayerSync", "Services", "TextureCap", "TexMipTrimmer.cs");
    Expect(classifierSrc != null && trimmerSrc != null, "418: texture cap sources found");
    if (classifierSrc != null)
    {
        var t = File.ReadAllText(classifierSrc);
        Expect(t.Contains("var protectedPath = paths.Exists(IsProtected);") && t.Contains("var blockedCap = (!protectedPath && clampOn && scopeAllows) ? clampPx : 0;"),
            "416 I-1: an unowned protected texture (index/ID, VFX/UI, shared) never gets the 4K clamp");
        var i = t.IndexOf("if (paths.Exists(IsProtected))", StringComparison.Ordinal);
        Expect(i > 0 && t.IndexOf("result.Add(new TextureDecision(hash, group.Key, clampPx, 0, false, TextureCapTiers.ClampReason(clampPx), Clamp: true, Part: part));", i, StringComparison.Ordinal) > i
            && t.Substring(i, 220).Contains("index/ID, VFX/UI or shared texture") && t.Substring(i, 220).Contains("continue;"),
            "416 I-1: an unreferenced protected .tex is skipped before the 4K clamp decision is added");
    }
    if (trimmerSrc != null)
    {
        var t = File.ReadAllText(trimmerSrc);
        Expect(t.Contains("Guid.NewGuid().ToString(\"N\") + \".tmp\"") && t.Contains("File.Delete(temp)") && !t.Contains("destination + \".tmp\""),
            "416 I-3: the copy is written to a unique temp name that is removed if the move fails");
    }

    // config, UI, service and About wiring (source pins)
    var cfg = FindSource("PlayerSync", "Services", "VierAIConfig.cs");
    Expect(cfg != null, "418 config source found");
    if (cfg != null)
    {
        var t = File.ReadAllText(cfg);
        Expect(t.Contains("public int MemoryBudgetSortMode { get; set; } = 0;"), "418: the sort mode defaults to nearest first");
        Expect(t.Contains("Try(nameof(VierAIConfig.MemoryBudgetSortMode), el => target.MemoryBudgetSortMode = PSyncBudgetOrder.ClampMode(el.GetInt32()));"),
            "418: save/reload reads the field (clamped); a config without it stays at nearest first (RoundTripSelfCheck covers the int)");
    }
    var svc = FindSource("PlayerSync", "Services", "Crowd", "PSyncCrowdService.cs");
    Expect(svc != null, "418 service source found");
    if (svc != null)
    {
        var t = File.ReadAllText(svc);
        Expect(t.Contains("PSyncBudgetOrder.Order(") && t.Contains("cfg.MemoryBudgetSortMode)") && !t.Contains(".OrderBy(x => x.Tier).ThenBy(x => x.Dist)"),
            "418: the budget orders through the tested rule with the saved mode");
        Expect(t.Contains("Cost: Math.Max(0, p.LastAppliedApproximateVRAMBytes)") && t.Contains("Known: p.LastAppliedApproximateVRAMBytes"),
            "418: unknown cost still counts as 0 toward the cap");
        Expect(t.Contains("new PSyncBudgetOrder.Candidate(x.Pair.UserData.UID, x.Tier, x.Dist, x.Known, !PSyncCrowd.IsBudgetHeld(x.Pair.UserData.UID))"),
            "418 I-1: the anti-flap Rendered flag is !IsBudgetHeld (already shown, not already held)");
        Expect(t.Contains("exhausted && cfg.MemoryBudgetSortMode != PSyncBudgetOrder.CheapestFirst") && t.Contains("long limit = held ? (long)(cap * (1 - margin)) : cap;") && t.Contains("nowUtc - changed < minHold"),
            "419: cheapest first still lets a later pair that fits (including an unknown counted as 0) through after a more expensive overflow; margin and min-hold are unchanged");
        Expect(t.Contains("float.IsFinite(d) ? d : float.MaxValue") || File.ReadAllText(FindSource("PlayerSync", "Services", "Crowd", "PSyncCrowd.cs")!).Contains("float.IsFinite(d) ? d : float.MaxValue"),
            "418 I-2: DistanceOf maps a non-finite distance to MaxValue");
    }
    var ui = FindSource("PlayerSync", "UI", "SettingsUi.Budget.cs");
    Expect(ui != null, "418 budget UI source found");
    if (ui != null)
    {
        var t = File.ReadAllText(ui);
        Expect(t.Contains("\"Sort within a priority tier\"") && t.Contains("Nearest first\\0Cheapest first\\0"), "418: the Memory budget has the sort combo with both choices");
        var i = t.IndexOf("Sort within a priority tier", StringComparison.Ordinal);
        Expect(i > 0 && t.IndexOf("_uiShared.DrawHelpText(\"Priority tiers always come first", i, StringComparison.Ordinal) > i, "418: the sort combo has an (i) help text");
        Expect(t.IndexOf("ImRaii.Disabled(!enabled)", StringComparison.Ordinal) is var d && d > 0 && i > d, "418: the sort combo is disabled while the budget is off");
        // no control writes the live config any more; only the commit does
        var draw = t.Substring(t.IndexOf("private void DrawPerformanceMemoryBudget()", StringComparison.Ordinal));
        draw = draw.Substring(0, draw.IndexOf("ImGui.TextUnformatted(\"Active mode: \"", StringComparison.Ordinal));
        Expect(!System.Text.RegularExpressions.Regex.IsMatch(draw, @"cfg\.MemoryBudget\w+\s*=[^=]") && !draw.Contains("MarkDirty"), "418: the Memory budget controls edit the pending copy, never the live config");
        Expect(draw.Contains("ImGui.Button(\"Apply##psyncbudgetapply\")") && draw.Contains("ImGui.Button(\"Revert##psyncbudgetrevert\"") && draw.Contains("ImRaii.Disabled(!pending)"),
            "418: Apply and Revert buttons exist and are disabled when nothing is pending");
        Expect(draw.Contains("Unsaved changes") && draw.Contains("PSyncBudgetSettings.Settle(live, draft)") && draw.Contains("_psyncBudgetDraft ?? live.Clone()"),
            "418: pending changes show an unsaved-changes note and stay pending across tabs/closing (the draft is a field, never auto-applied)");
        var commit = t.Substring(t.IndexOf("private static void PSyncBudgetCommit", StringComparison.Ordinal));
        commit = commit.Substring(0, commit.IndexOf("private void DrawPerformanceMemoryBudget()", StringComparison.Ordinal));
        Expect(commit.Contains("VierAIConfigStore.MarkDirty();") && commit.Contains("PSyncCrowd.RequestBudgetEvaluation();") && commit.Contains(".Normalized()"),
            "418: Apply saves and asks for one re-evaluation");
        Expect(!t.Contains("OnClose") && !t.Contains("_psyncBudgetDraft = null;\r\n    }") , "418: nothing applies or drops the draft on leaving the tab");
        // every MemoryBudget* setting except the exempt list is in the pending copy and in both mappings
        var cfgPath = FindSource("PlayerSync", "Services", "VierAIConfig.cs")!;
        var props = System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(cfgPath), @"public \w+ (MemoryBudget\w+) \{ get; set; \}")
            .Select(m => m.Groups[1].Value).Where(n => n != "MemoryBudgetExemptUIDs").ToList();
        Expect(props.Count == 10 && props.All(p => commit.Contains("cfg." + p + " =") && t.Contains("cfg." + p + ",")), "418: every Memory budget setting (all 10) is read into and written from the pending copy");
    }
    var crowdSrc = FindSource("PlayerSync", "Services", "Crowd", "PSyncCrowd.cs");
    if (crowdSrc != null && svc != null)
    {
        var c = File.ReadAllText(crowdSrc);
        var sv = File.ReadAllText(svc);
        Expect(c.Contains("Interlocked.Exchange(ref s_budgetEvaluationRequested, 0) == 1") && sv.Contains("budgetRequested || now - _lastBudgetMs >= 3000"),
            "418: Apply triggers one evaluation on the next tick, once (the request is consumed)");
        Expect(c.Contains("public static long BudgetAutoCapBytes") && c.Contains("public static string BudgetAutoUnavailable")
            && sv.Contains("PSyncCrowd.BudgetAutoCapBytes = autoCap;") && sv.Contains("PSyncCrowd.BudgetAutoUnavailable = string.IsNullOrWhiteSpace(why)"),
            "418: the budget publishes the cap Auto is using (or why it is unavailable) for the settings screen");
        var uiSrc2 = FindSource("PlayerSync", "UI", "SettingsUi.Budget.cs");
        if (uiSrc2 != null)
        {
            var u = File.ReadAllText(uiSrc2);
            Expect(u.Contains("PSyncBudgetDisplay.ManualCap(draft.Mode, draft.ManualMiB, PSyncCrowd.BudgetAutoCapBytes, PSyncCrowd.BudgetAutoUnavailable)")
                && u.Contains("PSyncBudgetDisplay.AutoOptions(draft.Mode, draft.HeadroomPercent, draft.HeadroomMinMiB)"),
                "418: the greyed fields are driven by the pending mode (the draft), not the saved one");
            Expect(u.Contains("ImRaii.Disabled(manualView.Disabled)") && u.Contains("ImRaii.Disabled(autoView.Disabled)")
                && u.Contains("&& !manualView.Disabled) draft.ManualMiB = v;") && u.Contains("&& !autoView.Disabled) draft.HeadroomPercent = v;") && u.Contains("&& !autoView.Disabled) draft.HeadroomMinMiB = v;"),
                "418: a greyed field never writes back (the saved value is kept)");
            Expect(u.Contains("if (PSyncIntInput(\"Crowded cap (MB, 0 = off)\", draft.CrowdedMiB") && u.Contains("if (PSyncIntInput(\"Resume margin (%)\", draft.MarginPercent")
                && u.Contains("if (PSyncIntInput(\"Minimum hold time (s)\", draft.MinHoldSeconds"), "418: the options used by both modes stay editable");
        }
    }
}

// 419: eye texture setting is a real max; 416 L-2/I-2; 417 L-1/L-2
{
    // Eye max: 4096 eyes with N=2048 become 2048; 1024 eyes with N=2048 are unchanged
    Expect(TextureCapTiers.ApplyEyeMax(256, isEye: true, sizeCapEnabled: true, 2048) == 2048, "419: eyes ignore the size tiers and use the eye max");
    Expect(TextureCapTiers.ApplyEyeMax(256, isEye: false, sizeCapEnabled: true, 2048) == 256, "419: non-eye textures still use the size tier");
    Expect(TextureCapTiers.ApplyEyeMax(0, isEye: true, sizeCapEnabled: false, 2048) == 0, "419: with the size cap off, eyes are not capped by the eye setting (only the 4K clamp may apply)");
    Expect(TextureCapTiers.ApplyClamp4K(TextureCapTiers.ApplyEyeMax(0, true, false, 2048), true) == 4096, "419: eyes with the size cap off still get the 4K clamp");
    Expect(TextureCapTiers.ApplyClamp4K(TextureCapTiers.ApplyEyeMax(512, true, true, 2048), true) == 2048, "419: the 4K clamp is already satisfied because the eye max is at most 2048");
    Expect(TextureCapTiers.NeedsReduction(4096, 4096, 2048) && TextureCapTiers.ReducedSize(4096, 4096, 2048) == (2048, 2048), "419: 4096 eyes with N=2048 become 2048");
    Expect(!TextureCapTiers.NeedsReduction(1024, 1024, 2048) && TextureCapTiers.ReducedSize(1024, 1024, 2048) == (1024, 1024), "419: 1024 eyes with N=2048 are unchanged");
    Expect(TextureCapTiers.ReducedSize(4096, 2048, 2048) == (2048, 1024), "419: a non-square eye keeps its aspect ratio");
    Expect(TextureCapTiers.ReducedSize(8192, 8192, 2048) == (2048, 2048), "419: 8K eyes with N=2048 drop two mips to 2048");
    // TryTrim on synthetic files
    var dir = Path.Combine(Path.GetTempPath(), "psync-texcap-419-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var big = Path.Combine(dir, "AAAAAAAAAAAA_eye4096.tex");
        var small = Path.Combine(dir, "BBBBBBBBBBBB_eye1024.tex");
        File.WriteAllBytes(big, MakeTestTex(4096, 4096, 13));
        File.WriteAllBytes(small, MakeTestTex(1024, 1024, 11));
        var destBig = Path.Combine(dir, "out-2048.tex");
        var destSmall = Path.Combine(dir, "out-1024.tex");
        Expect(TexMipTrimmer.TryTrim(big, 2048, destBig, out var beforeBig, out var w, out var h, out _) && beforeBig.Width == 4096 && w == 2048 && h == 2048, "419: TryTrim reduces 4096 eyes to 2048");
        Expect(!TextureCapTiers.NeedsReduction(1024, 1024, 2048) && !File.Exists(destSmall), "419: 1024 eyes would not be trimmed at N=2048");
        // and if someone still called TryTrim, NeedsReduction would have skipped it in the worker; header confirms size
        Expect(TexMipTrimmer.TryReadHeader(small, out var hdr) && hdr.Width == 1024 && hdr.Height == 1024, "419: 1024 eye header is left as-is");
    }
    finally
    {
        try { Directory.Delete(dir, true); } catch { /* best effort */ }
    }

    var cfg419 = FindSource("PlayerSync", "Services", "VierAIConfig.cs");
    var ui419 = FindSource("PlayerSync", "UI", "SettingsUi.TextureCap.cs");
    var cl419 = FindSource("PlayerSync", "Services", "TextureCap", "TextureSizeClassifier.cs");
    var cache419 = FindSource("PlayerSync", "Services", "TextureCap", "DownscaledTextureCache.cs");
    var svc419 = FindSource("PlayerSync", "Services", "TextureCap", "TextureCapService.cs");
    var blame419 = FindSource("PlayerSync", "FileCache", "CrashQuarantineRules.cs");
    Expect(cfg419 != null && ui419 != null && cl419 != null && cache419 != null && svc419 != null && blame419 != null, "419 sources found");
    if (cfg419 != null)
    {
        var t = File.ReadAllText(cfg419);
        Expect(t.Contains("public int TextureCapEyeFloorPx { get; set; } = 2048;") && t.Contains("Try(nameof(VierAIConfig.TextureCapEyeFloorPx)"),
            "419: existing configs keep their N value (the property name is unchanged)");
    }
    if (cl419 != null)
    {
        var t = File.ReadAllText(cl419);
        Expect(t.Contains("TextureCapTiers.ApplyEyeMax(cap, eye, cfg.TextureCapEnabled, cfg.TextureCapEyeFloorPx)"),
            "419: classification uses the tested eye-max rule (tiers never shrink eyes)");
        Expect(!t.Contains("cap < cfg.TextureCapEyeFloorPx) cap = cfg.TextureCapEyeFloorPx"), "419: the old eye-floor raise is gone");
        // 1.15.6.426: clamp-only still decides by the .tex header, but walks models/materials first (cached) so Gear only can tell
        // body textures at mod paths.
        Expect(t.Contains("return ClassifyClampOnly(map, clampPx, scope, texPart, ct);") && t.Contains("if (!isProtected) headerRead = TexMipTrimmer.TryReadHeader(group.Key, out header);")
            && t.Contains("!cfg.TextureCapEnabled && clampOn"),
            "416 L-2 / 426: when only the clamp is on, Classify decides by the .tex header (models/materials only give the part)");
        Expect(t.Contains("if (!cfg.TextureCapEnabled && !clampOn)") && t.Contains("return [];"), "419: with both options off, Classify does no work");
    }
    if (cache419 != null)
    {
        var t = File.ReadAllText(cache419);
        Expect(t.Contains("_eye{cap}") && t.Contains("{hash.ToUpperInvariant()}_eye{cap}") && t.Contains("{hash.ToUpperInvariant()}_{cap}")
            && "ABC_eye2048" != "ABC_2048",
            "419: eye-capped copies use a distinct cache key (HASH_eyeN vs HASH_N)");
    }
    if (svc419 != null)
    {
        var t = File.ReadAllText(svc419);
        Expect(t.Contains("public void NotifySettingsChanged()") && t.Contains("_decisions.Clear();") && t.Contains("_fromSettings[uid] = 0;")
            && t.Contains("PublishReady(uid, gear: true, body: true, fromSettings: true);"),
            "416 I-2 / 426: changing settings drops the last cap snapshot and re-queues each pair (one in-place refresh when caps change)");
        // 1.15.6.421 (419 L-1): replaced by the applied-vs-wanted comparison, which covers loosened caps too
        Expect(t.Contains("if (TextureCapTiers.NeedsReapply(applied, wanted, made))"),
            "416 I-2: a job that loosened caps also triggers one reapply, even when no new copy was made");
        Expect(t.Contains("Cache.TryGet(hash, choice.Cap, out var smallPath, out var smallSize, choice.Eye, choice.Clamp)"),
            "419: ApplyCaps looks up eye-capped copies with the eye key");
    }
    if (ui419 != null)
    {
        var t = File.ReadAllText(ui419);
        Expect(t.Contains("TextureCapService.Instance?.NotifySettingsChanged();")
            && t.IndexOf("Enable texture size cap", StringComparison.Ordinal) is var e && e > 0
            && t.IndexOf("NotifySettingsChanged()", e, StringComparison.Ordinal) > e
            && t.Contains("cfg.TextureCapClamp4K = clampOn;") && t.Contains("SetTextureCapTiers(tiers)") && t.Contains("TextureCapEyeFloorPx = CapSizes[eye]"),
            "416 I-2: the enable box, the 4K clamp, the size tiers and the eye max all notify the service");
    }

    // 417 L-1: managed names with an argument list; bare native symbols are not frames
    const string parenWithArgs = """
        Call Stack {
          [0] PoseTool.dll+0x10	(PoseTool.Game.Posing.Skeletons.Bone.get_IsHidden())
          [1] ffxiv_dx11.exe+12345
        }
        """;
    var rArgs = CrashBlame.Classify(parenWithArgs);
    Expect(rArgs.Foreign && rArgs.Culprit == "PoseTool", "417 L-1: a (Managed.Type.Method()) Call Stack name with an argument list is a frame");
    Expect(!CrashBlame.Classify("Call Stack {\n  [0] KERNELBASE.dll+1234\t(RaiseException)\n  [1] ffxiv_dx11.exe+1\n}\n").Foreign,
        "417 L-1: a native symbol in parentheses with no dot is not a managed frame");
    Expect(CrashBlame.Classify("Call Stack {\n  [0] PoseTool.dll+99 (PoseTool.Game.Posing.Skeletons.Bone.get_IsHidden)\n}\n") is { Foreign: true, Culprit: "PoseTool" },
        "417 L-1: a (Managed.Name) frame without an argument list still matches");

    // 417 L-2: real Dalamud layout — Additional Information, no Stack: header
    const string dalamudClr = """
        CLR error occurred
        Additional Information
        {
        System.NullReferenceException: Object reference not set to an instance of an object.
           at PoseTool.Game.Posing.Skeletons.Bone.get_IsHidden()
           at PoseTool.Game.Posing.TimelineDriver.ApplyTimelinePose()
           at Dalamud.Game.Framework.RunFrameworkTick()

        Plugin that caused this: PoseTool
        }
        Call Stack {
          [0] ffxiv_dx11.exe+12345
        }
        """;
    var rDalamud = CrashBlame.Classify(dalamudClr);
    Expect(rDalamud.Foreign && rDalamud.Culprit == "PoseTool", "417 L-2: a realistic Dalamud Additional Information exception (no Stack: header) is classified");
    const string dalamudOurs = """
        Additional Information
        {
        System.Exception: boom
           at MareSynchronos.PlayerData.Handlers.GameObjectHandler.Update()
           at PoseTool.Game.Posing.Skeletons.Bone.get_IsHidden()
        }
        Call Stack {
          [0] PoseTool.dll+99 (PoseTool.Game.Posing.Skeletons.Bone.get_IsHidden())
        }
        """;
    Expect(!CrashBlame.Classify(dalamudOurs).Foreign, "417 L-2: a PSync frame in Additional Information keeps the quarantine even if Call Stack names another plugin");
}

// 1.15.6.421: clamp size (1k/2k/4k), shrink sizes greyed by the clamp, eye max = min(eye, clamp)
{
    Expect(TextureCapTiers.ClampSizes.SequenceEqual(new[] { 1024, 2048, 4096 }), "421: the clamp offers 1k, 2k and 4k");
    Expect(TextureCapTiers.NormalizeClampPx(0) == 4096 && TextureCapTiers.NormalizeClampPx(-5) == 4096 && TextureCapTiers.NormalizeClampPx(4096) == 4096 && TextureCapTiers.NormalizeClampPx(9999) == 4096,
        "421: a missing or too-large clamp size is 4k");
    Expect(TextureCapTiers.NormalizeClampPx(1024) == 1024 && TextureCapTiers.NormalizeClampPx(2048) == 2048 && TextureCapTiers.NormalizeClampPx(3000) == 2048
        && TextureCapTiers.NormalizeClampPx(1500) == 1024 && TextureCapTiers.NormalizeClampPx(500) == 1024 && TextureCapTiers.NormalizeClampPx(4097) == 4096,
        "421: a hand-edited clamp size snaps down to 1k/2k/4k (at least 1k)");
    Expect(TextureCapTiers.ClampLabel(1024) == "1k" && TextureCapTiers.ClampLabel(2048) == "2k" && TextureCapTiers.ClampLabel(4096) == "4k", "421: clamp labels");
    Expect(TextureCapTiers.ClampReason(4096) == "clamped to 4K" && TextureCapTiers.ClampReason(2048) == "clamped to 2K" && TextureCapTiers.ClampReason(1024) == "clamped to 1K", "421: clamp reasons");
    Expect(TextureCapTiers.ApplyClamp(0, true, 2048) == 2048 && TextureCapTiers.ApplyClamp(0, true, 1024) == 1024 && TextureCapTiers.ApplyClamp(0, false, 1024) == 0,
        "421: the clamp size applies with no tier; off leaves it alone");
    Expect(TextureCapTiers.ApplyClamp(512, true, 2048) == 512 && TextureCapTiers.ApplyClamp(2048, true, 1024) == 1024 && TextureCapTiers.ApplyClamp(1024, true, 1024) == 1024,
        "421: the tighter of tier and clamp wins");
    Expect(TextureCapTiers.ApplyClamp4K(0, true) == 4096 && TextureCapTiers.ApplyClamp4K(1024, true) == 1024, "421: ApplyClamp4K is the 4k case of ApplyClamp");
    // shrink sizes greyed out by a clamp below 4k
    Expect(TextureCapTiers.TierCoveredByClamp(2048, true, 2048) && !TextureCapTiers.TierCoveredByClamp(1024, true, 2048) && !TextureCapTiers.TierCoveredByClamp(512, true, 2048),
        "421: a 2k clamp greys out 2048 only");
    Expect(TextureCapTiers.TierCoveredByClamp(2048, true, 1024) && TextureCapTiers.TierCoveredByClamp(1024, true, 1024) && !TextureCapTiers.TierCoveredByClamp(512, true, 1024) && !TextureCapTiers.TierCoveredByClamp(256, true, 1024),
        "421: a 1k clamp greys out 1024 and 2048");
    Expect(TextureCapTiers.Sizes.All(px => !TextureCapTiers.TierCoveredByClamp(px, true, 4096)) && TextureCapTiers.Sizes.All(px => !TextureCapTiers.TierCoveredByClamp(px, false, 1024)),
        "421: a 4k clamp or a clamp that is off greys out nothing");
    // eye max: always selectable, effective = min(eye choice, clamp)
    Expect(TextureCapTiers.ApplyClamp(TextureCapTiers.ApplyEyeMax(0, true, true, 2048), true, 1024) == 1024, "421: 2048px eyes with a 1k clamp get 1024");
    Expect(TextureCapTiers.ApplyClamp(TextureCapTiers.ApplyEyeMax(0, true, true, 512), true, 1024) == 512, "421: 512px eyes stay 512 under a 1k clamp");
    Expect(TextureCapTiers.ApplyClamp(TextureCapTiers.ApplyEyeMax(256, true, true, 2048), true, 2048) == 2048, "421: eyes still ignore the tiers under the clamp");
    // 419 audit I-1 eye-floor-semantics survivor: Math.Max(tierCap, eyeMax) must fail here
    Expect(TextureCapTiers.ApplyEyeMax(1024, true, true, 256) == 256 && TextureCapTiers.ApplyEyeMax(2048, true, true, 512) == 512,
        "421 (419 I-1): an eye max below the tier cap is a real max (eyes get N, not the tier)");
    Expect(TextureCapTiers.NormalizeEyeMaxPx(0) == 0 && TextureCapTiers.NormalizeEyeMaxPx(1) == 256 && TextureCapTiers.NormalizeEyeMaxPx(9000) == 4096 && TextureCapTiers.NormalizeEyeMaxPx(1024) == 1024,
        "421 (419 I-2): a hand-edited eye max is kept between 256 and 4096");
    Expect(TextureCapTiers.ApplyEyeMax(0, true, true, 1) == 256, "421 (419 I-2): a hand-edited eye max of 1 no longer shrinks eyes to almost nothing");
    // clamp cache key ownership
    Expect(TextureCapTiers.IsClampCap(0, 2048, true, 2048) && TextureCapTiers.IsClampCap(4096, 2048, true, 2048) && !TextureCapTiers.IsClampCap(1024, 1024, true, 2048)
        && !TextureCapTiers.IsClampCap(2048, 2048, true, 2048) && !TextureCapTiers.IsClampCap(0, 0, false, 2048),
        "421: the clamp owns a cap only when no tighter (or equal) tier/eye cap decided it");
}

// 1.15.6.421 (419 audit I-1): clamp-only decisions with the protected-path skip and the size check
{
    Expect(TextureCapTiers.IsProtected("chara/common/texture/skin_m.tex") && TextureCapTiers.IsProtected("vfx/common/texture/x.tex") && TextureCapTiers.IsProtected("ui/icon/000000/000001.tex")
        && TextureCapTiers.IsProtected("chara/equipment/e0001/texture/v01_c0101e0001_top_id.tex") && TextureCapTiers.IsProtected("chara/human/c0101/obj/face/f0001/texture/c0101f0001_fac_index.tex")
        && TextureCapTiers.IsProtected("chara/x/dummy.tex"), "421: index/ID, VFX, UI, shared and dummy textures are protected");
    Expect(!TextureCapTiers.IsProtected("chara/equipment/e0001/texture/v01_c0101e0001_top_d.tex") && !TextureCapTiers.IsProtected("chara/human/c0101/obj/body/b0001/texture/--c0101b0001_n.tex"),
        "421: ordinary diffuse/normal textures are not protected");
    var prot = TextureCapTiers.ClampOnlyDecision(TextureCapTiers.IsProtected("chara/equipment/e0001/texture/v01_c0101e0001_top_id.tex"), true, 8192, 8192, 4096);
    Expect(prot.Cap == 0 && prot.Reason == "index/ID, VFX/UI or shared texture", "421 (419 I-1): an 8K protected map is never clamped (protected skip pinned)");
    var big = TextureCapTiers.ClampOnlyDecision(false, true, 8192, 8192, 4096);
    Expect(big.Cap == 4096 && big.Reason == "clamped to 4K", "421: an 8K texture is clamped to 4K");
    var fits = TextureCapTiers.ClampOnlyDecision(false, true, 4096, 2048, 4096);
    Expect(fits.Cap == 0 && fits.Reason == "already within 4K", "421 (419 I-1): a texture already within the clamp is left alone (NeedsReduction pinned)");
    Expect(TextureCapTiers.ClampOnlyDecision(false, false, 0, 0, 4096).Cap == 0, "421: an unreadable header is left alone");
    var two = TextureCapTiers.ClampOnlyDecision(false, true, 4096, 4096, 2048);
    Expect(two.Cap == 2048 && two.Reason == "clamped to 2K", "421: a 2k clamp caps 4K textures at 2048");
    Expect(TextureCapTiers.ClampOnlyDecision(false, true, 2048, 1024, 2048).Cap == 0, "421: 2048 textures are within a 2k clamp");
}

// 1.15.6.421 (419 audit L-1): reapply when the wanted caps differ from the applied ones, even with every copy cached
{
    var none = new Dictionary<string, (int Cap, bool Eye, bool Clamp)>();
    var a1024 = new Dictionary<string, (int Cap, bool Eye, bool Clamp)> { ["A"] = (1024, false, false) };
    var a2048 = new Dictionary<string, (int Cap, bool Eye, bool Clamp)> { ["A"] = (2048, false, false) };
    var a1024c = new Dictionary<string, (int Cap, bool Eye, bool Clamp)> { ["A"] = (1024, false, true) };
    var aZero = new Dictionary<string, (int Cap, bool Eye, bool Clamp)> { ["A"] = (0, false, false) };
    Expect(TextureCapTiers.NeedsReapply(none, a1024, made: 0), "421 (419 L-1): after a settings change applied full size, cached copies still get a second apply (pre-warmed cache)");
    Expect(!TextureCapTiers.NeedsReapply(a1024, a1024, made: 0), "421: the same caps as applied need no reapply (no loop)");
    Expect(TextureCapTiers.NeedsReapply(a1024, none, made: 0) && TextureCapTiers.NeedsReapply(a1024, aZero, made: 0), "421: removed or zeroed caps reapply (turning a cap off)");
    Expect(TextureCapTiers.NeedsReapply(a1024, a2048, made: 0) && TextureCapTiers.NeedsReapply(a2048, a1024, made: 0), "421: loosened and tightened caps reapply");
    Expect(TextureCapTiers.NeedsReapply(a1024, a1024c, made: 0), "421: a cap that moves to the clamp's own key reapplies");
    Expect(!TextureCapTiers.NeedsReapply(aZero, none, made: 0) && !TextureCapTiers.NeedsReapply(null, none, made: 0), "421: zero caps and nothing applied yet are not a change");
    Expect(TextureCapTiers.NeedsReapply(a1024, a1024, made: 1), "421: new copies always reapply");
}

// 1.15.6.421 (419 audit L-3): startup eviction of the downscaled folder and the stream-read trimmer
{
    var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
    const long MB = 1024L * 1024;
    var files = new List<(string Path, long Bytes, DateTime WriteUtc)>
    {
        ("d/A_1024.tex", 100 * MB, now.AddDays(-40)),
        ("d/B_1024.tex", 100 * MB, now.AddDays(-3)),
        ("d/C_2048.tex", 300 * MB, now.AddDays(-2)),
        ("d/D_eye2048.tex", 50 * MB, now.AddHours(-1)),
        ("d/E_1024.tex.x.tmp", 1 * MB, now.AddHours(-3)),
        ("d/F_1024.tex.y.tmp", 1 * MB, now.AddMinutes(-5)),
    };
    var gone = TextureCapTiers.PickEvictions(files, now, 400 * MB, TimeSpan.FromDays(30));
    Expect(gone.Contains("d/A_1024.tex") && gone.Contains("d/E_1024.tex.x.tmp") && !gone.Contains("d/F_1024.tex.y.tmp"), "421 (419 L-3): old copies and stale temp files go, a fresh temp file stays");
    Expect(gone.Contains("d/B_1024.tex") && !gone.Contains("d/C_2048.tex") && !gone.Contains("d/D_eye2048.tex"), "421 (419 L-3): over the size limit the oldest copy goes first until it fits");
    Expect(TextureCapTiers.PickEvictions(files.Skip(1).Take(3), now, 10_000 * MB, TimeSpan.FromDays(30)).Count == 0, "421: nothing is deleted under the limits");
    // 1.15.6.422 (421 audit F-3): the size limit is inclusive, and fresh temp files never count toward it
    var exact = new List<(string Path, long Bytes, DateTime WriteUtc)> { ("d/X_1024.tex", 100 * MB, now.AddDays(-2)), ("d/Y_1024.tex", 100 * MB, now.AddDays(-1)) };
    Expect(TextureCapTiers.PickEvictions(exact, now, 200 * MB, TimeSpan.FromDays(30)).Count == 0, "422 (421 F-3): exactly at the size limit nothing is deleted");
    Expect(TextureCapTiers.PickEvictions(exact, now, 200 * MB - 1, TimeSpan.FromDays(30)) is [ "d/X_1024.tex" ], "422 (421 F-3): one byte over the limit deletes only the oldest copy");
    var withTmp = new List<(string Path, long Bytes, DateTime WriteUtc)> { ("d/X_1024.tex", 100 * MB, now.AddDays(-2)), ("d/Z_1024.tex.q.tmp", 50 * MB, now.AddMinutes(-1)) };
    Expect(TextureCapTiers.PickEvictions(withTmp, now, 100 * MB, TimeSpan.FromDays(30)).Count == 0, "422 (421 F-3): a fresh temp file is neither deleted nor counted toward the limit");

    var dir = Path.Combine(Path.GetTempPath(), "psync-trim-421-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var src = Path.Combine(dir, "src.tex");
        var full = MakeTestTex(2048, 2048, 3);
        // 1.15.6.422 (421 audit F-3): a non-periodic fill (the old i*31+7 repeats every 256 bytes, so mip 0 and mip 1 looked alike)
        new Random(4221).NextBytes(full.AsSpan(TexMipTrimmer.HeaderSize));
        File.WriteAllBytes(src, full[..(full.Length - 100)]);
        Expect(!TexMipTrimmer.TryTrim(src, 1024, Path.Combine(dir, "o1.tex"), out _, out _, out _, out var r1) && r1 == "file shorter than its mips", "421: a truncated texture is refused without reading it whole");
        File.WriteAllBytes(src, full);
        var dst = Path.Combine(dir, "o2.tex");
        var ok = TexMipTrimmer.TryTrim(src, 1024, dst, out _, out var w, out var h, out _);
        var outBytes = ok ? File.ReadAllBytes(dst) : Array.Empty<byte>();
        var expected = TexMipTrimmer.HeaderSize + TexMipTrimmer.MipSize(0x3420, 1024, 1024) + TexMipTrimmer.MipSize(0x3420, 512, 512);
        Expect(ok && w == 1024 && h == 1024 && outBytes.Length == expected
            && outBytes.AsSpan(TexMipTrimmer.HeaderSize).SequenceEqual(full.AsSpan((int)(TexMipTrimmer.HeaderSize + TexMipTrimmer.MipSize(0x3420, 2048, 2048)))),
            "421 (419 L-3): the stream-read trimmer copies exactly the kept mips");
        var mip0 = (int)TexMipTrimmer.MipSize(0x3420, 2048, 2048);
        Expect(ok && !outBytes.AsSpan(TexMipTrimmer.HeaderSize, 64).SequenceEqual(full.AsSpan(TexMipTrimmer.HeaderSize, 64))
            && outBytes.AsSpan(TexMipTrimmer.HeaderSize, 64).SequenceEqual(full.AsSpan(TexMipTrimmer.HeaderSize + mip0, 64)),
            "422 (421 F-3): the payload starts at the first kept mip, not at mip 0");
        File.WriteAllBytes(src, new byte[40]);
        Expect(!TexMipTrimmer.TryTrim(src, 1024, Path.Combine(dir, "o3.tex"), out _, out _, out _, out var r3) && r3 == "too small", "421: a file shorter than the header is refused");
    }
    finally
    {
        try { Directory.Delete(dir, true); } catch { /* best effort */ }
    }
}

// 1.15.6.421 (419 audit I-1): memory budget order survivors
{
    const long MB = 1024L * 1024;
    PSyncBudgetOrder.Candidate C(string uid, int tier, float dist, long costMb, bool rendered = false) =>
        new(uid, tier, dist, costMb < 0 ? -1 : costMb * MB, rendered);
    string Names(List<PSyncBudgetOrder.Candidate> l) => string.Join(",", PSyncBudgetOrder.Order(l, c => c, PSyncBudgetOrder.CheapestFirst).Select(c => c.Uid));
    Expect(Names(new() { C("cheap", 4, 90, 20), C("bigA", 4, 50, 1000), C("bigB", 4, 60, 1000), C("unk", 4, 1, -1) }) == "cheap,unk,bigA,bigB",
        "421 (419 I-1): Order uses the unknown's median cost (an unknown near a cheap known person does not jump ahead of it)");
    Expect(Names(new() { C("zero", 4, 99, 0), C("a", 4, 1, 1000), C("b", 4, 2, 1000) }) == "zero,a,b",
        "421 (419 I-1): a known 0 cost is known, not unknown (it is not given the median)");
    Expect(Names(new() { C("z1", 4, 90, 0), C("z2", 4, 91, 0), C("big", 4, 5, 1000), C("unk", 4, 1, -1) }) == "unk,z1,z2,big",
        "421 (419 I-1): known 0 costs count toward the tier median");
    Expect(Names(new() { C("f1", 1, 10, 2000), C("f2", 1, 11, 2000), C("f3", 1, 12, 2000), C("t4cheap", 4, 50, 10), C("unk", 4, 1, -1) }) == "f1,f2,f3,unk,t4cheap",
        "421 (419 I-1): the median is taken per tier (other tiers' costs do not move an unknown)");
    Expect(PSyncBudgetOrder.SortCost(-1, new long[] { 100 * MB, 500 * MB }) == 500 * MB && PSyncBudgetOrder.SortCost(-1, new long[] { 500 * MB, 100 * MB, 300 * MB, 700 * MB }) == 500 * MB,
        "421 (419 I-1): an even count uses the upper median");
}

// 1.15.6.421 (419 audit L-2 and I-1): crash blame with compiler-generated names, the legacy Stack: fallback and the Call Stack stop
{
    Expect(!CrashBlame.Classify("Call Stack {\n  [0] ffxiv_dx11.exe+1 (MareSynchronos.Services.PSyncCrowdService+<>c.<Tick>b__3_0)\n  [1] PoseTool.dll+99 (PoseTool.Game.Posing.Skeletons.Bone.get_IsHidden)\n}\n").Foreign,
        "421 (419 L-2): a PSync lambda frame on the Call Stack keeps the quarantine");
    Expect(!CrashBlame.Classify("Call Stack {\n  [0] ffxiv_dx11.exe+1 (MareSynchronos.X.<Run>d__5.MoveNext())\n  [1] PoseTool.dll+99 (PoseTool.Game.Posing.Skeletons.Bone.get_IsHidden)\n}\n").Foreign,
        "421 (419 L-2): a PSync async state machine frame on the Call Stack keeps the quarantine");
    Expect(!CrashBlame.Classify("Call Stack {\n  [0] x.dll+1 (MareSynchronos.Y`1[System.Int32].Get)\n  [1] PoseTool.dll+99 (PoseTool.A.B)\n}\n").Foreign,
        "421 (419 L-2): a generic PSync frame keeps the quarantine");
    Expect(CrashBlame.Classify("Call Stack {\n  [0] PoseTool.dll+99 (PoseTool.Game.Posing+<>c.<Apply>b__1_0)\n}\n") is { Foreign: true, Culprit: "PoseTool" },
        "421 (419 L-2): another plugin's lambda frame is still foreign");
    const string legacy = "Stack:\n   at MareSynchronos.PlayerData.Handlers.GameObjectHandler.Update()\n}\nCall Stack {\n  [0] PoseTool.dll+99 (PoseTool.Game.Posing.Skeletons.Bone.get_IsHidden)\n}\n";
    Expect(!CrashBlame.Classify(legacy).Foreign, "421 (419 I-1): the legacy Stack: section is read before the Call Stack (fallback pinned)");
    const string stop = "Additional Information\n{\nSystem.Exception: boom\n   at PoseTool.Game.Posing.Skeletons.Bone.get_IsHidden()\n}\nCall Stack {\n  [0] ffxiv_dx11.exe+1\n}\nNested exception\n   at MareSynchronos.Late.Frame()\n";
    Expect(CrashBlame.Classify(stop) is { Foreign: true, Culprit: "PoseTool" }, "421 (419 I-1): Additional Information stops at Call Stack (frames after it are not read)");
    Expect(CrashBlame.Classify("Call Stack {\n  [0] x.dll+1 (<PrivateImplementationDetails>.ComputeHash)\n}\n") is { Foreign: false, Reason: "only runtime frames" },
        "422 (421 F-3): a managed frame whose type starts with '<' is still read as a managed frame (a runtime frame, not a native crash)");
}

// 1.15.6.421: mute stops music with "skip the redraw for sound-only changes" on
{
    Expect(SoundOnlyRefreshRule.FilterChanged(true, "sig-unmuted", "sig-muted"), "421 mute: a filter signature change is a filter change (the stripped copy's hash differs, it no longer matters)");
    Expect(!SoundOnlyRefreshRule.FilterChanged(true, "sig", "sig"), "421 mute: the same signature is not a filter change");
    Expect(!SoundOnlyRefreshRule.FilterChanged(false, "a", "b") && !SoundOnlyRefreshRule.FilterChanged(true, null, "b"), "421 mute: nothing applied yet is not a filter change");
    IEnumerable<string>[] P(params string[][] e) => e;
    var withSounds = P(new[] { "sound/a.scd" }, new[] { "sound/b.scd", "sound/b2.scd" }, new[] { "vfx/x.avfx" });
    var muted = P(new[] { "vfx/x.avfx" });
    Expect(SoundOnlyRefreshRule.IsNetSoundRemoval(withSounds, muted), "421 mute: muting (every .scd stripped) is a net sound removal, so it redraws");
    Expect(SoundOnlyRefreshRule.IsNetSoundRemoval(withSounds, P(new[] { "sound/a.scd" }, new[] { "vfx/x.avfx" })), "421 mute: a partial strip (whitelist keeps some) is a net removal");
    Expect(!SoundOnlyRefreshRule.IsNetSoundRemoval(withSounds, withSounds), "421: same paths (a DJ track replaced in place) is not a removal");
    Expect(!SoundOnlyRefreshRule.IsNetSoundRemoval(P(new[] { "sound/a.scd" }), P(new[] { "sound/b.scd" })), "421: swapping one track path for another is not a net removal");
    Expect(!SoundOnlyRefreshRule.IsNetSoundRemoval(muted, withSounds) && !SoundOnlyRefreshRule.IsNetSoundRemoval(null, null), "421: adding sounds (unmute) is not a removal");
    Expect(SoundOnlyRefreshRule.IsNetSoundRemoval(P(new[] { "sound/a.SCD" }, new[] { "vfx/x.avfx" }), muted), "422 (421 F-3): an upper-case .SCD path counts as a sound");
    var ext = FindSource("PlayerSync", "Utils", "VariousExtensions.cs");
    var fork = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Fork.cs");
    var hnd = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs");
    Expect(ext != null && fork != null && hnd != null, "421 mute sources found");
    if (ext != null)
    {
        var t = File.ReadAllText(ext);
        var i = t.IndexOf("soundOnlyTransients = IsSoundOnlyReplacementDiff(", StringComparison.Ordinal);
        var n = t.IndexOf("SoundOnlyRefreshRule.IsNetSoundRemoval(", StringComparison.Ordinal);
        var s = t.IndexOf("var skipSoundOnly =", StringComparison.Ordinal);
        Expect(i > 0 && n > i && s > n && t.Substring(n, s - n).Contains("soundOnlyTransients = false;"),
            "421 mute: CheckUpdatedData clears sound-only on a net removal before deciding to skip the redraw (skip on: mute redraws)");
        Expect(t.Contains("changes.Add(PlayerChanges.ForcedRedraw);") && t.Contains("&& VierAIConfigStore.Current.SkipRedrawOnSoundOnlyChanges"),
            "421 mute: with skip off a transient change still redraws (unchanged)");
    }
    if (fork != null)
    {
        var t = File.ReadAllText(fork);
        var f = t.Substring(t.IndexOf("private bool ForkFilterChanged(", StringComparison.Ordinal));
        f = f.Substring(0, f.IndexOf("private void ForkResetDebounce()", StringComparison.Ordinal));
        Expect(f.Contains("SoundOnlyRefreshRule.FilterChanged(baseline != null, appliedSig, sig)") && !f.Contains("DataHash"),
            "421 mute: ForkFilterChanged no longer compares the stripped copy's hash");
    }
    if (hnd != null)
    {
        var t = File.ReadAllText(hnd);
        var f = t.IndexOf("if (filterChanged)\n", StringComparison.Ordinal) is var a && a > 0 ? a : t.IndexOf("if (filterChanged)\r\n", StringComparison.Ordinal);
        Expect(f > 0 && t.IndexOf("filterPlayer.Add(PlayerChanges.ForcedRedraw);", f, StringComparison.Ordinal) > f, "421 mute: a filter change adds ForcedRedraw");
        Expect(!t.Contains("FullRestart") || !t.Substring(t.IndexOf("if (filterChanged)", StringComparison.Ordinal), 400).Contains("FullRestart"), "421 mute: the stop is a redraw, not the DJ watchdog or a full restart");
    }
}

// 1.15.6.421: settings UI, config and wiring for the clamp size
{
    var ui = FindSource("PlayerSync", "UI", "SettingsUi.TextureCap.cs");
    var cfg = FindSource("PlayerSync", "Services", "VierAIConfig.cs");
    var cls = FindSource("PlayerSync", "Services", "TextureCap", "TextureSizeClassifier.cs");
    var cache = FindSource("PlayerSync", "Services", "TextureCap", "DownscaledTextureCache.cs");
    var svc = FindSource("PlayerSync", "Services", "TextureCap", "TextureCapService.cs");
    var about = FindSource("PlayerSync", "UI", "SettingsUi.VierAIAbout.cs");
    Expect(ui != null && cfg != null && cls != null && cache != null && svc != null && about != null, "421 sources found");
    if (ui != null)
    {
        var t = File.ReadAllText(ui);
        var indent = t.IndexOf("using (ImRaii.PushIndent())", StringComparison.Ordinal);
        var box = t.IndexOf("ImGui.Checkbox(\"Clamp max texture size to##texcapClamp\", ref clampOn)", StringComparison.Ordinal);
        var combo = t.IndexOf("ImGui.Combo(\"##texcapClampPx\", ref clampIndex, ClampLabels, ClampLabels.Length)", StringComparison.Ordinal);
        var capOff = t.IndexOf("using (ImRaii.Disabled(!cfg.TextureCapEnabled))", StringComparison.Ordinal);
        Expect(indent > 0 && box > indent && combo > box && capOff > combo, "421: the clamp row is indented, reads 'Clamp max texture size to' + a dropdown, and is not greyed by the size cap");
        Expect(t.Contains("private static readonly string[] ClampLabels = [\"1k\", \"2k\", \"4k\"];") && !t.Contains("Clamp >4k to 4k"), "421: the clamp dropdown offers 1k/2k/4k and the old label is gone");
        Expect(t.Contains("private static readonly string[] CapLabels = [\"256px\", \"512px\", \"1024px\", \"2048px\"];") && t.Contains("ImGui.TextUnformatted(\"max for eye textures\")") && !t.Contains("\"px max for eye textures\""),
            "421: the eye dropdown items carry the px and the text after reads 'max for eye textures'");
        Expect(t.Contains("var covered = TextureCapTiers.TierCoveredByClamp(t.Px, cfg.TextureCapClamp4K, clampPx);") && t.Contains("using (ImRaii.Disabled(covered))") && t.Contains("using (ImRaii.Disabled(!on || covered))"),
            "421: shrink sizes at or above a clamp below 4k are greyed out (checkbox and cm)");
        var eyeCombo = t.IndexOf("ImGui.Combo(\"##texcapEyeFloor\"", StringComparison.Ordinal);
        var eyeBlock = t.Substring(t.IndexOf("var eye = Array.IndexOf(CapSizes", StringComparison.Ordinal), eyeCombo - t.IndexOf("var eye = Array.IndexOf(CapSizes", StringComparison.Ordinal));
        Expect(eyeCombo > 0 && !eyeBlock.Contains("Disabled") && !eyeBlock.Contains("covered"), "421: the eye dropdown is never greyed by the clamp");
        // 419 audit I-1 Notify wiring survivors: each control that changes the clamp or eye setting asks for a reapply
        string Block(string start, string end) { var a = t.IndexOf(start, StringComparison.Ordinal); var b = a < 0 ? -1 : t.IndexOf(end, a, StringComparison.Ordinal); return a < 0 || b < 0 ? "" : t[a..b]; }
        Expect(Block("ImGui.Checkbox(\"Clamp max texture size to##texcapClamp\"", "ImGui.SameLine();").Contains("TextureCapService.Instance?.NotifySettingsChanged();"), "421 (419 I-1): the clamp checkbox notifies the service");
        Expect(Block("ImGui.Combo(\"##texcapClampPx\"", "_uiShared.DrawHelpText(").Contains("TextureCapService.Instance?.NotifySettingsChanged();"), "421: the clamp size dropdown notifies the service");
        Expect(Block("ImGui.Combo(\"##texcapEyeFloor\"", "ImGui.SameLine();").Contains("TextureCapService.Instance?.NotifySettingsChanged();"), "421 (419 I-1): the eye dropdown notifies the service");
        Expect(t.Contains("_uiShared.DrawHelpText(\"Other players' textures larger than this size (1k = 1024, 2k = 2048, 4k = 4096 px)") && t.Contains("a 1k clamp keeps eyes at 1024 px"), "421: the (i) texts explain the clamp size and the eye interaction");
    }
    if (cfg != null)
    {
        var t = File.ReadAllText(cfg);
        Expect(t.Contains("public int TextureCapClampPx { get; set; } = 4096;") && t.Contains("Try(nameof(VierAIConfig.TextureCapClampPx), el => target.TextureCapClampPx = el.GetInt32());")
            && t.Contains("public bool TextureCapClamp4K { get; set; } = true;"),
            "421: the clamp size is saved and loaded; an older config keeps the clamp on at 4k (no field = defaults)");
    }
    if (cls != null)
    {
        var t = File.ReadAllText(cls);
        Expect(t.Contains("var clampPx = TextureCapTiers.NormalizeClampPx(cfg.TextureCapClampPx);") && t.Contains("cap = TextureCapTiers.ApplyClamp(cap, clampOn, clampPx);") && !t.Contains("Clamp4KPx"),
            "421: classification uses the chosen clamp size everywhere");
        Expect(t.Contains("public static bool IsProtected(string texGamePath) => TextureCapTiers.IsProtected(texGamePath);") && t.Contains("var isProtected = paths.Exists(IsProtected);")
            && t.Contains("TextureCapTiers.ClampOnlyDecision(isProtected, headerRead, header.Width, header.Height, clampPx)"),
            "421 (419 I-1): clamp-only uses the tested decision with the protected skip");
        Expect(t.Contains("var blockedCap = (!protectedPath && clampOn && scopeAllows) ? clampPx : 0;"), "421: unowned textures get the clamp size unless protected");
    }
    if (cache != null)
    {
        var t = File.ReadAllText(cache);
        Expect(t.Contains(": clamp && cap != TextureCapTiers.Clamp4KPx ? $\"{hash.ToUpperInvariant()}_clamp{cap}\"") && t.Contains("eye ? $\"{hash.ToUpperInvariant()}_eye{cap}\""),
            "421: clamp copies below 4k use HASH_clampN, 4k keeps HASH_4096 (416-420 copies reused)");
        Expect(t.Contains("TextureCapTiers.PickEvictions(files, nowUtc, MaxFolderBytes, MaxCopyAge)") && t.Contains("MaxFolderBytes = 4L * 1024 * 1024 * 1024"), "421 (419 L-3): the downscaled folder is bounded");
    }
    if (svc != null)
    {
        var t = File.ReadAllText(svc);
        Expect(t.Contains("TextureCapTiers.NeedsReapply(applied, wanted, made)") && !t.Contains("var loosened"), "421 (419 L-1): Process reapplies by comparing with what was applied");
        Expect(t.Contains("if (!commit) return result;") && t.Contains("_applied[user.UID] = applied;"), "421 (419 L-1) / 426: every apply that sets the files mod records the caps it really used");
        var n = t.Substring(t.IndexOf("public void NotifySettingsChanged()", StringComparison.Ordinal));
        n = n.Substring(0, n.IndexOf("private void WorkerLoop()", StringComparison.Ordinal));
        Expect(n.Contains("_decisions.Clear();") && n.Contains("_swapped.Clear();") && n.Contains("Enqueue(uid, _live.GetPresent(uid)?.Name ?? uid, map);"),
            "421 (419 I-1) / 426 / 442: NotifySettingsChanged clears the snapshot and the swapped sizes and re-queues each known pair");
        Expect(t.Contains("Cache.EvictAtStartup(DateTime.UtcNow)") && t.IndexOf("Cache.EvictAtStartup", StringComparison.Ordinal) < t.IndexOf("new Thread(WorkerLoop)", StringComparison.Ordinal),
            "421 (419 L-3): eviction runs at startup before the workers start");
    }
    if (about != null)
    {
        var t = File.ReadAllText(about);
        Expect(t.Contains("can clamp textures to a chosen maximum (1k, 2k or 4k)"), "421: the About tab describes the clamp size");
    }
}

// 1.15.6.421 (420 audit F-1): profile pictures decode PNG/JPEG only, first frame, no metadata (ImageSharp 3.2 needs a license key to build)
{
    Expect(ImageTools.PngJpegOnly.SkipMetadata && ImageTools.PngJpegOnly.MaxFrames == 1
        && ImageTools.PngJpegOnly.Configuration.ImageFormats.Select(f => f.Name).OrderBy(n => n).SequenceEqual(new[] { "JPEG", "PNG" }),
        "421 (F-1): the profile picture decoder knows only PNG and JPEG, reads one frame and skips ICC/EXIF metadata");
    using var img = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(64, 32);
    using var jpg = new MemoryStream();
    SixLabors.ImageSharp.ImageExtensions.SaveAsJpeg(img, jpg);
    var png = ImageTools.ConvertJpegToPng(jpg.ToArray());
    Expect(png.Length > 8 && png[1] == (byte)'P' && png[2] == (byte)'N' && png[3] == (byte)'G', "421 (F-1): a JPEG profile picture converts to PNG");
    using (var back = SixLabors.ImageSharp.Image.Load<SixLabors.ImageSharp.PixelFormats.Rgba32>(ImageTools.PngJpegOnly, png))
        Expect(back.Width == 64 && back.Height == 32, "421 (F-1): the PNG decodes with the PNG/JPEG-only options");
    using var bmp = new MemoryStream();
    SixLabors.ImageSharp.ImageExtensions.SaveAsBmp(img, bmp);
    var refused = false;
    try { using var x = SixLabors.ImageSharp.Image.Load<SixLabors.ImageSharp.PixelFormats.Rgba32>(ImageTools.PngJpegOnly, bmp.ToArray()); }
    catch (SixLabors.ImageSharp.UnknownImageFormatException) { refused = true; }
    Expect(refused, "421 (F-1): other formats (BMP here) are not decoded");
}

// 1.15.6.422 (421 audit F-1): the applied file list stands in for the cached data when the cached data is the received data that
// was applied (compared by the received hash, not by the hash of the filtered copy). Models the handler: SetPairCharacterData stores
// the received data, ForkSetApplied stores the filtered copy plus the received hash, the next apply reads the cached copy.
{
    var received = new BaselineFake("H-received", new[] { "sound/dj1.scd", "chara/body.mdl" });
    var filtered = new BaselineFake("H-filtered", new[] { "chara/body.mdl" }); // muted: sounds stripped, so its own hash differs
    var cached = new BaselineFake("H-received", new[] { "sound/dj1.scd", "chara/body.mdl" });
    static BaselineFake Swap(BaselineFake c, BaselineFake a) => c with { Files = a.Files };
    var oldRule = string.Equals(cached.Hash, filtered.Hash, StringComparison.Ordinal) ? Swap(cached, filtered) : cached;
    var baseline = SoundOnlyRefreshRule.AppliedBaseline(cached, cached.Hash, filtered, received.Hash, Swap);
    Expect(oldRule.Files.Length == 2 && baseline != null && baseline.Files.SequenceEqual(new[] { "chara/body.mdl" }),
        "422 (421 F-1): a muted pair's diff baseline is what was applied (the old filtered-hash compare never matched)");
    // the DJ changes track while muted: the new filtered data equals the applied one, so the diff sees no removal and no redraw
    var nextFiltered = new[] { "chara/body.mdl" };
    var removal = SoundOnlyRefreshRule.IsNetSoundRemoval(new[] { baseline!.Files.AsEnumerable() }, new[] { nextFiltered.AsEnumerable() });
    Expect(!removal, "422 (421 F-1): a muted DJ's track change is not a net sound removal against the applied baseline (no full redraw per track)");
    var oldRemoval = SoundOnlyRefreshRule.IsNetSoundRemoval(new[] { oldRule.Files.AsEnumerable() }, new[] { nextFiltered.AsEnumerable() });
    Expect(oldRemoval, "422 (421 F-1): with the old baseline the same track change looked like a removal (the redraw the audit found)");
    Expect(SoundOnlyRefreshRule.AppliedBaseline(cached with { Hash = "H-newer" }, "H-newer", filtered, received.Hash, Swap)!.Files.Length == 2,
        "422 (421 F-1): newer received data than what was applied keeps the cached list");
    Expect(SoundOnlyRefreshRule.AppliedBaseline(cached, cached.Hash, null, received.Hash, Swap) == cached
        && SoundOnlyRefreshRule.AppliedBaseline(cached, cached.Hash, filtered, null, Swap) == cached
        && SoundOnlyRefreshRule.AppliedBaseline<BaselineFake>(null, null, filtered, received.Hash, Swap) == null,
        "422 (421 F-1): nothing applied, no stored hash, or no cache keeps the cached data");
    var forkSrc = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Fork.cs");
    var hndSrc = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs");
    var ft = forkSrc != null ? File.ReadAllText(forkSrc) : "";
    var ht = hndSrc != null ? File.ReadAllText(hndSrc) : "";
    Expect(ft.Contains("_forkAppliedReceivedHash = receivedHash;") && ft.Contains("SoundOnlyRefreshRule.AppliedBaseline(cached, cached?.DataHash.Value, applied, appliedReceivedHash,")
        && !ft.Contains("cached.DataHash.Value, applied.DataHash.Value"),
        "422 (421 F-1): the handler stores the received hash and compares the cached hash with it");
    // 1.15.6.424 (422 audit I-1): the expression itself is pinned: the hash is the RECEIVED data's hash, falling back to the applied copy's
    Expect(ft.Contains("var receivedHash = applied == null ? null : (received ?? applied).DataHash.Value;") && !ft.Contains("var receivedHash = applied == null ? null : applied.DataHash.Value;"),
        "424 (422 I-1): ForkSetApplied stores (received ?? applied).DataHash, not the applied copy's hash (that restores the 421 muted-DJ redraw)");
    var gi = ft.IndexOf("private CharacterData? ForkAppliedBaseline(", StringComparison.Ordinal);
    Expect(gi > 0 && ft.Substring(gi, Math.Min(700, ft.Length - gi)).Contains("appliedReceivedHash"), "424 (422 I-1): the baseline compares against the stored received hash");
    Expect(ht.Contains("ForkSetApplied(dataApplication.CharacterData, dataApplication.ReceivedData);") && ht.Contains("ForkSetApplied(charaData, dataApplication.ReceivedData);")
        && ht.Contains("SetPairCharacterData(dataApplication.ReceivedData ?? charaData);") && ht.Contains("ForkSetApplied(null, null);"),
        "422 (421 F-1): every apply path passes the received data next to the applied copy");
}

// 1.15.6.423: an unmute that arrives while the mute's forced redraw is still running is queued and runs once when it ends.
// Models the handler: one running application id, the gate, and the filter rule the queued run uses (latest state wins).
{
    var sim = new UnmuteSim();
    // mute: its forced redraw starts and is still waiting for the draw
    sim.SetMuted(true); Expect(sim.Request(byUser: false) == "started", "423: the mute starts its own application");
    // unmute 2.6 s later, mute apply still running: queued, not dropped
    sim.SetMuted(false); Expect(sim.Request(byUser: true) == "queued", "423: an unmute during the running mute redraw is queued");
    Expect(sim.End() is { Ran: true, ByUser: true, Redraw: true } && !sim.AppliedMuted,
        "423: when the mute redraw ends, the queued unmute reapply runs once, redraws (filter changed) and restores the sounds");
    Expect(sim.End() is { Ran: false }, "423: the queued reapply runs once, it does not loop");
    // unmute after the mute finished: starts at once
    var s2 = new UnmuteSim();
    s2.SetMuted(true); s2.Request(false); s2.End();
    s2.SetMuted(false); Expect(s2.Request(byUser: true) == "started" && s2.End() is { Ran: false } && !s2.AppliedMuted, "423: an unmute after the mute finished starts at once");
    // rapid mute / unmute / mute: one run, ends muted, no redraw needed (the state is the one already applied)
    var s3 = new UnmuteSim();
    s3.SetMuted(true); s3.Request(false);
    s3.SetMuted(false); s3.Request(true);
    s3.SetMuted(true); Expect(s3.Request(false) == "queued", "423: a second request while busy joins the queue");
    Expect(s3.End() is { Ran: true, Redraw: false } && s3.AppliedMuted && s3.End() is { Ran: false }, "423: rapid mute/unmute/mute ends muted after a single queued run");
    // the skip-redraw option does not change the decision: an unmute is a filter change, which always forces the redraw
    foreach (var skip in new[] { true, false })
        Expect(SoundOnlyRefreshRule.FilterChanged(true, "sig-muted", "sig-unmuted") && !SoundOnlyRefreshRule.IsNetSoundRemoval(new[] { new[] { "vfx/x.avfx" }.AsEnumerable() }, new[] { new[] { "sound/a.scd", "vfx/x.avfx" }.AsEnumerable() }),
            $"423: with skip {(skip ? "on" : "off")} the queued unmute is a filter change (forced redraw), not a sound-only skip");
    var g = new ReapplyAfterCurrent();
    Expect(!g.TryTake(out _, out _) && !g.Pending, "423: nothing queued, nothing to run");
    g.Queue(false); g.Queue(true); g.Queue(false);
    Expect(g.TryTake(out var gu, out var gf) && gu && gf && !g.TryTake(out _, out _), "423: queued requests collapse into one run and keep 'by user'");
    // 1.15.6.424 (423 audit I-1): the by-user flag does not leak into the next batch
    g.Queue(true); g.TryTake(out _, out _); g.Queue(false); 
    Expect(g.TryTake(out var gu2, out _) && !gu2, "424 (423 I-1): queue(by user), take, queue(not by user), take -> not by user");
    // 1.15.6.424 (423 audit I-3): the requested force is OR-ed, not always forced
    g.Queue(false, force: false);
    Expect(g.TryTake(out _, out var f1) && !f1, "424 (423 I-3): a non-forced request stays non-forced when it runs");
    g.Queue(false, force: false); g.Queue(false, force: true); g.Queue(false, force: false);
    Expect(g.TryTake(out _, out var f2) && f2, "424 (423 I-3): one forced request among collapsed ones makes the run forced");
    g.Queue(true, force: true); g.TryTake(out _, out _); g.Queue(false, force: false);
    Expect(g.TryTake(out _, out var f3) && !f3, "424 (423 I-3): the force flag is reset after a take");
    Expect(!typeof(ReapplyAfterCurrent).GetMethods().Any(mi => mi.Name == "Clear"), "424 (423 I-4): the unused Clear() is gone");

    var hs = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs");
    var ms = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationManager.cs");
    var ps = FindSource("PlayerSync", "PlayerData", "Pairs", "Pair.cs");
    var us = FindSource("PlayerSync", "Services", "UnmuteSoundRestore.cs");
    var h = hs != null ? File.ReadAllText(hs) : ""; var m = ms != null ? File.ReadAllText(ms) : ""; var p = ps != null ? File.ReadAllText(ps) : ""; var u = us != null ? File.ReadAllText(us) : "";
    var end = h.IndexOf("public void EndDataApplcation(Guid appId)", StringComparison.Ordinal);
    Expect(end > 0 && h.IndexOf("runQueued = _psyncReapplyAfterCurrent.TryTake(out queuedByUser, out queuedForce, out queuedLight, out queuedCapRefresh);", end, StringComparison.Ordinal) > end
        && h.Contains("if (runQueued) PSyncRunQueuedReapply(queuedByUser, queuedForce, queuedLight, queuedCapRefresh);") && h.Contains("if (byUser) ForkBypassDebounceOnce();")
        && h.Contains("Mediator.Publish(new ReapplyCachedPairDataMessage(Pair, Force: force, Caller: byUser ? \"QueuedUserReapply\" : \"QueuedReapply\", Light: light, CapRefresh: capRefresh));"),
        "423/440: ending an application runs the queued reapply once, with the queued force/light/capRefresh, with the user flags set again");
    Expect(m.Contains("if (pair.QueueReapplyIfBusy(force, light, capRefresh))") && !m.Contains("another application is already running!\",\n                        applicationBase, pair.PairUIDName);\n\n                    break;"),
        "423/440: a cached reapply refused by a running application is queued with force/light/capRefresh, not dropped");
    Expect(p.Contains("if (DataHandler?.PSyncQueueReapplyIfBusy(byUser: true) == true) return true;") && p.Contains("public bool ReapplyCachedDataByUser()"),
        "423: a user reapply (unmute) while busy is queued as a user reapply");
    Expect(u.Contains("if (!pair.ReapplyCachedDataByUser()) _last.TryRemove(uid, out _);"), "423: the unmute restore does not count a reapply that could not run");
    // 1.15.6.424 (423 audit I-1): pin the handler-level guards and arguments the audit's mutants removed
    {
        var qi = h.IndexOf("public bool PSyncQueueReapplyIfBusy(", StringComparison.Ordinal);
        var qb = qi > 0 ? h.Substring(qi, Math.Min(900, h.Length - qi)) : "";
        Expect(qb.Contains("if (_psyncDisposed) return false;") && qb.Contains("var user = byUser ?? Volatile.Read(ref _forkUserReapplyPending) == 1;"),
            "424 (423 I-1): queueing is refused once the handler is disposed, and 'by user' defaults to the pending user flag");
        var idle = qb.IndexOf("if (_runningApplicationId == null) return false;", StringComparison.Ordinal);
        var queue = qb.IndexOf("_psyncReapplyAfterCurrent.Queue(user, force, light, capRefresh);", StringComparison.Ordinal);
        Expect(idle > 0 && queue > idle, "424/440 (423 I-1): with nothing running nothing is queued (returns false before the queue call)");
        var ri = h.IndexOf("private void PSyncRunQueuedReapply(bool byUser, bool force, bool light, bool capRefresh)", StringComparison.Ordinal);
        var rb = ri > 0 ? h.Substring(ri, Math.Min(900, h.Length - ri)) : "";
        Expect(rb.Contains("if (_psyncDisposed) return;") && rb.Contains("Mediator.Publish(new ReapplyCachedPairDataMessage(Pair, Force: force, Caller:") && rb.Contains("Light: light, CapRefresh: capRefresh") && !rb.Contains("Force: true"),
            "424/440 (423 I-1/I-3): the queued run checks disposal and publishes with the queued force/light/capRefresh, not always Force: true");
        var mi2 = m.IndexOf("the other application just ended; retrying", StringComparison.Ordinal);
        var mb = mi2 > 0 ? m.Substring(mi2, Math.Min(260, m.Length - mi2)) : "";
        Expect(mb.Contains("continue;") && !mb.Contains("break;"), "424 (423 I-1): when the other application just ended the cached reapply retries (continue), it does not stop");
        Expect(m.Contains("if (pair.QueueReapplyIfBusy(force, light, capRefresh))"), "424/440 (423 I-3): the manager passes the requested force/light/capRefresh to the queue");
        var ci = p.IndexOf("public bool ReapplyCachedDataByUser()", StringComparison.Ordinal);
        var cb = ci > 0 ? p.Substring(ci, Math.Min(500, p.Length - ci)) : "";
        Expect(cb.Contains("if (!HasCachedData) return false;"), "424 (423 I-1): a user reapply with nothing cached does nothing and says so");
        // 1.15.6.424 (423 audit I-2): a reapply that stops early must not leave the user flags armed
        Expect(m.Contains("pair?.ClearUserReapplyFlags(); // 1.15.6.424 (423 audit I-2)") && m.Contains("pair.ClearUserReapplyFlags(); // 1.15.6.424 (423 audit I-2)"),
            "424 (423 I-2): the not-visible and held early exits clear the user reapply flags");
        var fi = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Fork.cs");
        var fk = fi != null ? File.ReadAllText(fi) : "";
        Expect(fk.Contains("public void ForkClearUserReapplyFlags() { Interlocked.Exchange(ref _forkBypassDebounceOnce, 0); Interlocked.Exchange(ref _forkUserReapplyPending, 0); Interlocked.Exchange(ref _psyncSilenceRedrawOnce, 0); Interlocked.Exchange(ref _psyncReapplyRedrawOnce, 0); }"),
            "424/426/440: clearing resets the debounce bypass, the full-restart flag, the blacklist silence redraw and the one-shot reapply redraw");
    }
}

// 1.15.6.422: ImageSharp 3.2 (fixed advisories) with the build-time key from the environment only; PNG/JPEG-only decode stays
{
    var csproj = FindSource("PlayerSync", "PlayerSync.csproj");
    var props = FindSource("Directory.Build.props");
    var ignore = FindSource(".gitignore");
    Expect(csproj != null && File.ReadAllText(csproj).Contains("<PackageReference Include=\"SixLabors.ImageSharp\" Version=\"3.2.1\" />"),
        "422: the plugin references ImageSharp 3.2.1");
    Expect((System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(SixLabors.ImageSharp.Image).Assembly)?.InformationalVersion ?? "").StartsWith("3.2.", StringComparison.Ordinal), "422: the tests run against ImageSharp 3.2 or later");
    Expect(props != null && File.ReadAllText(props).Contains("<SixLaborsLicenseKey>$(SIXLABORS_LICENSE_KEY)</SixLaborsLicenseKey>"),
        "422: the Six Labors key comes from SIXLABORS_LICENSE_KEY, not from a file in the repo");
    Expect(ignore != null && File.ReadAllText(ignore).Contains("*.lic"), "422: license files are git-ignored");
    var imageTools = FindSource("PlayerSync", "Utils", "ImageTools.cs");
    var editProfile = FindSource("PlayerSync", "UI", "EditProfileUi.cs");
    Expect(imageTools != null && editProfile != null && File.ReadAllText(editProfile).Contains("Image.Load<Rgba32>(ImageTools.PngJpegOnly, pngBytes)"),
        "422: profile pictures still decode with the PNG/JPEG-only, no-metadata options");
}

// 1.15.6.424: "Prioritize players playing a whitelisted sound": a player whose data holds a whitelisted sound downloads in the top tier
{
    static bool IsWl(string path) => path.Contains("bpmloop", StringComparison.OrdinalIgnoreCase) || path.Contains("djset", StringComparison.OrdinalIgnoreCase);
    // classifier: on/off, whitelist hit/miss
    Expect(PriorityTiers.Classify(false, false, false, false, whitelistedSound: true) == PriorityTiers.Listed, "424: a whitelisted sound puts an unknown player in the top tier");
    Expect(PriorityTiers.Classify(false, false, false, false) == PriorityTiers.Everyone && PriorityTiers.Classify(false, false, false, false, whitelistedSound: false) == PriorityTiers.Everyone,
        "424: without the whitelisted sound (option off or no sound) the tier is unchanged");
    Expect(PriorityTiers.Classify(false, true, false, false, true) == PriorityTiers.Listed && PriorityTiers.Classify(false, false, true, true, true) == PriorityTiers.Listed,
        "424: the whitelisted sound beats friend, party and direct sync");
    Expect(PriorityTiers.Classify(false, true, false, false) == PriorityTiers.InGameFriend && PriorityTiers.Classify(false, false, true, false) == PriorityTiers.PartyMember
        && PriorityTiers.Classify(false, false, false, true) == PriorityTiers.DirectSync && PriorityTiers.Classify(true, false, false, false) == PriorityTiers.Listed,
        "424: the four existing classes classify as before");
    Expect(PriorityTiers.Classify(false, false, false, false, true) == 0, "424: the top tier is tier 0, no new tier (the per-tier slot shares stay five)");
    // data -> paths
    var paths = WhitelistedSoundPriority.ScdPathsOf(new IEnumerable<string>?[]
    {
        new[] { "sound/dj/Track1.SCD", "chara/a.mdl" }, null, new[] { "sound/voice/x.scd", "" }, new[] { "vfx/e.avfx" },
    });
    Expect(paths.Count == 2 && paths.Contains("sound/dj/track1.scd") && paths.Contains("SOUND/VOICE/X.SCD") && !paths.Contains("chara/a.mdl"), "424: only .scd game paths are kept, any case");
    // whitelist hit / miss
    var miss = WhitelistedSoundPriority.ScdPathsOf(new IEnumerable<string>?[] { new[] { "sound/voice/x.scd" } });
    var hit = WhitelistedSoundPriority.ScdPathsOf(new IEnumerable<string>?[] { new[] { "sound/voice/x.scd", "sound/dj/BPMLoop_01.scd" } });
    Expect(!WhitelistedSoundPriority.AnyWhitelisted(miss, IsWl) && WhitelistedSoundPriority.AnyWhitelisted(hit, IsWl) && !WhitelistedSoundPriority.AnyWhitelisted(null, IsWl)
        && !WhitelistedSoundPriority.AnyWhitelisted(new HashSet<string>(), IsWl), "424: whitelist hit and miss (same word match as the Noises whitelist; no sounds and no data are a miss)");
    // state: a player's data comes in, changes, leaves
    var pair = new WhitelistedSoundPriority();
    Expect(!pair.Has("w1", IsWl), "424: a player with no data has no whitelisted sound");
    Expect(!pair.Set(miss, "w1", IsWl) && !pair.Has("w1", IsWl), "424: data without a whitelisted sound: no change, not prioritized");
    Expect(pair.Set(hit, "w1", IsWl) && pair.Has("w1", IsWl), "424: data with a whitelisted sound turns the priority on and reports a change (waiting downloads are re-tiered)");
    Expect(!pair.Set(hit, "w1", IsWl) && pair.Has("w1", IsWl), "424: the next data with the same answer reports no change");
    Expect(pair.Set(miss, "w1", IsWl) && !pair.Has("w1", IsWl), "424: the next data without the sound drops the priority and reports a change (fallback)");
    pair.Set(hit, "w1", IsWl); pair.Set(null, "w1", IsWl);
    Expect(!pair.Has("w1", IsWl), "424: data cleared (pair gone) drops the priority");
    // an edited whitelist is picked up without new data, and the answer is cached per signature
    var calls = 0; bool Wl2(string x) { calls++; return x.Contains("voice", StringComparison.OrdinalIgnoreCase); }
    pair.Set(miss, "w1", IsWl);
    Expect(!pair.Has("w1", Wl2) && calls == 0, "424: an unchanged whitelist answers from the cache without re-matching");
    Expect(pair.Has("w2", Wl2) && calls > 0, "424: a changed whitelist re-matches the same data (a new whitelist word applies without new data)");
    pair.Clear(); Expect(!pair.Has("w2", Wl2), "424: Clear forgets the data");
    // promotion of waiting downloads and fallback: a file two players need is waiting at their best tier; the whitelist answer re-tiers it
    var dj = new WhitelistedSoundPriority();
    var other = new WhitelistedSoundPriority();
    bool optionOn = true;
    int TierOf(string who) => PriorityTiers.Classify(false, who == "friend", false, who == "direct", optionOn && (who == "dj" ? dj : other).Has("w1", IsWl));
    var waiting = new Dictionary<string, string[]> { ["fileA"] = new[] { "dj", "stranger" }, ["fileB"] = new[] { "stranger" }, ["fileC"] = new[] { "dj", "friend" } };
    int[] Tiers() => waiting.Values.Select(l => PriorityTiers.BestOf(l, TierOf)).ToArray();
    Expect(Tiers().SequenceEqual(new[] { 4, 4, 1 }), "424: before the DJ's data arrives: strangers wait in the last tier, a friend's file in the friend tier");
    dj.Set(hit, "w1", IsWl);
    Expect(Tiers().SequenceEqual(new[] { 0, 4, 0 }), "424: when the DJ's data holds a whitelisted sound, every waiting file the DJ needs jumps to the top tier (promotion), others stay");
    optionOn = false;
    Expect(Tiers().SequenceEqual(new[] { 4, 4, 1 }), "424: with the option off the same data changes nothing");
    optionOn = true;
    dj.Set(miss, "w1", IsWl);
    Expect(Tiers().SequenceEqual(new[] { 4, 4, 1 }), "424: when their next data has no whitelisted sound they fall back to their normal tier");
    Expect(PriorityTiers.BestOf(Array.Empty<string>(), TierOf) == PriorityTiers.Everyone, "424: a file nobody needs is the last tier");

    // wiring pins
    var cfgF = FindSource("PlayerSync", "Services", "VierAIConfig.cs");
    var uiF = FindSource("PlayerSync", "UI", "Components", "NoiseFilterEditor.cs");
    var qF = FindSource("PlayerSync", "WebAPI", "Files", "DownloadPriorityQueue.cs");
    var hF = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs");
    var pF = FindSource("PlayerSync", "PlayerData", "Pairs", "Pair.cs");
    var wF = FindSource("PlayerSync", "WebAPI", "Files", "WhitelistedSoundPriority.cs");
    Expect(cfgF != null && uiF != null && qF != null && hF != null && pF != null && wF != null, "424 sources found");
    if (cfgF != null && uiF != null && qF != null && hF != null && pF != null && wF != null)
    {
        var c = File.ReadAllText(cfgF); var u = File.ReadAllText(uiF); var q = File.ReadAllText(qF); var hh = File.ReadAllText(hF); var pp = File.ReadAllText(pF); var w = File.ReadAllText(wF);
        // config: off by default, an older config (no field) loads as off, saved and reloaded
        Expect(c.Contains("public bool NoisesPrioritizeWhitelistedSound { get; set; } = false;"), "424: the option is off by default");
        Expect(c.Contains("Try(nameof(VierAIConfig.NoisesPrioritizeWhitelistedSound), el => target.NoisesPrioritizeWhitelistedSound = el.GetBoolean());"), "424: the option is read back from the settings file (RoundTripSelfCheck covers the bool)");
        var tryFn = c.IndexOf("void Try(string name, Action<JsonElement> apply)", StringComparison.Ordinal);
        Expect(tryFn > 0 && c.IndexOf("if (!root.TryGetProperty(name, out var el)) return;", tryFn, StringComparison.Ordinal) > tryFn,
            "424: a config from 423 without the field keeps the default (off)");
        Expect(c.Contains("public bool NoisesAutoUnmuteWhitelisted { get; set; } = false;") && c.Contains("public bool SkipRedrawOnSoundOnlyChanges { get; set; } = false;"),
            "424: the auto-unmute default and the DJ skip-redraw default are untouched");
        // UI: directly under the auto-unmute option, indented, label and help text
        var au = u.IndexOf("\"Auto-unmute when a muted player plays a whitelisted sound##\"", StringComparison.Ordinal);
        var pr = u.IndexOf("\"Prioritize players playing a whitelisted sound##\"", StringComparison.Ordinal);
        var rs = u.IndexOf("ImGui.Button(\"Reset lists##\"", StringComparison.Ordinal);
        Expect(au > 0 && pr > au && rs > pr, "424: the checkbox sits right under the auto-unmute option, before the Reset lists button");
        Expect(u.Substring(Math.Max(0, pr - 200), 200).Contains("using (ImRaii.PushIndent())"), "424: the checkbox is indented like a sub-option");
        Expect(u.Contains("ui.DrawHelpText(\"Whitelist DJ tracks and ensure DJs load fast.") && u.Contains("cfg.NoisesPrioritizeWhitelistedSound = prioritize;")
            && u.Contains("DownloadPriorityQueue.Instance?.Retier(\"the whitelisted sound priority option changing\");"),
            "424: (i) help text, stores the option and re-tiers waiting downloads at once");
        // queue: top tier with option on AND flag (443: pair-level boost as well as per-file .scd SoundBoost); re-tier uses the same function
        Expect(q.Contains("PriorityTiers.PairSoundBoost(cfg.NoisesPrioritizeWhitelistedSound, () => pair.PSyncHasWhitelistedSound)")
            && q.Contains("PriorityTiers.SoundBoost(cfg.NoisesPrioritizeWhitelistedSound, () => pair.PSyncIsSoundFile(fileHash), () => pair.PSyncHasWhitelistedSound)")
            && q.Contains("pair.IsDirectlyPaired && !pair.IsOneSidedPair, whitelistedSound);")
            && q.Contains("return PriorityTiers.BestOf(pairs, p => GetTier(p, key));"), "424/425/443: the queue classifies with pair-level and per-file whitelisted sound boost and re-tiers with the same rule");
        // handler: the paths are taken from the received data before any download of it, on every data and on data reset
        var ni = hh.IndexOf("PSyncNoteIncomingSounds(characterData);", StringComparison.Ordinal);
        var ns = hh.IndexOf("PSyncNoteStripSignature(characterData);", StringComparison.Ordinal);
        Expect(ni > 0 && ns > ni && hh.Contains("PSyncNoteIncomingSounds(null);"), "424: the sound paths are noted from the received data when it arrives and cleared with the data");
        Expect(hh.Contains("if (on) MareSynchronos.WebAPI.Files.DownloadPriorityQueue.Instance?.Retier(") && hh.Contains("Logger.LogInformation(\"Priority: {pair} {state} a whitelisted sound in their data"),
            "424: a change re-tiers waiting downloads (only when the option is on) and is logged");
        Expect(pp.Contains("public bool PSyncHasWhitelistedSound => DataHandler?.PSyncHasWhitelistedSound ?? false;"), "424: Pair exposes the flag");
        // priority only: nothing in the new helper touches permissions, mutes or applied data
        Expect(!w.Contains("Permission") && !w.Contains("Mute") && !w.Contains("ToggleMute") && !w.Contains("Mediator") && !w.Contains("Apply"), "424: the helper is priority only (no permission, mute or apply code)");
    }
}

// 424: Noises playing list: rows whose sounds the blacklist stripped (blocked state, fade timer, drop)
{
    const string sig = "sound/a/djbanned.scd|sound/b/other.scd";
    Expect(StrippedSounds.IsStripped(sig, "sound/a/djbanned.scd") && StrippedSounds.IsStripped(sig, "Sound/A/DJBanned.scd"), "424: a path in the applied strip signature is stripped (case-insensitive)");
    Expect(!StrippedSounds.IsStripped(sig, "sound/a/djban.scd") && !StrippedSounds.IsStripped(sig, "sound/a/djbanned.scd.x"), "424: only whole paths match (no partial match)");
    Expect(!StrippedSounds.IsStripped(null, "sound/a/djbanned.scd") && !StrippedSounds.IsStripped("", "sound/a/djbanned.scd") && !StrippedSounds.IsStripped(sig, null) && !StrippedSounds.IsStripped(sig, ""),
        "424: nothing applied yet, stripping off or no path never blocks");
    Expect(StrippedSounds.AllStripped(new[] { "sound/a/djbanned.scd", "sound/b/other.scd" }, sig), "424: every flagged sound stripped -> blocked");
    Expect(!StrippedSounds.AllStripped(new[] { "sound/a/djbanned.scd", "sound/c/live.scd" }, sig), "424: one sound still playing -> not blocked");
    Expect(!StrippedSounds.AllStripped(Array.Empty<string>(), sig) && !StrippedSounds.AllStripped(new[] { "sound/a/djbanned.scd" }, null), "424: no flagged sounds, or nothing stripped -> not blocked");
    var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    var recent = new List<(string, DateTimeOffset)>
    {
        ("sound/a/djbanned.scd", now.AddSeconds(-3)),
        ("sound/c/live.scd", now.AddSeconds(-30)),
        ("sound/z/old.scd", now.AddSeconds(-200)),
    };
    // state began 40 s ago: the live sound belongs to the state, the old one does not
    var flagged = StrippedSounds.FlaggedPaths(recent, now.AddSeconds(-40), now, 2.5, 10);
    Expect(flagged.Count == 2 && flagged.Contains("sound/c/live.scd") && !flagged.Contains("sound/z/old.scd"), "424: flagged = newest plus the sounds of the current state, not older ones");
    Expect(!StrippedSounds.AllStripped(flagged, sig), "424: a live sound in the same state keeps the row unblocked");
    var onlyBanned = StrippedSounds.FlaggedPaths(recent, now.AddSeconds(-10), now, 2.5, 10);
    Expect(onlyBanned.Count == 1 && StrippedSounds.AllStripped(onlyBanned, sig), "424: only the stripped sound in the current state -> blocked");
    var staleNewest = StrippedSounds.FlaggedPaths(new List<(string, DateTimeOffset)> { ("sound/a/djbanned.scd", now.AddSeconds(-50)) }, now.AddSeconds(-5), now, 2.5, 10);
    Expect(staleNewest.Count == 1 && StrippedSounds.AllStripped(staleNewest, sig), "424: the newest sound is always flagged, even when it is older than the current state");
    Expect(!StrippedSounds.ShouldDrop(now, now.AddSeconds(StrippedSounds.BlockedLingerSeconds - 0.1)) && StrippedSounds.ShouldDrop(now, now.AddSeconds(StrippedSounds.BlockedLingerSeconds)),
        "424: a blocked row is dropped after the linger time");
    Expect(StrippedSounds.BlockedTitle == "Blocked (blacklisted)" && StrippedSounds.BlockedDetail == "Sound removed, not playing", "424: blocked row texts");

    var ph = FindSource("PlayerSync", "PlayerData", "Handlers", "PairHandler.cs");
    var bl = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Blacklist.cs");
    var nm = FindSource("PlayerSync", "UI", "NoiseMakersUi.cs");
    if (ph != null && bl != null && nm != null)
    {
        var p = File.ReadAllText(ph).Replace("\r\n", "\n");
        var b = File.ReadAllText(bl).Replace("\r\n", "\n");
        var n = File.ReadAllText(nm).Replace("\r\n", "\n");
        // (2) a load of a stripped path returns before it can record a failure or restart a fade
        var start = p.IndexOf("private void ApplySoundLoad(", StringComparison.Ordinal);
        var body = start < 0 ? "" : p.Substring(start);
        var gate = body.IndexOf("if (Pair.PSyncIsStrippedPath(gamePath))", StringComparison.Ordinal);
        var failIdx = body.IndexOf("SoundActivity.OnSoundLoadFailed(", StringComparison.Ordinal);
        var loadIdx = body.IndexOf("SoundActivity.OnSoundLoaded(", StringComparison.Ordinal);
        Expect(gate > 0 && gate < failIdx && gate < loadIdx, "424: a stripped path is checked before a failed or successful load is recorded (it never restarts the fade timer)");
        var gateEnd = body.IndexOf("\n        }", gate, StringComparison.Ordinal);
        Expect(gate > 0 && body.Substring(gate, gateEnd - gate).Contains("return;"), "424: the stripped-path load returns without touching the state");
        Expect(b.Contains("=> PSyncBlacklistStripActive() && PSyncIsBlacklistedScd(gamePath) && StrippedSounds.IsStripped(PSyncAppliedStripSignature, gamePath);"),
            "424: stripped = strip active, still blacklisted under the current filter, and in the applied signature");
        Expect(n.Contains("if (IsBlockedRow(pair, now))") && n.Contains("if (StrippedSounds.ShouldDrop(blockedSince, now)) continue;") && n.Contains("_blockedRows.Add(uid);"),
            "424: the Noises window marks blocked rows and drops them after the linger time");
        Expect(n.Contains("var glow = blocked ? null : NoiseGlow.ColorFor(") && n.Contains("(blocked)") && n.Contains("StrippedSounds.BlockedTitle + \"\\n\" + StrippedSounds.BlockedDetail"),
            "424: a blocked row has no red glow, is dimmed and says why in its tooltip");
        Expect(!File.ReadAllText(FindSource("PlayerSync", "Services", "StrippedSounds.cs")!).Contains("Permission"), "424: the stripped-sound helper touches no permission or mute code");
    }
}


// 425: a blacklist edit silences players already playing a newly blocked sound; sound-only DJ boost; 424 audit I-1, I-2, I-4
{
    var off = new StrippedSounds.FilterState(false, new[] { "bpm" }, new[] { "suck" });
    var none = new StrippedSounds.FilterState(true, new[] { "bpm" }, Array.Empty<string>());
    var suck = new StrippedSounds.FilterState(true, new[] { "bpm" }, new[] { "suck" });
    var suckSchlop = new StrippedSounds.FilterState(true, new[] { "bpm" }, new[] { "suck", "schlop" });
    Expect(StrippedSounds.IsBlockedUnder(suck, "vfx/bonefactor/Suck7.scd") && StrippedSounds.IsBlockedUnder(suck, "sound/x/SUCK1.SCD"), "425: a blacklist word in the file name blocks the sound (any case)");
    Expect(!StrippedSounds.IsBlockedUnder(off, "vfx/bonefactor/suck7.scd"), "425: nothing is blocked with auto-mute blacklisted off");
    Expect(!StrippedSounds.IsBlockedUnder(suck, "sound/suck/track.scd") && !StrippedSounds.IsBlockedUnder(suck, "vfx/suck7.avfx") && !StrippedSounds.IsBlockedUnder(suck, null) && !StrippedSounds.IsBlockedUnder(suck, ""),
        "425: only .scd files, and only the file name counts (a folder named like the word does not block)");
    Expect(!StrippedSounds.IsBlockedUnder(suck, "sound/dj/bpm_suck_mix.scd"), "425: the whitelist wins over the blacklist");
    // the t942 case: "suck" added while two players are playing suck sounds
    var playerA = new[] { "vfx/bonefactor/suck7.scd", "vfx/bonefactor/suck8.scd", "vfx/bonefactor/suck9.scd", "sound/voice/hi.scd" };
    var playerB = new[] { "vfx/bonefactor/suck1.scd", "vfx/bonefactor/suck2.scd", "vfx/bonefactor/suck3.scd" };
    var playerC = new[] { "sound/voice/hi.scd", "sound/dj/bpm_loop.scd" };
    Expect(StrippedSounds.NewlyBlocked(playerA, none, suck).Count == 3 && StrippedSounds.NewlyBlocked(playerB, none, suck).Count == 3,
        "425: adding a word finds every player whose sounds it newly blocks (they are re-applied with a redraw at once)");
    Expect(StrippedSounds.NewlyBlocked(playerC, none, suck).Count == 0, "425: a player with no matching sound is left alone (no redraw)");
    Expect(StrippedSounds.NewlyBlocked(playerA, suck, suckSchlop).Count == 0, "425: adding an unrelated word does not redraw players whose sounds were already blocked");
    Expect(StrippedSounds.NewlyBlocked(playerA, suck, none).Count == 0, "425: removing a word blocks nothing new (the sound comes back through the normal outdated reapply)");
    Expect(StrippedSounds.NewlyBlocked(playerA, off, suck).Count == 3, "425: turning auto-mute blacklisted on silences players already playing blacklisted sounds");
    Expect(StrippedSounds.NewlyBlocked(new[] { "sound/dj/bpm_suck.scd" }, new StrippedSounds.FilterState(true, new[] { "bpm" }, new[] { "suck" }), new StrippedSounds.FilterState(true, Array.Empty<string>(), new[] { "suck" })).Count == 1,
        "425: removing the whitelist word that protected a blacklisted sound newly blocks it");
    Expect(StrippedSounds.NewlyBlocked(null, none, suck).Count == 0, "425: a player without sounds has nothing to silence");

    // B8 (424 audit I-4): the blocked-since prune
    var since = new Dictionary<string, int> { ["a"] = 1, ["b"] = 2, ["c"] = 3 };
    var scratch = new List<string> { "stale" };
    Expect(StrippedSounds.PruneUnseen(since, new HashSet<string> { "b" }, scratch) == 2 && since.Count == 1 && since.ContainsKey("b"),
        "425: a row not blocked this frame loses its blocked-since time (a later block starts a fresh linger time)");
    Expect(StrippedSounds.PruneUnseen(since, new HashSet<string> { "b" }, scratch) == 0 && since.Count == 1, "425: rows still blocked keep their time");
    Expect(StrippedSounds.PruneUnseen(new Dictionary<string, int>(), new HashSet<string>(), scratch) == 0, "425: nothing to prune");

    // L-2: only the DJ's sound files get the top tier
    var hashes = WhitelistedSoundPriority.ScdHashesOf(new (IEnumerable<string>?, string?)[]
    {
        (new[] { "sound/dj/bpm_loop.scd" }, "HSCD1"), (new[] { "chara/a.mdl", "sound/x/Y.SCD" }, "hscd2"), (new[] { "chara/a.mdl" }, "HMDL"),
        (null, "HNULL"), (new[] { "sound/z.scd" }, null), (new[] { "sound/z.scd" }, ""),
    });
    // 1.15.6.426 (425 audit L-1): a hash with any non-.scd game path (hscd2 is also an .mdl) is not a sound file
    Expect(hashes.Count == 1 && hashes.Contains("hscd1") && !hashes.Contains("HSCD2") && !hashes.Contains("HMDL") && !hashes.Contains("HNULL"),
        "425/426 L-1: the sound file hashes are the files whose game paths are all .scd (any case), nothing else");
    bool IsWl425(string x) => x.Contains("bpm", StringComparison.OrdinalIgnoreCase);
    var djState = new WhitelistedSoundPriority();
    var djPaths = WhitelistedSoundPriority.ScdPathsOf(new IEnumerable<string>?[] { new[] { "sound/dj/bpm_loop.scd" } });
    Expect(!djState.IsSoundFile("HSCD1"), "425: no data, no sound files");
    djState.Set(djPaths, "w1", IsWl425, hashes);
    Expect(djState.IsSoundFile("HSCD1") && !djState.IsSoundFile("HMDL") && !djState.IsSoundFile(null) && !djState.IsSoundFile(""), "425: a download hash is a sound file only when it is one of their .scd files");
    djState.Clear(); Expect(!djState.IsSoundFile("HSCD1"), "425: Clear forgets the sound files");
    djState.Set(djPaths, "w1", IsWl425, hashes);
    var boostCalls = 0;
    bool Wl() { boostCalls++; return true; }
    Expect(PriorityTiers.SoundBoost(true, () => true, () => true) && !PriorityTiers.SoundBoost(true, () => false, () => true) && !PriorityTiers.SoundBoost(false, () => true, () => true)
        && !PriorityTiers.SoundBoost(true, () => true, () => false), "425: boost = option on AND a sound file AND a whitelisted sound in their data");
    Expect(!PriorityTiers.SoundBoost(false, () => true, Wl) && !PriorityTiers.SoundBoost(true, () => false, Wl) && boostCalls == 0, "425: the whitelist match runs only for a sound file with the option on");
    int FileTier(string file) => PriorityTiers.Classify(false, false, false, false, PriorityTiers.SoundBoost(true, () => djState.IsSoundFile(file), () => djState.Has("w1", IsWl425)));
    Expect(FileTier("HSCD1") == 0 && FileTier("HMDL") == PriorityTiers.Everyone, "425: the DJ's sound file goes to the top tier, their model stays in their normal tier");

    // I-1: Has() re-match never overwrites a newer Set()
    var raced = new WhitelistedSoundPriority();
    var oldPaths = WhitelistedSoundPriority.ScdPathsOf(new IEnumerable<string>?[] { new[] { "sound/a/bpm_old.scd" } });
    var newPaths = WhitelistedSoundPriority.ScdPathsOf(new IEnumerable<string>?[] { new[] { "sound/a/plain.scd" } });
    raced.Set(oldPaths, "w1", IsWl425);
    var inMatch = false;
    bool RacingWl(string x)
    {
        if (!inMatch) { inMatch = true; raced.Set(newPaths, "w2", IsWl425); } // new data lands while Has() re-matches the old paths
        return IsWl425(x);
    }
    Expect(!raced.Has("w2", RacingWl), "425 I-1: a Set() during the re-match wins (the answer is for the new data)");
    Expect(!raced.Has("w2", _ => throw new InvalidOperationException()), "425 I-1: the newer state is kept and answers from its cache");
    var flip = new WhitelistedSoundPriority();
    flip.Set(oldPaths, "w1", _ => false);
    Expect(!flip.Set(oldPaths, "w2", IsWl425) && flip.Has("w2", IsWl425), "425: same data after a whitelist edit is no change for Set (the edit itself re-tiers), compared under the new whitelist, not a stale cached answer");
    Expect(flip.Set(newPaths, "w2", IsWl425) && !flip.Has("w2", IsWl425), "425: new data without the sound is a change");

    var q425 = FindSource("PlayerSync", "WebAPI", "Files", "DownloadPriorityQueue.cs");
    var nf425 = FindSource("PlayerSync", "Services", "NoiseFilter.cs");
    var nm425 = FindSource("PlayerSync", "UI", "NoiseMakersUi.cs");
    var p425 = FindSource("PlayerSync", "PlayerData", "Pairs", "Pair.cs");
    var bl425 = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Blacklist.cs");
    var fm425 = FindSource("PlayerSync", "WebAPI", "Files", "FileDownloadManager.cs");
    var ph425 = FindSource("PlayerSync", "PlayerData", "Handlers", "PairHandler.cs");
    Expect(q425 != null && nf425 != null && nm425 != null && p425 != null && bl425 != null && fm425 != null && ph425 != null, "425 sources found");
    if (q425 != null && nf425 != null && nm425 != null && p425 != null && bl425 != null && fm425 != null && ph425 != null)
    {
        var q = File.ReadAllText(q425).Replace("\r\n", "\n");
        var nf = File.ReadAllText(nf425).Replace("\r\n", "\n");
        var nm = File.ReadAllText(nm425).Replace("\r\n", "\n");
        var pp = File.ReadAllText(p425).Replace("\r\n", "\n");
        var bl = File.ReadAllText(bl425).Replace("\r\n", "\n");
        var fm = File.ReadAllText(fm425).Replace("\r\n", "\n");
        var ph = File.ReadAllText(ph425).Replace("\r\n", "\n");
        // item 1 wiring
        var pub = nf.IndexOf("VierAIConfigStore.MarkDirty();\n        // 1.15.6.425", StringComparison.Ordinal);
        Expect(pub > 0 && nf.IndexOf("try { listener(whitelist); }", pub, StringComparison.Ordinal) > pub, "425: Publish raises Changed after storing the list, each listener guarded");
        Expect(nm.Contains("NoiseFilter.Changed += OnNoiseFilterChanged;") && nm.Contains("NoiseFilter.Changed -= OnNoiseFilterChanged;"), "425: the Noises window acts on a list edit at once and unsubscribes on dispose");
        var nb = nm.IndexOf("StrippedSounds.NewlyBlocked(pair.PSyncSoundPathsForBlacklist(), before.Value, state)", StringComparison.Ordinal);
        var sn = nb > 0 ? nm.IndexOf("pair.PSyncSilenceBlacklistedNow();", nb, StringComparison.Ordinal) : -1;
        var od = sn > 0 ? nm.IndexOf("if (pair.PSyncBlacklistStripOutdated())", sn, StringComparison.Ordinal) : -1;
        Expect(nb > 0 && sn > nb && od > sn, "425: newly blocked players are silenced now; the outdated reapply stays for removals");
        Expect(nm.Contains("if (first || pair.UserPair == null || pair.IsPaused || !pair.IsVisible) continue;") && nm.Contains("before == null || !pair.PSyncBlacklistStripIsActive()"),
            "425: only visible, unpaused pairs with the strip active, never on the first pass");
        Expect(pp.Contains("DataHandler?.PSyncArmBlacklistSilence();\n        ReapplyCachedData(forced: true);"), "425: silencing is a forced reapply");
        Expect(bl.Contains("Interlocked.Exchange(ref _forkBypassDebounceOnce, 1);\n        Interlocked.Exchange(ref _psyncSilenceRedrawOnce, 1);"), "425/426 I-3: silencing skips the duplicate check and ends in a redraw (own flag)");
        Expect(bl.Contains("all.UnionWith(received);") && bl.Contains("all.UnionWith(referenced);") && bl.Contains("all.UnionWith(_psyncObservedForeignScd);"), "425: own, referenced and observed sounds are checked");
        // L-1 unchanged: a blocked sound returns before the auto-mute bookkeeping
        Expect(ph.Contains("if (Pair.PSyncIsStrippedPath(gamePath))"), "425: the 424 blocked-sound gate (no whole-player auto-mute) is kept");
        // L-2 / I-2 wiring
        Expect(q.Contains("if (pair != null) tier = Math.Min(tier, GetTier(pair, key)); // 1.15.6.425: a boosted sound file waits in the top tier")
            && q.Contains("if (pair != null) tier = Math.Min(tier, GetTier(pair, key)); // 1.15.6.425: per-file tier (sound boost)"), "425: waiting and promoted downloads use the per-file tier");
        Expect(q.Contains("var t = BestTierOf(w.Pairs, w.Key);") && q.Contains("var t = BestTierOf(pairs, key);"), "425: re-tiering is per file");
        Expect(q.Contains("public int GetTier(Pair? pair) => GetTier(pair, null);"), "425: the batch tier and the work gate get no sound boost");
        Expect(q.Contains("if (whitelist && VierAIConfigStore.Current.NoisesPrioritizeWhitelistedSound) Retier(\"a whitelist edit\");"), "425 I-2: a whitelist edit re-tiers waiting downloads");
        Expect(fm.Contains("directDownload.Hash, batchTier"), "425: downloads wait with their file hash as the key (the per-file tier lookup)");
        // I-4: the 424 mutants that survived
        Expect(pp.Contains("public bool QueueReapplyIfBusy(bool force = true, bool light = false, bool capRefresh = false)")
            && pp.Contains("DataHandler?.PSyncQueueReapplyIfBusy(force: force, light: light, capRefresh: capRefresh) ?? false;"),
            "425/440: a queued reapply keeps whether it was forced, light, or capRefresh");
        Expect(pp.Contains("public void ClearUserReapplyFlags() => DataHandler?.ForkClearUserReapplyFlags();"), "425 I-4 (I2d): ClearUserReapplyFlags reaches the handler");
        Expect(nm.Contains("StrippedSounds.PruneUnseen(_blockedSince, _blockedSeen, _scratchRemove);"), "425 I-4 (B8): the Noises window prunes blocked-since times every frame");
    }
}

// 425 (t947): a first load applied full-size textures, then the texture cap job sent a forced reapply ~6 s later whose redraw
// restarted the player's sounds. The first apply now waits briefly for the job: one apply, already capped, no second redraw.
{
    Expect(FirstApplyGate.ShouldHold(true, false, false, true, true), "425: a first apply with textures and the cap on waits for its caps");
    Expect(!FirstApplyGate.ShouldHold(false, false, false, true, true) && !FirstApplyGate.ShouldHold(true, true, false, true, true)
        && !FirstApplyGate.ShouldHold(true, false, true, true, true) && !FirstApplyGate.ShouldHold(true, false, false, false, true)
        && !FirstApplyGate.ShouldHold(true, false, false, true, false),
        "425: no wait with the cap off, an exempt pair, decisions already made (later applies), no textures, or an apply that changes no files");
    Expect(FirstApplyGate.Wait > TimeSpan.Zero && FirstApplyGate.Wait <= TimeSpan.FromSeconds(8), "425: the wait is short and bounded");
    var gate = new FirstApplyGate();
    // job finishes in time: the apply gets the caps and the job sends no reapply
    var w1 = gate.WaitAsync("dj", TimeSpan.FromSeconds(5), CancellationToken.None);
    Expect(!w1.IsCompleted, "425: the first apply is held while the job runs");
    Expect(gate.Complete("dj"), "425: the finished job sees the waiting apply (and so sends no forced reapply)");
    Expect(w1.Wait(2000) && w1.Result, "425: the held apply goes ahead with the caps");
    Expect(!gate.Complete("dj"), "425: a later job for the same pair has no waiter (normal reapply rules)");
    // job too slow: the apply goes ahead full size, the job then reapplies as before
    var w2 = gate.WaitAsync("slow", TimeSpan.FromMilliseconds(50), CancellationToken.None);
    Expect(w2.Wait(2000) && !w2.Result, "425: past the wait the apply goes ahead without the caps");
    Expect(!gate.Complete("slow"), "425: a job that finishes after the timeout reapplies as before (fallback)");
    // cancelled apply
    using (var cts = new CancellationTokenSource())
    {
        var w3 = gate.WaitAsync("gone", TimeSpan.FromSeconds(5), cts.Token);
        cts.Cancel();
        Expect(w3.Wait(2000) && !w3.Result && !gate.Complete("gone"), "425: a cancelled apply stops waiting and leaves no waiter");
    }
    // two applies of one pair share the waiter
    var w4 = gate.WaitAsync("two", TimeSpan.FromSeconds(5), CancellationToken.None);
    var w5 = gate.WaitAsync("two", TimeSpan.FromSeconds(5), CancellationToken.None);
    Expect(gate.Complete("two") && w4.Wait(2000) && w5.Wait(2000) && w4.Result && w5.Result, "425: every waiting apply of the pair is released by its job");
    var w6 = gate.WaitAsync("cleared", TimeSpan.FromSeconds(5), CancellationToken.None);
    gate.Clear();
    Expect(w6.Wait(2000) && !w6.Result, "425: Clear releases waiters (no apply hangs)");
    // race: the job completes right as the wait abandons
    var tcs = gate.Register("race");
    Expect(gate.Complete("race") && gate.Abandon("race", tcs), "425: an abandon after the job completed still reports the caps as ready");
    var tcs2 = gate.Register("race2");
    Expect(!gate.Abandon("race2", tcs2) && !gate.Complete("race2"), "425: an abandon before the job removes the waiter (the job then reapplies)");
    // NeedsReapply rules kept: no forced reapply when the applied caps already match and nothing was made
    var capsA = new Dictionary<string, (int Cap, bool Eye, bool Clamp)>(StringComparer.OrdinalIgnoreCase) { ["h1"] = (1024, false, false) };
    Expect(!TextureCapTiers.NeedsReapply(capsA, capsA, 0), "425: applied caps already match and no copy made -> no forced reapply");
    Expect(TextureCapTiers.NeedsReapply(new Dictionary<string, (int, bool, bool)>(), capsA, 0), "425: full-size apply vs wanted caps still reapplies (fallback after a timeout)");

    var capF = FindSource("PlayerSync", "Services", "TextureCap", "TextureCapService.cs");
    var hF425 = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs");
    var rdF = FindSource("PlayerSync", "Services", "VierAIConfig.cs");
    Expect(capF != null && hF425 != null && rdF != null, "425 texture sources found");
    if (capF != null && hF425 != null && rdF != null)
    {
        var cs = File.ReadAllText(capF).Replace("\r\n", "\n");
        var hs = File.ReadAllText(hF425).Replace("\r\n", "\n");
        var wait = hs.IndexOf("await psyncCap.WaitForFirstCapsAsync(Pair.UserData, moddedPathsData, dataApplication.UpdateModdedPaths, cancellationToken)", StringComparison.Ordinal);
        var apply = hs.IndexOf("TextureCapService.Instance?.ApplyCaps(Pair.UserData, moddedPathsData, dataApplication.UpdateModdedPaths)", StringComparison.Ordinal);
        Expect(wait > 0 && apply > wait, "425: the apply waits for the first caps before swapping texture paths");
        var reg = cs.IndexOf("var wait = _firstApply.WaitAsync(user.UID, FirstApplyGate.Wait, ct);", StringComparison.Ordinal);
        var enq = cs.IndexOf("Enqueue(user.UID, user.AliasOrUID, moddedPaths);", reg < 0 ? 0 : reg, StringComparison.Ordinal);
        Expect(reg > 0 && enq > reg, "425: the waiter is registered before the job is queued (a fast job cannot be missed)");
        var comp = cs.IndexOf("if (_firstApply.Complete(job.Uid))", StringComparison.Ordinal);
        var need = cs.IndexOf("if (TextureCapTiers.NeedsReapply(applied, wanted, made))", StringComparison.Ordinal);
        var dec = cs.IndexOf("_decisions[job.Uid] = new Dictionary", StringComparison.Ordinal);
        Expect(dec > 0 && comp > dec && need > comp && cs.Substring(comp, need - comp).Contains("return;"),
            "425: the job publishes its caps and makes copies before releasing the apply, and then sends no reapply");
        Expect(File.ReadAllText(rdF).Contains("public bool SkipRedrawOnSoundOnlyChanges { get; set; } = false;"), "425: the DJ skip-redraw default is untouched");
    }
}

// ===== 1.15.6.426 (PFAF-26): texture cap without redraws, light reapplies, audit 115670 todos =====
{
    // item 2: classifier parts by game path
    Expect(TextureCapRules.PartOfPath("chara/equipment/e6001/texture/v01_c0201e6001_top_n.tex") == TexturePart.Gear, "426: equipment textures are gear");
    Expect(TextureCapRules.PartOfPath("chara/accessory/a0001/texture/v01_c0101a0001_ear_m.tex") == TexturePart.Gear, "426: accessories are gear");
    Expect(TextureCapRules.PartOfPath("chara/weapon/w0101/obj/body/b0001/texture/v01_w0101b0001_n.tex") == TexturePart.Weapon, "426: weapons (even obj/body) are weapons, capped with gear");
    Expect(TextureCapRules.PartOfPath("chara/human/c0201/obj/body/b0001/texture/c0201b0001_base.tex") == TexturePart.Body, "426: body skin is body");
    Expect(TextureCapRules.PartOfPath("chara/human/c1401/obj/face/f0001/texture/c1401f0001_fac_n.tex") == TexturePart.Body, "426: faces are body");
    Expect(TextureCapRules.PartOfPath("chara/human/c0101/obj/hair/h0005/texture/c0101h0005_hir_n.tex") == TexturePart.Body, "426: hair is body");
    Expect(TextureCapRules.PartOfPath("chara/human/c1401/obj/tail/t0001/texture/c1401t0001_til_n.tex") == TexturePart.Body, "426: tails are body");
    Expect(TextureCapRules.PartOfPath("chara/human/c1801/obj/zear/z0001/texture/c1801z0001_zer_n.tex") == TexturePart.Body, "426: ears are body");
    Expect(TextureCapRules.PartOfPath("chara/common/texture/eye/eye01_base.tex") == TexturePart.Body, "426: shared eye/skin textures are body");
    Expect(TextureCapRules.PartOfPath("chara/monster/m0451/obj/body/b0001/texture/v01_m0451b0001_d.tex") == TexturePart.Body, "426: mounts/monsters are body");
    Expect(TextureCapRules.PartOfPath("chara/demihuman/d1003/obj/equipment/e0001/texture/v01_d1003e0001_top_d.tex") == TexturePart.Body, "426: demihuman mounts are body");
    Expect(TextureCapRules.PartOfPath("CHARA\\Human\\c0201\\obj\\body\\b0001\\texture\\x.tex") == TexturePart.Body, "426: backslashes and case do not matter");
    Expect(TextureCapRules.PartOfPath("mods/bibo/obj/body/skin_n.tex") == TexturePart.Body, "426: a mod path with obj/body is body");
    Expect(TextureCapRules.PartOfPath("vfx/common/texture/x.tex") == TexturePart.Gear && TextureCapRules.PartOfPath(null) == TexturePart.Gear
        && TextureCapRules.PartOfPath("mods/prop/ring_d.tex") == TexturePart.Gear, "426: unknown paths count as gear");
    Expect(TextureCapRules.Combine(TexturePart.Gear, TexturePart.Body) == TexturePart.Body && TextureCapRules.Combine(TexturePart.Body, TexturePart.Weapon) == TexturePart.Body
        && TextureCapRules.Combine(TexturePart.Gear, TexturePart.Weapon) == TexturePart.Weapon && TextureCapRules.Combine(TexturePart.Gear, TexturePart.Gear) == TexturePart.Gear,
        "426: a texture with several owners: body wins, then weapon, then gear");
    Expect(!TextureCapRules.ScopeAllows(TextureCapRules.ScopeGearOnly, TexturePart.Body) && TextureCapRules.ScopeAllows(TextureCapRules.ScopeGearOnly, TexturePart.Gear)
        && TextureCapRules.ScopeAllows(TextureCapRules.ScopeGearOnly, TexturePart.Weapon) && TextureCapRules.ScopeAllows(TextureCapRules.ScopeGearAndBodies, TexturePart.Body),
        "426: Gear only never caps body; Gear and bodies caps everything");
    Expect(TextureCapRules.NormalizeScope(7) == 0 && TextureCapRules.NormalizeScope(-1) == 0 && TextureCapRules.NormalizeScope(1) == 1, "426: an unknown scope is Gear only");
    Expect(TextureCapRules.ScopeLabels.Length == 2 && TextureCapRules.ScopeLabels[0] == "Gear only" && TextureCapRules.ScopeLabels[1] == "Gear and bodies"
        && TextureCapRules.ScopeTooltip.Contains("redraw"), "426: the scope combo reads Gear only / Gear and bodies and warns about redraws");

    // item 1: refresh plan (never a full redraw for gear)
    Expect(TextureCapRules.Plan(true, false, 0, true) == CapRefreshPlan.TextureRefresh && TextureCapRules.Plan(true, false, 1, true) == CapRefreshPlan.TextureRefresh,
        "426: a gear cap change refreshes in place, in both scopes");
    Expect(TextureCapRules.Plan(false, true, 1, true) == CapRefreshPlan.Redraw && TextureCapRules.Plan(true, true, 1, true) == CapRefreshPlan.Redraw,
        "426: Gear and bodies: a body cap change gets one redraw");
    Expect(TextureCapRules.Plan(false, true, 1, false) == CapRefreshPlan.TextureRefresh, "426: a settings change never redraws a body (next natural load)");
    Expect(TextureCapRules.Plan(false, true, 0, true) == CapRefreshPlan.TextureRefresh, "426: Gear only: body caps removed refresh without a redraw");
    Expect(TextureCapRules.Plan(false, false, 1, true) == CapRefreshPlan.None, "426: nothing changed, nothing to do");

    // item 4: coalescing (at most one per pair per 10 s)
    var t0 = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
    var w = TextureCapRules.CoalesceWindow;
    Expect(w == TimeSpan.FromSeconds(10), "426: the cap-ready window is 10 s");
    Expect(TextureCapRules.Coalesce(null, t0, w, false).Action == CoalesceAction.Fire, "426: the first cap-ready fires");
    var c1 = TextureCapRules.Coalesce(t0, t0.AddSeconds(3), w, false);
    Expect(c1.Action == CoalesceAction.Delay && c1.Delay == TimeSpan.FromSeconds(7), "426: a second one within 10 s waits for the end of the window");
    Expect(TextureCapRules.Coalesce(t0, t0.AddSeconds(4), w, true).Action == CoalesceAction.Drop, "426: a third one folds into the waiting one");
    Expect(TextureCapRules.Coalesce(t0, t0.AddSeconds(10), w, false).Action == CoalesceAction.Fire, "426: after the window it fires again");
    Expect(TextureCapRules.Coalesce(t0, t0.AddSeconds(30), w, true).Action == CoalesceAction.Drop, "426: a delayed one already waiting covers a late one");

    // item 4: changed hashes and parts
    var applied426 = new Dictionary<string, (int Cap, bool Eye, bool Clamp)>(StringComparer.OrdinalIgnoreCase) { ["g1"] = (512, false, false), ["b1"] = (1024, false, false), ["z"] = (0, false, false) };
    var wanted426 = new Dictionary<string, (int Cap, bool Eye, bool Clamp)>(StringComparer.OrdinalIgnoreCase) { ["G1"] = (512, false, false), ["g2"] = (256, false, false) };
    var changed426 = TextureCapRules.ChangedHashes(applied426, wanted426);
    Expect(changed426.Count == 2 && changed426.Contains("g2") && changed426.Contains("b1") && !changed426.Contains("g1") && !changed426.Contains("z"),
        "426: changed = new or different live caps plus removed live caps (cap 0 ignored, case-insensitive)");
    Expect(TextureCapRules.ChangedHashes(null, wanted426).Count == 2, "426: nothing applied yet: every wanted cap is a change");
    var tightened = new Dictionary<string, (int Cap, bool Eye, bool Clamp)>(StringComparer.OrdinalIgnoreCase) { ["g1"] = (256, false, false) };
    var clampFlip = new Dictionary<string, (int Cap, bool Eye, bool Clamp)>(StringComparer.OrdinalIgnoreCase) { ["g1"] = (512, false, true) };
    Expect(TextureCapRules.ChangedHashes(applied426, tightened).Contains("g1") && TextureCapRules.ChangedHashes(applied426, clampFlip).Contains("g1"),
        "426: a different cap (or clamp/eye key) on the same hash is a change");
    var parts426 = new Dictionary<string, TexturePart>(StringComparer.OrdinalIgnoreCase) { ["b1"] = TexturePart.Body, ["g2"] = TexturePart.Weapon };
    Expect(TextureCapRules.PartsOf(changed426, parts426) == (true, true), "426: a weapon change counts as gear, a body change as body");
    Expect(TextureCapRules.PartsOf(new[] { "unknown" }, parts426) == (true, false) && TextureCapRules.PartsOf(Array.Empty<string>(), parts426) == (false, false),
        "426: unknown hashes count as gear; no changes, no parts");

    // item 4: first-apply hold only for unseen textures, not when the queue is deep (L-2); G16: no textures -> no hold
    Expect(TextureCapRules.ShouldHoldFirst(true, false, true, 3, 0), "426: unseen textures with a short queue are held");
    Expect(!TextureCapRules.ShouldHoldFirst(true, false, true, 0, 0), "426 (G16): no unseen textures (returning pair, or no textures) -> no hold");
    Expect(!TextureCapRules.ShouldHoldFirst(true, false, true, 3, TextureCapRules.MaxQueueForHold), "426 (L-2): a deep cap queue -> no hold");
    Expect(TextureCapRules.ShouldHoldFirst(true, false, true, 1, TextureCapRules.MaxQueueForHold - 1), "426: just under the queue limit still holds");
    Expect(!TextureCapRules.ShouldHoldFirst(false, false, true, 3, 0) && !TextureCapRules.ShouldHoldFirst(true, true, true, 3, 0) && !TextureCapRules.ShouldHoldFirst(true, false, false, 3, 0),
        "426: cap off, exempt pair, or an apply that does not set files -> no hold");

    // item 4: persisted decision store, invalidated by the settings signature
    var tiers426 = new[] { new TextureCapTiers.Tier(512, true, 10f), new TextureCapTiers.Tier(1024, false, 30f) };
    var sigA = TextureCapRules.ConfigSignature(true, true, 4096, 2048, 0, tiers426);
    Expect(sigA != TextureCapRules.ConfigSignature(true, true, 4096, 2048, 1, tiers426), "426: the scope is part of the signature");
    Expect(sigA != TextureCapRules.ConfigSignature(true, true, 2048, 2048, 0, tiers426) && sigA != TextureCapRules.ConfigSignature(false, true, 4096, 2048, 0, tiers426)
        && sigA != TextureCapRules.ConfigSignature(true, true, 4096, 1024, 0, tiers426)
        && sigA != TextureCapRules.ConfigSignature(true, true, 4096, 2048, 0, new[] { new TextureCapTiers.Tier(512, true, 12f), tiers426[1] }),
        "426: clamp size, cap on/off, eye max and tier cm are part of the signature");
    Expect(sigA == TextureCapRules.ConfigSignature(true, true, 4096, 2048, 0, tiers426), "426: the same settings give the same signature");
    var store = new CapDecisionStore();
    store.UseSignature(sigA);
    store.Put("U1", new Dictionary<string, StoredDecision> { ["h1"] = new(512, false, false, TexturePart.Gear), ["h2"] = new(0, false, false, TexturePart.Body) });
    var got = store.Get("U1", new[] { "H1", "h2", "h3", "h4" });
    Expect(got.Decisions.Count == 2 && got.Decisions["h1"].Cap == 512 && got.Decisions["h2"].Part == TexturePart.Body && got.Unseen == 2,
        "427 (L-2): stored decisions come back (case-insensitive); a hash with no stored decision (no separate seen set any more) is unseen");
    Expect(store.Get("U2", new[] { "h1" }).Unseen == 1 && store.Get("U2", new[] { "h1" }).Decisions.Count == 0, "426: decisions are per pair");
    var json = store.ToJson();
    Expect(!store.Dirty, "426: saving clears the dirty flag");
    var loaded = CapDecisionStore.FromJson(json);
    loaded.UseSignature(sigA);
    Expect(loaded.Get("U1", new[] { "h1" }).Decisions.Count == 1 && !loaded.Dirty, "426: the store survives a save/load under the same settings");
    loaded.UseSignature(TextureCapRules.ConfigSignature(true, true, 4096, 2048, 1, tiers426));
    Expect(loaded.Get("U1", new[] { "h1" }).Decisions.Count == 0 && loaded.Get("U1", new[] { "h1" }).Unseen == 1 && loaded.Dirty,
        "426: a settings change (scope) drops every stored decision");
    Expect(CapDecisionStore.FromJson("{not json").PairCount == 0 && CapDecisionStore.FromJson(null).PairCount == 0 && CapDecisionStore.FromJson("").PairCount == 0,
        "426: a broken or missing store loads empty");
    var bad = CapDecisionStore.FromJson("{\"Signature\":\"s\",\"Decisions\":{\"U\":{\"h\":[99999,0,0,0],\"k\":[512,0,0,9],\"ok\":[256,1,0,2]}},\"Seen\":{}}");
    bad.UseSignature("s");
    var badGot = bad.Get("U", new[] { "h", "k", "ok" });
    Expect(badGot.Decisions.Count == 1 && badGot.Decisions["ok"].Eye && badGot.Decisions["ok"].Part == TexturePart.Body, "426: out-of-range stored entries are ignored");
    var big = new CapDecisionStore();
    big.UseSignature("s");
    for (var i = 0; i < CapDecisionStore.MaxPairs; i++) big.Put("P" + i, new Dictionary<string, StoredDecision>());
    Expect(big.PairCount == CapDecisionStore.MaxPairs, "426: the store holds up to MaxPairs pairs");
    big.Put("PX", new Dictionary<string, StoredDecision>());
    Expect(big.PairCount == 1, "426: past MaxPairs the store starts over");

    // item 6: running VRAM savings
    var ledger = new SavingsLedger();
    Expect(ledger.Add("h1_512.tex", TexturePart.Gear, 4000, 1000) == 3000 && ledger.Add("h1_512.tex", TexturePart.Gear, 4000, 1000) == 0,
        "426: a copy counts once per session");
    Expect(ledger.Add("w_1024.tex", TexturePart.Weapon, 2000, 500) == 1500 && ledger.Add("b_1024.tex", TexturePart.Body, 10000, 2500) == 7500,
        "426: weapon and body copies count");
    Expect(ledger.SessionGear == 4500 && ledger.SessionBody == 7500 && ledger.TotalGear == 4500 && ledger.TotalBody == 7500 && ledger.SessionTextures == 3,
        "426: weapons go to gear; body is split out; totals follow");
    Expect(ledger.Add("same.tex", TexturePart.Gear, 1000, 1000) == 0 && ledger.Add("", TexturePart.Gear, 9, 1) == 0, "426: a copy that saves nothing (or has no key) is not counted");
    var ledgerJson = ledger.ToJson();
    var ledger2 = SavingsLedger.FromJson(ledgerJson);
    Expect(ledger2.TotalGear == 4500 && ledger2.TotalBody == 7500 && ledger2.SessionGear == 0 && ledger2.SessionTextures == 0, "426: totals persist; the session starts at 0");
    ledger2.Add("h1_512.tex", TexturePart.Gear, 4000, 1000);
    Expect(ledger2.TotalGear == 7500 && ledger2.SessionGear == 3000, "426: a new session adds to the total");
    ledger2.ResetTotals();
    Expect(ledger2.TotalGear == 3000 && ledger2.TotalBody == 0, "426: reset starts the total over from this session");
    Expect(SavingsLedger.FromJson("{\"TotalGear\":-5,\"TotalBody\":7}").TotalGear == 0 && SavingsLedger.FromJson("garbage").TotalBody == 0, "426: a broken or negative total loads as 0");

    // item 5: light reapply / cap refresh rules
    var full = ReapplyModeRule.Merge(PSyncReapplyMode.None, force: true, light: false, capRefresh: false);
    Expect(full == PSyncReapplyMode.Full, "426: a forced non-light request is full");
    var lightOnly = ReapplyModeRule.Merge(PSyncReapplyMode.None, true, true, false);
    Expect(lightOnly == PSyncReapplyMode.Light, "426: a light request is light");
    Expect(ReapplyModeRule.Merge(PSyncReapplyMode.Full, true, true, false) == (PSyncReapplyMode.Full | PSyncReapplyMode.Light), "426: a pending full request is kept");
    Expect(ReapplyModeRule.Merge(PSyncReapplyMode.None, false, false, true) == PSyncReapplyMode.CapRefresh && ReapplyModeRule.Merge(PSyncReapplyMode.None, false, false, false) == PSyncReapplyMode.None,
        "426: a cap refresh is not forced; a plain non-forced request adds nothing");
    Expect(ReapplyModeRule.IsLight(lightOnly, true, false, false, false, true, true), "426: same data, still drawn with its collection -> light (no mods, no redraw)");
    Expect(!ReapplyModeRule.IsLight(lightOnly, false, false, false, false, true, true), "426: new data -> full");
    Expect(!ReapplyModeRule.IsLight(lightOnly, true, true, false, false, true, true), "426: a filter change -> full");
    Expect(!ReapplyModeRule.IsLight(lightOnly, true, false, true, false, true, true), "426: an armed redraw -> full");
    Expect(!ReapplyModeRule.IsLight(lightOnly, true, false, false, true, true, true), "426: forced mods pending -> full");
    Expect(!ReapplyModeRule.IsLight(lightOnly, true, false, false, false, false, true), "426: not drawn with its temp collection (or unknown) -> full");
    Expect(!ReapplyModeRule.IsLight(PSyncReapplyMode.Light | PSyncReapplyMode.Full, true, false, false, false, true, true) && !ReapplyModeRule.IsLight(PSyncReapplyMode.None, true, false, false, false, true, true),
        "426: full wins over light; no light request -> not light");
    Expect(ReapplyModeRule.IsCapRefresh(PSyncReapplyMode.CapRefresh, false, true, false, false), "426: cap refresh with the same data");
    Expect(!ReapplyModeRule.IsCapRefresh(PSyncReapplyMode.CapRefresh, true, true, false, false) && !ReapplyModeRule.IsCapRefresh(PSyncReapplyMode.CapRefresh, false, false, false, false)
        && !ReapplyModeRule.IsCapRefresh(PSyncReapplyMode.CapRefresh, false, true, true, false) && !ReapplyModeRule.IsCapRefresh(PSyncReapplyMode.CapRefresh, false, true, false, true)
        && !ReapplyModeRule.IsCapRefresh(PSyncReapplyMode.CapRefresh | PSyncReapplyMode.Full, false, true, false, false),
        "426: a forced apply, new data, a filter change, forced mods or a full request is not a cap refresh");
    Expect(ReapplyModeRule.ResendMetaForCapRefresh(true, true, true, false, false), "426: cap refresh re-sends the meta mod (counter bump)");
    Expect(!ReapplyModeRule.ResendMetaForCapRefresh(true, true, true, false, true), "426: no manipulation string -> nothing re-sent (caps on the next natural load)");
    Expect(!ReapplyModeRule.ResendMetaForCapRefresh(false, true, true, false, false) && !ReapplyModeRule.ResendMetaForCapRefresh(true, false, true, false, false)
        && !ReapplyModeRule.ResendMetaForCapRefresh(true, true, false, false, false) && !ReapplyModeRule.ResendMetaForCapRefresh(true, true, true, true, false),
        "426: only the player, only a cap refresh, only after the files mod, not when the meta was just sent");
    Expect(ReapplyModeRule.RestoreAfterFailure(PSyncReapplyMode.Light, PSyncReapplyMode.Full) == (PSyncReapplyMode.Light | PSyncReapplyMode.Full)
        && ReapplyModeRule.RestoreAfterFailure(PSyncReapplyMode.None, PSyncReapplyMode.Light) == PSyncReapplyMode.None,
        "426: a failed full apply puts Full back; a failed light one does not");
    Expect(ReapplyModeRule.VisibilityWindow == TimeSpan.FromSeconds(2.5), "426: visibility flaps are debounced over 2.5 s");
    Expect(!ManipRedrawRule.Redraw(false, "a", "a") && ManipRedrawRule.Redraw(true, "a", "a"), "426: an unchanged manipulation redraws only on a forced apply");

    // item 7: L-1 across entries; C3 behavioural
    var l1 = WhitelistedSoundPriority.ScdHashesOf(new (IEnumerable<string>?, string?)[] { (new[] { "sound/a.scd" }, "MIX"), (new[] { "chara/x.tex" }, "mix"), (new[] { "sound/b.scd", "sound/c.SCD" }, "SND") });
    Expect(l1.Count == 1 && l1.Contains("snd") && !l1.Contains("mix"), "426 (L-1): a hash also used as a non-sound file in another entry is not boosted");
    var wsp = new WhitelistedSoundPriority();
    wsp.Set(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "sound/dj/loop.scd" }, "sigA", _ => true, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SNDH" });
    var hasAfterRematch = wsp.Has("sigB", _ => true);
    Expect(hasAfterRematch && wsp.IsSoundFile("sndh"), "426 (C3): a re-match after a whitelist edit keeps the sound file hashes");

    // pins: wiring
    var h426F = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs");
    var r426F = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Reapply.cs");
    var m426F = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationManager.cs");
    var c426F = FindSource("PlayerSync", "Services", "TextureCap", "TextureCapService.cs");
    var k426F = FindSource("PlayerSync", "Services", "TextureCap", "TextureSizeClassifier.cs");
    var v426F = FindSource("PlayerSync", "Utils", "VariousExtensions.cs");
    var cr426F = FindSource("PlayerSync", "Services", "Crowd", "PSyncCrowdService.cs");
    var pm426F = FindSource("PlayerSync", "PlayerData", "Pairs", "Managers", "PairManager.cs");
    var ui426F = FindSource("PlayerSync", "UI", "SettingsUi.TextureCap.cs");
    var nm426F = FindSource("PlayerSync", "UI", "NoiseMakersUi.cs");
    var dc426F = FindSource("PlayerSync", "Services", "TextureCap", "DownscaledTextureCache.cs");
    var cfg426F = FindSource("PlayerSync", "Services", "VierAIConfig.cs");
    Expect(new[] { h426F, r426F, m426F, c426F, k426F, v426F, cr426F, pm426F, ui426F, nm426F, dc426F, cfg426F }.All(f => f != null), "426 sources found");
    if (new[] { h426F, r426F, m426F, c426F, k426F, v426F, cr426F, pm426F, ui426F, nm426F, dc426F, cfg426F }.All(f => f != null))
    {
        string Rd(string f) => File.ReadAllText(f).Replace("\r\n", "\n");
        var h = Rd(h426F!); var r = Rd(r426F!); var m = Rd(m426F!); var c = Rd(c426F!); var k = Rd(k426F!); var v = Rd(v426F!);
        var cr = Rd(cr426F!); var pm = Rd(pm426F!); var ui = Rd(ui426F!); var nm = Rd(nm426F!); var dc = Rd(dc426F!); var cfg = Rd(cfg426F!);
        Expect(h.Contains("PSyncRequestVisibilityReapply();") && !h.Contains("Mediator.Publish(new ReapplyCachedPairDataMessage(Pair, Force: true));"),
            "426: a visibility return asks for a light, debounced reapply (no plain forced reapply left)");
        Expect(cr.Contains("pair.ReapplyCachedDataLight();") && !cr.Contains("pair.ReapplyCachedData(forced: true);"), "426: a lifted crowd hold reapplies light");
        Expect(pm.Contains("pairs[i].ReapplyCachedDataLight(\"ReapplySweep\");") && !pm.Contains("pairs[i].ReapplyCachedData(forced: true);"), "426: the staggered sweep reapplies light");
        Expect(m.Contains("Logger.LogInformation(\"Forced reapply of {pair} requested by {caller}\", msg.Pair.UserData.AliasOrUID, caller);") && m.Contains("msg.Pair.PSyncNoteReapplyRequest(msg.Force, msg.Light, msg.CapRefresh);"),
            "427 (L-1): every non-light forced reapply is logged at INF with its caller; the request mode reaches the handler");
        Expect(m.Contains("?.PSyncTextureCapRefresh(msg.GearChanged, msg.BodyChanged, msg.FromSettings));") && !m.Contains("?.ReapplyCachedData(forced: true));"),
            "426: a cap-ready goes to the visible pair's cap refresh, never a plain forced reapply");
        var vi = h.IndexOf("var psyncCapRefresh = ReapplyModeRule.IsCapRefresh(", StringComparison.Ordinal);
        var dup = h.IndexOf("ForkIsDuplicateApply(characterData.DataHash.Value", StringComparison.Ordinal);
        var same = h.IndexOf("&& !forceApplyCustomization && !filterChanged && !psyncCapRefresh)", StringComparison.Ordinal);
        var capRet = h.IndexOf("dataApplication.CharacterDataToUpdate = new() { [ObjectKind.Player] = [PlayerChanges.ModFiles] };", StringComparison.Ordinal);
        var forceOr = h.IndexOf("if (!psyncLight) _forceApplyMods |= forceApplyCustomization;", StringComparison.Ordinal);
        Expect(vi > 0 && dup > vi && same > dup && capRet > same && forceOr > capRet, "426: Validate decides light/cap refresh before the skips; cap refresh sets only the files mod; light skips the forced mods");
        Expect(!h.Contains("\n        _forceApplyMods |= forceApplyCustomization;"), "426: no unconditional forced-mods escalation left");
        Expect(h.Contains("else if (ReapplyModeRule.ResendMetaForCapRefresh(objectKind == ObjectKind.Player, dataApplication.PSyncCapRefreshOnly,"),
            "426: the cap refresh re-sends the meta mod after the files mod");
        Expect(h.Contains("var psyncMode = PSyncTakeReapplyMode();") && h.Contains("PSyncRestoreReapplyMode(psyncMode);") && h.Contains("await PSyncCollectionIsOursAsync()"),
            "426: the cached apply takes the request mode, checks the collection for light, and restores Full on failure");
        Expect(h.Contains("if ((Interlocked.Exchange(ref _psyncSilenceRedrawOnce, 0) == 1) | (Interlocked.Exchange(ref _psyncReapplyRedrawOnce, 0) == 1))"),
            "426/440: the silence redraw and reapply redraw are one-shot flags consumed without short-circuiting");
        Expect(r.Contains("GetEffectiveCollectionOnFramework(chara.ObjectIndex) == collection.Value") && r.Contains("RunOnFrameworkThread"),
            "426: the collection check runs on the framework thread");
        Expect(r.Contains("TextureCapRules.Coalesce(_psyncLastVisibilityReapplyUtc, now, ReapplyModeRule.VisibilityWindow, _psyncVisibilityReapplyDelayed)")
            && r.Contains("if (_psyncDisposed || !_isPairValid || !HasCachedData) return;"), "426: visibility flaps coalesce; the delayed one checks the pair is still there");
        Expect(r.Contains("TextureCapRules.Plan(gearChanged, bodyChanged, VierAIConfigStore.Current.TextureCapScope, allowBodyRedraw: !fromSettings)")
            && r.Contains("Force: false, Caller: \"TextureCapRefresh\", CapRefresh: true"), "426: gear caps refresh non-forced; only the plan can redraw (body)");
        Expect(v.Contains("if (ManipRedrawRule.Redraw(forceApplyMods, oldData.ManipulationData, newData.ManipulationData)) changes.Add(PlayerChanges.ForcedRedraw);"), "427 (M-2): a manipulation diff redraws when it touches RSP/EST/GMP/ATCH/SHP/ATR (or forced), else not");
        Expect(c.Contains("if (!(_enqueuedByWait.TryRemove(user.UID, out var waited) && SameMap(waited, moddedPaths)))"), "426: no double enqueue after the first-apply wait");
        Expect(c.Contains("var unseen = IsActive && !IsExempt(user) ? SeedFromStore(user.UID, moddedPaths) : 0;") && c.Contains("TextureCapRules.ShouldHoldFirst(IsActive, IsExempt(user), updatesModdedPaths, unseen, QueueLength)"),
            "426: the hold uses unseen textures and the queue length");
        Expect(c.Contains("if (hashes.Count == 0) return 0;"), "426 (G16): no textures -> nothing unseen -> no hold");
        Expect(c.Contains("PublishReady(job.Uid, gear, body, fromSettings);") && !c.Contains("_mediator.Publish(new TextureCapReadyMessage(job.Uid));"), "426: cap-ready goes through the coalescer");
        Expect(c.Contains("if (commit) _ledger.Add(Path.GetFileName(smallPath), part, fullEst, smallEst);"), "426 / 442: savings count only copies an apply really put in use (GPU-estimated)");
        Expect(c.Contains("_store.Put(job.Uid,") && c.Contains("_store.UseSignature(CurrentSignature());"), "426: decisions persist under the settings signature");
        Expect(!c.Contains("File.Replace(") && !c.Contains("ResolvedFilepath") && !c.Contains("FileCacheManager"), "426: cache files are never replaced in place (copies stay in the downscaled folder)");
        Expect(dc.Contains("if (!f.EndsWith(\".tex\", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(\".tmp\", StringComparison.OrdinalIgnoreCase)) continue;"),
            "426: deleting the copies keeps the decision store and the savings");
        Expect(k.Contains("if (!scopeAllows && cap > 0) { cap = 0; reason = GearOnlyReason; byClamp = false; }") && k.Contains("var part = PartOfPaths(paths, texPart);")
            && k.Contains("texPart[candidate] = TextureCapRules.Combine(texPart.GetValueOrDefault(candidate), ownerPart);"),
            "426: the classifier takes the part from model, material and texture game paths and applies the scope");
        Expect(cfg.Contains("public int TextureCapScope { get; set; } = 0;") && cfg.Contains("Try(nameof(VierAIConfig.TextureCapScope), el => target.TextureCapScope = el.GetInt32());"),
            "426: the scope setting defaults to Gear only and is loaded");
        var en = ui.IndexOf("ImGui.Checkbox(\"Enable texture size cap\", ref enabled)", StringComparison.Ordinal);
        var sc = ui.IndexOf("ImGui.Combo(\"##texcapScope\", ref scope, TextureCapRules.ScopeLabels, TextureCapRules.ScopeLabels.Length)", StringComparison.Ordinal);
        Expect(en > 0 && sc > en && ui.IndexOf("_uiShared.DrawHelpText(TextureCapRules.ScopeTooltip);", sc, StringComparison.Ordinal) > sc && ui.Contains("ImGui.SameLine();\n        var scope ="),
            "426: the scope combo sits next to the Enable checkbox with a (?) tooltip");
        Expect(ui.Contains("Smaller copies made:") && ui.Contains("this session") && ui.Contains("all time"), "426 / 442: the running smaller-copies totals show clearly labeled in the texture cap tab");
        var wb = nm.IndexOf("var whiteState = new StrippedSounds.FilterState(", StringComparison.Ordinal);
        Expect(wb > 0 && nm.IndexOf("_lastFilterState = whiteState;", wb, StringComparison.Ordinal) > wb
            && nm.IndexOf("StrippedSounds.NewlyBlocked(pair.PSyncSoundPathsForBlacklist(), whiteBefore.Value, whiteState)", wb, StringComparison.Ordinal) > wb,
            "426 (I-4): a whitelist edit runs NewlyBlocked and keeps the filter state current");
        // 426 (I-1, mutant L7): the handler passes the sound hashes to Set
        Expect(h.Contains("_psyncWhitelistedSound.Set(paths, NoiseFilter.WhitelistSignature(), NoiseFilter.IsWhitelisted, soundHashes)"), "426 (L7): the apply passes the sound hashes to the priority state");
    }
}

// ===== 1.15.6.427 (426 audit M-1, M-2, L-1, L-2, mutants) =====
{
    // --- M-2: decode old and new meta ---
    string Gz(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Optimal, true)) gz.Write(raw, 0, raw.Length);
        return Convert.ToBase64String(ms.ToArray());
    }
    byte[] Rec(int size, byte seed) { var b = new byte[size]; Array.Fill(b, seed); return b; }
    // a META0001 blob: sections IMC(14) EQP(12) EQDP(8) EST(8) RSP(6), then the tail (GMP and newer)
    string V1(byte[][]? imc = null, byte[][]? eqp = null, byte[][]? eqdp = null, byte[][]? est = null, byte[][]? rsp = null, byte[]? tail = null)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(1);
        ms.Write(System.Text.Encoding.ASCII.GetBytes("META0001"));
        foreach (var section in new[] { imc, eqp, eqdp, est, rsp })
        {
            ms.Write(BitConverter.GetBytes((section ?? []).Length));
            foreach (var r in section ?? []) ms.Write(r);
        }
        if (tail != null) ms.Write(tail);
        return Gz(ms.ToArray());
    }
    string V0(params (string Type, string Json)[] items)
    {
        var json = "[" + string.Join(",", items.Select(i => "{\"Type\":\"" + i.Type + "\",\"Manipulation\":" + i.Json + "}")) + "]";
        return Gz(new byte[] { 0 }.Concat(System.Text.Encoding.UTF8.GetBytes(json)).ToArray());
    }
    var baseEqp = new[] { Rec(12, 1), Rec(12, 2) };
    var baseV1 = V1(imc: [Rec(14, 1)], eqp: baseEqp, eqdp: [Rec(8, 1)], est: [Rec(8, 1)], rsp: [Rec(6, 1)], tail: [9, 9, 9]);
    Expect(!ManipDiffRule.NeedsRedraw(baseV1, baseV1) && !ManipDiffRule.NeedsRedraw(null, null) && !ManipDiffRule.NeedsRedraw("", null), "427 (M-2): identical or both-empty meta -> no redraw");
    Expect(!ManipDiffRule.NeedsRedraw(baseV1, V1(imc: [Rec(14, 1)], eqp: [Rec(12, 7), Rec(12, 8), Rec(12, 9)], eqdp: [Rec(8, 1)], est: [Rec(8, 1)], rsp: [Rec(6, 1)], tail: [9, 9, 9])),
        "427 (M-2): an EQP-only change stays no-redraw");
    Expect(!ManipDiffRule.NeedsRedraw(baseV1, V1(imc: [Rec(14, 1)], eqp: baseEqp, eqdp: [Rec(8, 5), Rec(8, 6)], est: [Rec(8, 1)], rsp: [Rec(6, 1)], tail: [9, 9, 9])),
        "427 (M-2): an EQDP-only change stays no-redraw");
    Expect(!ManipDiffRule.NeedsRedraw(baseV1, V1(imc: [Rec(14, 4)], eqp: baseEqp, eqdp: [Rec(8, 1)], est: [Rec(8, 1)], rsp: [Rec(6, 1)], tail: [9, 9, 9])),
        "427 (M-2): an IMC-only change stays no-redraw");
    Expect(!ManipDiffRule.NeedsRedraw(baseV1, V1(imc: [Rec(14, 4)], eqp: [Rec(12, 3)], eqdp: [Rec(8, 3)], est: [Rec(8, 1)], rsp: [Rec(6, 1)], tail: [9, 9, 9])),
        "427 (M-2): IMC + EQP + EQDP together stay no-redraw");
    Expect(!ManipDiffRule.NeedsRedraw(baseV1, V1(imc: [Rec(14, 1)], eqp: baseEqp.Reverse().ToArray(), eqdp: [Rec(8, 1)], est: [Rec(8, 1)], rsp: [Rec(6, 1)], tail: [9, 9, 9])),
        "427 (M-2): the same records in another order are no change");
    Expect(ManipDiffRule.NeedsRedraw(baseV1, V1(imc: [Rec(14, 1)], eqp: baseEqp, eqdp: [Rec(8, 1)], est: [Rec(8, 1)], rsp: [Rec(6, 2)], tail: [9, 9, 9])), "427 (M-2): an RSP change redraws");
    Expect(ManipDiffRule.NeedsRedraw(baseV1, V1(imc: [Rec(14, 1)], eqp: baseEqp, eqdp: [Rec(8, 1)], est: [Rec(8, 2)], rsp: [Rec(6, 1)], tail: [9, 9, 9])), "427 (M-2): an EST change redraws");
    Expect(ManipDiffRule.NeedsRedraw(baseV1, V1(imc: [Rec(14, 1)], eqp: baseEqp, eqdp: [Rec(8, 1)], est: [Rec(8, 1)], rsp: [Rec(6, 1)], tail: [9, 9, 8])),
        "427 (M-2): a change after the RSP section (GMP/ATCH/SHP/ATR) redraws");
    Expect(ManipDiffRule.NeedsRedraw(baseV1, V1(imc: [Rec(14, 1)], eqp: baseEqp, eqdp: [Rec(8, 1)], est: [Rec(8, 1)], rsp: [Rec(6, 1)])), "427 (M-2): dropping the tail redraws");
    Expect(ManipDiffRule.NeedsRedraw(baseV1, V1(imc: [Rec(14, 1)], eqp: baseEqp, eqdp: [Rec(8, 1)], est: [Rec(8, 1)], rsp: [], tail: [9, 9, 9])), "427 (M-2): removing the RSP entry redraws");
    Expect(ManipDiffRule.NeedsRedraw(null, V1(rsp: [Rec(6, 1)])) && ManipDiffRule.NeedsRedraw(V1(est: [Rec(8, 1)]), ""), "427 (M-2): adding or removing an RSP/EST entry from nothing redraws");
    Expect(!ManipDiffRule.NeedsRedraw(null, V1(eqp: baseEqp)) && !ManipDiffRule.NeedsRedraw(V1(imc: [Rec(14, 1)]), null), "427 (M-2): adding or removing only EQP/IMC entries does not redraw");
    // JSON (version 0) blobs, per type
    string Mk(string type, int n) => V0(("Eqp", "{\"id\":1}"), (type, "{\"v\":" + n + "}"));
    foreach (var quiet in new[] { "Eqp", "Eqdp", "Imc", "GlobalEqp", "SomethingNew" })
        Expect(!ManipDiffRule.NeedsRedraw(Mk(quiet, 1), Mk(quiet, 2)), $"427 (M-2): a JSON {quiet} change stays no-redraw");
    foreach (var loud in new[] { "Rsp", "Est", "Gmp", "Atch", "Shp", "Atr" })
        Expect(ManipDiffRule.NeedsRedraw(Mk(loud, 1), Mk(loud, 2)), $"427 (M-2): a JSON {loud} change redraws");
    Expect(ManipDiffRule.NeedsRedraw(baseV1, V0(("Rsp", "{\"v\":1}"))), "427 (M-2): two different formats can't be compared -> redraw");
    // anything undecodable redraws (the old behaviour)
    Expect(ManipDiffRule.NeedsRedraw(baseV1, "not base64!!") && ManipDiffRule.NeedsRedraw("QUJD", baseV1), "427 (M-2): not base64 / not gzip -> redraw");
    Expect(ManipDiffRule.NeedsRedraw(baseV1, Gz(new byte[] { 2, 1, 2, 3 })), "427 (M-2): an unknown version -> redraw");
    Expect(ManipDiffRule.NeedsRedraw(baseV1, Gz(new byte[] { 1 }.Concat(System.Text.Encoding.ASCII.GetBytes("META0002")).Concat(new byte[40]).ToArray())), "427 (M-2): a wrong header -> redraw");
    Expect(ManipDiffRule.NeedsRedraw(baseV1, Gz(new byte[] { 1 }.Concat(System.Text.Encoding.ASCII.GetBytes("META0001")).Concat(BitConverter.GetBytes(1000000)).ToArray())), "427 (M-2): a section count past the data -> redraw");
    Expect(ManipDiffRule.NeedsRedraw(baseV1, Gz(new byte[] { 1 }.Concat(System.Text.Encoding.ASCII.GetBytes("META0001")).Concat(BitConverter.GetBytes(-1)).ToArray())), "427 (M-2): a negative section count -> redraw");
    Expect(ManipRedrawRule.Redraw(false, baseV1, V1(rsp: [Rec(6, 3)])) && !ManipRedrawRule.Redraw(false, baseV1, V1(imc: [Rec(14, 1)], eqp: [Rec(12, 5)], eqdp: [Rec(8, 1)], est: [Rec(8, 1)], rsp: [Rec(6, 1)], tail: [9, 9, 9]))
        && ManipRedrawRule.Redraw(true, baseV1, baseV1), "427 (M-2): ManipRedrawRule = forced || decoded meta diff");

    // PFAF-27: a tiny manip-only diff never redraws unless it touches a listed type (a looping DJ must not be redrawn by it)
    Expect(!ManipRedrawRule.Redraw(false, V0(("Imc", "{\"a\":1}"), ("Eqp", "{\"a\":1}")), V0(("Imc", "{\"a\":2}"), ("Eqp", "{\"a\":1}"), ("Eqdp", "{\"a\":1}"), ("GlobalEqp", "{\"a\":1}"))),
        "427 (PFAF-27): IMC/EQP/EQDP/GlobalEqp-only diffs never redraw");
    Expect(!ManipRedrawRule.Redraw(false, V0(("Eqp", "{\"a\":1}")), V0(("Eqp", "{\"a\":1}"), ("MadeUpType", "{\"a\":1}"))), "427 (PFAF-27): a type that is not listed never redraws");
    Expect(ManipRedrawRule.Redraw(false, V0(("Eqp", "{\"a\":1}")), V0(("Eqp", "{\"a\":1}"), ("Rsp", "{\"a\":1}"))) && ManipRedrawRule.Redraw(false, V0(("Eqp", "{\"a\":1}")), V0(("Eqp", "{\"a\":1}"), ("Atr", "{\"a\":1}"))),
        "427 (PFAF-27): only the listed types (RSP, EST, GMP, ATCH, SHP, ATR) redraw");
    Expect(!ManipRedrawRule.Redraw(false, V0(("Rsp", "{\"a\":1}")), V0(("Rsp", "{\"a\":1}"), ("Imc", "{\"a\":9}"))), "427 (PFAF-27): an IMC change next to an unchanged RSP does not redraw");

    // --- M-1: files-dirty tracker and the light gate ---
    var t1 = new FilesDirtyTracker();
    Expect(t1.IsDirty, "427 (M-1): a pair that never applied its files is dirty");
    t1.MarkApplied(t1.Take());
    Expect(!t1.IsDirty, "427 (M-1): after a full apply the pair is clean");
    t1.MarkDirty();
    Expect(t1.IsDirty, "427 (M-1): an eviction marks the pair dirty");
    t1.MarkApplied(t1.Take());
    Expect(!t1.IsDirty, "427 (M-1): the next full apply clears it");
    var before = t1.Take();
    t1.MarkDirty(); // an eviction while the apply runs
    t1.MarkApplied(before);
    Expect(t1.IsDirty, "427 (M-1): an eviction during an apply is not lost");
    t1.MarkApplied(t1.Take());
    var t2 = new FilesDirtyTracker();
    t2.MarkApplied(t2.Take());
    Expect(!t1.IsDirty && !t2.IsDirty, "427 (M-1): two clean pairs");
    FilesDirtyTracker.BumpGlobal(); // ClearAll / cache cleanup
    Expect(t1.IsDirty && t2.IsDirty, "427 (M-1): ClearAll or a cache cleanup marks every pair dirty");
    var beforeG = t1.Take();
    FilesDirtyTracker.BumpGlobal();
    t1.MarkApplied(beforeG);
    Expect(t1.IsDirty, "427 (M-1): a cleanup during an apply is not lost");
    t1.MarkApplied(t1.Take());
    Expect(!t1.IsDirty, "427 (M-1): a full apply after the cleanup clears it");
    Expect(ReapplyModeRule.FilesIntact(true, false, true), "427 (M-1): nothing missing, nothing dirty, all paths exist -> files intact");
    Expect(!ReapplyModeRule.FilesIntact(false, false, true), "427 (M-1): MissingFiles not empty -> not intact (full)");
    Expect(!ReapplyModeRule.FilesIntact(true, true, true), "427 (M-1): files marked dirty -> not intact (full)");
    Expect(!ReapplyModeRule.FilesIntact(true, false, false), "427 (M-1): an applied path is gone -> not intact (full)");
    Expect(!ReapplyModeRule.FilesIntact(false, true, false), "427 (M-1): all three wrong -> not intact");
    var present = new HashSet<string> { "/c/a.tex", "/c/b.mdl" };
    Expect(ReapplyModeRule.AppliedFilesExist(["/c/a.tex", "/c/b.mdl"], present.Contains) && ReapplyModeRule.AppliedFilesExist([], present.Contains)
        && !ReapplyModeRule.AppliedFilesExist(["/c/a.tex", "/c/gone.tex"], present.Contains) && !ReapplyModeRule.AppliedFilesExist(["/c/gone.tex"], present.Contains),
        "427 (M-1): the File.Exists pass fails on the first missing applied path; no files is fine");
    var lt = PSyncReapplyMode.Light;
    Expect(ReapplyModeRule.IsLight(lt, true, false, false, false, true, true) && !ReapplyModeRule.IsLight(lt, true, false, false, false, true, false),
        "427 (M-1): a light reapply needs intact files; without them it is full");
    Expect(!ReapplyModeRule.RedrawArmed(false, false) && ReapplyModeRule.RedrawArmed(true, false) && ReapplyModeRule.RedrawArmed(false, true) && ReapplyModeRule.RedrawArmed(true, true),
        "427 (mutant): an armed redraw is either the redraw flag or the blacklist silence flag");
    Expect(!ReapplyModeRule.IsLight(lt, true, false, ReapplyModeRule.RedrawArmed(false, true), false, true, true)
        && !ReapplyModeRule.IsLight(lt, true, false, ReapplyModeRule.RedrawArmed(true, false), false, true, true)
        && ReapplyModeRule.IsLight(lt, true, false, ReapplyModeRule.RedrawArmed(false, false), false, true, true),
        "427 (mutant): the silence flag makes a light reapply full");

    // --- PFAF-27: settle re-check before a sound-only restart, expanded verify log ---
    Expect(SoundOnlyRefreshRule.PromoteAtSettle(true, true, false), "427 (PFAF-27): sound-only, pair there, not in a looping emote at the settle (mode Normal) -> one forced redraw");
    Expect(!SoundOnlyRefreshRule.PromoteAtSettle(true, true, true), "427 (PFAF-27): still looping at the settle -> the restart goes ahead (no redraw)");
    Expect(!SoundOnlyRefreshRule.PromoteAtSettle(true, false, false), "427 (PFAF-27): the pair is gone at the settle -> nothing to redraw");
    Expect(!SoundOnlyRefreshRule.PromoteAtSettle(false, true, false), "427 (PFAF-27): an apply that was not a sound-only no-redraw one is left alone (no redraw loop)");
    Expect(SoundOnlyRefreshRule.DescribeScdHeader("SEDBSSCF"u8, 1234) == "len=1234 magic=ok" && SoundOnlyRefreshRule.DescribeScdHeader("XXXXXXXX"u8, 5) == "len=5 magic=bad"
        && SoundOnlyRefreshRule.DescribeScdHeader("SED"u8, 3) == "len=3 magic=bad", "427 (PFAF-27): the resolved .scd is described by size and header magic");
    Expect(SoundOnlyRefreshRule.DescribeScdFile(null) == "none" && SoundOnlyRefreshRule.DescribeScdFile("no-such-dir-for-test/none.scd") == "missing", "427 (PFAF-27): a missing or absent resolved file is named, not thrown");
    var vTicket = SoundOnlyVerifier.Shared.Arm(777UL, new Dictionary<string, string> { ["sound/a.scd"] = "HASHA", ["sound/b.scd"] = "HASHB" });
    Expect(SoundOnlyVerifier.Shared.Observe(777UL, "sound/b.scd", "/c/hashb.scd") && vTicket.MatchedGamePath == "sound/b.scd" && vTicket.MatchedFilePath == "/c/hashb.scd" && vTicket.Expected.Count == 2,
        "427 (PFAF-27): the verify ticket keeps every expected .scd and the file the matched one resolved to");
    SoundOnlyVerifier.Shared.Disarm(vTicket);

    // --- mutant: the PublishReady fold ---
    var fold1 = TextureCapRules.FoldReady((true, false, true), false, true, true);
    Expect(fold1 == (true, true, true), "427 (mutant): gear and body changes add up; settings stays when every message was a settings change");
    Expect(TextureCapRules.FoldReady((true, false, true), false, true, false).FromSettings == false, "427 (mutant): a real change folded into a settings one is not a settings change");
    Expect(TextureCapRules.FoldReady((true, false, false), false, true, true).FromSettings == false, "427 (mutant): a settings change folded into a real one is not a settings change");
    Expect(TextureCapRules.FoldReady((false, false, false), false, false, false).FromSettings == false && TextureCapRules.FoldReady((true, true, true), true, true, true).FromSettings,
        "427 (mutant): only settings + settings stays settings");
    Expect(TextureCapRules.FoldReady((false, true, true), true, false, true) == (true, true, true) && TextureCapRules.FoldReady((false, false, true), false, false, true) == (false, false, true),
        "427: the fold keeps what was waiting and adds the new change");

    // --- L-2: decision store ---
    var s2 = new CapDecisionStore();
    s2.UseSignature("sig");
    s2.Put("U1", new Dictionary<string, StoredDecision> { ["a"] = new(512, false, false, TexturePart.Gear), ["b"] = new(0, false, false, TexturePart.Body) });
    var j2 = s2.ToJson();
    Expect(!j2.Contains("Seen", StringComparison.Ordinal) && s2.EntryCount == 2, "427 (L-2): no duplicate seen set is stored");
    var old = CapDecisionStore.FromJson("{\"Signature\":\"sig\",\"Decisions\":{\"U1\":{\"a\":[512,0,0,0]}},\"Seen\":{\"U1\":[\"a\",\"zzz\"]}}");
    old.UseSignature("sig");
    Expect(old.Get("U1", new[] { "a", "zzz" }) is { Unseen: 1 } g2 && g2.Decisions.Count == 1, "427 (L-2): an old file with a Seen list still loads (the list is ignored)");
    var many = new Dictionary<string, StoredDecision>();
    for (var i = 0; i < CapDecisionStore.MaxPerPair + 500; i++) many["h" + i] = new(256, false, false, TexturePart.Gear);
    var s3 = new CapDecisionStore();
    s3.UseSignature("s");
    s3.Put("big", many);
    Expect(s3.EntryCount == CapDecisionStore.MaxPerPair, "427 (L-2): one pair keeps at most MaxPerPair decisions");
    var perPairFull = new Dictionary<string, StoredDecision>();
    for (var i = 0; i < CapDecisionStore.MaxPerPair; i++) perPairFull["h" + i] = new(256, false, false, TexturePart.Gear);
    var s4 = new CapDecisionStore();
    s4.UseSignature("s");
    var fits = CapDecisionStore.MaxEntries / CapDecisionStore.MaxPerPair;
    for (var i = 0; i < fits; i++) s4.Put("P" + i, perPairFull);
    Expect(s4.PairCount == fits && s4.EntryCount == fits * CapDecisionStore.MaxPerPair && s4.EntryCount <= CapDecisionStore.MaxEntries, "427 (L-2): the store holds decisions up to MaxEntries in total");
    s4.Put("P0", perPairFull);
    Expect(s4.PairCount == fits && s4.EntryCount == fits * CapDecisionStore.MaxPerPair, "427 (L-2): replacing a pair does not double count it");
    s4.Put("PX", perPairFull);
    Expect(s4.PairCount == 1 && s4.EntryCount == CapDecisionStore.MaxPerPair && s4.Get("PX", new[] { "h1" }).Decisions.Count == 1, "427 (L-2): past MaxEntries the store starts over with the new pair");
    var loadedBig = CapDecisionStore.FromJson(s4.ToJson());
    Expect(loadedBig.EntryCount == CapDecisionStore.MaxPerPair, "427 (L-2): the entry count survives a save/load");
    var many2 = new Dictionary<string, StoredDecision>();
    for (var i = 0; i < 3000; i++) many2["h" + i] = new(256, false, false, TexturePart.Gear);
    var sx = new CapDecisionStore();
    sx.UseSignature("s");
    var errors = 0;
    var stop = false;
    var writer = Task.Run(() => { var n = 0; while (!stop) { try { sx.Put("W" + (n++ % 20), many2); } catch { errors++; } } });
    var saver = Task.Run(() => { for (var i = 0; i < 40; i++) { try { var js = sx.ToJson(); if (CapDecisionStore.FromJson(js).PairCount < 0) errors++; } catch { errors++; } } });
    saver.Wait();
    stop = true;
    writer.Wait();
    Expect(errors == 0, "427 (L-2): saving a snapshot while pairs are being stored works");

    // --- pins ---
    string? F(params string[] parts) => FindSource(parts);
    var hF = F("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs");
    var rF = F("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Reapply.cs");
    var psF = F("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.PSync.cs");
    var mF = F("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationManager.cs");
    var cF = F("PlayerSync", "Services", "TextureCap", "TextureCapService.cs");
    var rulesF = F("PlayerSync", "Services", "TextureCap", "TextureCapRules.cs");
    var dcF = F("PlayerSync", "Services", "TextureCap", "DownscaledTextureCache.cs");
    var fcF = F("PlayerSync", "FileCache", "FileCacheManager.cs");
    Expect(new[] { hF, rF, psF, mF, cF, rulesF, dcF, fcF }.All(f => f != null), "427 sources found");
    if (new[] { hF, rF, psF, mF, cF, rulesF, dcF, fcF }.All(f => f != null))
    {
        string Rd(string f) => File.ReadAllText(f).Replace("\r\n", "\n");
        var h = Rd(hF!); var r = Rd(rF!); var ps = Rd(psF!); var m = Rd(mF!); var c = Rd(cF!); var rules = Rd(rulesF!); var dc = Rd(dcF!); var fc = Rd(fcF!);
        // M-1
        Expect(h.Contains("var filesIntact = wantsLight && await PSyncFilesIntactAsync().ConfigureAwait(false);")
            && h.Contains("forceApplyCustomization, psyncMode, collectionOurs, filesIntact)"), "427 (M-1): the cached reapply checks the files before it may go light");
        Expect(h.Contains("dataApplication.PSyncCollectionOurs, dataApplication.PSyncFilesIntact);") && h.Contains("PSyncFilesIntact = psyncFilesIntact,"),
            "427 (M-1): Validate's light decision includes the files check");
        Expect(h.Contains("ReapplyModeRule.RedrawArmed(Volatile.Read(ref _redrawOnNextApplication) != 0, Volatile.Read(ref _psyncSilenceRedrawOnce) != 0, Volatile.Read(ref _psyncReapplyRedrawOnce) != 0)"),
            "427/440 (mutant): the light decision counts the blacklist silence and one-shot reapply redraw flags as armed redraws");
        Expect(r.Contains("if (!MissingFiles.IsEmpty || _psyncFilesTracker.IsDirty) return false;")
            && r.Contains("ReapplyModeRule.AppliedFilesExist(files, File.Exists)")
            && r.Contains("return ReapplyModeRule.FilesIntact(MissingFiles.IsEmpty, _psyncFilesTracker.IsDirty, allExist);"), "427 (M-1): missing files, the dirty flag and the File.Exists pass all gate the light path");
        Expect(h.Contains("if (toDownloadReplacements.Count == 0)\n            {\n                // 1.15.6.427 (426 audit M-1): nothing is missing any more; a stale entry from an earlier apply must not block light reapplies.\n                MissingFiles.Clear();"),
            "427 (M-1): a full apply with nothing missing clears MissingFiles");
        Expect(h.Contains("_psyncAppliedFiles = moddedPathsData.Where(kv => appliedFileGamePaths.Contains(kv.Key)).Select(kv => kv.Value)")
            && h.Contains("_psyncFilesTracker.MarkApplied(dataApplication.PSyncFilesSnap);") && h.Contains("PSyncFilesSnap = _psyncFilesTracker.Take(),"),
            "427 (M-1): a full apply records its file paths and the dirty counters taken before it");
        var evict = ps.IndexOf("private void PSyncRequestReapplyAfterEviction(string hash)", StringComparison.Ordinal);
        Expect(evict > 0 && ps.IndexOf("_psyncFilesTracker.MarkDirty();", evict, StringComparison.Ordinal) > evict
            && ps.IndexOf("_psyncFilesTracker.MarkDirty();", evict, StringComparison.Ordinal) < ps.IndexOf("Interlocked.Exchange(ref _psyncEvictReapplyPending, 1)", evict, StringComparison.Ordinal)
            && ps.IndexOf("FilesDirtyTracker.BumpGlobal();", evict, StringComparison.Ordinal) > evict,
            "427 (M-1): an eviction marks the files dirty before it checks whether the pair is visible");
        Expect(c.Contains("public void ClearAll()\n    {\n        // 1.15.6.427 (426 audit M-1): the downscaled copies the temp mods point to are removed; no light reapply until a full apply.\n        MareSynchronos.PlayerData.Pairs.FilesDirtyTracker.BumpGlobal();")
            && c.Contains("        SaveState();\n        MareSynchronos.PlayerData.Pairs.FilesDirtyTracker.BumpGlobal();\n    }"), "427 (M-1): ClearAll marks every pair's files dirty");
        Expect(dc.Split("FilesDirtyTracker.BumpGlobal();").Length == 3, "427 (M-1): the downscaled copy prune and clear mark files dirty");
        Expect(fc.Split("FilesDirtyTracker.BumpGlobal();").Length == 4, "427 (M-1): the cache cleanup, broken-file removal and cache wipe mark files dirty");
        Expect(ps.Contains("{ File.Delete(entry.ResolvedFilepath); FilesDirtyTracker.BumpGlobal(); }"), "427 (M-1): a forced file delete marks files dirty");
        // PFAF-27
        var fkF = F("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.Fork.cs");
        var esF = F("PlayerSync", "Services", "EmoteSoundRestart.cs");
        Expect(fkF != null && esF != null, "427 fork/emote sources found");
        if (fkF != null && esF != null)
        {
            var fk = Rd(fkF); var es = Rd(esF);
            var chk = fk.IndexOf("if (SoundOnlyRefreshRule.PromoteAtSettle(soundOnlyNoRedraw, settle.Found, settle.Looping))", StringComparison.Ordinal);
            var stopAt = fk.IndexOf("EmoteSoundRestart.TryStopLoopingEmote(Logger, address, who, out target", StringComparison.Ordinal);
            var rd = fk.IndexOf("EmoteSoundRestart.IsLoopingEmote(address), EmoteSoundRestart.ReadMode(address))", StringComparison.Ordinal);
            Expect(rd > 0 && chk > rd && stopAt > chk, "427 (PFAF-27): the emote state is read again at the settle, before the stop of the full restart");
            var body = chk > 0 ? fk.Substring(chk, Math.Min(1200, fk.Length - chk)) : string.Empty;
            Expect(body.Contains("SoundOnlyVerifier.Shared.Disarm(verifyTicket);") && body.Contains("Interlocked.Exchange(ref _psyncReapplyRedrawOnce, 1);")
                && body.Contains("Pair.ReapplyCachedData(forced: true);") && body.Contains("return;"), "427/440 (PFAF-27): the promotion disarms the watchdog and asks for one reapply-scoped forced redraw, then skips the restart");
            Expect(fk.Contains("if (fullRestart && soundOnlyNoRedraw)"), "427 (PFAF-27): the settle re-check only runs for a sound-only no-redraw apply");
            Expect(fk.Contains("scds[{count}]={all} resolved={resolved}") && fk.Contains("mode={mode}") && fk.Contains("expected.Keys.Select(ApplyChangeSummary.TruncateGamePath)")
                && fk.Contains("SoundOnlyRefreshRule.DescribeScdFile(resolvedFile)") && fk.Contains("ticket.Expected, ticket.MatchedFilePath);"),
                "427 (PFAF-27): the soundonly-verify line has the pre-restart mode, every .scd, and the resolved file");
            Expect(es.Contains("public static unsafe string ReadMode(nint address)"), "427 (PFAF-27): the mode can be read for the log");
        }
        // L-1
        Expect(m.Contains("Logger.LogDebug(\"Forced reapply of {pair} requested by {caller} (light: no mods or redraw if unchanged)\", msg.Pair.UserData.AliasOrUID, caller);")
            && !m.Contains("Forced reapply of {pair} requested by {caller}{light}") && !m.Contains("msg.Pair.PairUIDName"), "427 (L-1): light reapply requests log at Debug; none uses UID:character name");
        Expect(h.Contains("Logger.LogDebug(\"[BASE-{appbase}] Reapply of {pair} is full, not light") && !h.Contains("Logger.LogInformation(\"[BASE-{appbase}] Reapply of {player} is full, not light"),
            "427 (L-1): the full-not-light fallback logs at Debug with the alias or UID");
        Expect(!r.Contains("Logger.LogInformation(\"Texture cap: refreshing") && r.Contains("Logger.LogInformation(\"Texture cap: {pair} body textures changed (Gear and bodies); one redraw so they reload\", Pair.UserData.AliasOrUID);"),
            "427 (L-1): the cap lines use the alias or UID; the in-place refresh is Debug, the one redraw stays INF");
        // L-2 and mutant fold
        var toJson = rules.IndexOf("public string ToJson()", rules.IndexOf("class CapDecisionStore", StringComparison.Ordinal), StringComparison.Ordinal);
        var ser = rules.IndexOf("return JsonSerializer.Serialize(new Dto(signature, snapshot));", toJson, StringComparison.Ordinal);
        var lockEnd = rules.IndexOf("        }\n        try\n        {", toJson, StringComparison.Ordinal);
        Expect(toJson > 0 && lockEnd > toJson && ser > lockEnd, "427 (L-2): the decision store serializes a snapshot after the lock is released");
        Expect(c.Contains("_delayedReady[uid] = TextureCapRules.FoldReady(waiting, gear, body, fromSettings);") && !c.Contains("waiting.FromSettings &&"), "427 (mutant): PublishReady folds through the tested rule");
        Expect(c.Contains("StringComparer.OrdinalIgnoreCase));\n        // What the pair can use now") && !c.Contains("caps.Keys);"), "427 (L-2): the cap job stores decisions only (no seen set)");
    }
}

// 1.15.6.427 (PFAF-28): the stuck "+1 waiting" download queue
{
    // 1: tier slots no longer hold idle upper-tier shares
    Expect(MareSynchronos.WebAPI.Files.TierSlots.Reserve(4) == null && MareSynchronos.WebAPI.Files.TierSlots.Allowances(4, new int[5]) == null, "427 (PFAF-28): below 5 slots there is no split");
    string R(int total) => string.Join("/", MareSynchronos.WebAPI.Files.TierSlots.Reserve(total)!);
    Expect(R(5) == "1/1/1/0/0" && R(10) == "1/1/1/0/0" && R(20) == "1/1/1/0/0", "427 (PFAF-28): the reserve is 3 slots for 5..23 slots, top tier first");
    Expect(R(24) == "1/1/1/1/0" && R(30) == "2/1/1/1/0" && R(40) == "2/1/1/1/0" && R(100) == "2/1/1/1/0", "427 (PFAF-28): the reserve is at most 5 slots");
    string A(int total, params int[] demand) => string.Join("/", MareSynchronos.WebAPI.Files.TierSlots.Allowances(total, demand)!);
    Expect(A(20, 0, 0, 0, 0, 50) == "1/1/1/0/17", "427 (PFAF-28): an everyone-else crowd gets every slot except the reserve (17 of 20, not 7)");
    Expect(A(20, 0, 0, 0, 0, 0) == "1/1/1/0/17", "427 (PFAF-28): idle shares are not kept back");
    Expect(A(20, 1, 0, 0, 0, 50).StartsWith("1/"), "427 (PFAF-28): a newly arrived top-tier player has a slot while the crowd saturates the rest");
    Expect(A(20, 5, 0, 0, 0, 30) == "5/1/1/0/13", "427 (PFAF-28): a tier with demand takes what it needs, the others keep their reserve");
    Expect(A(20, 30, 0, 0, 0, 30) == "20/0/0/0/0", "427 (PFAF-28): a top tier's demand is capped by the total");
    Expect(A(20, 0, 0, 0, 3, 0) == "1/1/1/3/14", "427 (PFAF-28): the direct tier claws up to its demand");
    var sumsOk = true;
    var rnd = new Random(427);
    for (var total = 5; total <= 40; total++)
        for (var n = 0; n < 50; n++)
        {
            var d = new int[5]; for (var i = 0; i < 5; i++) d[i] = rnd.Next(0, 3) == 0 ? 0 : rnd.Next(0, 45);
            var al = MareSynchronos.WebAPI.Files.TierSlots.Allowances(total, d)!;
            if (al.Sum() != total || al.Any(x => x < 0)) sumsOk = false;
        }
    Expect(sumsOk, "427 (PFAF-28): the allowances always add up to the total and are never negative");
    Expect(MareSynchronos.WebAPI.Files.TierSlots.Describe(20).Contains("reserve 1/1/1/0") && MareSynchronos.WebAPI.Files.TierSlots.Describe(3).StartsWith("no split"), "427 (PFAF-28): the description names the reserve");

    // 2: a slot handed to a waiter that was cancelled goes back
    {
        var log = new List<string>();
        Expect(MareSynchronos.WebAPI.Files.SlotHandoff.Complete(() => true, () => log.Add("forget"), () => log.Add("release")) && log.Count == 0, "427 (PFAF-28): a waiter that gets the slot keeps it");
        var got = MareSynchronos.WebAPI.Files.SlotHandoff.Complete(() => false, () => log.Add("forget"), () => log.Add("release"));
        Expect(!got && string.Join(",", log) == "forget,release", "427 (PFAF-28): when the waiter was cancelled first the holder is forgotten and the slot is released");
        var tcs = new TaskCompletionSource();
        tcs.TrySetCanceled();
        log.Clear();
        Expect(!MareSynchronos.WebAPI.Files.SlotHandoff.Complete(() => tcs.TrySetResult(), () => log.Add("forget"), () => log.Add("release")) && log.Count == 2, "427 (PFAF-28): a real cancelled task source takes the release path");
    }
    var qF = FindSource("PlayerSync", "WebAPI", "Files", "DownloadPriorityQueue.cs");
    var orF = FindSource("PlayerSync", "WebAPI", "Files", "FileTransferOrchestrator.cs");
    var fmF = FindSource("PlayerSync", "WebAPI", "Files", "FileDownloadManager.cs");
    var uiF = FindSource("PlayerSync", "UI", "DownloadUi.cs");
    Expect(qF != null && orF != null && fmF != null && uiF != null, "427 (PFAF-28): sources found");
    if (qF != null && orF != null && fmF != null && uiF != null)
    {
        var q = File.ReadAllText(qF).Replace("\r\n", "\n");
        var o = File.ReadAllText(orF).Replace("\r\n", "\n");
        var m = File.ReadAllText(fmF).Replace("\r\n", "\n");
        var u = File.ReadAllText(uiF).Replace("\r\n", "\n");
        var pump = q.IndexOf("public void Pump()", StringComparison.Ordinal);
        var hand = q.IndexOf("SlotHandoff.Complete(() => next.Tcs.TrySetResult()", pump, StringComparison.Ordinal);
        var rel = q.IndexOf("_releaseSlot();", pump, StringComparison.Ordinal);
        Expect(pump > 0 && hand > pump && rel > hand && q.IndexOf("lock (_lock)", pump, StringComparison.Ordinal) < hand, "427 (PFAF-28): Pump hands the slot through the tested rule inside the lock");
        var lockEnd = q.IndexOf("        }\n\n        for (; staleHandoffs > 0; staleHandoffs--)", pump, StringComparison.Ordinal);
        Expect(lockEnd > hand && rel > lockEnd, "427 (PFAF-28): the stale slot is released after the queue lock is left (no semaphore call under the lock)");
        Expect(q.Contains("_holders.Remove(next.Key);") && q.Contains("_holderPairs.Remove(next.Key);") && q.Contains("() => staleHandoffs++"), "427 (PFAF-28): a lost hand-over drops the holder entry and counts one slot to give back");
        Expect(q.Contains("public bool TryForgetHolder(string? key, long sequence)") && q.Contains("if (!SlotHandoff.ForgetIfHolder(_holderSeq, key, sequence)) return false;") && q.Contains("_holderSeq[next.Key] = next.Sequence;"), "428 (LOW-1): the queue forgets a holder only when this waiter holds it, and records the sequence");
        Expect(o.Contains("_priorityQueue.SetSlotReleaser(() => ReleaseDownloadSlot());") && o.Contains("if (_priorityQueue.TryForgetHolder(ticket.Key, ticket.Sequence)) ReleaseDownloadSlot();") && o.Contains("public void ReleaseDownloadSlotIfHeld(in SlotTicket ticket)") && !o.Contains("TryForgetHolder(key)"), "428 (LOW-1): the orchestrator releases a cancelled wait only when this waiter is the holder, and the semaphore release is keyless");
        var oce = 0; var at = 0;
        while ((at = m.IndexOf("_orchestrator.ReleaseDownloadSlotIfHeld(slot);", at, StringComparison.Ordinal)) >= 0) { oce++; at++; }
        Expect(oce == 2 && !m.Contains("ReleaseDownloadSlotIfHeld(directDownload.Hash)"), "428 (LOW-1): both direct-download waits release only this waiter's ticket, never by hash alone");
        var c1 = m.IndexOf("catch (OperationCanceledException)\n                    {\n                        Logger.LogDebug(\"{hash}: Detected cancellation of file queued for direct download", StringComparison.Ordinal);
        Expect(c1 > 0 && m.IndexOf("ReleaseDownloadSlotIfHeld(slot);", c1, StringComparison.Ordinal) < m.IndexOf("RemoveDownload(directDownload);", c1, StringComparison.Ordinal)
            && m.Contains("var slot = _orchestrator.WaitForDownloadSlot(directDownload.Hash, batchTier, transferToken, batchInfo.Pair);")
            && m.Contains("var slot = _orchestrator.WaitForDownloadSlot(directDownload.Hash, batchTier, token, batchInfo.Pair);"), "428 (LOW-1): the ticket is taken before the wait, and the identity release comes before the row is removed");

        // 3: a disposed manager ends its batches; ghost rows are dropped
        var led = new MareSynchronos.WebAPI.Files.BatchLedger<string>();
        led.Begin("a"); led.Begin("b"); led.Begin("c");
        Expect(led.End("b") && !led.End("b") && led.Count == 2, "427 (PFAF-28): an ended batch leaves the ledger once");
        var drained = led.Drain();
        Expect(drained.Count == 2 && drained.Contains("a") && drained.Contains("c") && led.Count == 0 && led.Drain().Count == 0, "427 (PFAF-28): Drain returns every open batch once");
        var dispose = m.IndexOf("protected override void Dispose(bool disposing)", StringComparison.Ordinal);
        var clear = m.IndexOf("ClearDownload();", dispose, StringComparison.Ordinal);
        var drainAt = m.IndexOf("foreach (var open in _openBatches.Drain())", dispose, StringComparison.Ordinal);
        Expect(drainAt > dispose && drainAt < clear && m.IndexOf("new DownloadFinishedMessage(open)", drainAt, StringComparison.Ordinal) > drainAt, "427 (PFAF-28): Dispose publishes the finished message for every open batch");
        Expect(m.Contains("_openBatches.Begin(batchInfo);\n        Mediator.Publish(new DownloadStartedMessage(batchInfo, _downloadStatus));") && m.Contains("_openBatches.End(batchInfo);\n            SafePublish(() => Mediator.Publish(new DownloadFinishedMessage(batchInfo))"), "427 (PFAF-28): a batch is opened with its start message and closed with its finished message");
        Expect(m.Contains("var who = DownloadRowRules.LogWho(batchInfo.Pair?.UserData.AliasOrUID, batchInfo.DisplayType);")
            && m.Contains("if (DownloadRowRules.LogEndAtInfo(n))")
            && m.Contains("Logger.LogInformation(\"Download batch finished for {pair}: {count} file(s) in {ms} ms\", who, n, ms);")
            && m.Contains("Logger.LogDebug(\"Download batch finished for {pair}: {count} file(s) in {ms} ms\", who, n, ms);")
            && !m.Contains("AliasOrUID ?? batchInfo.DisplayName"), "428 (LOW-2): download-end INF uses alias/UID or the batch type, never a character name, and empty batches are Debug");
        Expect(m.Contains("Logger.LogInformation(\"Download batch of {pair} ended with the download manager\", DownloadRowRules.LogWho(open.Pair?.UserData.AliasOrUID, open.DisplayType));"), "428 (LOW-2): dispose INF uses LogWho, not DisplayName");
        Expect(u.Contains("Mediator.Subscribe<DisconnectedMessage>(this, (_) =>\n        {\n            _currentDownloads.Clear();"), "427 (PFAF-28): a disconnect clears the overlay rows");
        var prune = u.IndexOf("IsStaleRow(item.Key, item.Value)", StringComparison.Ordinal);
        Expect(prune > 0 && u.IndexOf("if (_currentDownloads.TryRemove(item.Key, out _))", prune, StringComparison.Ordinal) > prune
            && u.Contains("LogInformation(\"Transfer overlay: dropped a stuck download row for {who} (no progress for over {s} s, nothing queued for it)\",\n                        DownloadRowRules.LogWho(item.Key.Pair?.UserData.AliasOrUID, item.Key.DisplayType), (int)DownloadRowRules.StaleAfter.TotalSeconds);")
            && u.Contains("DownloadRowRules.IsStale(Environment.TickCount64 - started"), "428 (LOW-2): stuck rows are dropped through the tested rule and the INF line uses alias/UID or type, not the character name");
        Expect(u.Contains("DownloadRowRules.WaitingSummary(waiting, names ?? [])") && u.Contains("ImGui.SetTooltip(\"Waiting: \" + string.Join(\", \", waitingNames))") && u.Contains("waitingNames.Add(BatchName(item.Key));"), "427 (PFAF-28): the waiting batch names are shown");
    }
    var ageOk = (long)MareSynchronos.WebAPI.Files.DownloadRowRules.StaleAfter.TotalMilliseconds;
    bool St(long age = 200_000, bool active = false, long bytes = 0, int files = 0, bool beyond = false, bool pair = true, int qw = 0, int qr = 0)
        => MareSynchronos.WebAPI.Files.DownloadRowRules.IsStale(age, active, bytes, files, beyond, pair, qw, qr);
    Expect(ageOk == 120_000, "427 (PFAF-28): rows are looked at after 120 s");
    Expect(St() && St(files: 2) && St(files: 2, pair: false, qw: 4), "427 (PFAF-28): an empty row, or a row nothing is queued for, is stale");
    Expect(!St(age: ageOk - 1) && St(age: ageOk), "427 (PFAF-28): the age boundary is 120 s");
    Expect(!St(active: true) && !St(bytes: 1), "427 (PFAF-28): a running or moving transfer is never stale");
    Expect(!St(files: 2, beyond: true), "427 (PFAF-28): files waiting on the server queue keep the row");
    Expect(!St(files: 2, qw: 1) && !St(files: 2, qr: 1) && St(files: 2), "427 (PFAF-28): a row the slot queue still holds is kept");
    Expect(!St(files: 0, active: true), "427 (PFAF-28): the empty-row shortcut still needs no running work");
    Expect(MareSynchronos.WebAPI.Files.DownloadRowRules.WaitingSummary(2, new string[0]) == "+2 waiting"
        && MareSynchronos.WebAPI.Files.DownloadRowRules.WaitingSummary(2, new[] { "Anna", "Bo" }) == "+2 waiting (Anna, Bo)"
        && MareSynchronos.WebAPI.Files.DownloadRowRules.WaitingSummary(5, new[] { "A", "B", "C", "D", "E" }) == "+5 waiting (A, B, C +2 more)"
        && MareSynchronos.WebAPI.Files.DownloadRowRules.WaitingSummary(1, new[] { "Averyveryverylongcharname" }) == "+1 waiting (Averyveryverylon)", "427 (PFAF-28): the summary names the waiting batches");
}

// 1.15.6.428 (audit 115672 LOW-1 / LOW-2 / I-4)
{
    // LOW-1: two downloads share a hash; cancelling the first waiter must not release the second's slot
    var holders = new Dictionary<string, long>(StringComparer.Ordinal) { ["same-hash"] = 2 };
    Expect(!MareSynchronos.WebAPI.Files.SlotHandoff.ForgetIfHolder(holders, "same-hash", 1) && holders["same-hash"] == 2,
        "428 (LOW-1): a cancelled waiter does not release another download of the same hash");
    Expect(MareSynchronos.WebAPI.Files.SlotHandoff.ForgetIfHolder(holders, "same-hash", 2) && holders["same-hash"] == 2,
        "428 (LOW-1): the waiter that holds the slot is recognized (the map is not mutated by the predicate)");
    Expect(!MareSynchronos.WebAPI.Files.SlotHandoff.ForgetIfHolder(holders, "other", 2), "428 (LOW-1): a missing key is not a holder");
    holders[""] = 2;
    Expect(!MareSynchronos.WebAPI.Files.SlotHandoff.ForgetIfHolder(holders, "", 2) && !MareSynchronos.WebAPI.Files.SlotHandoff.ForgetIfHolder(holders, null, 2),
        "428 (LOW-1): an empty or null key is never a holder, even if present in the map");
    Expect(!MareSynchronos.WebAPI.Files.SlotHandoff.IsThisHolder(null, 1) && !MareSynchronos.WebAPI.Files.SlotHandoff.IsThisHolder(2, 1)
        && MareSynchronos.WebAPI.Files.SlotHandoff.IsThisHolder(1, 1), "428 (LOW-1): only this waiter's sequence is the holder");

    // LOW-2: INF names
    var L = MareSynchronos.WebAPI.Files.DownloadRowRules.LogWho;
    Expect(L("alias", "Character") == "alias" && L("UID123", "Stage") == "UID123" && L(null, "Character") == "Character"
        && L("", "Stage") == "Stage" && L("  ", "") == "batch" && L(null, null) == "batch",
        "428 (LOW-2): INF logs use alias or UID, or the batch type, never a blank or a missing name");
    Expect(!MareSynchronos.WebAPI.Files.DownloadRowRules.LogEndAtInfo(0) && MareSynchronos.WebAPI.Files.DownloadRowRules.LogEndAtInfo(1)
        && MareSynchronos.WebAPI.Files.DownloadRowRules.LogEndAtInfo(40), "428 (LOW-2): empty batches are not logged at Information");

    var msgF = FindSource("PlayerSync", "Services", "Mediator", "Messages.cs");
    Expect(msgF != null, "428 (I-4): Messages.cs found");
    if (msgF != null)
    {
        var msg = File.ReadAllText(msgF).Replace("\r\n", "\n");
        Expect(msg.Contains("public long BatchId { get; } = Interlocked.Increment(ref NextBatchId);")
            && msg.Contains("private static long NextBatchId;"), "428 (I-4): each download batch has a unique id so two batches for the same pair do not collide in the ledger");
    }
}



// 1.15.6.434 (kept in 435): Finalizing UI, finalize concurrency, virtual mip offsets, verified-OK memo.
{
    Expect(DownloadFinalizeRules.Concurrency(true, 16) == 1, "434: Wine/Mac finalize concurrency stays at 1");
    Expect(DownloadFinalizeRules.Concurrency(false, 2) == 3 && DownloadFinalizeRules.Concurrency(false, 4) == 3,
        "434: PCs with 4 or fewer cores stay at 3 finalize slots");
    Expect(DownloadFinalizeRules.Concurrency(false, 8) == 6 && DownloadFinalizeRules.Concurrency(false, 10) == 8
        && DownloadFinalizeRules.Concurrency(false, 32) == 16,
        "434: PCs use cores-2, clamped to 6..16");
    Expect(DownloadFinalizeRules.ShowFinalizing(downloading: 1, decompressing: 2, finalized: 0, totalFiles: 3, transferredBytes: 100, totalBytes: 100) == false,
        "434: still-downloading rows do not say Finalizing");
    Expect(DownloadFinalizeRules.ShowFinalizing(0, 2, 1, 3, 100, 100)
        && DownloadFinalizeRules.Label(true, 1, 3, "1/3 (100/100)") == "Finalizing 1/3",
        "434: after bytes are in, unpacking rows say Finalizing k/n");
    Expect(DownloadFinalizeRules.Label(false, 1, 3, "1/3 (100/100)") == "1/3 (100/100)",
        "434: in-progress downloads still show the byte text");

    byte[] VirtualHeader(ushort w, ushort h, uint format, int mips, bool virtualOffsets)
    {
        var b = new byte[80];
        BitConverter.TryWriteBytes(b.AsSpan(0), 0x800000u);
        BitConverter.TryWriteBytes(b.AsSpan(4), format);
        BitConverter.TryWriteBytes(b.AsSpan(8), w);
        BitConverter.TryWriteBytes(b.AsSpan(10), h);
        BitConverter.TryWriteBytes(b.AsSpan(12), (ushort)1);
        b[14] = (byte)mips; b[15] = 1;
        long packed = 80, virtualOff = 80;
        for (var i = 0; i < mips; i++)
        {
            var mw = Math.Max(1, w >> i);
            var mh = Math.Max(1, h >> i);
            var off = virtualOffsets ? virtualOff : packed;
            BitConverter.TryWriteBytes(b.AsSpan(28 + i * 4), (uint)off);
            packed += TexMipTrimmer.MipSize(format, mw, mh);
            virtualOff += (long)mw * mh * 4;
        }
        return b;
    }
    const uint bc7 = 0x6432u;
    var virt = VirtualHeader(1024, 1024, bc7, 3, virtualOffsets: true);
    long packedLen = 80 + TexMipTrimmer.MipSize(bc7, 1024, 1024) + TexMipTrimmer.MipSize(bc7, 512, 512) + TexMipTrimmer.MipSize(bc7, 256, 256);
    Expect(!CacheTruncationCheck.LooksTruncatedTexHeader(virt, packedLen),
        "434: a packed BC7 file with virtual uncompressed mip offsets is not flagged");
    Expect(CacheTruncationCheck.LooksTruncatedTexHeader(virt, packedLen - 1),
        "434: the same layout cut one byte short of the packed size is still flagged");
    var packedHdr = VirtualHeader(1024, 1024, bc7, 3, virtualOffsets: false);
    Expect(!CacheTruncationCheck.LooksTruncatedTexHeader(packedHdr, packedLen)
        && CacheTruncationCheck.LooksTruncatedTexHeader(packedHdr, packedLen - 1),
        "434: tightly packed offsets still use the packed-size check (412 behaviour kept)");

    var memoDir = Path.Combine(Path.GetTempPath(), "hp-okmemo-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(memoDir);
    var texPath = Path.Combine(memoDir, "ok.tex");
    var complete = new byte[144];
    var tiny = VirtualHeader(4, 16, 0x3431u, 1, virtualOffsets: false);
    Array.Copy(tiny, complete, 80);
    File.WriteAllBytes(texPath, complete);
    CacheTruncationCheck.InitializeMemo(memoDir);
    Expect(!CacheTruncationCheck.LooksTruncatedMemoized(texPath), "434: a complete packed texture is remembered as OK");
    CacheTruncationCheck.FlushMemo();
    var memoFile = Path.Combine(memoDir, CacheTruncationCheck.MemoFileName);
    Expect(File.Exists(memoFile) && File.ReadAllText(memoFile).Contains(texPath, StringComparison.OrdinalIgnoreCase),
        "434: the verified-OK memo is written next to config, keyed for reload");

    var uiF = FindSource("PlayerSync", "UI", "DownloadUi.cs");
    var dlF = FindSource("PlayerSync", "WebAPI", "Files", "FileDownloadManager.cs");
    Expect(uiF != null && dlF != null, "434: UI and download sources found");
    if (uiF != null && dlF != null)
    {
        var ui = File.ReadAllText(uiF).Replace("\r\n", "\n");
        var dl = File.ReadAllText(dlF).Replace("\r\n", "\n");
        Expect(ui.Contains("DownloadFinalizeRules.ShowFinalizing")
            && ui.Contains("DownloadFinalizeRules.Label")
            && dl.Contains("DownloadFinalizeRules.Concurrency(LowPriorityFile.IsWine, Environment.ProcessorCount)")
            && dl.Contains("statusCallback.Invoke(DownloadStatus.Finalized)"),
            "434: bars use Finalizing; the finalize gate uses the scaled concurrency; a finished file is marked Finalized");
    }
}

// 1.15.6.435: the height-pause whitelist override is removed; height auto-pause is the normal two-way server pause.
{
    Expect(FindSource("PlayerSync", "PlayerData", "Services", "HeightPauseWhitelistService.cs") == null
        && FindSource("PlayerSync", "PlayerData", "Data", "HeightPauseWhitelistRule.cs") == null
        && FindSource("PlayerSync", "PlayerData", "Data", "HeightPauseWhitelistGate.cs") == null
        && FindSource("PlayerSync", "PlayerData", "Data", "HeightPausePathStore.cs") == null,
        "435: override types are removed");

    var apiF = FindSource("PlayerSync", "WebAPI", "SignalR", "ApiController.cs");
    var perfSvcF = FindSource("PlayerSync", "PlayerData", "Services", "PlayerPerformanceService.cs");
    var pairF = FindSource("PlayerSync", "PlayerData", "Pairs", "Pair.cs");
    var mgrF = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationManager.cs");
    var hF = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs");
    var uiF = FindSource("PlayerSync", "UI", "SettingsUi.Performance.cs");
    var cfgF = FindSource("PlayerSync", "Services", "VierAIConfig.cs");
    var plugF = FindSource("PlayerSync", "Plugin.cs");
    Expect(apiF != null && perfSvcF != null && pairF != null && mgrF != null && hF != null && uiF != null && cfgF != null && plugF != null,
        "435: sources found");
    if (apiF != null && perfSvcF != null && pairF != null && mgrF != null && hF != null && uiF != null && cfgF != null && plugF != null)
    {
        var api = File.ReadAllText(apiF).Replace("\r\n", "\n");
        var perf = File.ReadAllText(perfSvcF).Replace("\r\n", "\n");
        var pair = File.ReadAllText(pairF).Replace("\r\n", "\n");
        var mgr = File.ReadAllText(mgrF).Replace("\r\n", "\n");
        var h = File.ReadAllText(hF).Replace("\r\n", "\n");
        var ui = File.ReadAllText(uiF).Replace("\r\n", "\n");
        var cfg = File.ReadAllText(cfgF).Replace("\r\n", "\n");
        var plug = File.ReadAllText(plugF).Replace("\r\n", "\n");

        var pauseAsync = api.IndexOf("public async Task PauseAsync(PauseMessage request", StringComparison.Ordinal);
        var nextMethod = api.IndexOf("public async Task UnPauseAsync", pauseAsync < 0 ? 0 : pauseAsync, StringComparison.Ordinal);
        var body = pauseAsync >= 0 && nextMethod > pauseAsync ? api[pauseAsync..nextMethod] : "";
        var setPaused = body.IndexOf("perm.SetPaused(paused: true);", StringComparison.Ordinal);
        var setPerms = body.IndexOf("await UserSetPairPermissions(new UserPermissionsDto(userData, perm)).ConfigureAwait(false);", StringComparison.Ordinal);
        var permBody = setPaused >= 0 && setPerms > setPaused
            ? body[..(setPerms + "await UserSetPairPermissions(new UserPermissionsDto(userData, perm)).ConfigureAwait(false);".Length)]
            : "";
        Expect(pauseAsync > 0 && nextMethod > pauseAsync
            && setPaused >= 0 && setPerms > setPaused
            && permBody.Contains("perm.SetPaused(paused: true);")
            && permBody.Contains("await UserSetPairPermissions(new UserPermissionsDto(userData, perm)).ConfigureAwait(false);")
            && !permBody.Contains("ThresholdHeight")
            && !permBody.Contains("ShouldSetServerPause")
            && !permBody.Contains("is local only"),
            "435: PauseAsync always sends a two-way server pause (SetPaused + UserSetPairPermissions), including for height");

        Expect(perf.Contains("_mediator.Publish(new PauseMessage(pair.UserData, PauseReason.ThresholdHeight, pauseDuration));")
            && !perf.Contains("SkipHeightPause")
            && !perf.Contains("HeightPauseAllowWhitelistedSound")
            && !perf.Contains("HeightPauseWhitelist"),
            "435: CheckForRspHeight publishes a height PauseMessage with no whitelist skip");

        Expect(pair.Contains("public bool IsPaused => UserPair.OwnPermissions.IsPaused();")
            && !pair.Contains("IsLocalHeightPaused")
            && !pair.Contains("PSyncHasHeightPauseExemptSound"),
            "435: IsPaused is only the server permission pause");

        Expect(!mgr.Contains("NoteIncoming") && !mgr.Contains("ShouldHoldApplyForHeightPause") && !mgr.Contains("HeightPauseWhitelistService"),
            "435: incoming data is not noted or held for a height-pause override");

        Expect(h.Contains("private void PSyncNoteIncomingSounds(CharacterData? data)")
            && !h.Contains("HeightPausePathsNotedMessage")
            && !h.Contains("HeightPauseSoundChangedMessage")
            && h.Contains("PSyncHasWhitelistedSound"),
            "435: sound noting remains for download priority and Noises, not for a height override");

        Expect(!ui.Contains("Allow players playing a whitelisted sound past the height limit")
            && !ui.Contains("HeightPauseAllowWhitelistedSound")
            && ui.Contains("private void DrawPerformanceHeightPausing()"),
            "435: the override toggle is gone; Auto Height Pausing UI remains");

        Expect(!cfg.Contains("public bool HeightPauseAllowWhitelistedSound")
            && cfg.Contains("Try(\"HeightPauseAllowWhitelistedSound\", _ => { });"),
            "435: the leftover config key is ignored so older config files still load");

        Expect(!plug.Contains("HeightPauseWhitelistService") && !plug.Contains("HeightPausePathStore") && !plug.Contains("HeightPauseWhitelistGate")
            && plug.Contains("CacheTruncationCheck.InitializeMemo"),
            "435: the override service is not registered; the texture memo still loads");
    }
}


// 1.15.6.436: the Noises lists show only custom sounds that were played (a modded file on disk), in the main window too.
{
    // A default game sound resolves to a game path, not a file on disk: raw or redirected, it is not listed.
    Expect(!SoundListingRules.CountsAsPlayedSound(true, false, "sound/foot/foot_stone/foot_stone_walk_a.scd"), "436: a raw vanilla footstep is not listed");
    Expect(!SoundListingRules.CountsAsPlayedSound(false, false, "sound/foot/foot_stone/foot_stone_walk_a.scd"), "436: a footstep resolved to its game path is not listed");
    Expect(!SoundListingRules.CountsAsPlayedSound(false, false, "sound/battle/sword/slash_a.scd"), "436: a vanilla battle sound is not listed");
    Expect(!SoundListingRules.CountsAsPlayedSound(false, false, "sound/vfx/some_other.scd"), "436: a swap to another game file is not listed");
    // A load that only has a game path / nothing, or the mute target, is not a played custom sound.
    Expect(!SoundListingRules.CountsAsPlayedSound(false, false, ""), "436: an empty file path is not listed");
    Expect(!SoundListingRules.CountsAsPlayedSound(false, false, null), "436: a missing file path is not listed");
    Expect(!SoundListingRules.CountsAsPlayedSound(false, true, "C:\\mods\\x\\song.scd"), "436: the mute target is never listed");
    Expect(!SoundListingRules.CountsAsPlayedSound(true, false, "C:\\mods\\x\\song.scd"), "436: a raw load is never listed");
    // A real modded file on disk is listed (a drive, a UNC path and a unix path).
    Expect(SoundListingRules.CountsAsPlayedSound(false, false, "C:\\mods\\x\\song.scd"), "436: a modded file on a drive is listed");
    Expect(SoundListingRules.CountsAsPlayedSound(false, false, "\\\\server\\cache\\song.scd"), "436: a modded file on a UNC path is listed");
    Expect(SoundListingRules.CountsAsPlayedSound(false, false, "/mnt/cache/song.scd"), "436: a modded file on a unix path is listed");
    Expect(SoundListingRules.IsDiskPath("C:\\a.scd") && !SoundListingRules.IsDiskPath("ab") && !SoundListingRules.IsDiskPath("vfx/a.scd"), "436: IsDiskPath edges");

    // A muted pair's request redirected to the mute target: their own sounds count, default game sounds do not.
    Expect(SoundListingRules.CountsAsMutedPlay(true, "sound/foot/foot_stone/foot_stone_walk_a.scd"), "436: a muted pair's own synced sound counts even under a default prefix");
    Expect(!SoundListingRules.CountsAsMutedPlay(false, "sound/foot/foot_stone/foot_stone_walk_a.scd"), "436: a muted pair's footstep is not a muted play");
    Expect(!SoundListingRules.CountsAsMutedPlay(false, "SOUND\\BATTLE\\x.scd"), "436: the default-prefix check ignores case and slashes");
    Expect(SoundListingRules.CountsAsMutedPlay(false, "vfx/dj/track.scd"), "436: a muted pair's referenced vfx sound still counts");

    // The main window hides game-channel-muted rows the same way the standalone window does.
    Expect(!SoundListingRules.MainWindowListed(true, true, false, true), "436: a playing row on muted game channels is hidden in the main window");
    Expect(!SoundListingRules.MainWindowListed(false, true, true, true), "436: a muted row on muted game channels is hidden in the main window");
    Expect(SoundListingRules.MainWindowListed(true, false, false, true), "436: a playing row is listed");
    Expect(SoundListingRules.MainWindowListed(false, false, true, true), "436: a player you muted after they made noise stays listed");
    Expect(!SoundListingRules.MainWindowListed(false, false, true, false), "436: a muted player who never made noise is not listed");
    Expect(!SoundListingRules.MainWindowListed(false, false, false, true), "436: a faded, unmuted row is not listed");
    Expect(!SoundListingRules.MainWindowListed(false, false, false, false), "436: a pair with only sound files and no play is not listed");

    // Wiring: the load handler uses the rule after observing for muting; the main-window list uses the same rule.
    var phF = FindSource("PlayerSync", "PlayerData", "Handlers", "PairHandler.cs");
    var saF = FindSource("PlayerSync", "Services", "SoundActivity.cs");
    var fsF = FindSource("PlayerSync", "Services", "PSyncForeignSounds.cs");
    Expect(phF != null && saF != null && fsF != null, "436: sources found");
    if (phF != null && saF != null && fsF != null)
    {
        var ph = File.ReadAllText(phF).Replace("\r\n", "\n");
        var sa = File.ReadAllText(saF).Replace("\r\n", "\n");
        var fs = File.ReadAllText(fsF).Replace("\r\n", "\n");
        var observe = ph.IndexOf("Pair.PSyncObserveForeignSound(resourceLoad.GamePath);", StringComparison.Ordinal);
        var gate = ph.IndexOf("SoundListingRules.CountsAsPlayedSound(resourceLoad.Raw, false, ScdInfo.NormalizePath(", StringComparison.Ordinal);
        var apply = ph.IndexOf("ApplySoundLoad(gamePath, filePath, loadedAt, info.Value)", StringComparison.Ordinal);
        Expect(observe > 0 && gate > observe && apply > gate, "436: the played-sound gate runs after the mute observation and before any listing");
        Expect(!ph.Contains("ClassifyGameFileAsync") && !ph.Contains("TryGetGameInfo"), "436: game-file sounds are no longer listed");
        Expect(ph.Contains("SoundListingRules.CountsAsMutedPlay(knownOwn, resourceLoad.GamePath)"), "436: a muted player's footsteps are not recorded as a muted play");
        Expect(sa.Contains("SoundListingRules.MainWindowListed(IsListed(pair, now), SoundChannelLog.HiddenByGameMute(pair.UserData.UID, now),")
            && !sa.Contains("if (SoundChannelLog.HiddenByGameMute(pair.UserData.UID, now)) return true;"),
            "436: the main window uses the shared rule and no longer shows hidden rows");
        // 437 (audit 115681 INFO-1): args 3 and 4 are pinned too (own mute flag; heard-before flag), in order, on the same call.
        Expect(sa.Contains("SoundListingRules.MainWindowListed(IsListed(pair, now), SoundChannelLog.HiddenByGameMute(pair.UserData.UID, now),\n            pair.UserPair?.OwnPermissions.IsDisableSounds() ?? false, pair.SoundStateSince != null || pair.SoundMutedPlayAt != null);")
            && !sa.Contains("pair.UserPair?.OwnPermissions.IsDisableSounds() ?? true")
            && !sa.Contains("pair.SoundStateSince != null && pair.SoundMutedPlayAt != null"),
            "437: IsListedInMainWindow passes the mute flag as arg 3 and (state seen OR muted play seen) as arg 4");
        Expect(fs.Contains("SoundListingRules.IsDiskPath(ScdInfo.NormalizePath(filePath))"), "436: IsDiskPath shares the rule");
        Expect(!ph.Contains("Pair.PSyncObserveForeignSound(resourceLoad.GamePath);\n            if (!PSyncForeignSounds.IsDiskPath"), "436: the observation still happens for muting");
    }
}


// 1.15.6.437: finalize cache writes leave the gate and the single disk thread; unpacked bytes waiting for a write are capped.
{
    // Rules per platform (1.15.6.440: PC workers raised to 6, clamped 6..8; Wine/Mac stays 1).
    Expect(DownloadFinalizeRules.WriteWorkers(false) == 6, "440: a PC finalizes cache writes on 6 write workers");
    Expect(DownloadFinalizeRules.WriteWorkers(true) == 1, "437: Wine/Mac keeps a single cache writer");
    Expect(DownloadFinalizeRules.ReleaseGateBeforeWrite(false) && !DownloadFinalizeRules.ReleaseGateBeforeWrite(true),
        "437: a PC releases the gate before the write; Wine/Mac holds it through the paced write");
    Expect(DownloadFinalizeRules.MaxPendingWriteBytes >= 256L * 1024 * 1024 && DownloadFinalizeRules.MaxPendingWriteBytes <= 512L * 1024 * 1024,
        "437: the pending-write cap is between 256 and 512 MB");

    bool Done(Task t, int ms = 2000) => t.Wait(ms);
    bool NotDone(Task t, int ms = 150) => !t.Wait(ms);

    // 1. The gate is released before the write (PC), so another file can unpack while a write is still running; Wine/Mac holds it.
    {
        var gate = new TieredGate(1);
        var budget = new ByteBudget(1000);
        var writeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var unpacks = 0;
        var run = FinalizePipeline.RunAsync<byte[], (long, int)>(gate, budget, true, () => Task.CompletedTask,
            () => { Interlocked.Increment(ref unpacks); return new byte[10]; }, b => b.LongLength,
            async b => { writeStarted.TrySetResult(true); await writeRelease.Task; return (b.LongLength, 1); },
            estimatedBytes: 10);
        Expect(Done(writeStarted.Task), "437: the write starts");
        Expect(gate.CurrentCount == 1, "437: the gate is released while the write is still running (PC)");
        var run2 = FinalizePipeline.RunAsync<byte[], (long, int)>(gate, budget, true, () => Task.CompletedTask,
            () => { Interlocked.Increment(ref unpacks); return new byte[10]; }, b => b.LongLength,
            b => Task.FromResult((b.LongLength, 2)),
            estimatedBytes: 10);
        Expect(Done(run2) && Volatile.Read(ref unpacks) == 2 && run2.Result is { } r2 && r2.Item2 == 2,
            "437: a second file unpacks and finishes while the first file's write is still pending");
        Expect(NotDone(run), "437: the first file is not done until its write finishes");
        writeRelease.SetResult(true);
        Expect(Done(run) && gate.CurrentCount == 1 && budget.InFlight == 0, "437: after the write the gate is free and the budget is empty");
    }
    {
        var gate = new TieredGate(1);
        var budget = new ByteBudget(1000);
        var writeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = FinalizePipeline.RunAsync<byte[], (long, int)>(gate, budget, false, () => Task.CompletedTask,
            () => new byte[10], b => b.LongLength,
            async b => { writeStarted.TrySetResult(true); await writeRelease.Task; return (b.LongLength, 1); },
            estimatedBytes: 10);
        Expect(Done(writeStarted.Task) && gate.CurrentCount == 0, "437: Wine/Mac keeps the gate during the write");
        writeRelease.SetResult(true);
        Expect(Done(run) && gate.CurrentCount == 1, "437: Wine/Mac frees the gate after the write");
    }

    // 2. The memory cap blocks once reached, resumes when a write finishes; one file bigger than the cap still goes through.
    {
        var gate = new TieredGate(8);
        var budget = new ByteBudget(100);
        var releases = new List<TaskCompletionSource<bool>>();
        var unpacks = 0;
        Task<(long, int)?> Start(int n, long size)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (releases) releases.Add(tcs);
            return FinalizePipeline.RunAsync<byte[], (long, int)>(gate, budget, true, () => Task.CompletedTask,
                () => { Interlocked.Increment(ref unpacks); return new byte[size]; }, b => b.LongLength,
                async b => { await tcs.Task; return (b.LongLength, n); },
                estimatedBytes: size);
        }
        var a = Start(1, 50);
        var b2 = Start(2, 50);   // 50 + 50 == cap: both fit and unpack
        SpinWait.SpinUntil(() => Volatile.Read(ref unpacks) == 2, 2000);
        Expect(Volatile.Read(ref unpacks) == 2 && budget.InFlight == 100, "437: two files unpack while within the cap");
        var c = Start(3, 50);    // in flight 100 == cap: must wait before unpacking
        Thread.Sleep(200);
        Expect(Volatile.Read(ref unpacks) == 2 && !c.IsCompleted, "437: unpacking waits while the pending-write bytes are at the cap");
        lock (releases) releases[0].SetResult(true);
        Expect(Done(a) && SpinWait.SpinUntil(() => Volatile.Read(ref unpacks) == 3, 2000), "437: unpacking resumes when a write finishes and frees room");
        lock (releases) { releases[1].SetResult(true); releases[2].SetResult(true); }
        Expect(Done(b2) && Done(c) && budget.InFlight == 0, "437: everything drains to an empty budget");
    }
    {
        var budget = new ByteBudget(10);
        var gate = new TieredGate(2);
        var rel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var big = FinalizePipeline.RunAsync<byte[], (long, int)>(gate, budget, true, () => Task.CompletedTask,
            () => new byte[500], b => b.LongLength, async b => { await rel.Task; return (b.LongLength, 1); },
            estimatedBytes: 500);
        SpinWait.SpinUntil(() => budget.InFlight == 500, 2000);
        Expect(budget.InFlight == 500, "437: a file larger than the cap goes through when nothing else is pending");
        var waiter = budget.ReserveAsync(5);
        Expect(NotDone(waiter), "437: nothing else unpacks behind an over-cap file");
        rel.SetResult(true);
        Expect(Done(big) && Done(waiter) && budget.InFlight == 5, "437: the over-cap file's write releases the waiters");
        budget.Release(waiter.Result);
        Expect(budget.InFlight == 0, "437: releasing waiter reservation empties budget");
    }

    // 3. Failure paths: a hash failure, a blocked file or a write failure frees the gate and the budget.
    {
        var gate = new TieredGate(1);
        var budget = new ByteBudget(1000);
        var t1 = FinalizePipeline.RunAsync<byte[], (long, int)>(gate, budget, true, () => Task.CompletedTask,
            () => throw new InvalidDataException("hash"), b => b.LongLength, b => Task.FromResult((1L, 1)));
        Expect(Done(Task.WhenAny(t1)) && t1.IsFaulted && gate.CurrentCount == 1 && budget.InFlight == 0, "437: an unpack failure frees the gate and counts no bytes");
        var wrote = false;
        var t2 = FinalizePipeline.RunAsync<byte[], (long, int)>(gate, budget, true, () => Task.CompletedTask,
            () => null, b => b.LongLength, b => { wrote = true; return Task.FromResult((1L, 1)); });
        Expect(Done(t2) && t2.Result == null && !wrote && gate.CurrentCount == 1 && budget.InFlight == 0, "437: a blocked file is not written and frees the gate");
        var t3 = FinalizePipeline.RunAsync<byte[], (long, int)>(gate, budget, true, () => Task.CompletedTask,
            () => new byte[50], b => b.LongLength, b => throw new IOException("disk full"));
        Expect(Done(Task.WhenAny(t3)) && t3.IsFaulted && gate.CurrentCount == 1 && budget.InFlight == 0, "437: a write failure frees the gate and the budget, and the file is not reported done");
        var t4 = FinalizePipeline.RunAsync<byte[], (long, int)>(gate, budget, false, () => throw new IOException("read"),
            () => new byte[1], b => b.LongLength, b => Task.FromResult((1L, 1)));
        Expect(Done(Task.WhenAny(t4)) && t4.IsFaulted && gate.CurrentCount == 1, "437: a read failure frees the gate");
    }

    // 4. Done fires only after the write: the result (and so the DB save and the Finalized status) comes after the write ends.
    {
        var gate = new TieredGate(2);
        var budget = new ByteBudget(1000);
        var log = new List<string>();
        var rel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = FinalizePipeline.RunAsync<byte[], (long, int)>(gate, budget, true, () => Task.CompletedTask,
            () => { lock (log) log.Add("unpack"); return new byte[5]; }, b => b.LongLength,
            async b => { await rel.Task; lock (log) log.Add("write-end"); return (b.LongLength, 1); });
        var persisted = run.ContinueWith(_ => { lock (log) log.Add("persist"); }, TaskScheduler.Default);
        Thread.Sleep(150);
        lock (log) Expect(string.Join(",", log) == "unpack", "437: no persist and no done before the write finishes");
        rel.SetResult(true);
        Expect(Done(persisted), "437: the persist continuation runs after the write");
        lock (log) Expect(string.Join(",", log) == "unpack,write-end,persist", "437: order is unpack, write end, then persist");
    }

    // 5. The write pool: N workers run N writes at once and no more; failures do not kill a worker; Dispose drains the queue.
    {
        using var pool = new FinalizeWritePool(3, "psync-test");
        var running = 0; var peak = 0;
        var gate3 = new CountdownEvent(3);
        var open = new ManualResetEventSlim(false);
        var tasks = new List<Task<int>>();
        for (var i = 0; i < 6; i++)
        {
            tasks.Add(pool.RunAsync(() =>
            {
                var now = Interlocked.Increment(ref running);
                int p; while (now > (p = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, now, p) != p) { }
                if (gate3.CurrentCount > 0) gate3.Signal();
                open.Wait(2000);
                Interlocked.Decrement(ref running);
                return 1;
            }));
        }
        Expect(gate3.Wait(2000), "437: three writes run at the same time on a 3-worker pool");
        Thread.Sleep(150);
        Expect(Volatile.Read(ref peak) == 3 && pool.Workers == 3, "437: a 3-worker pool never runs more than 3 writes at once");
        open.Set();
        Expect(Task.WaitAll(tasks.ToArray(), 3000), "437: the queued writes all finish");
        var bad = pool.RunAsync<int>(() => throw new IOException("x"));
        Expect(Done(Task.WhenAny(bad)) && bad.IsFaulted, "437: a failed write faults only its own task");
        Expect(Done(pool.RunAsync(() => 7)) , "437: the pool keeps working after a failed write");
    }
    {
        var pool = new FinalizeWritePool(1, "psync-test-drain");
        var started = new ManualResetEventSlim(false); var go = new ManualResetEventSlim(false);
        var done = 0;
        var first = pool.RunAsync(() => { started.Set(); go.Wait(2000); Interlocked.Increment(ref done); return 1; });
        started.Wait(2000);
        var second = pool.RunAsync(() => { Interlocked.Increment(ref done); return 2; });
        var disposer = Task.Run(() => pool.Dispose());
        Thread.Sleep(100);
        go.Set();
        Expect(Done(disposer, 4000) && first.IsCompletedSuccessfully && second.IsCompletedSuccessfully && Volatile.Read(ref done) == 2,
            "437: Dispose lets the queued writes finish before it returns");
        var late = pool.RunAsync(() => 1);
        Expect(Done(Task.WhenAny(late)) && late.IsFaulted, "437: a write queued after Dispose is refused, not lost");
        var hookStart = 0; var hookEnd = 0;
        var hooked = new FinalizeWritePool(2, "psync-test-hook", () => Interlocked.Increment(ref hookStart), () => Interlocked.Increment(ref hookEnd));
        SpinWait.SpinUntil(() => Volatile.Read(ref hookStart) == 2, 2000);
        hooked.Dispose();
        Expect(Volatile.Read(ref hookStart) == 2 && Volatile.Read(ref hookEnd) == 2, "437: each worker runs the thread start and end hooks once");
    }

    // Wiring.
    var fdmF = FindSource("PlayerSync", "WebAPI", "Files", "FileDownloadManager.cs");
    var fcF = FindSource("PlayerSync", "FileCache", "FileCompactor.cs");
    var bdwF = FindSource("PlayerSync", "FileCache", "BackgroundDiskWorker.cs");
    Expect(fdmF != null && fcF != null && bdwF != null, "437: sources found");
    if (fdmF != null && fcF != null && bdwF != null)
    {
        var fdm = File.ReadAllText(fdmF).Replace("\r\n", "\n");
        var fc = File.ReadAllText(fcF).Replace("\r\n", "\n");
        var bdw = File.ReadAllText(bdwF).Replace("\r\n", "\n");
        var bodyStart = fdm.IndexOf("DecompressVerifyAndWriteAsync(DownloadFileTransfer", StringComparison.Ordinal);
        var body = bodyStart > 0 ? fdm[bodyStart..] : string.Empty;
        Expect(fdm.Contains("private static readonly ByteBudget s_writeBudget = new(DownloadFinalizeRules.MaxPendingWriteBytes);")
            && body.Contains("FinalizePipeline.RunAsync<byte[], (long Size, DateTime LastWriteUtc)>(")
            && body.Contains("s_finalizeGate, s_writeBudget, DownloadFinalizeRules.ReleaseGateBeforeWrite(LowPriorityFile.IsWine),"),
            "437: the finalize step runs through the pipeline with the gate, the budget and the platform rule");
        Expect(!body.Contains("await s_finalizeGate.WaitAsync()") && !body.Contains("s_finalizeGate.Release();"),
            "437: the finalize step no longer takes or frees the gate by hand (the pipeline does, before the write on PC)");
        var persist = fdm.IndexOf("await PersistFileToStorageAsync(directDownload.Hash, finalFilename, stored.Value.Size", StringComparison.Ordinal);
        var finalized = fdm.IndexOf("statusCallback.Invoke(DownloadStatus.Finalized);", persist > 0 ? persist : 0, StringComparison.Ordinal);
        var storedAt = fdm.IndexOf("var stored = await Task.Run(() => DecompressVerifyAndWriteAsync(", StringComparison.Ordinal);
        Expect(storedAt > 0 && persist > storedAt && finalized > persist,
            "437: the file is persisted and marked Finalized only after DecompressVerifyAndWriteAsync (the write) returned");
        Expect(fc.Contains("DownloadFinalizeRules.WriteWorkers(dalamudUtilService.IsWine)")
            && fc.Contains("if (writeWorkers > 1)")
            && fc.Contains("if (_writePool != null)")
            && fc.Contains("_writePool.RunAsync(() =>")
            && fc.Contains("_writePool?.Dispose();"),
            "437: finalize writes use the write pool on PC and the single disk thread on Wine/Mac; Dispose drains the pool");
        Expect(fc.Contains("LowPriorityFile.WriteAllBytesWithTimes(filePath, decompressedFile, creationUtc, lastAccessUtc, lastWriteUtc);")
            && !fc.Contains("_writePool.RunAsync(() =>\n                {\n                    LowPriorityFile.WriteAllBytes(filePath"),
            "437: the pool writes the same stamped file as before (no new write path)");
        Expect(bdw.Contains("Volatile.Read(ref _externalWrites) == 0 && _idle.TryDequeue(out var idle)")
            && bdw.Contains("public void BeginExternalWrite()") && bdw.Contains("public void EndExternalWrite()")
            && fc.Contains("_disk.BeginExternalWrite();") && fc.Contains("_disk.EndExternalWrite();"),
            "437: idle maintenance still waits while a finalize write is pending, now also on the pool");
    }
}


// 1.15.6.439: finalize priority (tier-ordered gate, byte budget and write pool) + same-hash write dedupe.
{
    FinalizePriorityTests.Run(Expect);

    // Wiring pins.
    var fdmF = FindSource("PlayerSync", "WebAPI", "Files", "FileDownloadManager.cs");
    var fcF = FindSource("PlayerSync", "FileCache", "FileCompactor.cs");
    var ftoF = FindSource("PlayerSync", "WebAPI", "Files", "FileTransferOrchestrator.cs");
    Expect(fdmF != null && fcF != null && ftoF != null, "439: sources found");
    if (fdmF != null && fcF != null && ftoF != null)
    {
        var fdm = File.ReadAllText(fdmF).Replace("\r\n", "\n");
        var fc = File.ReadAllText(fcF).Replace("\r\n", "\n");
        var fto = File.ReadAllText(ftoF).Replace("\r\n", "\n");
        var bodyStart = fdm.IndexOf("DecompressVerifyAndWriteAsync(DownloadFileTransfer", StringComparison.Ordinal);
        var body = bodyStart > 0 ? fdm[bodyStart..] : string.Empty;
        Expect(fdm.Contains("private static readonly TieredGate s_finalizeGate = new(DownloadFinalizeRules.Concurrency(LowPriorityFile.IsWine, Environment.ProcessorCount));"),
            "439: FileDownloadManager uses TieredGate for s_finalizeGate");
        Expect(fdm.Contains("var finalizeTier = Math.Min(batchTier, _orchestrator.GetTier(batchInfo.Pair, directDownload.Hash));")
            && fdm.Contains("DecompressVerifyAndWriteAsync(directDownload, payload, finalFilename, origin, fileExtension, batchInfo, finalizeTier)"),
            "439: FileDownloadManager computes per-file tier and passes it into DecompressVerifyAndWriteAsync");
        Expect(body.Contains("tier: tier")
            && body.Contains("_fileCompactor.WriteAllBytesWithTimesAsync(finalFilename, bytes, creationUtc, DateTime.UtcNow, lastWriteUtc, CancellationToken.None, tier)"),
            "439: DecompressVerifyAndWriteAsync passes tier to FinalizePipeline.RunAsync and FileCompactor.WriteAllBytesWithTimesAsync");
        Expect(fto.Contains("public int GetTier(MareSynchronos.PlayerData.Pairs.Pair? pair, string? fileHash) => _priorityQueue.GetTier(pair, fileHash);"),
            "439: FileTransferOrchestrator exposes per-file GetTier for finalize");
        Expect(fc.Contains("private readonly MareSynchronos.WebAPI.Files.InFlightWrites _inFlightWrites = new();")
            && fc.Contains("await _inFlightWrites.RunAsync(key, slot =>")
            && fc.Contains("slot.Attach(promoter);")
            && fc.Contains("await _inFlightWrites.RunAsync(key, () => _disk.RunAsync(() =>"),
            "439: FileCompactor deduplicates concurrent writes on both the write-pool and disk-worker paths and promotes queued writes");
        Expect(fc.Contains("int tier = MareSynchronos.WebAPI.Files.PriorityTiers.Everyone")
            && fc.Contains("}, tier, out var promoter);"),
            "439: FileCompactor passes tier to FinalizeWritePool.RunAsync");
    }
}


// 1.15.6.438: Auto Height Pausing is back under Performance; VierAI > Height Pause is gone (UI-only, config keys unchanged).
{
    var perfF = FindSource("PlayerSync", "UI", "SettingsUi.Performance.cs");
    var vierF = FindSource("PlayerSync", "UI", "SettingsUi.VierAI.cs");
    Expect(perfF != null && vierF != null, "438: Performance and VierAI UI sources found");
    if (perfF != null && vierF != null)
    {
        var perf = File.ReadAllText(perfF).Replace("\r\n", "\n");
        var vier = File.ReadAllText(vierF).Replace("\r\n", "\n");
        Expect(perf.Contains("new(PerformanceTabs.Height, \"Auto Height Pausing\", DrawPerformanceHeightPausing)")
            && perf.Contains("Height")
            && perf.Contains("private void DrawPerformanceHeightPausing()")
            && !perf.Contains("Auto Height Pausing is now under VierAI > Height Pause."),
            "438: Auto Height Pausing is a Performance tab again, with no VierAI pointer");
        Expect(!vier.Contains("VierAITabs.Height")
            && !vier.Contains("DrawVierAIHeight")
            && !vier.Contains("Height Pause")
            && !vier.Contains("Performance > Auto Height Pausing"),
            "438: the VierAI > Height Pause section is removed");
        Expect(!perf.Contains("Allow players playing a whitelisted sound past the height limit")
            && !perf.Contains("HeightPauseAllowWhitelistedSound")
            && !vier.Contains("HeightPauseAllowWhitelistedSound"),
            "438: the removed whitelist-sound override is still gone");
    }
}

// 1.15.6.440 / 1.15.6.441: write pool priority, strict tier priority, budget-before-gate, wake-all, debounced saves, per-tier stage timings, P1/P2/P3/P4, V2/V3/B1/A2.
Build440Tests.Run(Expect, parts => FindSource(parts));

// 1.15.6.442: texture-cap GPU-size estimator, present-player pruning + recent list, 2h history ring + markers, per-bucket attribution, window wiring.
Build442Tests.Run(Expect, parts => FindSource(parts));

// Next build (delta): drawn delta for the perf warning triangle count on the main window.
PerfDeltaTests.Run(Expect, parts => FindSource(parts));

// 1.15.6.443: DJ / sound-only fixes (pair-level whitelist priority, 8 s verify + late-load cancel + 1 retry, mid-loop removal, diagnostics).
Build443Tests.Run(Expect, parts => FindSource(parts));

// 1.15.6.444: Audit Bot NO-GO blockers (framework-thread reapply, SSRF guard, apply cleanup, file swaps & expansion bounds, Discord OAuth URI).
Build444Tests.Run(Expect, parts => FindSource(parts));

if (failed != 0)
{
    Console.Error.WriteLine($"{failed} failed, {passed} passed");
    return 1;
}

Console.WriteLine($"{passed} tests passed");
return 0;

// 1.15.6.422 (421 audit F-1): a stand-in for CharacterData in the baseline test
internal sealed record BaselineFake(string Hash, string[] Files);

// 1.15.6.423: a model of one pair's application gate (running id + ReapplyAfterCurrent) and the filter rule a run uses
internal sealed class UnmuteSim
{
    private readonly ReapplyAfterCurrent _gate = new();
    private bool _running;
    private bool _wantMuted;
    public bool AppliedMuted { get; private set; }
    public void SetMuted(bool muted) => _wantMuted = muted;
    /// <summary>"started" (runs now, applying the current state when it ends) or "queued" (another application is running).</summary>
    public string Request(bool byUser)
    {
        if (_running) { _gate.Queue(byUser); return "queued"; }
        _running = true;
        _pendingState = _wantMuted;
        return "started";
    }
    private bool _pendingState;
    public readonly record struct EndResult(bool Ran, bool ByUser, bool Redraw);
    /// <summary>The running application finishes; a queued reapply then runs at once with the filter state of that moment.</summary>
    public EndResult End()
    {
        if (_running) { AppliedMuted = _pendingState; _running = false; }
        if (!_gate.TryTake(out var byUser, out _)) return new EndResult(false, false, false);
        var before = AppliedMuted;
        var redraw = SoundOnlyRefreshRule.FilterChanged(true, before ? "sig-muted" : "sig-unmuted", _wantMuted ? "sig-muted" : "sig-unmuted");
        AppliedMuted = _wantMuted;
        return new EndResult(true, byUser, redraw);
    }
}
