using Dalamud.Game.ClientState.Objects.Types;
using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace MareSynchronos.Utils;

public static partial class VariousExtensions
{
    public static string ToByteString(this int bytes, bool addSuffix = true)
    {
        string[] suffix = ["B", "KiB", "MiB", "GiB", "TiB"];
        int i;
        double dblSByte = bytes;
        for (i = 0; i < suffix.Length && bytes >= 1024; i++, bytes /= 1024)
        {
            dblSByte = bytes / 1024.0;
        }

        return addSuffix ? $"{dblSByte:0.00} {suffix[i]}" : $"{dblSByte:0.00}";
    }

    public static string ToByteString(this long bytes, bool addSuffix = true)
    {
        string[] suffix = ["B", "KiB", "MiB", "GiB", "TiB"];
        int i;
        double dblSByte = bytes;
        for (i = 0; i < suffix.Length && bytes >= 1024; i++, bytes /= 1024)
        {
            dblSByte = bytes / 1024.0;
        }

        return addSuffix ? $"{dblSByte:0.00} {suffix[i]}" : $"{dblSByte:0.00}";
    }

    public static void CancelDispose(this CancellationTokenSource? cts)
    {
        try
        {
            cts?.Cancel();
            cts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // swallow it
        }
    }

    public static CancellationTokenSource CancelRecreate(this CancellationTokenSource? cts)
    {
        cts?.CancelDispose();
        return new CancellationTokenSource();
    }

    private static bool TryGetMtrlTexHashChanges(IReadOnlyList<FileReplacementData> oldRepls, IReadOnlyList<FileReplacementData> newRepls, out List<(string Path, string OldHash, string NewHash)> changed)
    {
        static Dictionary<string, string> BuildMap(IReadOnlyList<FileReplacementData> repls)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in repls)
            {
                var hash = r.Hash ?? string.Empty;
                foreach (var p in r.GamePaths)
                {
                    if (p.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
                    {
                        // we don't care if there are multiple of the same path
                        map[p] = hash;
                    }
                }
            }

            return map;
        }

        var oldMap = BuildMap(oldRepls);
        var newMap = BuildMap(newRepls);
        changed = new List<(string, string, string)>();

        foreach (var (path, oldHash) in oldMap)
        {
            if (!newMap.TryGetValue(path, out var newHash) || !string.Equals(oldHash, newHash, StringComparison.OrdinalIgnoreCase))
                changed.Add((path, oldHash, newHash ?? string.Empty));
        }

        foreach (var (path, newHash) in newMap)
        {
            if (!oldMap.ContainsKey(path))
                changed.Add((path, string.Empty, newHash));
        }

        return changed.Count > 0;
    }

    public static Dictionary<ObjectKind, HashSet<PlayerChanges>> CheckUpdatedData(this CharacterData newData, Guid applicationBase,
        CharacterData? oldData, ILogger logger, PairHandler cachedPlayer, bool forceApplyCustomization, bool forceApplyMods, bool diag = true)
        => CheckUpdatedData(newData, applicationBase, oldData, logger, cachedPlayer, forceApplyCustomization, forceApplyMods, diag, allowSenderNetSoundRemoval: false);

    public static Dictionary<ObjectKind, HashSet<PlayerChanges>> CheckUpdatedData(this CharacterData newData, Guid applicationBase,
        CharacterData? oldData, ILogger logger, PairHandler cachedPlayer, bool forceApplyCustomization, bool forceApplyMods, bool diag, bool allowSenderNetSoundRemoval)
    {
        oldData ??= new CharacterData();

        var objectKinds = Enum.GetValues<ObjectKind>();
        var charaDataToUpdate = new Dictionary<ObjectKind, HashSet<PlayerChanges>>(objectKinds.Length);
        var comparer = PlayerData.Data.FileReplacementDataComparer.Instance;

        foreach (var objectKind in objectKinds)
        {
            var changes = new HashSet<PlayerChanges>();
            bool? differentFace = null, differentHair = null, differentTail = null, differentTransients = null;
            var soundOnlyTransients = false;
            var filesDiffered = false;
            var arrivalMismatch = false;

            oldData.FileReplacements.TryGetValue(objectKind, out var existingFileReplacements);
            newData.FileReplacements.TryGetValue(objectKind, out var newFileReplacements);
            oldData.GlamourerData.TryGetValue(objectKind, out var existingGlamourerData);
            newData.GlamourerData.TryGetValue(objectKind, out var newGlamourerData);

            var hasNewButNotOldFileReplacements = newFileReplacements != null && existingFileReplacements == null;
            var hasOldButNotNewFileReplacements = existingFileReplacements != null && newFileReplacements == null;
            var hasNewButNotOldGlamourerData = newGlamourerData != null && existingGlamourerData == null;
            var hasOldButNotNewGlamourerData = existingGlamourerData != null && newGlamourerData == null;

            if (hasNewButNotOldFileReplacements || hasOldButNotNewFileReplacements || hasNewButNotOldGlamourerData || hasOldButNotNewGlamourerData)
            {
                arrivalMismatch = true;
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Some new data arrived: NewButNotOldFiles:{hasNewButNotOldFileReplacements},"
                        + " OldButNotNewFiles:{hasOldButNotNewFileReplacements}, NewButNotOldGlam:{hasNewButNotOldGlamourerData}, OldButNotNewGlam:{hasOldButNotNewGlamourerData}) => {change}, {change2}",
                        applicationBase, cachedPlayer, objectKind, hasNewButNotOldFileReplacements, hasOldButNotNewFileReplacements,
                        hasNewButNotOldGlamourerData, hasOldButNotNewGlamourerData, PlayerChanges.ModFiles, PlayerChanges.Glamourer);

                changes.Add(PlayerChanges.ModFiles);
                changes.Add(PlayerChanges.Glamourer);
                changes.Add(PlayerChanges.ForcedRedraw);
            }
            else
            {
                if (existingFileReplacements != null && newFileReplacements != null && (forceApplyMods || !existingFileReplacements.SequenceEqual(newFileReplacements, comparer)))
                {
                    filesDiffered = true;
                    logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (FileReplacements not equal) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.ModFiles);

                    changes.Add(PlayerChanges.ModFiles);

                    if (forceApplyMods || objectKind != ObjectKind.Player)
                    {
                        changes.Add(PlayerChanges.ForcedRedraw);
                    }
                    else
                    {
                        var (existingFace, existingHair, existingTail, existingTransients) = GetRedrawSubparts(existingFileReplacements);
                        var (newFace, newHair, newTail, newTransients) = GetRedrawSubparts(newFileReplacements);

                        logger.LogTrace("[BASE-{appbase}] ExistingFace: {of}, NewFace: {fc}; ExistingHair: {eh}, NewHair: {nh}; ExistingTail: {et}, NewTail: {nt}; ExistingTransient: {etr}, NewTransient: {ntr}",
                                applicationBase, existingFace.Count, newFace.Count, existingHair.Count, newHair.Count, existingTail.Count, newTail.Count, existingTransients.Count, newTransients.Count);

                        differentFace = !existingFace.SequenceEqual(newFace, comparer);
                        differentHair = !existingHair.SequenceEqual(newHair, comparer);
                        differentTail = !existingTail.SequenceEqual(newTail, comparer);
                        differentTransients = !existingTransients.SequenceEqual(newTransients, comparer);

                        if (differentFace == true || differentHair == true || differentTail == true || differentTransients == true)
                        {
                            // 1.15.6.406: a .scd-only FileReplacements change is a transient and used to force a
                            // full Penumbra RedrawType.Redraw, which unloads the character for a second or two.
                            // Mods are already applied to the temp collection in an earlier stage, and the next
                            // play resolves through Penumbra's resource hooks. Skip the redraw when only .scd
                            // transients differ (setting, on by default in internal builds). Face/hair/tail or
                            // any non-sound transient (VFX, animation, etc.) still redraws.
                            soundOnlyTransients = IsSoundOnlyReplacementDiff(existingTransients, newTransients, comparer);
                            // 1.15.6.421 (mute fix): sounds taken away (mute/blacklist/filter) must stop now, so a net .scd removal always redraws.
                            // 1.15.6.443: a sender-driven mid-loop sound drop (between tracks, not caused by our mute/blacklist/filter)
                            // stays on the sound-only path so MaybePromoteSoundOnlyRefreshAsync keeps it redraw-free only while looping.
                            if (soundOnlyTransients && SoundOnlyRefreshRule.IsNetSoundRemoval(existingTransients.Select(r => (IEnumerable<string>?)r.GamePaths),
                                    newTransients.Select(r => (IEnumerable<string>?)r.GamePaths)))
                            {
                                if (!allowSenderNetSoundRemoval)
                                {
                                    soundOnlyTransients = false;
                                    logger.LogDebug("[BASE-{appbase}] Sounds removed (net) for {object}/{kind}; not a sound-only change, redrawing",
                                            applicationBase, cachedPlayer, objectKind);
                                }
                                else
                                {
                                    logger.LogDebug("[BASE-{appbase}] Sounds removed (net) by sender for {object}/{kind}; deferring redraw decision to looping-emote check",
                                            applicationBase, cachedPlayer, objectKind);
                                }
                            }
                            var skipSoundOnly = differentFace != true && differentHair != true && differentTail != true
                                && differentTransients == true
                                && VierAIConfigStore.Current.SkipRedrawOnSoundOnlyChanges
                                && soundOnlyTransients;

                            if (skipSoundOnly)
                            {
                                logger.LogDebug("[BASE-{appbase}] Sound-only transient change; skipping ForcedRedraw for {object}/{kind}",
                                        applicationBase, cachedPlayer, objectKind);
                                // The apply will restart a looping emote from the start, or promote this to ForcedRedraw
                                // if there is no looping emote (a Normal-mode DJ's next track will not start otherwise).
                                changes.Add(PlayerChanges.SoundOnlyRefresh);
                            }
                            else
                            {
                                logger.LogDebug("[BASE-{appbase}] Different Subparts: Face: {face}, Hair: {hair}, Tail: {tail}, Transients: {transients} => {change}",
                                        applicationBase, differentFace, differentHair, differentTail, differentTransients, PlayerChanges.ForcedRedraw);

                                changes.Add(PlayerChanges.ForcedRedraw);
                            }
                        }
                    }

                    //try
                    //{
                    //    if (TryGetMtrlTexHashChanges(existingFileReplacements, newFileReplacements, out var changed))
                    //    {
                    //        logger.LogDebug("[BASE-{appBase}] {object}/{kind} .mtrl/.tex hash change count: {count}. Changes: {changes}",
                    //                applicationBase, cachedPlayer, objectKind, changed.Count, string.Join(", ", changed.Select(c => $"{c.Path} {c.OldHash} -> {c.NewHash}")));

                    //        if (changed.Count > 0)
                    //        {
                    //            changes.Add(PlayerChanges.ForcedRedraw);
                    //        }
                    //    }
                    //}
                    //catch (Exception)
                    //{
                    //    logger.LogDebug("[BASE-{appBase}] {object}/{kind} .mtrl/.tex failed to calculate changes", applicationBase, cachedPlayer, objectKind);
                    //}
                }

                if (existingGlamourerData != null && newGlamourerData != null && (!string.Equals(existingGlamourerData, newGlamourerData, StringComparison.Ordinal) || forceApplyCustomization))
                {
                    logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Glamourer different) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Glamourer);

                    changes.Add(PlayerChanges.Glamourer);
                }
            }

            oldData.CustomizePlusData.TryGetValue(objectKind, out var oldCustomizePlusData);
            newData.CustomizePlusData.TryGetValue(objectKind, out var newCustomizePlusData);
            oldCustomizePlusData ??= string.Empty;
            newCustomizePlusData ??= string.Empty;

            if (!string.Equals(oldCustomizePlusData, newCustomizePlusData, StringComparison.Ordinal) || (forceApplyCustomization && !string.IsNullOrEmpty(newCustomizePlusData)))
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff customize data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Customize);

                changes.Add(PlayerChanges.Customize);
            }

            if (objectKind == ObjectKind.Player)
            {
                if (!string.Equals(oldData.ManipulationData, newData.ManipulationData, StringComparison.Ordinal) || forceApplyMods)
                {
                    logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff manip data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.ModManip);

                    changes.Add(PlayerChanges.ModManip);
                    // 1.15.6.426 (PFAF-26): a manipulation-only diff no longer redraws by itself. Setting the meta mod is a Penumbra
                    // temp-mod change, and Glamourer re-flags the gear slots after it (its PenumbraAutoRedraw), which loads the new
                    // gear meta. A forced apply still redraws (forceApplyMods), and so does any file diff that needs it (above).
                    // 1.15.6.427 (426 audit M-2): a meta diff that touches RSP, EST, GMP, ATCH, SHP or ATR (or can't be decoded) redraws too.
                    if (ManipRedrawRule.Redraw(forceApplyMods, oldData.ManipulationData, newData.ManipulationData)) changes.Add(PlayerChanges.ForcedRedraw);
                }

                if (!string.Equals(oldData.HeelsData, newData.HeelsData, StringComparison.Ordinal) || (forceApplyCustomization && !string.IsNullOrEmpty(newData.HeelsData)))
                {
                    logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff heels data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Heels);

                    changes.Add(PlayerChanges.Heels);
                }

                if (!string.Equals(oldData.HonorificData, newData.HonorificData, StringComparison.Ordinal) || (forceApplyCustomization && !string.IsNullOrEmpty(newData.HonorificData)))
                {
                    logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff honorific data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Honorific);

                    changes.Add(PlayerChanges.Honorific);
                }

                if (!string.Equals(oldData.MoodlesData, newData.MoodlesData, StringComparison.Ordinal) || (forceApplyCustomization && !string.IsNullOrEmpty(newData.MoodlesData)))
                {
                    logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff moodles data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Moodles);

                    changes.Add(PlayerChanges.Moodles);
                }

                var oldLociData = oldData.LociData.GetValueOrDefault(objectKind, string.Empty);
                var newLociData = newData.LociData.GetValueOrDefault(objectKind, string.Empty);

                if (!string.Equals(oldLociData, newLociData, StringComparison.Ordinal) || (forceApplyCustomization && !string.IsNullOrEmpty(newLociData)))
                {
                    logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff loci data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Loci);

                    changes.Add(PlayerChanges.Loci);
                }

                if (!string.Equals(oldData.PetNamesData, newData.PetNamesData, StringComparison.Ordinal) || (forceApplyCustomization && !string.IsNullOrEmpty(newData.PetNamesData)))
                {
                    logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff petnames data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.PetNames);

                    changes.Add(PlayerChanges.PetNames);
                }

                // 1.15.6.413: internal-only apply diagnostics (public build drops the call and its text).
                // 1.15.6.414 (413 audit L-2): Player only (inside this block), after both the arrival-mismatch branch and the
                // file-diff branch, labelled with the kind and object index; the invalid-state precheck passes diag: false.
                if (diag && changes.Count > 0)
                {
                    PSyncRedrawDiagApply(logger, applicationBase, objectKind, cachedPlayer?.CharacterHandler?.PSyncObjectIndex ?? -1,
                        existingFileReplacements, newFileReplacements, comparer,
                        differentFace, differentHair, differentTail, differentTransients, soundOnlyTransients,
                        filesDiffered, arrivalMismatch, forceApplyMods, forceApplyCustomization,
                        VierAIConfigStore.Current.SkipRedrawOnSoundOnlyChanges,
                        oldData.ManipulationData, newData.ManipulationData,
                        existingGlamourerData, newGlamourerData,
                        oldData.HeelsData, newData.HeelsData,
                        oldCustomizePlusData, newCustomizePlusData,
                        oldData.HonorificData, newData.HonorificData,
                        oldData.MoodlesData, newData.MoodlesData,
                        oldLociData, newLociData,
                        oldData.PetNamesData, newData.PetNamesData,
                        changes);
                }
            }

            if (changes.Count > 0)
            {
                charaDataToUpdate.Add(objectKind, changes.OrderByDescending(p => (int)p).ToHashSet());
            }
        }

        return charaDataToUpdate;

        static (List<FileReplacementData> Face, List<FileReplacementData> Hair, List<FileReplacementData> Tail, List<FileReplacementData> Transients) GetRedrawSubparts(List<FileReplacementData> replacements)
        {
            var replacementParts = new List<(FileReplacementData Replacement, bool Face, bool Hair, bool Tail, bool Transients)>();

            foreach (var replacement in replacements)
            {
                bool hasFace = false;
                bool hasHair = false;
                bool hasTail = false;
                bool hasTransients = false;

                foreach (var path in replacement.GamePaths)
                {
                    if (!hasFace && path.Contains("/face/", StringComparison.OrdinalIgnoreCase))
                    {
                        hasFace = true;
                    }

                    if (!hasHair && path.Contains("/hair/", StringComparison.OrdinalIgnoreCase))
                    {
                        hasHair = true;
                    }

                    if (!hasTail && path.Contains("/tail/", StringComparison.OrdinalIgnoreCase))
                    {
                        hasTail = true;
                    }

                    if (!hasTransients && !path.EndsWith("mdl") && !path.EndsWith("tex") && !path.EndsWith("mtrl"))
                    {
                        hasTransients = true;
                    }

                    if (hasFace && hasHair && hasTail && hasTransients)
                    {
                        break;
                    }
                }

                if (hasFace || hasHair || hasTail || hasTransients)
                {
                    replacementParts.Add((replacement, hasFace, hasHair, hasTail, hasTransients));
                }
            }

            var face = new List<FileReplacementData>();
            var hair = new List<FileReplacementData>();
            var tail = new List<FileReplacementData>();
            var transients = new List<FileReplacementData>();

            foreach (var replacement in replacementParts.OrderBy(static c => string.IsNullOrEmpty(c.Replacement.Hash) ? c.Replacement.FileSwapPath : c.Replacement.Hash, StringComparer.OrdinalIgnoreCase))
            {
                if (replacement.Face)
                {
                    face.Add(replacement.Replacement);
                }

                if (replacement.Hair)
                {
                    hair.Add(replacement.Replacement);
                }

                if (replacement.Tail)
                {
                    tail.Add(replacement.Replacement);
                }

                if (replacement.Transients)
                {
                    transients.Add(replacement.Replacement);
                }
            }

            return (face, hair, tail, transients);
        }

        static bool IsSoundOnlyReplacementDiff(List<FileReplacementData> existing, List<FileReplacementData> updated, PlayerData.Data.FileReplacementDataComparer comparer)
        {
            var changed = existing.Where(old => !updated.Contains(old, comparer))
                .Concat(updated.Where(neu => !existing.Contains(neu, comparer)))
                .ToList();
            return changed.Count > 0 && changed.All(IsSoundOnlyReplacement);
        }

        static bool IsSoundOnlyReplacement(FileReplacementData replacement)
        {
            if (replacement.GamePaths == null || replacement.GamePaths.Length == 0)
            {
                return false;
            }

            if (!replacement.GamePaths.All(IsSoundGamePath))
            {
                return false;
            }

            return string.IsNullOrEmpty(replacement.FileSwapPath) || IsSoundGamePath(replacement.FileSwapPath);
        }

        static bool IsSoundGamePath(string path) => path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase);
    }

    public static T DeepClone<T>(this T obj)
    {
        return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(obj))!;
    }

    public static unsafe int? ObjectTableIndex(this IGameObject? gameObject)
    {
        if (gameObject == null || gameObject.Address == IntPtr.Zero)
        {
            return null;
        }

        return ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)gameObject.Address)->ObjectIndex;
    }

    /// <summary>
    /// 1.15.6.413: internal apply diagnostics for why a change skipped or forced a redraw.
    /// A partial method, so a public build drops the method and every call with its argument text.
    /// </summary>
    static partial void PSyncRedrawDiagApply(
        ILogger logger,
        Guid applicationBase,
        ObjectKind objectKind,
        int objectIndex,
        List<FileReplacementData>? existing,
        List<FileReplacementData>? updated,
        PlayerData.Data.FileReplacementDataComparer comparer,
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
        HashSet<PlayerChanges> changes);
}