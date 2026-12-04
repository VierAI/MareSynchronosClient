using Dalamud.Interface.Utility;

namespace MareSynchronos.UI;

/// <summary>
/// 1.15.6.417: Settings &gt; VierAI &gt; About. Lists what this VierAI build adds or changes compared with official
/// PlayerSync, including behind-the-scenes behaviour that has no setting of its own. Public wording only.
/// </summary>
public partial class SettingsUi
{
    private void DrawVierAIAbout()
    {
        _uiShared.BigText($"VierAI-fied PlayerSync {_uiShared.Version}");
        UiSharedService.TextWrapped($"Based on official PlayerSync {PlayerSyncUpstreamVersion}.");
        ImGuiHelpers.ScaledDummy(6);
        UiSharedService.TextWrapped("This page lists what this VierAI build adds or changes compared with official PlayerSync, including things that run behind the scenes and have no setting of their own.");
        ImGuiHelpers.ScaledDummy(8);

        DrawVierAIAboutSection("Syncing and downloads",
        [
            "Downloads are ordered by priority: listed players, in-game friends, party and alliance, direct pairs, then everyone else, with nearer people first within a tier.",
            "A player the game is not drawing waits for their files, unless they are listed, a friend, or in your party or alliance.",
            "An apply is held until that player's files have finished downloading, and a redraw waits if a download for them is still running.",
            "Cached files that are empty, truncated, or no longer match their hash are removed and fetched again.",
            "Only game mod file types are accepted; files that look like programs or archives are refused, and hashes and paths are checked so files stay in the cache folder.",
            "On Mac and Linux, downloads are limited and spaced out so a burst is less likely to crash the game.",
            "Missing files are not retried automatically; use Force re-download for one player.",
        ]);
        DrawVierAIAboutSection("Visuals and redraws",
        [
            "A friend's data is applied across several frames instead of all at once, so the game stays smoother.",
            "After a redraw, Customize+ and Heels are applied again once the skeleton is ready, so people are less likely to load half-finished.",
            "A queued redraw is tied to that character, so it is never sent to someone else who appears in the same slot.",
            "Friends who are sitting, lying down, or holding a pose keep that pose when a redraw or reapply would have restarted their emote sound.",
            "When only sound files change, the character can be updated without a full redraw (see Noises); the dance is reloaded so a DJ's next track can start, and if it does not, that player is redrawn once.",
            "Texture Cap can shrink oversized textures on small models, can clamp textures to a chosen maximum (1k, 2k or 4k), and can cap other players' eye textures at a chosen maximum size.",
            "The Memory budget can order people within each priority tier nearest first or cheapest first (lowest VRAM), avoids flicker by favoring people who are already shown, and applies its settings only when you press Apply.",
        ]);
        DrawVierAIAboutSection("Sound",
        [
            "The Noises list and window show people who are actually playing a sound or recently did, including sounds started by their animations or effects, and mute applies to those too.",
            "Unmuting or Reapply Last Data restarts a looping emote so their music comes back, without resetting a sitting friend's pose.",
        ]);
        DrawVierAIAboutSection("Crash safety",
        [
            "Files that fail the crash checks are skipped and remembered; you can review or clear them under Pairs & Files.",
            "A crash only blocks a file if the same file is loading in a second crash; a crash caused by another plugin is ignored, and older single-crash blocks are lifted automatically.",
            "Missing body parts can be repaired automatically after a load (see Pairs & Files).",
        ]);
        DrawVierAIAboutSection("Uploads and stats",
        [
            "Upload totals count the compressed bytes actually sent; files the server already had are shown separately on the usage page.",
        ]);
        DrawVierAIAboutSection("Performance and crash fixes",
        [
            "Many smaller performance and crash fixes, including smoother work in busy areas, retries that back off instead of looping, safer file reads on Mac and Linux, and checks that models and animations are valid before they are applied.",
        ]);
        DrawVierAIAboutSection("Other",
        [
            "Fork settings are saved in their own file, so they are kept if you switch between this build and official PlayerSync.",
        ]);
    }

    private void DrawVierAIAboutSection(string heading, string[] lines)
    {
        _uiShared.BigText(heading);
        foreach (var line in lines)
            UiSharedService.TextWrapped("• " + line);
        ImGuiHelpers.ScaledDummy(6);
    }
}
