using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.PlayerData.Data;
using MareSynchronos.PlayerData.Pairs;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.Utils;

public static partial class VariousExtensions
{
#if PSYNC_INTERNAL
    private static readonly object RedrawDiagLock = new();
    private static long RedrawDiagWindowStart;
    private static int RedrawDiagWindowCount;
    private static int RedrawDiagDropped;
    private const int RedrawDiagLimit = 30;
    private const long RedrawDiagWindowMs = 60_000;

    static partial void PSyncRedrawDiagApply(
        ILogger logger,
        Guid applicationBase,
        ObjectKind objectKind,
        int objectIndex,
        List<FileReplacementData>? existing,
        List<FileReplacementData>? updated,
        FileReplacementDataComparer comparer,
        bool? differentFace, bool? differentHair, bool? differentTail, bool? differentTransients, bool soundOnlyTransients,
        bool filesDiffered, bool arrivalMismatch, bool forceApplyMods, bool forceApplyCustomization, bool skipSetting,
        string? oldManip, string? newManip,
        string? oldGlam, string? newGlam,
        string? oldHeels, string? newHeels,
        string? oldCustomize, string? newCustomize,
        string? oldHonorific, string? newHonorific,
        string? oldMoodles, string? newMoodles,
        string? oldLoci, string? newLoci,
        string? oldPetNames, string? newPetNames,
        HashSet<PlayerChanges> changes)
    {
        try
        {
            var dropped = 0;
            lock (RedrawDiagLock)
            {
                var now = Environment.TickCount64;
                if (RedrawDiagWindowStart == 0 || now - RedrawDiagWindowStart >= RedrawDiagWindowMs)
                {
                    dropped = RedrawDiagDropped;
                    RedrawDiagWindowStart = now;
                    RedrawDiagWindowCount = 0;
                    RedrawDiagDropped = 0;
                }
                if (RedrawDiagWindowCount >= RedrawDiagLimit)
                {
                    RedrawDiagDropped++;
                    return;
                }
                RedrawDiagWindowCount++;
            }

            var files = ApplyChangeSummary.FormatExtCounts(ChangedGamePaths(existing, updated, comparer));
            var manipDiff = !string.Equals(oldManip, newManip, StringComparison.Ordinal);
            var decision = Decision(changes);
            var reason = ApplyReason(arrivalMismatch, forceApplyMods, manipDiff, differentFace, differentHair, differentTail, differentTransients, soundOnlyTransients, skipSetting, filesDiffered);
            var changesList = string.Join(',', changes.OrderBy(c => (int)c).Select(c => c.ToString()));
            logger.LogInformation(
                "RedrawDiag apply {app} kind={kind} obj={obj} files={files} face={face} hair={hair} tail={tail} trans={trans} soundOnlyTrans={sound} arrival={arrival} forceMods={forceMods} forceCustom={forceCustom} skipSetting={skip} manip={manip} glam={glam} heels={heels} customize={customize} honorific={honorific} moodles={moodles} loci={loci} petnames={pet} changes={changes} decision={decision} reason={reason}",
                applicationBase,
                objectKind,
                objectIndex >= 0 ? objectIndex.ToString(System.Globalization.CultureInfo.InvariantCulture) : "-",
                files,
                ApplyChangeSummary.DiffWord(differentFace),
                ApplyChangeSummary.DiffWord(differentHair),
                ApplyChangeSummary.DiffWord(differentTail),
                ApplyChangeSummary.DiffWord(differentTransients),
                soundOnlyTransients ? "yes" : "no",
                arrivalMismatch ? "yes" : "no",
                forceApplyMods ? "yes" : "no",
                forceApplyCustomization ? "yes" : "no",
                skipSetting ? "on" : "off",
                FormatBlob(oldManip, newManip, manipDiff, forceApplyMods),
                FormatBlob(oldGlam, newGlam, !string.Equals(oldGlam, newGlam, StringComparison.Ordinal), forceApplyCustomization),
                FormatBlob(oldHeels, newHeels, !string.Equals(oldHeels, newHeels, StringComparison.Ordinal), forceApplyCustomization && !string.IsNullOrEmpty(newHeels)),
                FormatBlob(oldCustomize, newCustomize, !string.Equals(oldCustomize, newCustomize, StringComparison.Ordinal), forceApplyCustomization && !string.IsNullOrEmpty(newCustomize)),
                FormatBlob(oldHonorific, newHonorific, !string.Equals(oldHonorific, newHonorific, StringComparison.Ordinal), forceApplyCustomization && !string.IsNullOrEmpty(newHonorific)),
                FormatBlob(oldMoodles, newMoodles, !string.Equals(oldMoodles, newMoodles, StringComparison.Ordinal), forceApplyCustomization && !string.IsNullOrEmpty(newMoodles)),
                FormatBlob(oldLoci, newLoci, !string.Equals(oldLoci, newLoci, StringComparison.Ordinal), forceApplyCustomization && !string.IsNullOrEmpty(newLoci)),
                FormatBlob(oldPetNames, newPetNames, !string.Equals(oldPetNames, newPetNames, StringComparison.Ordinal), forceApplyCustomization && !string.IsNullOrEmpty(newPetNames)),
                changesList,
                decision,
                reason);
            if (dropped > 0)
                logger.LogInformation("RedrawDiag rate-limited, dropped {dropped} earlier line(s) this minute", dropped);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "RedrawDiag apply failed");
        }
    }

    private static IEnumerable<string> ChangedGamePaths(List<FileReplacementData>? existing, List<FileReplacementData>? updated, FileReplacementDataComparer comparer)
    {
        if (existing == null && updated == null) yield break;
        if (existing == null)
        {
            foreach (var p in PathsOf(updated)) yield return p;
            yield break;
        }
        if (updated == null)
        {
            foreach (var p in PathsOf(existing)) yield return p;
            yield break;
        }

        foreach (var r in existing)
        {
            if (!updated.Contains(r, comparer))
                foreach (var p in r.GamePaths ?? []) yield return p;
        }
        foreach (var r in updated)
        {
            if (!existing.Contains(r, comparer))
                foreach (var p in r.GamePaths ?? []) yield return p;
        }
    }

    private static IEnumerable<string> PathsOf(List<FileReplacementData>? list)
    {
        if (list == null) yield break;
        foreach (var r in list)
            foreach (var p in r.GamePaths ?? [])
                yield return p;
    }

    private static string FormatBlob(string? oldVal, string? newVal, bool differed, bool forced)
    {
        oldVal ??= string.Empty;
        newVal ??= string.Empty;
        var state = differed ? "diff" : forced ? "forced" : "same";
        if (differed)
            return $"{state}:{oldVal.Length}->{newVal.Length}:{ApplyChangeSummary.ShortHash(oldVal)}->{ApplyChangeSummary.ShortHash(newVal)}";
        return $"{state}:{oldVal.Length}:{ApplyChangeSummary.ShortHash(oldVal)}";
    }

    private static string Decision(HashSet<PlayerChanges> changes)
    {
        var redraw = changes.Contains(PlayerChanges.ForcedRedraw);
        var sound = changes.Contains(PlayerChanges.SoundOnlyRefresh);
        if (redraw && sound) return "ForcedRedraw+SoundOnlyRefresh";
        if (redraw) return "ForcedRedraw";
        if (sound) return "SoundOnlyRefresh";
        return "no-redraw";
    }

    private static string ApplyReason(bool arrival, bool forceMods, bool manipDiff,
        bool? face, bool? hair, bool? tail, bool? trans, bool soundOnlyTrans, bool skipSetting, bool filesDiffered)
    {
        var parts = new List<string>();
        if (arrival) parts.Add("arrival-mismatch");
        if (forceMods) parts.Add("force-mods");
        if (manipDiff) parts.Add("manip-changed");
        if (face == true) parts.Add("face");
        if (hair == true) parts.Add("hair");
        if (tail == true) parts.Add("tail");
        if (trans == true && !soundOnlyTrans) parts.Add("non-scd-transients");
        if (trans == true && soundOnlyTrans && !skipSetting) parts.Add("scd-only-transients-setting-off");
        if (trans == true && soundOnlyTrans && skipSetting) parts.Add("scd-only-transients");
        if (filesDiffered && face != true && hair != true && tail != true && trans != true && !forceMods && !arrival)
            parts.Add("files-no-subpart-diff");
        if (parts.Count == 0) parts.Add("data-only");
        return string.Join(',', parts);
    }
#endif
}
