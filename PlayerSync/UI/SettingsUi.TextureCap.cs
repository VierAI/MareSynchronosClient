using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MareSynchronos.Services;
using MareSynchronos.Services.TextureCap;
using System.Numerics;

namespace MareSynchronos.UI;

// Fork (texture size cap): settings tab under Performance.
public partial class SettingsUi
{
    private string _textureCapExemptInput = string.Empty;

    private void DrawPerformanceTextureCap()
    {
        var cfg = VierAIConfigStore.Current;
        _uiShared.BigText("Texture Size Cap");
        ImGuiHelpers.ScaledDummy(2);
        UiSharedService.TextWrapped("Shrinks other players' textures that are only used on physically small models (rings, earrings, nails...). "
            + "Each size below is its own switch with its own model size in cm (the longest side of the model's bounding box; a texture shared by several models uses the largest one). "
            + "A separate option also reduces any of their textures above a chosen maximum (1k, 2k or 4k) to that size. Your own textures are never changed. "
            + "Index/ID maps, VFX and UI are never changed.");
        UiSharedService.ColorTextWrapped("Smaller copies are made in the background by dropping mip levels (no recompression) and are used from the next time that player is applied. Original files are never changed.", ImGuiColors.DalamudYellow);
        ImGui.Dummy(new Vector2(6));

        var enabled = cfg.TextureCapEnabled;
        if (ImGui.Checkbox("Enable texture size cap", ref enabled))
        {
            cfg.TextureCapEnabled = enabled;
            VierAIConfigStore.MarkDirty();
            TextureCapService.Instance?.NotifySettingsChanged();
        }

        // 1.15.6.416: independent of the size/cm tiers (not greyed out when the cap is off).
        // 1.15.6.421: indented under the cap, and "Clamp max texture size to [1k/2k/4k]" instead of a fixed 4k.
        var clampPx = TextureCapTiers.NormalizeClampPx(cfg.TextureCapClampPx);
        using (ImRaii.PushIndent())
        {
            var clampOn = cfg.TextureCapClamp4K;
            if (ImGui.Checkbox("Clamp max texture size to##texcapClamp", ref clampOn))
            {
                cfg.TextureCapClamp4K = clampOn;
                VierAIConfigStore.MarkDirty();
                TextureCapService.Instance?.NotifySettingsChanged();
            }
            ImGui.SameLine();
            var clampIndex = Math.Max(0, Array.IndexOf(TextureCapTiers.ClampSizes, clampPx));
            ImGui.SetNextItemWidth(60 * ImGuiHelpers.GlobalScale);
            using (ImRaii.Disabled(!cfg.TextureCapClamp4K))
            {
                if (ImGui.Combo("##texcapClampPx", ref clampIndex, ClampLabels, ClampLabels.Length))
                {
                    cfg.TextureCapClampPx = TextureCapTiers.ClampSizes[clampIndex];
                    clampPx = cfg.TextureCapClampPx;
                    VierAIConfigStore.MarkDirty();
                    TextureCapService.Instance?.NotifySettingsChanged();
                }
            }
            _uiShared.DrawHelpText("Other players' textures larger than this size (1k = 1024, 2k = 2048, 4k = 4096 px) on either side are downscaled to it to save VRAM, keeping their aspect ratio (same method as the sizes below). This runs even when the size cap is off, and even on models too large for any size. A smaller size that is switched on still applies; sizes at or above the clamp are greyed out below because the clamp already covers them. Eye textures are kept at or under the clamp too. Index/ID maps, VFX and UI are never changed, and neither are your own textures.");
        }

        using (ImRaii.Disabled(!cfg.TextureCapEnabled))
        using (ImRaii.PushIndent())
        {
            ImGui.TextUnformatted("Shrink textures to at most this many pixels on their longest side, on models up to this size:");
            var tiers = cfg.TextureCapTierList();
            var changed = false;
            for (var i = 0; i < tiers.Length; i++)
            {
                var t = tiers[i];
                var on = t.Enabled;
                // 1.15.6.421: a clamp below 4k greys out the sizes at or above it (a 2k clamp greys out 2048); the saved switch is kept.
                var covered = TextureCapTiers.TierCoveredByClamp(t.Px, cfg.TextureCapClamp4K, clampPx);
                using (ImRaii.Disabled(covered))
                {
                    if (ImGui.Checkbox($"{t.Px} px##texcapOn{t.Px}", ref on))
                    {
                        tiers[i] = t with { Enabled = on };
                        changed = true;
                    }
                }
                UiSharedService.AttachToolTip(covered
                    ? $"Not used while the clamp is {TextureCapTiers.ClampLabel(clampPx)}: every texture is already at most {clampPx} px."
                    : $"Textures on models up to the size on the right are reduced to {t.Px} px on their longest side. The aspect ratio is kept and textures already that small are left alone.");
                ImGui.SameLine(110 * ImGuiHelpers.GlobalScale);
                var cm = t.MaxModelCm;
                using (ImRaii.Disabled(!on || covered))
                {
                    ImGui.SetNextItemWidth(90 * ImGuiHelpers.GlobalScale);
                    if (ImGui.DragFloat($"cm##texcapCm{t.Px}", ref cm, 0.1f, TextureCapTiers.MinCm, TextureCapTiers.MaxCm, "%.1f"))
                    {
                        tiers[i] = t with { Enabled = on, MaxModelCm = TextureCapTiers.ClampCm(cm) };
                        changed = true;
                    }
                }
                UiSharedService.AttachToolTip("Model size in cm: the longest side of the model's bounding box. A texture shared by several models uses the largest one.");
            }
            if (changed)
            {
                cfg.SetTextureCapTiers(tiers);
                VierAIConfigStore.MarkDirty();
                TextureCapService.Instance?.NotifySettingsChanged();
            }
            UiSharedService.TextWrapped("When a model matches several sizes, the smallest px that is switched on is used. Models larger than every switched-on size are not capped.");

            // 1.15.6.421: the dropdown items read "256px", "512px", ... followed by "max for eye textures". Always selectable;
            // with a clamp below the choice, eyes get the clamp size (min of the two). Values and config are unchanged.
            var eye = Array.IndexOf(CapSizes, cfg.TextureCapEyeFloorPx);
            if (eye < 0) eye = 3;
            ImGui.SetNextItemWidth(80 * ImGuiHelpers.GlobalScale);
            if (ImGui.Combo("##texcapEyeFloor", ref eye, CapLabels, CapLabels.Length))
            {
                cfg.TextureCapEyeFloorPx = CapSizes[eye];
                VierAIConfigStore.MarkDirty();
                TextureCapService.Instance?.NotifySettingsChanged();
            }
            ImGui.SameLine();
            ImGui.TextUnformatted("max for eye textures");
            _uiShared.DrawHelpText("Other players' eye textures larger than this size on their longest side are reduced to it, keeping their aspect ratio (same method as the sizes above). Eye textures already at or under this size are left alone. The size tiers never shrink eyes; this setting and the clamp above are the only caps on them (a 1k clamp keeps eyes at 1024 px even with 2048px chosen here). Your own textures are never changed.");

            ImGui.Dummy(new Vector2(4));
            ImGui.TextUnformatted("Exempt UIDs/aliases (players in the performance override list are also exempt):");
            ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
            ImGui.InputText("##texcapexempt", ref _textureCapExemptInput, 64);
            ImGui.SameLine();
            if (ImGui.Button("Add##texcapexempt") && !string.IsNullOrWhiteSpace(_textureCapExemptInput)
                && !cfg.TextureCapExemptUIDs.Contains(_textureCapExemptInput.Trim(), StringComparer.Ordinal))
            {
                cfg.TextureCapExemptUIDs.Add(_textureCapExemptInput.Trim());
                _textureCapExemptInput = string.Empty;
                VierAIConfigStore.MarkDirty();
            }
            foreach (var uid in cfg.TextureCapExemptUIDs.ToList())
            {
                ImGui.BulletText(uid);
                ImGui.SameLine();
                if (ImGui.SmallButton($"Remove##texcap{uid}"))
                {
                    cfg.TextureCapExemptUIDs.Remove(uid);
                    VierAIConfigStore.MarkDirty();
                }
            }
        }

        ImGui.Separator();
        var service = TextureCapService.Instance;
        if (service == null)
        {
            ImGui.TextUnformatted("Texture cap service is not running.");
            return;
        }

        var (files, bytes) = service.Cache.DiskUsage();
        ImGui.TextUnformatted($"Estimated VRAM saved (players currently applied): {UiSharedService.ByteToString(service.TotalSavedBytes)}");
        ImGui.TextUnformatted($"Smaller copies on disk: {files} ({UiSharedService.ByteToString(bytes)}), waiting jobs: {service.QueueLength}, skipped textures: {service.Cache.FailedCount}");
        if (ImGui.Button("Delete smaller copies"))
            service.ClearAll();
        UiSharedService.AttachToolTip("Deletes the files in the cache's downscaled folder. Players switch back to full-size textures on their next apply.");

        var rows = service.Stats.Where(s => s.Value.SavedBytes > 0 || s.Value.Capped > 0).OrderByDescending(s => s.Value.SavedBytes).ToList();
        if (rows.Count == 0) return;
        using var table = ImRaii.Table("##texcapstats", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit);
        if (!table) return;
        ImGui.TableSetupColumn("Player");
        ImGui.TableSetupColumn("Capped textures");
        ImGui.TableSetupColumn("In use");
        ImGui.TableSetupColumn("VRAM saved");
        ImGui.TableHeadersRow();
        foreach (var (_, s) in rows)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.TextUnformatted(s.Name);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(s.Capped.ToString());
            ImGui.TableNextColumn(); ImGui.TextUnformatted(s.Swapped.ToString());
            ImGui.TableNextColumn(); ImGui.TextUnformatted(UiSharedService.ByteToString(s.SavedBytes));
        }
    }

    private static readonly int[] CapSizes = [256, 512, 1024, 2048];
    private static readonly string[] CapLabels = ["256px", "512px", "1024px", "2048px"];
    private static readonly string[] ClampLabels = ["1k", "2k", "4k"];
}
