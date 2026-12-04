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
    public static int ApplyClamp4K(int tierCap, bool clamp4K)
    {
        if (!clamp4K) return tierCap;
        return tierCap <= 0 ? Clamp4KPx : Math.Min(tierCap, Clamp4KPx);
    }

    /// <summary>
    /// 1.15.6.419: the eye setting is a maximum, not a floor. Eyes ignore the size tiers. When the size cap is on, their cap
    /// is exactly <paramref name="eyeMaxPx"/> (at most 4096, so the 4K clamp is already satisfied). When the size cap is off,
    /// this returns the incoming cap (usually 0) so only the 4K clamp may still apply.
    /// </summary>
    public static int ApplyEyeMax(int tierCap, bool isEye, bool sizeCapEnabled, int eyeMaxPx)
    {
        if (!isEye || !sizeCapEnabled) return tierCap;
        return eyeMaxPx > 0 ? eyeMaxPx : tierCap;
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
