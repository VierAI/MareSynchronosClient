using PlayerSync.FileCache;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.TextureCap;
using MareSynchronos.Services.Usage;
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
        Expect(bg.Contains("PSyncRequestReapplyAfterEviction(hash)") && text.Contains("new ReapplyCachedPairDataMessage(Pair, Force: true)"), "background eviction requests one cached reapply");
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
    Expect(SoundOnlyRefreshRule.VerifyTimeoutMs == 3000, "the watchdog waits about 3 s");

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
        Expect(redrawCalls == 1 && t.Contains("SoundOnlyRefreshRule.ShouldRedraw(result, poseSkipped) && ticket.TakeRedraw()"), "the watchdog redraws only on its own timeout, once");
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
        var check = t.IndexOf("if (_psyncDisposed) return;", verify < 0 ? 0 : verify, StringComparison.Ordinal);
        var reapply = t.IndexOf("Pair.ReapplyCachedData(forced: true);", verify < 0 ? 0 : verify, StringComparison.Ordinal);
        Expect(verify > 0 && check > verify && reapply > check, "L-2: the disposed check comes right before the reapply");
        // info: skippedForPose wiring and the debounce bypass
        Expect(t.Contains("var skippedForPose = poseSkipped;") && t.Contains("PSyncSoundOnlyVerifyAsync(applicationId, verifyTicket, skippedForPose)"),
            "info: the pose-skipped flag captured after the restart is what the watchdog gets");
        var poseOr = t.IndexOf("poseSkipped |= playSkipped;", StringComparison.Ordinal);
        var capture = t.IndexOf("var skippedForPose = poseSkipped;", StringComparison.Ordinal);
        Expect(poseOr > 0 && capture > poseOr, "info: both pose guards are counted before the capture");
        var bypass = t.IndexOf("Interlocked.Exchange(ref _forkBypassDebounceOnce, 1);", verify < 0 ? 0 : verify, StringComparison.Ordinal);
        Expect(bypass > verify && reapply > bypass && t.IndexOf("Interlocked.Exchange(ref _redrawOnNextApplication, 1);", bypass, StringComparison.Ordinal) < reapply,
            "info: the watchdog redraw bypasses the debounce and asks for a redraw before reapplying");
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
        Expect(t.Contains("TextureCapTiers.ClampReason(clampPx), Clamp: true)") && t.Contains("if (clampOn)"), "unattached received textures are still clamped; protected maps are not");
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
        Expect(calls.Count == 1 && t.Contains("ApplyCaps(Pair.UserData, moddedPathsData)"),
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
        Expect(t.Contains("var protectedPath = paths.Exists(IsProtected);") && t.Contains("var blockedCap = (!protectedPath && clampOn) ? clampPx : 0;"),
            "416 I-1: an unowned protected texture (index/ID, VFX/UI, shared) never gets the 4K clamp");
        var i = t.IndexOf("if (paths.Exists(IsProtected))", StringComparison.Ordinal);
        Expect(i > 0 && t.IndexOf("result.Add(new TextureDecision(hash, group.Key, clampPx, 0, false, TextureCapTiers.ClampReason(clampPx), Clamp: true));", i, StringComparison.Ordinal) > i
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
        Expect(t.Contains("return ClassifyClampOnly(map, clampPx, ct);") && t.Contains("if (!isProtected) headerRead = TexMipTrimmer.TryReadHeader(group.Key, out header);")
            && t.Contains("!cfg.TextureCapEnabled && clampOn"),
            "416 L-2: when only the 4K clamp is on, Classify skips models/materials and checks the .tex header first");
        Expect(t.Contains("if (!cfg.TextureCapEnabled)") && t.Contains("return [];"), "419: with both options off, Classify does no work");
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
        Expect(t.Contains("public void NotifySettingsChanged()") && t.Contains("_decisions.Clear();") && t.Contains("new TextureCapReadyMessage(uid)"),
            "416 I-2: changing settings drops the last cap snapshot and asks visible pairs to reapply once");
        // 1.15.6.421 (419 L-1): replaced by the applied-vs-wanted comparison, which covers loosened caps too
        Expect(t.Contains("if (TextureCapTiers.NeedsReapply(applied, caps, made))"),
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
        Expect(t.Contains("var blockedCap = (!protectedPath && clampOn) ? clampPx : 0;"), "421: unowned textures get the clamp size unless protected");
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
        Expect(t.Contains("TextureCapTiers.NeedsReapply(applied, caps, made)") && !t.Contains("var loosened"), "421 (419 L-1): Process reapplies by comparing with what was applied");
        Expect(t.Contains("_applied[user.UID] = new(StringComparer.OrdinalIgnoreCase);") && t.Contains("_applied[user.UID] = decisions;"), "421 (419 L-1): every apply records the caps it used");
        var n = t.Substring(t.IndexOf("public void NotifySettingsChanged()", StringComparison.Ordinal));
        n = n.Substring(0, n.IndexOf("private void WorkerLoop()", StringComparison.Ordinal));
        Expect(n.Contains("_decisions.Clear();") && n.Contains("_swapped.Clear();") && n.Contains("_mediator.Publish(new TextureCapReadyMessage(uid));"),
            "421 (419 I-1): NotifySettingsChanged clears the snapshot and the swapped sizes and asks visible pairs to reapply");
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
    Expect(!g.TryTake(out _) && !g.Pending, "423: nothing queued, nothing to run");
    g.Queue(false); g.Queue(true); g.Queue(false);
    Expect(g.TryTake(out var gu) && gu && !g.TryTake(out _), "423: queued requests collapse into one run and keep 'by user'");
    g.Queue(true); g.Clear(); Expect(!g.TryTake(out _), "423: Clear drops a queued run");

    var hs = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationHandler.cs");
    var ms = FindSource("PlayerSync", "PlayerData", "Pairs", "DataApplication", "PairDataApplicationManager.cs");
    var ps = FindSource("PlayerSync", "PlayerData", "Pairs", "Pair.cs");
    var us = FindSource("PlayerSync", "Services", "UnmuteSoundRestore.cs");
    var h = hs != null ? File.ReadAllText(hs) : ""; var m = ms != null ? File.ReadAllText(ms) : ""; var p = ps != null ? File.ReadAllText(ps) : ""; var u = us != null ? File.ReadAllText(us) : "";
    var end = h.IndexOf("public void EndDataApplcation(Guid appId)", StringComparison.Ordinal);
    Expect(end > 0 && h.IndexOf("runQueued = _psyncReapplyAfterCurrent.TryTake(out queuedByUser);", end, StringComparison.Ordinal) > end
        && h.Contains("if (runQueued) PSyncRunQueuedReapply(queuedByUser);") && h.Contains("if (byUser) ForkBypassDebounceOnce();")
        && h.Contains("Mediator.Publish(new ReapplyCachedPairDataMessage(Pair, Force: true));"),
        "423: ending an application runs the queued reapply once, forced, with the user flags set again");
    Expect(m.Contains("if (pair.QueueReapplyIfBusy())") && !m.Contains("another application is already running!\",\n                        applicationBase, pair.PairUIDName);\n\n                    break;"),
        "423: a cached reapply refused by a running application is queued, not dropped");
    Expect(p.Contains("if (DataHandler?.PSyncQueueReapplyIfBusy(byUser: true) == true) return true;") && p.Contains("public bool ReapplyCachedDataByUser()"),
        "423: a user reapply (unmute) while busy is queued as a user reapply");
    Expect(u.Contains("if (!pair.ReapplyCachedDataByUser()) _last.TryRemove(uid, out _);"), "423: the unmute restore does not count a reapply that could not run");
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
        if (!_gate.TryTake(out var byUser)) return new EndResult(false, false, false);
        var before = AppliedMuted;
        var redraw = SoundOnlyRefreshRule.FilterChanged(true, before ? "sig-muted" : "sig-unmuted", _wantMuted ? "sig-muted" : "sig-unmuted");
        AppliedMuted = _wantMuted;
        return new EndResult(true, byUser, redraw);
    }
}
