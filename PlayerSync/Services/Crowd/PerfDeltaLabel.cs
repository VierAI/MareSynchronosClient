using System;
using System.Globalization;

namespace MareSynchronos.Services;

/// <summary>
/// Next build (delta): pure helpers for the per-pair perf warning triangle count on the main window.
/// The row shows the number followed by a drawn capital delta (triangle outline) instead of the letter "T".
/// The delta is drawn with draw-list lines because Dalamud's default font (the game's AXIS font) has no guaranteed Greek delta glyph.
/// The chat notice keeps the "T" text (chat cannot draw).
/// </summary>
public static class PerfDeltaLabel
{
    public const string TrisKNumberFormat = "{0}k";
    public const string TrisNumberFormat = "{0}";

    /// <summary>Width of the drawn delta and the gap before it, relative to the font size.</summary>
    public const float DeltaWidthRatio = 0.70f;
    public const float DeltaGapRatio = 0.14f;

    public static string TrisNumberText(long tris) => tris >= 1000
        ? string.Format(CultureInfo.InvariantCulture, TrisKNumberFormat, tris / 1000)
        : string.Format(CultureInfo.InvariantCulture, TrisNumberFormat, tris);

    /// <summary>Horizontal space the drawn delta takes after the number.</summary>
    public static float DeltaAdvance(float fontSize) => fontSize * (DeltaGapRatio + DeltaWidthRatio);

    /// <summary>
    /// Geometry of an outlined capital delta placed right after a text item.
    /// textRight/textTop/textBottom = the text item's rectangle. Returns apex, bottom-left, bottom-right and stroke thickness.
    /// </summary>
    public static (float ApexX, float ApexY, float LeftX, float RightX, float BaseY, float Thickness) DeltaGeometry(
        float textRight, float textTop, float textBottom, float fontSize)
    {
        float lineH = Math.Max(1f, textBottom - textTop);
        float fs = fontSize > 0 ? fontSize : lineH;
        float h = Math.Min(lineH, fs) * 0.68f;
        float w = fs * DeltaWidthRatio;
        float left = textRight + fs * DeltaGapRatio;
        // Base sits slightly above the bottom of the text box, near the baseline of a capital letter.
        float baseY = textBottom - lineH * 0.16f;
        float top = baseY - h;
        return (left + w / 2f, top, left, left + w, baseY, Math.Max(1f, fs * 0.085f));
    }
}
