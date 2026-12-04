using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MareSynchronos.UI.ModernUi;
using System.Numerics;

namespace MareSynchronos.UI;

/// <summary>
/// 1.15.6.302: one "VierAI" page in Settings with every setting the VierAI fork added (owner request).
/// The controls were moved here unchanged from their old places; config keys (vierai-config.json and the
/// upstream config files) are untouched, so saved settings carry over. Old places are noted on each tab.
/// </summary>
public partial class SettingsUi
{
    private UiNav.Tab<VierAITabs>? _selectedTabVierAI;

    private IReadOnlyList<UiNav.Tab<VierAITabs>>? _vierAITabs;
    private IReadOnlyList<UiNav.Tab<VierAITabs>> VierAITabsList => _vierAITabs ??=
    [
        new(VierAITabs.Noises, "Noises", DrawVierAINoises),
        new(VierAITabs.Animations, "Animations", DrawVierAIAnimations),
        new(VierAITabs.Downloads, "Downloads", DrawVierAIDownloads),
        new(VierAITabs.Pairs, "Pairs & Files", DrawVierAIPairs),
        new(VierAITabs.TextureCap, "Texture Cap", DrawVierAITextureCap),
        new(VierAITabs.Memory, "Memory", DrawVierAIMemory),
        new(VierAITabs.Diagnostics, "Diagnostics", DrawVierAIDiagnostics),
        new(VierAITabs.About, "About", DrawVierAIAbout),
    ];

    private enum VierAITabs
    {
        Noises,
        Animations,
        Downloads,
        Pairs,
        TextureCap,
        Memory,
        Diagnostics,
        About,
    }

    private readonly MareSynchronos.UI.Components.TransferUsageView _transferUsageView = new();

    private void DrawVierAISettings()
    {
        _lastTab = "VierAI";

        _selectedTabVierAI = UiNav.DrawTabsUnderline(_theme, VierAITabsList, _selectedTabVierAI, _uiShared.IconFont);

        using var child = ImRaii.Child("##panel", new Vector2(0, 0), false);

        _selectedTabVierAI.TabAction.Invoke();
    }

    private static void DrawVierAIMovedFrom(string oldPlace)
    {
        ImGui.TextDisabled("Moved here from " + oldPlace + ".");
    }

    private void DrawVierAINoises()
    {
        _uiShared.BigText("Noises & Sounds");
        DrawVierAIMovedFrom("Interface > Game UI (the Noises window gear opens this tab)");
        ImGuiHelpers.ScaledDummy(2);
        DrawSoundActivitySettings();
    }

    private void DrawVierAIAnimations()
    {
        DrawAnimationSettings();
        DrawVierAIMovedFrom("Interface > Animations");
    }

    private void DrawVierAIDownloads()
    {
        DrawTransfersPriority();
        DrawVierAIMovedFrom("Transfers > Priority");

        ImGuiHelpers.ScaledDummy(5);
        Ui.DrawHorizontalRule(_theme);
        _uiShared.BigText("Transfer usage");
        DrawVierAIMovedFrom("Transfers > Usage");
        _uiShared.DrawHelpText("Also available as its own window from the chart icon in the main window title bar.");
        _transferUsageView.Draw(_uiShared);

        ImGuiHelpers.ScaledDummy(5);
        Ui.DrawHorizontalRule(_theme);
        _uiShared.BigText("Changed by VierAI, still in their usual place");
        _uiShared.DrawHelpText("These are standard PlayerSync settings. VierAI only changed their limits and how they are shared, so they stay where they always were.");
        using (ImRaii.PushIndent())
        {
            UiSharedService.TextWrapped("Transfers > Bandwidth > Maximum Parallel Downloads: limit raised from 30 to 50 and split across the priority tiers above.");
            UiSharedService.TextWrapped("Sync Settings > Pair Loading > Max Concurrent Applications: limit raised from 20 to 50, default 20 (was 10), split across the priority tiers above.");
            UiSharedService.TextWrapped("Performance > Auto Threshold Pausing: its warning limits also drive the VierAI over-limit label (Memory tab).");
        }
    }

    private void DrawVierAIPairs()
    {
        _uiShared.BigText("Pairs & Files");
        ImGuiHelpers.ScaledDummy(2);

        // Moved from Interface > PlayerSync UI.
        var showUnique = MareSynchronos.Services.VierAIConfigStore.Current.ShowSyncshellUniqueCount;
        if (ImGui.Checkbox("Show people only reachable through each syncshell (green number)", ref showUnique))
        {
            MareSynchronos.Services.VierAIConfigStore.Current.ShowSyncshellUniqueCount = showUnique;
            MareSynchronos.Services.VierAIConfigStore.MarkDirty();
        }
        _uiShared.DrawHelpText("Next to each syncshell in the main window: how many members you would lose by leaving it (not directly paired and in none of your other syncshells)." + UiSharedService.TooltipSeparator +
            "Moved here from Interface > PlayerSync UI.");

        ImGuiHelpers.ScaledDummy(5);
        Ui.DrawHorizontalRule(_theme);
        ImGui.TextUnformatted("Blocked files and automatic repair");
        _uiShared.DrawHelpText("The crash check itself (\"Filter out broken files that are likely to cause the game to crash\") is a standard setting and stays in Sync Settings > Filtering.");
        DrawVierAIMovedFrom("Sync Settings > Filtering");
        // 1.15.5.1415: files blocked by validation or by the crash quarantine are remembered across restarts.
        var fileSafety = PlayerSync.FileCache.PSyncFileSafetyStore.Instance;
        if (fileSafety != null)
        {
            using (ImRaii.PushIndent())
            {
                ImGui.TextUnformatted($"Blocked files: {fileSafety.BadCount}");
                ImGui.SameLine();
                using (ImRaii.Disabled(fileSafety.BadCount == 0))
                {
                    if (ImGui.Button("Clear blocked files"))
                    {
                        _ = fileSafety.ClearBadAsync();
                    }
                }
                _uiShared.DrawHelpText("Files that failed the crash checks, or that were being applied when the game closed unexpectedly, are blocked and remembered across restarts." + UiSharedService.TooltipSeparator +
                    "Blocked files are released after 7 days and checked again the next time they are applied." + UiSharedService.TooltipSeparator +
                    "Clear the list if a file was blocked by mistake. Cleared files are checked again the next time they are applied.");
                DrawPSyncBlockedFilesList(fileSafety); // 1.15.6.215
            }
        }
        // 1.15.6.215: automatic fix for pairs drawn with missing body parts.
        var autoHeal = MareSynchronos.Services.VierAIConfigStore.Current.AutoHealMissingParts;
        if (ImGui.Checkbox("Fix missing body parts automatically", ref autoHeal))
        {
            MareSynchronos.Services.VierAIConfigStore.Current.AutoHealMissingParts = autoHeal;
            MareSynchronos.Services.VierAIConfigStore.MarkDirty();
        }
        _uiShared.DrawHelpText("A few seconds after a pair is loaded, PlayerSync checks that their body, legs, head and face loaded. If a part is missing, it reapplies their last data with a redraw (after about 5 seconds, and once more 30 seconds later if needed)." + UiSharedService.TooltipSeparator +
            "At most 2 tries per pair for the same data, so it never repeats endlessly. Off = only the manual Reapply Last Data.");
    }

    private void DrawVierAITextureCap()
    {
        DrawPerformanceTextureCap();
        DrawVierAIMovedFrom("Performance > Texture Size Cap");
    }

    private void DrawVierAIMemory()
    {
        DrawVierAIMovedFrom("Performance > Memory Budget & Blocklist");
        DrawPerformanceMemoryBudget();
    }

    private void DrawVierAIDiagnostics()
    {
        _uiShared.BigText("Diagnostics");
        DrawVierAIMovedFrom("Debug and Storage");
        ImGuiHelpers.ScaledDummy(2);
#if PSYNC_INTERNAL
        // 1.15.5.1703 (ghost clapping item): one file with the full sync, pair and sound state, to track down sounds the mute misses.
        using (ImRaii.Disabled(MareSynchronos.Services.PSyncSyncDump.IsRunning))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.FileExport, "Dump all sync info"))
            {
                Mediator.Publish(new MareSynchronos.Services.PSyncDumpSyncInfoMessage());
            }
        }
        _uiShared.DrawHelpText("Writes one text file to the PlayerSync config folder (dumps) with every visible and paired player: permissions (paused, sounds, animations, VFX),"
            + " noise state, files received and applied by type (game path -> file and source), what Penumbra has loaded on them now, recent sound (.scd) and"
            + " VFX/animation loads per object (modded or raw), and the sounds the game is playing right now with the nearest object."
            + " Read-only; nothing is muted or changed. Also: /psync dump. The path is shown here and in chat.");
        var lastDump = MareSynchronos.Services.PSyncSyncDump.LastDumpPath;
        if (lastDump != null)
        {
            if (_uiShared.IconButton(FontAwesomeIcon.Copy)) ImGui.SetClipboardText(lastDump);
            UiSharedService.AttachToolTip("Copy the path");
            ImGui.SameLine();
            ImGui.TextUnformatted("Last dump: " + lastDump);
        }
        if (MareSynchronos.Services.PSyncSyncDump.LastDumpError is { } dumpError)
        {
            ImGui.TextColored(Dalamud.Interface.Colors.ImGuiColors.DalamudRed, "Dump failed: " + dumpError);
        }
#endif
        ImGuiHelpers.ScaledDummy(5);
        bool allowDebugPairInfo = MareSynchronos.Services.VierAIConfigStore.Current.AllowLocalDebugPairInfo;
        if (ImGui.Checkbox("Allow local debug tools to read pair info", ref allowDebugPairInfo))
        {
            MareSynchronos.Services.VierAIConfigStore.Current.AllowLocalDebugPairInfo = allowDebugPairInfo;
            MareSynchronos.Services.VierAIConfigStore.MarkDirty();
        }
        _uiShared.DrawHelpText("Lets other local plugins read the names, load state and pause reasons of visible paired players through the PSync.GetPairStates IPC. Read-only; no UIDs are shared. Off by default.");
        ImGuiHelpers.ScaledDummy(5);
        ImGui.TextUnformatted("Mac/Linux (Wine)");
        if (_dalamudUtilService.IsWine)
        {
            MareSynchronos.Services.WineAnalysisSetting.Draw(true);
        }
        else
        {
            ImGui.TextDisabled("Skip animation bone check: only shown when the game runs under Wine (Mac/Linux).");
        }
        _uiShared.DrawHelpText("Moved here from Storage (under the storage folder). Wine also limits how many downloads run at once for the whole plugin; that limit is built in, not a setting.");
    }
}
