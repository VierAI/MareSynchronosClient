namespace MareSynchronos.Services;

/// <summary>
/// 1.15.6.418 (VierAI): the Memory budget settings screen edits one of these (a pending copy) instead of the live config.
/// Apply copies it into the config and saves; Revert drops it. Pure code (no game or Dalamud types) so
/// build/promote-redraw-wait-test runs it. The clamps match VierAIConfig.ApplyFields and the settings UI.
/// </summary>
public sealed class PSyncBudgetSettings : IEquatable<PSyncBudgetSettings>
{
    public bool Enabled { get; set; }
    public int Mode { get; set; }
    public int ManualMiB { get; set; } = 6144;
    public int CrowdedMiB { get; set; } = 3072;
    public int CrowdedPlayers { get; set; } = 40;
    public int HeadroomPercent { get; set; } = 10;
    public int HeadroomMinMiB { get; set; } = 512;
    public int MarginPercent { get; set; } = 10;
    public int MinHoldSeconds { get; set; } = 30;
    public int SortMode { get; set; }

    public PSyncBudgetSettings Clone() => (PSyncBudgetSettings)MemberwiseClone();

    /// <summary>Same limits as the saved-config loader.</summary>
    public PSyncBudgetSettings Normalized() => new()
    {
        Enabled = Enabled,
        Mode = Math.Clamp(Mode, 0, 1),
        ManualMiB = Math.Clamp(ManualMiB, 256, 262144),
        CrowdedMiB = Math.Clamp(CrowdedMiB, 0, 262144),
        CrowdedPlayers = Math.Clamp(CrowdedPlayers, 0, 1000),
        HeadroomPercent = Math.Clamp(HeadroomPercent, 0, 50),
        HeadroomMinMiB = Math.Clamp(HeadroomMinMiB, 0, 16384),
        MarginPercent = Math.Clamp(MarginPercent, 0, 50),
        MinHoldSeconds = Math.Clamp(MinHoldSeconds, 10, 600),
        SortMode = PSyncBudgetOrder.ClampMode(SortMode),
    };

    /// <summary>
    /// The pending copy to keep after this frame: null when it equals the live settings (nothing pending), else the draft.
    /// A draft that is left alone stays pending when the tab or the settings window is closed.
    /// </summary>
    public static PSyncBudgetSettings? Settle(PSyncBudgetSettings live, PSyncBudgetSettings draft) => draft.Equals(live) ? null : draft;

    public bool Equals(PSyncBudgetSettings? o) => o != null && Enabled == o.Enabled && Mode == o.Mode && ManualMiB == o.ManualMiB
        && CrowdedMiB == o.CrowdedMiB && CrowdedPlayers == o.CrowdedPlayers && HeadroomPercent == o.HeadroomPercent
        && HeadroomMinMiB == o.HeadroomMinMiB && MarginPercent == o.MarginPercent && MinHoldSeconds == o.MinHoldSeconds && SortMode == o.SortMode;

    public override bool Equals(object? obj) => Equals(obj as PSyncBudgetSettings);

    public override int GetHashCode() => HashCode.Combine(HashCode.Combine(Enabled, Mode, ManualMiB, CrowdedMiB, CrowdedPlayers), HeadroomPercent, HeadroomMinMiB, MarginPercent, HashCode.Combine(MinHoldSeconds, SortMode));
}

/// <summary>
/// 1.15.6.418 (VierAI): what the Memory budget screen shows for the Manual and Auto option fields. The fields of the mode that is
/// not selected are greyed out and show what they stand for; the saved values are never changed by this (it only decides what
/// is displayed), so switching back restores them. The mode is the PENDING mode (the draft), so greying follows the dropdown
/// before Apply. Crowded cap, crowded player count, resume margin and minimum hold time apply in both modes and stay editable.
/// </summary>
public static class PSyncBudgetDisplay
{
    private const long MiB = 1024L * 1024L;

    public readonly record struct ManualCapView(bool Disabled, int ShownMiB, string Note);
    public readonly record struct AutoOptionsView(bool Disabled, int ShownPercent, int ShownMinMiB, string Note);

    /// <param name="pendingMode">0 Manual, 1 Auto (the draft's mode).</param>
    /// <param name="savedManualMiB">The saved (draft) manual cap; never overwritten.</param>
    /// <param name="autoCapBytes">The cap Auto is using right now, or -1 when Auto is not running or not available.</param>
    /// <param name="autoUnavailableWhy">Non-empty when Auto is running but cannot be used (iGPU, Wine, query failed); the manual cap is in use then.</param>
    public static ManualCapView ManualCap(int pendingMode, int savedManualMiB, long autoCapBytes, string? autoUnavailableWhy)
    {
        if (PSyncBudgetOrderMode(pendingMode) == 0) return new(false, savedManualMiB, string.Empty);
        if (autoCapBytes >= 0)
            return new(true, (int)Math.Clamp(autoCapBytes / MiB, 0, int.MaxValue), "Auto is using this cap right now (your saved manual cap is kept).");
        if (!string.IsNullOrEmpty(autoUnavailableWhy))
            return new(false, savedManualMiB, $"Auto is unavailable ({autoUnavailableWhy}), so this manual cap is the one in use.");
        return new(true, savedManualMiB, "Auto's cap shows here once Auto is applied and running (your saved manual cap is kept).");
    }

    public static AutoOptionsView AutoOptions(int pendingMode, int savedPercent, int savedMinMiB)
    {
        if (PSyncBudgetOrderMode(pendingMode) == 1) return new(false, savedPercent, savedMinMiB, string.Empty);
        return new(true, savedPercent, savedMinMiB,
            $"Not used in Manual mode. Auto would keep max({savedPercent}% of the GPU memory budget, {savedMinMiB} MB) free (your saved Auto options are kept).");
    }

    private static int PSyncBudgetOrderMode(int mode) => mode == 1 ? 1 : 0;
}
