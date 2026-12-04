namespace MareSynchronos.Services.TextureCap;

/// <summary>
/// 1.15.6.410: the texture size cap as four independent tiers (256, 512, 1024, 2048 px). A tier that is on shrinks the
/// textures of models whose longest bounding-box side is at most the tier's number of centimetres, so the texture's
/// longest side is at most the tier's px (aspect ratio kept, never enlarged). Pure code (no game or Dalamud types) so
/// build/promote-redraw-wait-test runs it.
/// </summary>
public static class TextureCapTiers
{
    public static readonly int[] Sizes = [256, 512, 1024, 2048];

    /// <summary>1.15.6.416: longest side after the optional 4K clamp. Distinct from the tier sizes, so cache keys cannot collide.</summary>
    public const int Clamp4KPx = 4096;

    /// <summary>1.15.6.421: the sizes "Clamp max texture size to" offers (1k, 2k, 4k). 4k is the default and the 416-420 behaviour.</summary>
    public static readonly int[] ClampSizes = [1024, 2048, 4096];

    /// <summary>1.15.6.421: a saved clamp size made valid: one of <see cref="ClampSizes"/> (the largest not above it, at least 1024; 0 or less = 4096).</summary>
    public static int NormalizeClampPx(int px)
    {
        if (px <= 0) return Clamp4KPx;
        var snapped = ClampSizes[0];
        foreach (var s in ClampSizes)
        {
            if (s <= px) snapped = s;
        }
        return snapped;
    }

    /// <summary>1.15.6.421: "1k", "2k" or "4k" for a clamp size.</summary>
    public static string ClampLabel(int px) => $"{NormalizeClampPx(px) / 1024}k";

    /// <summary>
    /// 1.15.6.421: a shrink size is greyed out in settings when the clamp is on and below 4k and the size is at or above the
    /// clamp (a 2k clamp greys out 2048), because the clamp already keeps every texture at or under that size.
    /// </summary>
    public static bool TierCoveredByClamp(int tierPx, bool clampOn, int clampPx)
    {
        var c = NormalizeClampPx(clampPx);
        return clampOn && c < Clamp4KPx && tierPx >= c;
    }

    /// <summary>1.15.6.421: a saved eye max made valid (0 or less = not set, else 256..4096).</summary>
    public static int NormalizeEyeMaxPx(int px) => px <= 0 ? 0 : Math.Clamp(px, Sizes[0], Clamp4KPx);

    public const float MinCm = 0.1f;
    public const float MaxCm = 500f;

    public readonly record struct Tier(int Px, bool Enabled, float MaxModelCm);

    /// <summary>Default model size (cm) per tier. The enabled defaults equal the old Tiny/Small/Medium defaults (512 up to 1 cm, 1024 up to 5 cm, 2048 up to 20 cm).</summary>
    public static float DefaultCm(int px) => px switch { 256 => 0.5f, 512 => 1f, 1024 => 5f, _ => 20f };

    public static bool DefaultEnabled(int px) => px != 256;

    public static float ClampCm(float cm) => float.IsNaN(cm) ? MinCm : Math.Clamp(cm, MinCm, MaxCm);

    /// <summary>
    /// The px cap for a model of <paramref name="modelCm"/> centimetres: the SMALLEST px among the enabled tiers whose size
    /// reaches the model (a tiny ring that matches a 256 tier and a 2048 tier gets 256). 0 = no cap.
    /// </summary>
    public static int PickCap(float modelCm, IEnumerable<Tier> tiers)
    {
        var best = 0;
        foreach (var t in tiers)
        {
            if (!t.Enabled || t.Px <= 0 || modelCm > t.MaxModelCm) continue;
            if (best == 0 || t.Px < best) best = t.Px;
        }
        return best;
    }

    /// <summary>
    /// 1.15.6.416: combine a tier cap with the optional 4K clamp. The clamp applies even when no tier matches (tierCap is 0).
    /// A smaller (tighter) tier still wins. 0 = no cap.
    /// </summary>
    public static int ApplyClamp4K(int tierCap, bool clamp4K) => ApplyClamp(tierCap, clamp4K, Clamp4KPx);

    /// <summary>
    /// 1.15.6.421: combine a cap with the clamp at its chosen size (1k/2k/4k). The clamp applies even when no tier matches
    /// (cap 0). A smaller (tighter) cap still wins, so an eye max under the clamp is kept and an eye max over it is cut to it.
    /// </summary>
    public static int ApplyClamp(int cap, bool clampOn, int clampPx)
    {
        if (!clampOn) return cap;
        var c = NormalizeClampPx(clampPx);
        return cap <= 0 ? c : Math.Min(cap, c);
    }

    /// <summary>
    /// 1.15.6.421: true when the clamp decided this cap (no tighter tier or eye max), so the copy is stored under the clamp's
    /// own cache key. A 4k clamp keeps the plain HASH_4096 key it has used since 416.
    /// </summary>
    public static bool IsClampCap(int capBeforeClamp, int finalCap, bool clampOn, int clampPx)
        => clampOn && finalCap > 0 && finalCap == NormalizeClampPx(clampPx) && (capBeforeClamp <= 0 || capBeforeClamp > finalCap);

    /// <summary>
    /// 1.15.6.421 (419 audit L-1): the pair must be reapplied when the caps a finished job wants differ from the caps its last
    /// apply used (only caps above 0 count), or when new copies were made. Comparing with what was applied, not with the
    /// previous job, means a settings change that cleared the snapshot still gets its second apply when every copy was cached.
    /// </summary>
    public static bool NeedsReapply(IReadOnlyDictionary<string, (int Cap, bool Eye, bool Clamp)>? applied,
        IReadOnlyDictionary<string, (int Cap, bool Eye, bool Clamp)> wanted, int made)
    {
        if (made > 0) return true;
        static IEnumerable<KeyValuePair<string, (int Cap, bool Eye, bool Clamp)>> Live(IReadOnlyDictionary<string, (int Cap, bool Eye, bool Clamp)>? d)
            => d == null ? [] : d.Where(kv => kv.Value.Cap > 0);
        var a = Live(applied).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        var w = Live(wanted).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        if (a.Count != w.Count) return true;
        foreach (var (k, v) in w)
        {
            if (!a.TryGetValue(k, out var old) || old != v) return true;
        }
        return false;
    }

    /// <summary>
    /// 1.15.6.421 (419 audit I-1, the 416 I-1 hazard): the clamp-only decision for one texture file, kept pure so it is tested.
    /// Protected maps (index/ID, VFX/UI, shared) are never capped; a file whose header can't be read or that is already within
    /// the clamp is left alone.
    /// </summary>
    public static (int Cap, string Reason) ClampOnlyDecision(bool anyPathProtected, bool headerRead, int width, int height, int clampPx)
    {
        var c = NormalizeClampPx(clampPx);
        if (anyPathProtected) return (0, "index/ID, VFX/UI or shared texture");
        if (!headerRead || !NeedsReduction(width, height, c)) return (0, $"already within {ClampLabel(c).ToUpperInvariant()}");
        return (c, ClampReason(c));
    }

    /// <summary>"clamped to 4K" / "clamped to 2K" / "clamped to 1K".</summary>
    public static string ClampReason(int clampPx) => $"clamped to {ClampLabel(clampPx).ToUpperInvariant()}";

    /// <summary>Index/ID maps, VFX/UI, shared common textures and dummies are never resized. (Moved here in 1.15.6.421 so it is tested.)</summary>
    public static bool IsProtected(string texGamePath)
    {
        var p = texGamePath.Replace('\\', '/').ToLowerInvariant();
        if (p.StartsWith("vfx/", StringComparison.Ordinal) || p.StartsWith("ui/", StringComparison.Ordinal)
            || p.StartsWith("bg/", StringComparison.Ordinal) || p.StartsWith("bgcommon/", StringComparison.Ordinal)
            || p.Contains("/vfx/", StringComparison.Ordinal) || p.StartsWith("chara/common/texture/", StringComparison.Ordinal))
            return true;
        var name = Path.GetFileNameWithoutExtension(p);
        return name.EndsWith("_id", StringComparison.Ordinal) || name.Contains("_id_", StringComparison.Ordinal)
            || name.Contains("index", StringComparison.Ordinal) || name.Contains("dummy", StringComparison.Ordinal);
    }

    /// <summary>
    /// 1.15.6.421 (419 audit L-3): which smaller copies to delete at startup. Leftover temp files go first, then copies not
    /// written for <paramref name="maxAge"/>, then the oldest until the folder is under <paramref name="maxBytes"/>. Copies are
    /// made again when needed.
    /// </summary>
    public static List<string> PickEvictions(IEnumerable<(string Path, long Bytes, DateTime WriteUtc)> files, DateTime nowUtc, long maxBytes, TimeSpan maxAge)
    {
        var list = files.ToList();
        var remove = new List<string>();
        var keep = new List<(string Path, long Bytes, DateTime WriteUtc)>();
        foreach (var f in list)
        {
            var tmp = f.Path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
            if (tmp ? nowUtc - f.WriteUtc > TimeSpan.FromHours(1) : nowUtc - f.WriteUtc > maxAge) remove.Add(f.Path);
            else if (!tmp) keep.Add(f);
        }
        var total = keep.Sum(f => f.Bytes);
        foreach (var f in keep.OrderBy(f => f.WriteUtc).ThenBy(f => f.Path, StringComparer.Ordinal))
        {
            if (total <= maxBytes) break;
            remove.Add(f.Path);
            total -= f.Bytes;
        }
        return remove;
    }

    /// <summary>
    /// 1.15.6.419: the eye setting is a maximum, not a floor. Eyes ignore the size tiers. When the size cap is on, their cap
    /// is exactly <paramref name="eyeMaxPx"/> (256..4096; 1.15.6.421: a smaller clamp then cuts it further, see <see cref="ApplyClamp"/>). When the size cap is off,
    /// this returns the incoming cap (usually 0) so only the 4K clamp may still apply.
    /// </summary>
    public static int ApplyEyeMax(int tierCap, bool isEye, bool sizeCapEnabled, int eyeMaxPx)
    {
        if (!isEye || !sizeCapEnabled) return tierCap;
        var eye = NormalizeEyeMaxPx(eyeMaxPx);
        return eye > 0 ? eye : tierCap;
    }

    /// <summary>A texture is only reduced when its longest side is above the cap (never enlarged).</summary>
    public static bool NeedsReduction(int width, int height, int cap) => cap > 0 && Math.Max(width, height) > cap;

    /// <summary>Size after reduction by whole mip steps: halve both sides until the longest side fits. Aspect ratio is kept.</summary>
    public static (int Width, int Height) ReducedSize(int width, int height, int cap)
    {
        if (cap <= 0) return (width, height);
        var skip = 0;
        while (Math.Max(Math.Max(1, width >> skip), Math.Max(1, height >> skip)) > cap) skip++;
        return (Math.Max(1, width >> skip), Math.Max(1, height >> skip));
    }

    /// <summary>One old model-size rule: up to <paramref name="MaxCm"/> cm, px max <paramref name="Px"/>, shrinking the texture sizes in <paramref name="ApplyTo"/>.</summary>
    public readonly record struct LegacyRule(float MaxCm, int Px, int[] ApplyTo);

    /// <summary>
    /// Old settings (Tiny/Small/Medium rules) to the four tiers. A rule turns its px tier on with its cm. A rule that never shrank
    /// anything (no ticked size above its px) is dropped. Two rules with the same px keep the larger cm. Tiers no rule used are off with their default cm.
    /// </summary>
    public static Tier[] FromLegacy(IEnumerable<LegacyRule> rules)
    {
        var on = new Dictionary<int, float>();
        foreach (var r in rules)
        {
            var px = SnapPx(r.Px);
            var effective = r.ApplyTo.Any(s => s > px) || (px >= 2048 && r.ApplyTo.Contains(2048));
            if (!effective) continue;
            var cm = ClampCm(r.MaxCm);
            on[px] = on.TryGetValue(px, out var existing) ? Math.Max(existing, cm) : cm;
        }

        return Sizes.Select(px => on.TryGetValue(px, out var cm)
            ? new Tier(px, true, cm)
            : new Tier(px, false, DefaultCm(px))).ToArray();
    }

    /// <summary>The longest side the old (409 and older) bucket a source texture belonged to: up to 256, 512, 1024, else 2048.</summary>
    private static int LegacyBucket(int longestSide) => longestSide <= 256 ? 256 : longestSide <= 512 ? 512 : longestSide <= 1024 ? 1024 : 2048;

    /// <summary>
    /// 1.15.6.411 (410 L2): compares what the old rules did with what the migrated tiers do. The old settings picked the FIRST rule
    /// (Tiny, Small, Medium) whose size reached the model and then shrank only the ticked source sizes; the tiers pick the smallest
    /// switched-on px that reaches the model and shrink every larger texture. Returns the first case where a texture is now shrunk
    /// more than before (for example a Tiny rule with no ticked sizes, followed by a Small rule), or null when nothing got stronger.
    /// </summary>
    public static string? DescribeStrengthening(IReadOnlyList<LegacyRule> rules, IReadOnlyList<Tier> tiers)
    {
        var models = new SortedSet<float> { MinCm, MaxCm };
        foreach (var r in rules)
        {
            models.Add(ClampCm(r.MaxCm));
            models.Add(Math.Min(MaxCm, ClampCm(r.MaxCm) + 0.05f));
        }
        foreach (var t in tiers)
        {
            models.Add(ClampCm(t.MaxModelCm));
            models.Add(Math.Min(MaxCm, ClampCm(t.MaxModelCm) + 0.05f));
        }

        foreach (var cm in models)
        {
            LegacyRule? hit = null;
            foreach (var r in rules)
            {
                if (cm <= r.MaxCm) { hit = r; break; }
            }
            var newCap = PickCap(cm, tiers);
            foreach (var src in new[] { 4096, 2048, 1024, 512, 256 })
            {
                var oldSize = src;
                if (hit is { } h && h.ApplyTo.Contains(LegacyBucket(src)) && src > h.Px) oldSize = h.Px;
                var newSize = NeedsReduction(src, src, newCap) ? newCap : src;
                if (newSize < oldSize)
                {
                    return $"models up to {cm:0.##} cm: {src} px textures are now reduced to {newSize} px" +
                        (oldSize == src ? " (before they were left alone)" : $" (before {oldSize} px)");
                }
            }
        }
        return null;
    }

    /// <summary>The largest tier size that is not above <paramref name="px"/> (at least 256).</summary>
    public static int SnapPx(int px)
    {
        var snapped = Sizes[0];
        foreach (var s in Sizes)
        {
            if (s <= px) snapped = s;
        }
        return snapped;
    }
}
