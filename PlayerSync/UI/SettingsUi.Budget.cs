using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MareSynchronos.Services;

namespace MareSynchronos.UI;

// 1.15.5.1217: memory/VRAM budget, hard blocklist, inline perf label, missing-file auto re-download.
public partial class SettingsUi
{
    private string _psyncBlockUidInput = string.Empty;
    private string _psyncBlockStatus = string.Empty;
    private int _psyncBlockSelected = -1;

    private static bool PSyncIntInput(string label, int value, int min, int max, out int result, float width = 120f)
    {
        result = value;
        ImGui.SetNextItemWidth(width * ImGuiHelpers.GlobalScale);
        if (ImGui.InputInt(label, ref result))
        {
            result = Math.Clamp(result, min, max);
            return true;
        }
        return false;
    }

    // 1.15.6.418: the Memory budget screen edits this pending copy; nothing takes effect until Apply. It stays pending when
    // the tab is left or the settings window is closed (this object lives as long as the settings window object).
    private PSyncBudgetSettings? _psyncBudgetDraft;

    private static PSyncBudgetSettings PSyncBudgetLive(VierAIConfig cfg) => new()
    {
        Enabled = cfg.MemoryBudgetEnabled,
        Mode = cfg.MemoryBudgetMode,
        ManualMiB = cfg.MemoryBudgetManualMiB,
        CrowdedMiB = cfg.MemoryBudgetCrowdedMiB,
        CrowdedPlayers = cfg.MemoryBudgetCrowdedPlayers,
        HeadroomPercent = cfg.MemoryBudgetHeadroomPercent,
        HeadroomMinMiB = cfg.MemoryBudgetHeadroomMinMiB,
        MarginPercent = cfg.MemoryBudgetMarginPercent,
        MinHoldSeconds = cfg.MemoryBudgetMinHoldSeconds,
        SortMode = cfg.MemoryBudgetSortMode,
    };

    private static void PSyncBudgetCommit(VierAIConfig cfg, PSyncBudgetSettings pending)
    {
        var p = pending.Normalized();
        cfg.MemoryBudgetEnabled = p.Enabled;
        cfg.MemoryBudgetMode = p.Mode;
        cfg.MemoryBudgetManualMiB = p.ManualMiB;
        cfg.MemoryBudgetCrowdedMiB = p.CrowdedMiB;
        cfg.MemoryBudgetCrowdedPlayers = p.CrowdedPlayers;
        cfg.MemoryBudgetHeadroomPercent = p.HeadroomPercent;
        cfg.MemoryBudgetHeadroomMinMiB = p.HeadroomMinMiB;
        cfg.MemoryBudgetMarginPercent = p.MarginPercent;
        cfg.MemoryBudgetMinHoldSeconds = p.MinHoldSeconds;
        cfg.MemoryBudgetSortMode = p.SortMode;
        VierAIConfigStore.MarkDirty();
        PSyncCrowd.RequestBudgetEvaluation(); // re-evaluate who renders once, on the next tick
    }

    private void DrawPerformanceMemoryBudget()
    {
        var cfg = VierAIConfigStore.Current;
        var live = PSyncBudgetLive(cfg);
        var draft = _psyncBudgetDraft ?? live.Clone();

        _uiShared.BigText("Memory budget");
        var enabled = draft.Enabled;
        if (ImGui.Checkbox("Enable memory budget", ref enabled)) draft.Enabled = enabled;
        _uiShared.DrawHelpText("Off (default) changes nothing. When on, PlayerSync keeps the total approximate VRAM of synced players under a cap."
            + Environment.NewLine + "When over, it holds players in download-priority order: lowest tier first (Others, then Direct, Party, Friends),"
            + Environment.NewLine + "farthest first within a tier (or most expensive first if you choose Cheapest first below). Listed players are never held. Held players are shown unmodded and also stop getting your data,"
            + Environment.NewLine + "and both resume automatically once there is room again. Nothing is paused permanently."
            + Environment.NewLine + "Changes on this screen only take effect when you press Apply.");

        using (ImRaii.Disabled(!enabled))
        {
            var mode = draft.Mode;
            ImGui.SetNextItemWidth(220 * ImGuiHelpers.GlobalScale);
            if (ImGui.Combo("Budget mode", ref mode, "Manual MB cap\0Auto (live GPU memory)\0")) draft.Mode = mode;
            _uiShared.DrawHelpText("Auto reads your GPU's memory budget and usage (DXGI) and keeps PlayerSync under it with headroom."
                + Environment.NewLine + "On integrated GPUs, under Wine (Mac/Linux, incl. Apple Silicon unified memory), or if the GPU query fails, the manual cap is used.");
            if (PSyncGpuMemory.IsWine)
            {
                UiSharedService.ColorTextWrapped("Wine detected (Mac/Linux): Auto is not used here because memory is unified/shared; the manual cap applies.", ImGuiColors.DalamudYellow);
            }

            var sortMode = PSyncBudgetOrder.ClampMode(draft.SortMode);
            ImGui.SetNextItemWidth(220 * ImGuiHelpers.GlobalScale);
            if (ImGui.Combo("Sort within a priority tier", ref sortMode, "Nearest first\0Cheapest first\0")) draft.SortMode = sortMode;
            _uiShared.DrawHelpText("Priority tiers always come first (listed, friends, party/alliance, direct pairs, then others); this only orders people inside a tier."
                + Environment.NewLine + "Nearest first (default): the nearest people are shown first and the farthest are held first."
                + Environment.NewLine + "Cheapest first: the lowest estimated VRAM goes first, so the most people fit in the budget; ties go to the nearer person."
                + Environment.NewLine + "To avoid people flickering, someone already shown counts as a bit cheaper than they are, nearly equal costs count as equal, and nobody changes state faster than the minimum hold time."
                + Environment.NewLine + "People whose VRAM is not known yet (nothing downloaded) come after everyone with a known cost in their tier.");

            // 1.15.6.418: the fields of the mode that is not selected are greyed out and show what they stand for. The saved
            // values are kept (the greyed field edits a copy that is thrown away), and the pending mode decides, so this follows
            // the dropdown before Apply. Crowded cap, crowded players, resume margin and hold time apply in both modes.
            var manualView = PSyncBudgetDisplay.ManualCap(draft.Mode, draft.ManualMiB, PSyncCrowd.BudgetAutoCapBytes, PSyncCrowd.BudgetAutoUnavailable);
            int v;
            using (ImRaii.Disabled(manualView.Disabled))
            {
                if (PSyncIntInput("Manual cap (MB)", manualView.ShownMiB, 256, 262144, out v) && !manualView.Disabled) draft.ManualMiB = v;
            }
            if (!string.IsNullOrEmpty(manualView.Note)) UiSharedService.ColorTextWrapped(manualView.Note, ImGuiColors.DalamudGrey);
            if (PSyncIntInput("Crowded cap (MB, 0 = off)", draft.CrowdedMiB, 0, 262144, out v)) draft.CrowdedMiB = v;
            if (PSyncIntInput("Crowded when players nearby >=", draft.CrowdedPlayers, 0, 1000, out v)) draft.CrowdedPlayers = v;
            _uiShared.DrawHelpText("With this many players around (synced or not), the stricter crowded cap is used.");
            var autoView = PSyncBudgetDisplay.AutoOptions(draft.Mode, draft.HeadroomPercent, draft.HeadroomMinMiB);
            using (ImRaii.Disabled(autoView.Disabled))
            {
                if (PSyncIntInput("Auto headroom (%)", autoView.ShownPercent, 0, 50, out v) && !autoView.Disabled) draft.HeadroomPercent = v;
                if (PSyncIntInput("Auto headroom minimum (MB)", autoView.ShownMinMiB, 0, 16384, out v) && !autoView.Disabled) draft.HeadroomMinMiB = v;
            }
            if (!string.IsNullOrEmpty(autoView.Note)) UiSharedService.ColorTextWrapped(autoView.Note, ImGuiColors.DalamudGrey);
            if (PSyncIntInput("Resume margin (%)", draft.MarginPercent, 0, 50, out v)) draft.MarginPercent = v;
            if (PSyncIntInput("Minimum hold time (s)", draft.MinHoldSeconds, 10, 600, out v)) draft.MinHoldSeconds = v;
            _uiShared.DrawHelpText("A held player only comes back when they fit under the cap minus this margin, and nobody flips state faster than the hold time.");
        }

        // Apply / Revert: the draft is kept until one of them is pressed, even if this tab or the window is closed.
        _psyncBudgetDraft = PSyncBudgetSettings.Settle(live, draft);
        var pending = _psyncBudgetDraft != null;
        using (ImRaii.Disabled(!pending))
        {
            if (ImGui.Button("Apply##psyncbudgetapply"))
            {
                PSyncBudgetCommit(cfg, _psyncBudgetDraft!);
                _psyncBudgetDraft = null;
                pending = false;
            }
            ImGui.SameLine();
            if (ImGui.Button("Revert##psyncbudgetrevert"))
            {
                _psyncBudgetDraft = null;
                pending = false;
            }
        }
        if (pending)
        {
            ImGui.SameLine();
            UiSharedService.ColorText("Unsaved changes (press Apply to use them)", ImGuiColors.DalamudYellow);
        }

        ImGui.TextUnformatted("Active mode: " + PSyncCrowd.BudgetModeText);
        if (enabled && PSyncCrowd.BudgetCapBytes >= 0)
        {
            ImGui.TextUnformatted($"Synced players: {PSyncCrowd.BudgetUsedBytes / (1024 * 1024)} MB of {PSyncCrowd.BudgetCapBytes / (1024 * 1024)} MB, {PSyncCrowd.BudgetHeldCount} held");
        }
        if (enabled && cfg.MemoryBudgetMode == 1)
        {
            ImGui.TextUnformatted(PSyncGpuMemory.StatusText);
        }

        ImGui.Separator();
        _uiShared.BigText("Display & repair");
        var perfPane = cfg.PerfWarningInVisiblePane;
        if (ImGui.Checkbox("Show perf warning in visible pane", ref perfPane))
        {
            cfg.PerfWarningInVisiblePane = perfPane;
            VierAIConfigStore.MarkDirty();
        }
        _uiShared.DrawHelpText("Next to a visible pair, show only the value that is over your warning limit in Settings > Performance, e.g. \"277M\" (VRAM) or \"325k\" followed by a triangle symbol (triangles). Yellow = over warning, red = over auto-pause. Nothing is shown when they are under your limits.");
        var perfChat = cfg.PerfWarningInChat;
        if (ImGui.Checkbox("Show perf warning in chat", ref perfChat))
        {
            cfg.PerfWarningInChat = perfChat;
            VierAIConfigStore.MarkDirty();
        }
        _uiShared.DrawHelpText("Print one chat line the first time a visible pair is over a warning limit (once per player per session, at most one line every 10 seconds).");
        // 1.15.5.1414: the missing-file auto re-download was removed, so its checkbox is gone (the config key stays, unused).
        ImGui.TextUnformatted($"Downloads blocked by file safety checks this session: {PSyncFileSafety.BlockedCount}");

        ImGui.Separator();
        _uiShared.BigText("Blocklist");
        _uiShared.DrawHelpText("Blocked users: nothing from them is downloaded or applied and they stop getting your data. Separate from pause; kept across restarts.");
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        ImGui.InputText("UID / Vanity ID##psyncblock", ref _psyncBlockUidInput, 20);
        ImGui.SameLine();
        using (ImRaii.Disabled(string.IsNullOrWhiteSpace(_psyncBlockUidInput)))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Ban, "Block"))
            {
                // Audit M2: always store the UID. A vanity ID is resolved through your pairs; unknown text is kept as a UID.
                var input = _psyncBlockUidInput.Trim();
                var pair = _pairManager.GetPairByUID(input) ?? _pairManager.GetPairByAliasOrUID(input);
                var uid = pair?.UserData.UID ?? input;
                PSyncBlocklist.SetBlocked(uid, true, pair);
                _psyncBlockStatus = pair != null
                    ? $"Blocked {uid}"
                    : $"Stored \"{uid}\" as a UID (no pair with that UID or vanity ID right now; vanity IDs only work for current pairs)";
                _psyncBlockUidInput = string.Empty;
            }
        }
        _uiShared.DrawHelpText("A vanity ID is turned into that user's UID when you add it (it must be one of your pairs). Matching is by UID only, so changing a vanity ID does not unblock anyone. UIDs are case sensitive.");
        if (!string.IsNullOrEmpty(_psyncBlockStatus)) ImGui.TextWrapped(_psyncBlockStatus);

        List<string> blocked;
        lock (cfg.BlockedUIDs) blocked = cfg.BlockedUIDs.ToList();
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        using (var lb = ImRaii.ListBox("Blocked users"))
        {
            if (lb)
            {
                for (int i = 0; i < blocked.Count; i++)
                {
                    if (ImGui.Selectable(blocked[i] + "##psb" + i, _psyncBlockSelected == i)) _psyncBlockSelected = i;
                }
            }
        }
        using (ImRaii.Disabled(_psyncBlockSelected < 0 || _psyncBlockSelected >= blocked.Count))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, "Unblock selected"))
            {
                var uid = blocked[_psyncBlockSelected];
                _pairManager.TryGetPairByUserData(new MareSynchronos.API.Data.UserData(uid), out var pair);
                PSyncBlocklist.SetBlocked(uid, false, pair);
                _psyncBlockSelected = -1;
            }
        }
    }
}
