using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImPlot;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.TextureCap;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;

namespace MareSynchronos.UI;

/// <summary>
/// 1.15.6.442: dedicated "PlayerSync - Texture Cap Savings" window showing accurate present-player
/// estimated texture memory savings, an ImPlot savings-over-time graph (last 2 h, 10 s samples) with
/// % of VRAM and settings-change markers, a per-bucket breakdown, and the present / recently-left player table.
/// Reads only immutable snapshots (zero per-frame allocations or disk/DXGI calls).
/// </summary>
internal sealed class TextureCapStatsUi : WindowMediatorSubscriberBase
{
    private static readonly Vector4 SavedColor = new(0.30f, 0.78f, 0.55f, 1f);
    private static readonly Vector4 PctColor = new(0.35f, 0.68f, 1.00f, 1f);
    private static readonly Vector4 VramUsageColor = new(0.95f, 0.55f, 0.25f, 1f);
    private static readonly Vector4 MarkerColor = new(1.00f, 0.82f, 0.25f, 0.90f);

    private static readonly (CapBucket Bucket, Vector4 Color)[] BucketPalette =
    [
        (CapBucket.Tier256, new Vector4(0.90f, 0.35f, 0.35f, 1f)),
        (CapBucket.Tier512, new Vector4(0.95f, 0.60f, 0.25f, 1f)),
        (CapBucket.Tier1024, new Vector4(0.92f, 0.82f, 0.28f, 1f)),
        (CapBucket.Tier2048, new Vector4(0.35f, 0.78f, 0.52f, 1f)),
        (CapBucket.Clamp, new Vector4(0.35f, 0.65f, 0.98f, 1f)),
        (CapBucket.Eye, new Vector4(0.75f, 0.45f, 0.95f, 1f)),
    ];

    // 1.15.6.442: preallocated graph buffers reused across refreshes (no per-frame allocation).
    private readonly double[] _xs = new double[TextureCapHistory.Capacity];
    private readonly double[] _savedMiB = new double[TextureCapHistory.Capacity];
    private readonly double[] _savedPct = new double[TextureCapHistory.Capacity];
    private readonly double[] _vramUsedMiB = new double[TextureCapHistory.Capacity];
    private readonly int[] _players = new int[TextureCapHistory.Capacity];
    private readonly double[] _markerXs = new double[TextureCapHistory.MaxMarkers];
    private readonly string[] _markerLabels = new string[TextureCapHistory.MaxMarkers];

    private long _nextRefreshTick;
    private LiveSavingsSnapshot? _snapshot;
    private VramSnapshot _vram;
    private int _sampleCount;
    private int _markerCount;
    private bool _hasPct;
    private bool _hasVramUsage;
    private double _maxSavedMiB = 10.0;
    private double _maxVramUsedMiB = 1024.0;

    private bool _autoFit = true;
    private bool _showPct = true;
    private bool _showVramUsed;
    private bool _showRecent;

    public TextureCapStatsUi(
        ILogger<TextureCapStatsUi> logger,
        MareMediator mediator,
        PerformanceCollectorService performanceCollector)
        : base(logger, mediator, "PlayerSync - Texture Cap Savings###PlayerSyncTextureCapSavings", performanceCollector)
    {
        SizeConstraints = new()
        {
            MinimumSize = new Vector2(580, 500),
            MaximumSize = new Vector2(1800, 2000),
        };
    }

    private void RefreshSnapshot(TextureCapService service, bool force = false)
    {
        var nowTick = Environment.TickCount64;
        if (!force && nowTick < _nextRefreshTick && _snapshot != null) return;
        _nextRefreshTick = nowTick + 1000;

        _snapshot = service.GetSnapshot(includeRecent: _showRecent);
        _vram = service.LastVram;

        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _sampleCount = service.History.CopySamples(
            _xs, _savedMiB, _savedPct, _vramUsedMiB, _players,
            nowUnix, out var oldestUnix, out _, out _hasPct, out _hasVramUsage);

        _maxSavedMiB = 1.0;
        _maxVramUsedMiB = 256.0;
        for (int i = 0; i < _sampleCount; i++)
        {
            if (_savedMiB[i] > _maxSavedMiB) _maxSavedMiB = _savedMiB[i];
            if (_hasVramUsage && double.IsFinite(_vramUsedMiB[i]) && _vramUsedMiB[i] > _maxVramUsedMiB)
                _maxVramUsedMiB = _vramUsedMiB[i];
        }

        long minMarkerUnix = _sampleCount > 0 ? Math.Min(oldestUnix, nowUnix - 300) : nowUnix - TextureCapHistory.WindowSeconds;
        _markerCount = service.History.CopyMarkers(_markerXs, _markerLabels, nowUnix, minMarkerUnix);
    }

    protected override void DrawInternal()
    {
        var service = TextureCapService.Instance;
        if (service == null)
        {
            ImGui.TextUnformatted("Texture cap service is not running.");
            return;
        }

        RefreshSnapshot(service);
        var snap = _snapshot!;
        var h = snap.Headline;
        var scale = ImGuiHelpers.GlobalScale;

        DrawHeaderSummary(service, h);
        ImGui.Separator();
        DrawSavingsGraph(scale);
        ImGui.Separator();
        DrawBucketBreakdown(h, scale);
        ImGui.Separator();
        DrawPlayerTable(service, snap, scale);
    }

    private void DrawHeaderSummary(TextureCapService service, LiveSavingsHeadline h)
    {
        var pct = _vram.HasTotal ? TextureCapHistory.ComputeSavedPercent(h.TotalSavedBytes, _vram.TotalDedicatedBytes) : null;
        var pctSuffix = pct.HasValue
            ? $" ({pct.Value.ToString("0.0", CultureInfo.InvariantCulture)}% of {UiSharedService.ByteToString(_vram.TotalDedicatedBytes)} VRAM)"
            : string.Empty;

        ImGui.TextUnformatted(
            $"Saving ~{UiSharedService.ByteToString(h.TotalSavedBytes)} estimated texture memory for {h.PresentPlayers} player(s) present{pctSuffix}");
        UiSharedService.AttachToolTip(
            "Estimated texture memory saved for players currently rendered on screen, computed from .tex headers "
            + "(format, dimensions, mip chain) of each original vs. capped texture. Departed, unloaded, paused, and zoned players are excluded.");

        ImGui.TextColored(ImGuiColors.DalamudGrey,
            $"Currently in use: {h.Buckets.TotalTextures} capped texture(s) (gear {UiSharedService.ByteToString(h.GearSavedBytes)}, body {UiSharedService.ByteToString(h.BodySavedBytes)})");

        if (_vram.HasTotal && _vram.HasUsage)
        {
            ImGui.TextColored(ImGuiColors.DalamudGrey,
                $"GPU local VRAM in use: {UiSharedService.ByteToString(_vram.LocalUsageBytes)} / {UiSharedService.ByteToString(_vram.LocalBudgetBytes)} budget ({UiSharedService.ByteToString(_vram.TotalDedicatedBytes)} dedicated)");
        }

        var ledger = service.Ledger;
        ImGui.TextUnformatted(
            $"Smaller copies made (session): {UiSharedService.ByteToString(ledger.SessionGear + ledger.SessionBody)} "
            + $"(gear {UiSharedService.ByteToString(ledger.SessionGear)}, body {UiSharedService.ByteToString(ledger.SessionBody)}, {ledger.SessionTextures} unique textures)");
        ImGui.TextUnformatted(
            $"Smaller copies made (all time): {UiSharedService.ByteToString(ledger.TotalGear + ledger.TotalBody)} "
            + $"(gear {UiSharedService.ByteToString(ledger.TotalGear)}, body {UiSharedService.ByteToString(ledger.TotalBody)})");
        UiSharedService.AttachToolTip(
            "Cumulative estimated texture memory difference of smaller copies created and put into use (each unique copy counted once per session). "
            + "This is NOT current VRAM usage.");
        ImGui.SameLine();
        if (ImGui.SmallButton("Reset total##texcapStatsResetTotal"))
            service.ResetSavingsTotals();
        UiSharedService.AttachToolTip("Resets the all-time total back to this session's total.");

        var (files, bytes) = service.CachedDiskUsage;
        ImGui.TextColored(ImGuiColors.DalamudGrey,
            $"Smaller copies on disk: {files} ({UiSharedService.ByteToString(bytes)}), waiting jobs: {service.QueueLength}, skipped: {service.Cache.FailedCount}");
        ImGui.SameLine();
        if (ImGui.SmallButton("Delete smaller copies##texcapStatsClear"))
        {
            service.ClearAll();
            RefreshSnapshot(service, force: true);
        }
        UiSharedService.AttachToolTip("Deletes cached downscaled copies on disk. Players revert to full-size textures on their next apply.");
    }

    private void DrawSavingsGraph(float scale)
    {
        ImGui.TextUnformatted("Estimated Texture Memory Saved Over Time (last 2 hours, 10 s samples)");
        ImGui.Checkbox("Auto-fit##texcapPlotFit", ref _autoFit);
        if (_hasPct)
        {
            ImGui.SameLine();
            ImGui.Checkbox("Show % of VRAM##texcapPlotPct", ref _showPct);
        }
        if (_hasVramUsage)
        {
            ImGui.SameLine();
            ImGui.Checkbox("Show GPU VRAM used##texcapPlotVram", ref _showVramUsed);
        }

        if (_sampleCount < 2)
        {
            ImGui.TextDisabled("Collecting samples (10 s interval)...");
            return;
        }

        bool plotPct = _hasPct && _showPct;
        bool plotUsage = _hasVramUsage && _showVramUsed && !plotPct;

        if (ImPlot.BeginPlot("##texcapSavingsPlot", new Vector2(-1, 210 * scale), ImPlotFlags.NoMenus))
        {
            try
            {
                ImPlot.SetupLegend(ImPlotLocation.NorthWest, ImPlotLegendFlags.Horizontal);
                ImPlot.SetupAxis(ImAxis.X1, "Minutes ago");
                ImPlot.SetupAxisFormat(ImAxis.X1, "%.0f m");
                ImPlot.SetupAxis(ImAxis.Y1, "Saved (MiB)", ImPlotAxisFlags.LockMin);

                if (plotPct)
                {
                    ImPlot.SetupAxis(ImAxis.Y2, "% of VRAM", ImPlotAxisFlags.Opposite | ImPlotAxisFlags.LockMin);
                    ImPlot.SetupAxisFormat(ImAxis.Y2, "%.2f%%");
                }
                else if (plotUsage)
                {
                    ImPlot.SetupAxis(ImAxis.Y2, "GPU VRAM used (MiB)", ImPlotAxisFlags.Opposite | ImPlotAxisFlags.LockMin);
                }

                if (_autoFit)
                {
                    double xMin = Math.Min(-5.0, Math.Max(-120.0, _xs[0] - 0.5));
                    ImPlot.SetupAxisLimits(ImAxis.X1, xMin, 0.5, ImPlotCond.Always);
                    double yMax = Math.Max(10.0, _maxSavedMiB * 1.15);
                    ImPlot.SetupAxisLimits(ImAxis.Y1, 0.0, yMax, ImPlotCond.Always);

                    if (plotPct && _vram.TotalDedicatedBytes > 0)
                    {
                        double totalMiB = _vram.TotalDedicatedBytes / (1024.0 * 1024.0);
                        double pctMax = Math.Max(0.1, yMax * 100.0 / totalMiB);
                        ImPlot.SetupAxisLimits(ImAxis.Y2, 0.0, pctMax, ImPlotCond.Always);
                    }
                    else if (plotUsage)
                    {
                        ImPlot.SetupAxisLimits(ImAxis.Y2, 0.0, Math.Max(256.0, _maxVramUsedMiB * 1.15), ImPlotCond.Always);
                    }
                }

                ImPlot.SetAxes(ImAxis.X1, ImAxis.Y1);
                ImPlot.PushStyleColor(ImPlotCol.Line, SavedColor);
                ImPlot.PlotLine("Saved (MiB)", ref _xs[0], ref _savedMiB[0], _sampleCount);
                ImPlot.PopStyleColor();

                if (plotPct)
                {
                    ImPlot.SetAxes(ImAxis.X1, ImAxis.Y2);
                    ImPlot.PushStyleColor(ImPlotCol.Line, PctColor);
                    ImPlot.PlotLine("% of VRAM", ref _xs[0], ref _savedPct[0], _sampleCount);
                    ImPlot.PopStyleColor();
                }
                else if (plotUsage)
                {
                    ImPlot.SetAxes(ImAxis.X1, ImAxis.Y2);
                    ImPlot.PushStyleColor(ImPlotCol.Line, VramUsageColor);
                    ImPlot.PlotLine("GPU VRAM used (MiB)", ref _xs[0], ref _vramUsedMiB[0], _sampleCount);
                    ImPlot.PopStyleColor();
                }

                if (_markerCount > 0)
                {
                    ImPlot.SetAxes(ImAxis.X1, ImAxis.Y1);
                    ImPlot.PushStyleColor(ImPlotCol.Line, MarkerColor);
                    ImPlot.PlotInfLines("Settings changed", ref _markerXs[0], _markerCount);
                    ImPlot.PopStyleColor();
                    int firstTag = Math.Max(0, _markerCount - 6);
                    for (int i = firstTag; i < _markerCount; i++)
                    {
                        ImPlot.TagX(_markerXs[i], MarkerColor, "Cfg");
                    }
                }
            }
            finally
            {
                ImPlot.EndPlot();
            }
        }

        if (_markerCount > 0)
        {
            int showFrom = Math.Max(0, _markerCount - 3);
            ImGui.TextColored(ImGuiColors.DalamudYellow, "Recent settings changes:");
            for (int i = _markerCount - 1; i >= showFrom; i--)
            {
                ImGui.SameLine();
                ImGui.TextColored(ImGuiColors.DalamudGrey,
                    $"[{-_markerXs[i]:0.0}m ago: {_markerLabels[i]}]");
            }
        }
    }

    private void DrawBucketBreakdown(LiveSavingsHeadline h, float scale)
    {
        var cfg = VierAIConfigStore.Current;
        var scope = TextureCapRules.NormalizeScope(cfg.TextureCapScope);
        var clampLabel = TextureCapTiers.ClampLabel(cfg.TextureCapClampPx);
        var b = h.Buckets;
        var total = b.TotalSavedBytes;

        ImGui.TextUnformatted("Savings Breakdown by Rule (present players)");

        // Stacked horizontal bar
        float availW = Math.Max(200f, ImGui.GetContentRegionAvail().X);
        float barH = 16f * scale;
        var origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##texcapBucketBar", new Vector2(availW, barH));
        var hovered = ImGui.IsItemHovered();
        var mouseX = ImGui.GetMousePos().X;
        var dl = ImGui.GetWindowDrawList();
        var rounding = ImGui.GetStyle().FrameRounding;
        dl.AddRectFilled(origin, origin + new Vector2(availW, barH), ImGui.GetColorU32(ImGuiCol.FrameBg), rounding);

        if (total > 0)
        {
            float x = origin.X;
            string? tip = null;
            foreach (var (bucket, color) in BucketPalette)
            {
                long bytes = b.BytesFor(bucket);
                if (bytes <= 0) continue;
                float frac = (float)bytes / total;
                float segW = Math.Max(2f, frac * availW);
                float segEnd = Math.Min(origin.X + availW, x + segW);
                dl.AddRectFilled(new Vector2(x, origin.Y), new Vector2(segEnd, origin.Y + barH), ImGui.GetColorU32(color));
                if (hovered && mouseX >= x && mouseX <= segEnd)
                {
                    tip = $"{BucketLabel(bucket, cfg, clampLabel)}: {UiSharedService.ByteToString(bytes)} ({frac * 100f:0.0}% of savings, {b.CountFor(bucket)} texture(s))";
                }
                x = segEnd;
            }
            if (tip != null) ImGui.SetTooltip(tip);
        }

        using var table = ImRaii.Table("##texcapBucketsTable", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
        if (!table) return;
        ImGui.TableSetupColumn("Rule", ImGuiTableColumnFlags.WidthStretch, 0.45f);
        ImGui.TableSetupColumn("Textures", ImGuiTableColumnFlags.WidthFixed, 70 * scale);
        ImGui.TableSetupColumn("Estimated saved", ImGuiTableColumnFlags.WidthFixed, 115 * scale);
        ImGui.TableSetupColumn("Share", ImGuiTableColumnFlags.WidthFixed, 65 * scale);
        ImGui.TableHeadersRow();

        foreach (var (bucket, color) in BucketPalette)
        {
            long bytes = b.BytesFor(bucket);
            int count = b.CountFor(bucket);
            double share = total > 0 ? bytes * 100.0 / total : 0.0;

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextColored(color, "■");
            ImGui.SameLine();
            ImGui.TextUnformatted(BucketLabel(bucket, cfg, clampLabel));
            if (bucket == CapBucket.Eye && scope == TextureCapRules.ScopeGearOnly)
            {
                ImGui.SameLine();
                ImGui.TextDisabled("(excluded by Gear only)");
            }

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(count.ToString(CultureInfo.InvariantCulture));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(UiSharedService.ByteToString(bytes));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(total > 0 ? $"{share:0.0}%" : "--");
        }
    }

    private static string BucketLabel(CapBucket bucket, VierAIConfig cfg, string clampLabel) => bucket switch
    {
        CapBucket.Tier256 => $"256 px (<= {cfg.TextureCap256MaxCm:0.#} cm)",
        CapBucket.Tier512 => $"512 px (<= {cfg.TextureCap512MaxCm:0.#} cm)",
        CapBucket.Tier1024 => $"1024 px (<= {cfg.TextureCap1024MaxCm:0.#} cm)",
        CapBucket.Tier2048 => $"2048 px (<= {cfg.TextureCap2048MaxCm:0.#} cm)",
        CapBucket.Clamp => $"Max size clamp ({clampLabel})",
        CapBucket.Eye => $"Eye max ({cfg.TextureCapEyeFloorPx} px)",
        _ => "Other",
    };

    private void DrawPlayerTable(TextureCapService service, LiveSavingsSnapshot snap, float scale)
    {
        if (ImGui.Checkbox("Show recently left players (last 15 min)##texcapShowRecent", ref _showRecent))
        {
            RefreshSnapshot(service, force: true);
            snap = _snapshot!;
        }
        ImGui.SameLine();
        ImGui.TextDisabled($"({snap.Present.Count} present" + (_showRecent ? $", {snap.Recent.Count} recently left)" : ")"));

        using var child = ImRaii.Child("##texcapPlayersScroll", new Vector2(0, 0), false);
        if (!child) return;

        if (snap.Present.Count == 0 && (!_showRecent || snap.Recent.Count == 0))
        {
            ImGui.TextDisabled("No players with capped textures currently present.");
            return;
        }

        using var table = ImRaii.Table("##texcapPlayersTable", 5, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY);
        if (!table) return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Player", ImGuiTableColumnFlags.WidthStretch, 0.34f);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthStretch, 0.24f);
        ImGui.TableSetupColumn("Capped", ImGuiTableColumnFlags.WidthFixed, 60 * scale);
        ImGui.TableSetupColumn("In use", ImGuiTableColumnFlags.WidthFixed, 55 * scale);
        ImGui.TableSetupColumn("Est. saved", ImGuiTableColumnFlags.WidthFixed, 95 * scale);
        ImGui.TableHeadersRow();

        foreach (var p in snap.Present)
        {
            if (p.SavedBytes <= 0 && p.Capped <= 0 && p.Swapped <= 0) continue;
            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.TextUnformatted(p.Name);
            ImGui.TableNextColumn(); ImGui.TextColored(ImGuiColors.HealerGreen, "Present");
            ImGui.TableNextColumn(); ImGui.TextUnformatted(p.Capped.ToString(CultureInfo.InvariantCulture));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(p.Swapped.ToString(CultureInfo.InvariantCulture));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(UiSharedService.ByteToString(p.SavedBytes));
        }

        if (_showRecent)
        {
            var nowUtc = DateTime.UtcNow;
            foreach (var r in snap.Recent)
            {
                var s = r.Stats;
                var ago = nowUtc - r.LeftAtUtc;
                var agoText = ago.TotalMinutes < 1 ? "<1m ago" : $"{(int)ago.TotalMinutes}m ago";
                var status = string.IsNullOrEmpty(r.Reason) ? $"Left {agoText}" : $"{r.Reason} ({agoText})";

                ImGui.TableNextRow();
                using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
                {
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(s.Name);
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(status);
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(s.Capped.ToString(CultureInfo.InvariantCulture));
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(s.Swapped.ToString(CultureInfo.InvariantCulture));
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(UiSharedService.ByteToString(s.SavedBytes));
                }
            }
        }
    }
}
