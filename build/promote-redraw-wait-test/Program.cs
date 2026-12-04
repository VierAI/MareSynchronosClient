using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services.TextureCap;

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
        Expect(System.Text.RegularExpressions.Regex.Matches(text, @"RestorePose\(chara,").Count >= 2, "both PlayEmote calls restore the pose after");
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
        var cutPath = Path.Combine(dir, "de676922-cut"); File.WriteAllBytes(cutPath, file.AsSpan(0, 5100).ToArray());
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

if (failed != 0)
{
    Console.Error.WriteLine($"{failed} failed, {passed} passed");
    return 1;
}

Console.WriteLine($"{passed} tests passed");
return 0;
