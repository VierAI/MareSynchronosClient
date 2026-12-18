using System;
using System.IO;
using MareSynchronos.Services;

// Next build (delta): the main-window perf warning shows the triangle count with a drawn delta instead of "T".
internal static class PerfDeltaTests
{
    public static void Run(Action<bool, string> expect, Func<string[], string?> findSource)
    {
        expect(PerfDeltaLabel.TrisNumberText(325_000) == "325k", "delta: 325000 triangles -> \"325k\" (no T)");
        expect(PerfDeltaLabel.TrisNumberText(1_000) == "1k", "delta: 1000 triangles -> \"1k\"");
        expect(PerfDeltaLabel.TrisNumberText(740) == "740", "delta: under 1000 -> exact count, no T");

        const float fs = 17f;
        var g = PerfDeltaLabel.DeltaGeometry(textRight: 100f, textTop: 10f, textBottom: 10f + fs, fontSize: fs);
        expect(g.LeftX > 100f, "delta: symbol starts after the number (gap)");
        expect(g.ApexX > g.LeftX && g.ApexX < g.RightX, "delta: apex is between the two base corners");
        expect(Math.Abs(g.ApexX - (g.LeftX + g.RightX) / 2f) < 0.01f, "delta: apex is centered");
        expect(g.ApexY < g.BaseY, "delta: apex is above the base");
        expect(g.BaseY <= 10f + fs && g.ApexY >= 10f, "delta: symbol stays inside the text line vertically");
        expect(g.RightX <= 100f + PerfDeltaLabel.DeltaAdvance(fs) + 0.01f, "delta: symbol fits in the reserved advance");
        expect(g.Thickness >= 1f, "delta: stroke at least 1 px");

        // Source guards: the row uses the number without "T" and draws the triangle; chat keeps its text.
        var row = findSource(["PlayerSync", "UI", "Components", "DrawUserPair.cs"]);
        if (row != null)
        {
            var src = File.ReadAllText(row);
            expect(src.Contains("PerfDeltaLabel.TrisNumberText(", StringComparison.Ordinal), "delta: main-window row uses the number-only triangle text");
            expect(src.Contains("AddTriangle(", StringComparison.Ordinal) && src.Contains("PerfDeltaLabel.DeltaGeometry(", StringComparison.Ordinal),
                "delta: main-window row draws the delta outline");
            expect(!src.Contains("PSyncPerfWarning.TrisText(", StringComparison.Ordinal), "delta: main-window row no longer shows the \"T\" suffix");
        }
        var perf = findSource(["PlayerSync", "Services", "Crowd", "PSyncPerfWarning.cs"]);
        if (perf != null)
        {
            var src = File.ReadAllText(perf);
            expect(src.Contains("TrisText(pair.LastAppliedDataTris)", StringComparison.Ordinal), "delta: chat notice label still uses the text format");
        }
    }
}
