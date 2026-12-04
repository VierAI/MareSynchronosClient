using MareSynchronos.FileCache;
using MareSynchronos.Interop.GameModel;
using System.Collections.Concurrent;
using System.Text;

namespace MareSynchronos.Services.TextureCap;

/// <summary>
/// Fork (texture size cap): decides a size cap for each texture in a pair's file set from the physical size of the
/// models it is drawn on. It follows the pair's own replacements: .mdl (bounding box + material names) -> .mtrl
/// (texture paths) -> .tex. Slot and path are never used to pick a cap, because model swaps put any model on any path.
/// A texture gets the cap of the LARGEST model using it. Textures that can't be tied to a modded model (their material
/// isn't referenced by any modded model in the set) are left alone, as are index/ID maps, VFX/UI and shared textures.
/// Parsed models and materials are cached by file hash.
/// </summary>
public sealed class TextureSizeClassifier
{
    public sealed record MtrlInfo(string ShaderPackage, string[] TexturePaths);

    /// <summary>One texture file. <see cref="Cap"/> 0 means no cap.</summary>
    /// <summary>1.15.6.421: <see cref="Clamp"/> = the clamp decided the cap (its own cache key, HASH_clampN below 4k).</summary>
    public sealed record TextureDecision(string Hash, string FilePath, int Cap, float LargestModelMetres, bool Eye, string Reason, bool Clamp = false);

    // Below this the bounding box is treated as missing (some tools write zero boxes).
    private const float MinValidDimension = 0.0005f;

    private readonly ConcurrentDictionary<string, MdlBoundsReader.Result?> _models = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MtrlInfo?> _materials = new(StringComparer.OrdinalIgnoreCase);

    public int CachedModels => _models.Count;
    public int CachedMaterials => _materials.Count;

    public static string? HashOf(string filePath)
    {
        var name = Path.GetFileNameWithoutExtension(filePath);
        return FileCacheManager.IsValidFileHash(name) ? name.ToUpperInvariant() : null;
    }

    /// <summary>1.15.6.410: the px cap for a model of this size (metres). The smallest px among the enabled tiers that reach the model.</summary>
    public static int CapFor(float metres, VierAIConfig c) => c.TextureCapForCm(metres * 100f);

    /// <summary>Index/ID maps, VFX/UI, shared common textures and dummies are never resized.</summary>
    public static bool IsProtected(string texGamePath) => TextureCapTiers.IsProtected(texGamePath);

    public static bool IsEye(string texGamePath, string shaderPackage)
    {
        var p = texGamePath.Replace('\\', '/').ToLowerInvariant();
        return shaderPackage.StartsWith("iris", StringComparison.OrdinalIgnoreCase)
            || p.Contains("_iri", StringComparison.Ordinal) || p.Contains("catchlight", StringComparison.Ordinal)
            || p.Contains("/eye/", StringComparison.Ordinal) || p.Contains("_eye", StringComparison.Ordinal);
    }

    public static MtrlInfo? ReadMtrl(string path)
    {
        try
        {
            var b = File.ReadAllBytes(path);
            if (b.Length < 16) return null;
            int stringTableSize = BitConverter.ToUInt16(b, 8);
            int shaderOffset = BitConverter.ToUInt16(b, 10);
            int textureCount = b[12], uvSetCount = b[13], colorSetCount = b[14];
            var stringStart = 16 + 4 * (textureCount + uvSetCount + colorSetCount);
            if (stringStart + stringTableSize > b.Length) return null;

            string Str(int offset)
            {
                var s = stringStart + offset;
                if (offset < 0 || offset >= stringTableSize) return string.Empty;
                var end = Array.IndexOf(b, (byte)0, s, stringStart + stringTableSize - s);
                if (end < 0) end = stringStart + stringTableSize;
                return Encoding.UTF8.GetString(b, s, end - s);
            }

            var textures = new string[textureCount];
            for (var i = 0; i < textureCount; i++)
                textures[i] = Str(BitConverter.ToUInt16(b, 16 + 4 * i));
            return new MtrlInfo(Str(shaderOffset), textures);
        }
        catch
        {
            return null;
        }
    }

    public List<TextureDecision> Classify(IReadOnlyDictionary<string, string> gamePathToFile, VierAIConfig cfg, CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in gamePathToFile) map[kv.Key.Replace('\\', '/')] = kv.Value;

        // 1.15.6.419 (416 audit L-2): when only the clamp is on, skip model/material parsing. Read each .tex header
        // and only cap files whose longest side is above the clamp size (1.15.6.421: 1k/2k/4k). Protected maps are left alone.
        var clampOn = cfg.TextureCapClamp4K;
        var clampPx = TextureCapTiers.NormalizeClampPx(cfg.TextureCapClampPx);
        if (!cfg.TextureCapEnabled && clampOn)
            return ClassifyClampOnly(map, clampPx, ct);
        if (!cfg.TextureCapEnabled)
            return [];

        var mtrlByName = map.Keys.Where(k => k.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase))
            .GroupBy(k => k[(k.LastIndexOf('/') + 1)..], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        // 1) material game path -> largest model using it
        var mtrlLargest = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        foreach (var (gamePath, file) in map)
        {
            ct.ThrowIfCancellationRequested();
            if (!gamePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)) continue;
            var hash = HashOf(file);
            if (hash == null) continue;
            var model = _models.GetOrAdd(hash, _ => MdlBoundsReader.TryRead(file));
            if (model == null || model.MaxDimension < MinValidDimension) continue;
            foreach (var material in model.Materials)
            {
                if (string.IsNullOrEmpty(material)) continue;
                IEnumerable<string> targets = material.StartsWith('/')
                    ? (mtrlByName.TryGetValue(material.TrimStart('/'), out var list) ? list : [])
                    : (map.ContainsKey(material) ? [material] : []);
                foreach (var t in targets)
                    mtrlLargest[t] = Math.Max(mtrlLargest.GetValueOrDefault(t), model.MaxDimension);
            }
        }

        // 2) texture game path -> largest model, blocked, eye
        var texLargest = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var texReason = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var eyes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (gamePath, file) in map)
        {
            ct.ThrowIfCancellationRequested();
            if (!gamePath.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase)) continue;
            var hash = HashOf(file);
            if (hash == null) continue;
            var mtrl = _materials.GetOrAdd(hash, _ => ReadMtrl(file));
            if (mtrl == null) continue;
            var owned = mtrlLargest.TryGetValue(gamePath, out var dim);
            foreach (var texPath in mtrl.TexturePaths)
            {
                if (string.IsNullOrEmpty(texPath)) continue;
                var normal = texPath.Replace('\\', '/');
                var slash = normal.LastIndexOf('/');
                var dx11 = slash >= 0 ? normal[..(slash + 1)] + "--" + normal[(slash + 1)..] : "--" + normal;
                foreach (var candidate in new[] { normal, dx11 })
                {
                    if (!map.ContainsKey(candidate)) continue;
                    if (!owned) { blocked.Add(candidate); texReason[candidate] = "material not used by a modded model"; continue; }
                    if (IsProtected(candidate)) { blocked.Add(candidate); texReason[candidate] = "index/ID, VFX/UI or shared texture"; continue; }
                    texLargest[candidate] = Math.Max(texLargest.GetValueOrDefault(candidate), dim);
                    if (IsEye(candidate, mtrl.ShaderPackage)) eyes.Add(candidate);
                }
            }
        }

        // 3) per texture file (several game paths can share one file); any blocked path blocks the file
        var result = new List<TextureDecision>();
        foreach (var group in map.Where(kv => kv.Key.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)
                     && (texLargest.ContainsKey(kv.Key) || blocked.Contains(kv.Key)))
                 .GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase))
        {
            var hash = HashOf(group.Key);
            if (hash == null) continue;
            var paths = group.Select(g => g.Key).ToList();
            var blockedPath = paths.FirstOrDefault(blocked.Contains);
            if (blockedPath != null)
            {
                var blockedReason = texReason.GetValueOrDefault(blockedPath, "blocked");
                var protectedPath = paths.Exists(IsProtected);
                // Unowned textures still use VRAM: the clamp applies unless the file is a protected map/VFX/UI texture.
                var blockedCap = (!protectedPath && clampOn) ? clampPx : 0;
                result.Add(new TextureDecision(hash, group.Key, blockedCap, 0, false,
                    blockedCap > 0 ? TextureCapTiers.ClampReason(clampPx) : blockedReason, Clamp: blockedCap > 0));
                continue;
            }
            var largest = paths.Max(p => texLargest[p]);
            var eye = paths.Exists(eyes.Contains);
            // Tiers only apply when the size cap is on; eyes ignore the tiers and use the eye max instead (1.15.6.419).
            var cap = cfg.TextureCapEnabled ? CapFor(largest, cfg) : 0;
            cap = TextureCapTiers.ApplyEyeMax(cap, eye, cfg.TextureCapEnabled, cfg.TextureCapEyeFloorPx);
            // 1.15.6.421: the clamp size is 1k/2k/4k; the effective eye max is min(eye choice, clamp).
            var beforeClamp = cap;
            cap = TextureCapTiers.ApplyClamp(cap, clampOn, clampPx);
            var byClamp = TextureCapTiers.IsClampCap(beforeClamp, cap, clampOn, clampPx);
            var reason = eye && cfg.TextureCapEnabled && cap > 0 ? "capped as an eye texture"
                : byClamp ? TextureCapTiers.ClampReason(clampPx)
                : cap > 0 ? "capped by model size" : "model too large for a cap";
            result.Add(new TextureDecision(hash, group.Key, cap, largest, eye, reason, Clamp: byClamp && !eye));
        }

        // 1.15.6.416: when the clamp is on, also cover received .tex files the tiers never saw (not tied to a modded
        // model). Index/ID, VFX, UI and shared textures stay untouched, same as the tiers.
        if (clampOn)
        {
            var already = new HashSet<string>(result.Select(d => d.Hash), StringComparer.OrdinalIgnoreCase);
            foreach (var group in map.Where(kv => kv.Key.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
                         .GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase))
            {
                var hash = HashOf(group.Key);
                if (hash == null || already.Contains(hash)) continue;
                var paths = group.Select(g => g.Key).ToList();
                if (paths.Exists(IsProtected))
                {
                    result.Add(new TextureDecision(hash, group.Key, 0, 0, false, "index/ID, VFX/UI or shared texture"));
                    continue;
                }
                result.Add(new TextureDecision(hash, group.Key, clampPx, 0, false, TextureCapTiers.ClampReason(clampPx), Clamp: true));
            }
        }

        return result;
    }

    /// <summary>Clamp-only: no model or material I/O. Header dimensions first; textures already within the clamp size are left alone.</summary>
    private List<TextureDecision> ClassifyClampOnly(Dictionary<string, string> map, int clampPx, CancellationToken ct)
    {
        var result = new List<TextureDecision>();
        foreach (var group in map.Where(kv => kv.Key.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
                     .GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var hash = HashOf(group.Key);
            if (hash == null) continue;
            var paths = group.Select(g => g.Key).ToList();
            // 1.15.6.421 (419 audit I-1): the decision itself is TextureCapTiers.ClampOnlyDecision (tested); the header is only read for unprotected files.
            var isProtected = paths.Exists(IsProtected);
            var headerRead = false;
            TexMipTrimmer.TexInfo header = default;
            if (!isProtected) headerRead = TexMipTrimmer.TryReadHeader(group.Key, out header);
            var (cap, reason) = TextureCapTiers.ClampOnlyDecision(isProtected, headerRead, header.Width, header.Height, clampPx);
            result.Add(new TextureDecision(hash, group.Key, cap, 0, false, reason, Clamp: cap > 0));
        }
        return result;
    }
}
