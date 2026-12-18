using System.Text.Json;

namespace MareSynchronos.Services.TextureCap;

/// <summary>1.15.6.426: which part of a character a texture belongs to. Gear = equipment, accessories, glasses and anything
/// unknown (mod props); Weapon = main/off hand; Body = skin, face, eyes, hair, ears, tail, and monster/demihuman models (mounts,
/// minions). Gear only never caps Body.</summary>
public enum TexturePart
{
    Gear = 0,
    Weapon = 1,
    Body = 2,
}

/// <summary>1.15.6.426: what a finished cap job does for a visible pair (never a full redraw for gear).</summary>
public enum CapRefreshPlan
{
    None = 0,
    /// <summary>Update the temp mod with the capped paths and re-send the meta mod (bumps Penumbra's change counter); Glamourer then
    /// re-flags the gear slots by itself, without a redraw. Without a manipulation string the caps show on the next natural load.</summary>
    TextureRefresh = 1,
    /// <summary>"Gear and bodies": body textures need a redraw to reload (one, coalesced).</summary>
    Redraw = 2,
}

/// <summary>1.15.6.426: coalescing result for a cap-ready message.</summary>
public enum CoalesceAction
{
    Fire = 0,
    Delay = 1,
    Drop = 2,
}

/// <summary>1.15.6.442: which cap rule/bucket reduced a texture (for per-bucket VRAM savings breakdown).</summary>
public enum CapBucket
{
    None = 0,
    Tier256 = 1,
    Tier512 = 2,
    Tier1024 = 3,
    Tier2048 = 4,
    Clamp = 5,
    Eye = 6,
}

/// <summary>1.15.6.442: immutable per-bucket estimated texture memory savings and texture counts (value type, zero heap allocation).</summary>
public readonly record struct BucketBreakdown(
    long Tier256Bytes, int Tier256Count,
    long Tier512Bytes, int Tier512Count,
    long Tier1024Bytes, int Tier1024Count,
    long Tier2048Bytes, int Tier2048Count,
    long ClampBytes, int ClampCount,
    long EyeBytes, int EyeCount)
{
    public long TotalSavedBytes => Tier256Bytes + Tier512Bytes + Tier1024Bytes + Tier2048Bytes + ClampBytes + EyeBytes;
    public int TotalTextures => Tier256Count + Tier512Count + Tier1024Count + Tier2048Count + ClampCount + EyeCount;

    public long BytesFor(CapBucket bucket) => bucket switch
    {
        CapBucket.Tier256 => Tier256Bytes,
        CapBucket.Tier512 => Tier512Bytes,
        CapBucket.Tier1024 => Tier1024Bytes,
        CapBucket.Tier2048 => Tier2048Bytes,
        CapBucket.Clamp => ClampBytes,
        CapBucket.Eye => EyeBytes,
        _ => 0,
    };

    public int CountFor(CapBucket bucket) => bucket switch
    {
        CapBucket.Tier256 => Tier256Count,
        CapBucket.Tier512 => Tier512Count,
        CapBucket.Tier1024 => Tier1024Count,
        CapBucket.Tier2048 => Tier2048Count,
        CapBucket.Clamp => ClampCount,
        CapBucket.Eye => EyeCount,
        _ => 0,
    };

    public BucketBreakdown Add(CapBucket bucket, long savedBytes)
    {
        if (savedBytes < 0) savedBytes = 0;
        return bucket switch
        {
            CapBucket.Tier256 => this with { Tier256Bytes = Tier256Bytes + savedBytes, Tier256Count = Tier256Count + 1 },
            CapBucket.Tier512 => this with { Tier512Bytes = Tier512Bytes + savedBytes, Tier512Count = Tier512Count + 1 },
            CapBucket.Tier1024 => this with { Tier1024Bytes = Tier1024Bytes + savedBytes, Tier1024Count = Tier1024Count + 1 },
            CapBucket.Tier2048 => this with { Tier2048Bytes = Tier2048Bytes + savedBytes, Tier2048Count = Tier2048Count + 1 },
            CapBucket.Clamp => this with { ClampBytes = ClampBytes + savedBytes, ClampCount = ClampCount + 1 },
            CapBucket.Eye => this with { EyeBytes = EyeBytes + savedBytes, EyeCount = EyeCount + 1 },
            _ => this,
        };
    }

    public static BucketBreakdown operator +(BucketBreakdown a, BucketBreakdown b) => new(
        a.Tier256Bytes + b.Tier256Bytes, a.Tier256Count + b.Tier256Count,
        a.Tier512Bytes + b.Tier512Bytes, a.Tier512Count + b.Tier512Count,
        a.Tier1024Bytes + b.Tier1024Bytes, a.Tier1024Count + b.Tier1024Count,
        a.Tier2048Bytes + b.Tier2048Bytes, a.Tier2048Count + b.Tier2048Count,
        a.ClampBytes + b.ClampBytes, a.ClampCount + b.ClampCount,
        a.EyeBytes + b.EyeBytes, a.EyeCount + b.EyeCount);
}

/// <summary>1.15.6.426: pure texture cap rules (tested).</summary>
public static class TextureCapRules
{
    /// <summary>"Gear only" (default) and "Gear and bodies".</summary>
    public const int ScopeGearOnly = 0;
    public const int ScopeGearAndBodies = 1;
    public static readonly string[] ScopeLabels = ["Gear only", "Gear and bodies"];

    public const string ScopeTooltip = "Gear only caps clothing, accessories and weapons. Skin, face, hair, ears and tail stay full size. "
        + "Gear and bodies also shrinks bodies, faces, hair, ears, tails and mounts, which saves more memory but can cause extra redraws "
        + "(a body texture only reloads when the character is redrawn).";

    public static int NormalizeScope(int scope) => scope == ScopeGearAndBodies ? ScopeGearAndBodies : ScopeGearOnly;

    /// <summary>One cap-ready message per pair per this window; later ones are folded into one at the end of the window.</summary>
    public static readonly TimeSpan CoalesceWindow = TimeSpan.FromSeconds(10);

    /// <summary>A first apply does not wait for its cap job when this many jobs are already queued (424/425 audit L-2).</summary>
    public const int MaxQueueForHold = 3;

    /// <summary>The part of a texture, material or model by its GAME path (the slot loads the game path, whatever file is behind it).
    /// Unknown paths count as gear.</summary>
    public static TexturePart PartOfPath(string? gamePath)
    {
        if (string.IsNullOrEmpty(gamePath)) return TexturePart.Gear;
        var p = gamePath.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
        if (p.StartsWith("chara/weapon/", StringComparison.Ordinal)) return TexturePart.Weapon;
        if (p.StartsWith("chara/equipment/", StringComparison.Ordinal) || p.StartsWith("chara/accessory/", StringComparison.Ordinal))
            return TexturePart.Gear;
        if (p.StartsWith("chara/human/", StringComparison.Ordinal) || p.StartsWith("chara/common/texture/", StringComparison.Ordinal)
            || p.StartsWith("chara/monster/", StringComparison.Ordinal) || p.StartsWith("chara/demihuman/", StringComparison.Ordinal))
            return TexturePart.Body;
        // a mod texture at its own path: obj/body, obj/face, obj/hair, obj/tail, obj/zear folders still say what it is
        if (p.Contains("/obj/body/", StringComparison.Ordinal) && !p.Contains("chara/weapon/", StringComparison.Ordinal)
            || p.Contains("/obj/face/", StringComparison.Ordinal) || p.Contains("/obj/hair/", StringComparison.Ordinal)
            || p.Contains("/obj/tail/", StringComparison.Ordinal) || p.Contains("/obj/zear/", StringComparison.Ordinal))
            return TexturePart.Body;
        return TexturePart.Gear;
    }

    /// <summary>A texture used by several owners: Body wins (Gear only must keep it full size), then Weapon, then Gear.</summary>
    public static TexturePart Combine(TexturePart a, TexturePart b) => (TexturePart)Math.Max((int)a, (int)b);

    /// <summary>May this part be capped under the scope?</summary>
    public static bool ScopeAllows(int scope, TexturePart part) => part != TexturePart.Body || NormalizeScope(scope) == ScopeGearAndBodies;

    /// <summary>Gear/weapon textures never cause a redraw. Body textures ("Gear and bodies" only) reload only on a redraw: one when
    /// allowed (not for a settings change, which waits for the next natural load).</summary>
    public static CapRefreshPlan Plan(bool gearChanged, bool bodyChanged, int scope, bool allowBodyRedraw)
    {
        if (bodyChanged && NormalizeScope(scope) == ScopeGearAndBodies && allowBodyRedraw) return CapRefreshPlan.Redraw;
        if (gearChanged || bodyChanged) return CapRefreshPlan.TextureRefresh;
        return CapRefreshPlan.None;
    }

    /// <summary>1.15.6.427 (426 audit INFO): fold a cap-ready message into the one waiting. Gear and body changes add up; the settings flag
    /// stays only when every folded message was a settings change (so a real change in the window is never treated as a settings one).</summary>
    public static (bool Gear, bool Body, bool FromSettings) FoldReady((bool Gear, bool Body, bool FromSettings) waiting, bool gear, bool body, bool fromSettings)
        => (waiting.Gear || gear, waiting.Body || body, waiting.FromSettings && fromSettings);

    /// <summary>At most one cap-ready per pair per <paramref name="window"/>: fire when the last one is older than the window;
    /// otherwise delay to the end of the window, or drop when a delayed one is already waiting (it covers this one).</summary>
    public static (CoalesceAction Action, TimeSpan Delay) Coalesce(DateTime? lastFiredUtc, DateTime nowUtc, TimeSpan window, bool delayedPending)
    {
        if (lastFiredUtc == null || nowUtc - lastFiredUtc.Value >= window) return delayedPending ? (CoalesceAction.Drop, TimeSpan.Zero) : (CoalesceAction.Fire, TimeSpan.Zero);
        if (delayedPending) return (CoalesceAction.Drop, TimeSpan.Zero);
        var wait = window - (nowUtc - lastFiredUtc.Value);
        return (CoalesceAction.Delay, wait < TimeSpan.Zero ? TimeSpan.Zero : wait);
    }

    /// <summary>Hashes whose live cap (above 0) differs between what the last apply used and what is wanted now.</summary>
    public static HashSet<string> ChangedHashes(IReadOnlyDictionary<string, (int Cap, bool Eye, bool Clamp)>? applied,
        IReadOnlyDictionary<string, (int Cap, bool Eye, bool Clamp)> wanted)
    {
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in wanted)
        {
            if (v.Cap <= 0) continue;
            if (applied == null || !applied.TryGetValue(k, out var old) || old != v) changed.Add(k);
        }
        if (applied != null)
            foreach (var (k, v) in applied)
                if (v.Cap > 0 && (!wanted.TryGetValue(k, out var now) || now.Cap <= 0)) changed.Add(k);
        return changed;
    }

    /// <summary>Which parts the changed hashes touch (unknown hashes count as gear).</summary>
    public static (bool Gear, bool Body) PartsOf(IEnumerable<string> hashes, IReadOnlyDictionary<string, TexturePart>? parts)
    {
        bool gear = false, body = false;
        foreach (var h in hashes)
        {
            var part = parts != null && parts.TryGetValue(h, out var p) ? p : TexturePart.Gear;
            if (part == TexturePart.Body) body = true; else gear = true;
        }
        return (gear, body);
    }

    /// <summary>1.15.6.426: a first apply waits for its cap job only for textures never decided before (persisted decisions cover
    /// the rest), and not when the cap queue is already deep (the wait would time out anyway and hold an apply slot).</summary>
    public static bool ShouldHoldFirst(bool capActive, bool exempt, bool updatesModdedPaths, int unseenTextures, int queueDepth)
        => capActive && !exempt && updatesModdedPaths && unseenTextures > 0 && queueDepth < MaxQueueForHold;

    /// <summary>1.15.6.442: map a cap decision to its reporting bucket (exact attribution for tiers, clamp, and eye max).</summary>
    public static CapBucket BucketFor(int cap, bool eye, bool clamp)
    {
        if (cap <= 0) return CapBucket.None;
        if (clamp) return CapBucket.Clamp;
        if (eye) return CapBucket.Eye;
        return cap switch
        {
            256 => CapBucket.Tier256,
            512 => CapBucket.Tier512,
            1024 => CapBucket.Tier1024,
            2048 => CapBucket.Tier2048,
            _ => CapBucket.Clamp,
        };
    }

    /// <summary>The settings that change a decision; persisted decisions made under another signature are ignored.</summary>
    public static string ConfigSignature(bool enabled, bool clampOn, int clampPx, int eyePx, int scope, IEnumerable<TextureCapTiers.Tier> tiers)
    {
        var t = string.Join(",", tiers.Select(x => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{x.Px}:{(x.Enabled ? 1 : 0)}:{x.MaxModelCm:0.###}")));
        return $"v1|{(enabled ? 1 : 0)}|{(clampOn ? 1 : 0)}|{TextureCapTiers.NormalizeClampPx(clampPx)}|{eyePx}|{NormalizeScope(scope)}|{t}";
    }
}

/// <summary>1.15.6.426: one persisted decision (per pair and texture hash). 1.15.6.442: optional Bucket (derived when absent in older files).</summary>
public readonly record struct StoredDecision(int Cap, bool Eye, bool Clamp, TexturePart Part, CapBucket Bucket = CapBucket.None)
{
    public CapBucket EffectiveBucket => Bucket != CapBucket.None ? Bucket : TextureCapRules.BucketFor(Cap, Eye, Clamp);
}

/// <summary>
/// 1.15.6.426: cap decisions kept across sessions, so a returning pair is applied with its smaller copies on the first apply
/// (no wait). Keyed by pair UID and texture hash, valid only for the settings signature it was made under. Also the hashes each
/// pair's last job saw (textures without a decision), so "unseen" means really new. Pure (JSON in/out); the service does the file IO.
/// </summary>
public sealed class CapDecisionStore
{
    private readonly object _lock = new();
    private string _signature = string.Empty;
    private Dictionary<string, Dictionary<string, StoredDecision>> _decisions = new(StringComparer.Ordinal);
    private int _total; // decisions over all pairs
    public bool Dirty { get; private set; }

    /// <summary>Most pairs kept; past this the store starts over (decisions are just made again).</summary>
    public const int MaxPairs = 2000;

    /// <summary>1.15.6.427 (426 audit L-2): most decisions kept in total, and per pair; past the total the store starts over.</summary>
    public const int MaxEntries = 100000;
    public const int MaxPerPair = 4000;

    public int PairCount { get { lock (_lock) return _decisions.Count; } }
    public int EntryCount { get { lock (_lock) return _total; } }

    /// <summary>Drop everything made under another settings signature.</summary>
    public void UseSignature(string signature)
    {
        lock (_lock)
        {
            if (string.Equals(_signature, signature, StringComparison.Ordinal)) return;
            _signature = signature;
            if (_decisions.Count > 0) Dirty = true;
            _decisions.Clear();
            _total = 0;
        }
    }

    /// <summary>Remember this pair's decisions (every texture it was classified for, including cap 0). 1.15.6.427: a texture without a
    /// stored decision counts as new; there is no separate "seen" set any more.</summary>
    public void Put(string uid, IReadOnlyDictionary<string, StoredDecision> decisions)
    {
        lock (_lock)
        {
            var copy = new Dictionary<string, StoredDecision>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in decisions)
            {
                if (copy.Count >= MaxPerPair) break;
                copy[kv.Key] = kv.Value;
            }
            if (_decisions.TryGetValue(uid, out var old)) _total -= old.Count;
            else if (_decisions.Count >= MaxPairs) { _decisions.Clear(); _total = 0; }
            if (_total + copy.Count > MaxEntries) { _decisions.Clear(); _total = 0; }
            _decisions[uid] = copy;
            _total += copy.Count;
            Dirty = true;
        }
    }

    /// <summary>The stored decisions of this pair for these hashes, and how many of the hashes have no stored decision.</summary>
    public (Dictionary<string, StoredDecision> Decisions, int Unseen) Get(string uid, IEnumerable<string> textureHashes)
    {
        var result = new Dictionary<string, StoredDecision>(StringComparer.OrdinalIgnoreCase);
        var unseen = 0;
        lock (_lock)
        {
            _decisions.TryGetValue(uid, out var d);
            foreach (var h in textureHashes)
            {
                if (d != null && d.TryGetValue(h, out var dec)) result[h] = dec;
                else unseen++;
            }
        }
        return (result, unseen);
    }

    public void Clear()
    {
        lock (_lock) { _decisions.Clear(); _total = 0; Dirty = true; }
    }

    private sealed record Dto(string Signature, Dictionary<string, Dictionary<string, int[]>> Decisions);

    /// <summary>1.15.6.427 (426 audit L-2): the lock only covers copying a snapshot; the serialization runs outside it.</summary>
    public string ToJson()
    {
        string signature;
        Dictionary<string, Dictionary<string, int[]>> snapshot;
        lock (_lock)
        {
            Dirty = false;
            signature = _signature;
            snapshot = new Dictionary<string, Dictionary<string, int[]>>(_decisions.Count, StringComparer.Ordinal);
            foreach (var (uid, map) in _decisions)
            {
                var m = new Dictionary<string, int[]>(map.Count, StringComparer.Ordinal);
                foreach (var (hash, d) in map) m[hash] = [d.Cap, d.Eye ? 1 : 0, d.Clamp ? 1 : 0, (int)d.Part, (int)d.EffectiveBucket];
                snapshot[uid] = m;
            }
        }
        try
        {
            return JsonSerializer.Serialize(new Dto(signature, snapshot));
        }
        catch
        {
            lock (_lock) Dirty = true;
            throw;
        }
    }

    /// <summary>Load; a broken file loads as empty (decisions are made again). An old "Seen" list is ignored.</summary>
    public static CapDecisionStore FromJson(string? json)
    {
        var store = new CapDecisionStore();
        if (string.IsNullOrWhiteSpace(json)) return store;
        try
        {
            var dto = JsonSerializer.Deserialize<Dto>(json);
            if (dto == null) return store;
            store._signature = dto.Signature ?? string.Empty;
            foreach (var (uid, map) in dto.Decisions ?? [])
            {
                if (store._decisions.Count >= MaxPairs || store._total >= MaxEntries) break;
                var d = new Dictionary<string, StoredDecision>(StringComparer.OrdinalIgnoreCase);
                foreach (var (hash, v) in map ?? [])
                {
                    if (d.Count >= MaxPerPair || store._total + d.Count >= MaxEntries) break;
                    if (v == null || v.Length < 4 || v[0] < 0 || v[0] > 8192 || v[3] < 0 || v[3] > 2) continue;
                    // 1.15.6.442: backward-compatible with 4-element entries from older decisions.json files.
                    var bucket = v.Length >= 5 && v[4] >= 0 && v[4] <= (int)CapBucket.Eye
                        ? (CapBucket)v[4]
                        : TextureCapRules.BucketFor(v[0], v[1] == 1, v[2] == 1);
                    d[hash] = new StoredDecision(v[0], v[1] == 1, v[2] == 1, (TexturePart)v[3], bucket);
                }
                store._decisions[uid] = d;
                store._total += d.Count;
            }
        }
        catch (Exception)
        {
            return new CapDecisionStore();
        }
        return store;
    }
}

/// <summary>
/// 1.15.6.426: running VRAM savings. Each smaller copy that goes into use counts once per session (its full size minus its
/// copy size), split gear (gear + weapons) and body; the totals add up across sessions. Pure (JSON in/out).
/// </summary>
public sealed class SavingsLedger
{
    private readonly object _lock = new();
    private readonly HashSet<string> _countedThisSession = new(StringComparer.OrdinalIgnoreCase);
    public long SessionGear { get; private set; }
    public long SessionBody { get; private set; }
    public long TotalGear { get; private set; }
    public long TotalBody { get; private set; }
    public int SessionTextures { get { lock (_lock) return _countedThisSession.Count; } }
    public bool Dirty { get; private set; }

    /// <summary>Count one copy in use. Returns the bytes added (0 when it was already counted this session or saves nothing).</summary>
    public long Add(string copyKey, TexturePart part, long originalBytes, long copyBytes)
    {
        var saved = originalBytes - copyBytes;
        if (saved <= 0 || string.IsNullOrEmpty(copyKey)) return 0;
        lock (_lock)
        {
            if (!_countedThisSession.Add(copyKey)) return 0;
            if (part == TexturePart.Body) { SessionBody += saved; TotalBody += saved; }
            else { SessionGear += saved; TotalGear += saved; }
            Dirty = true;
            return saved;
        }
    }

    public void ResetTotals()
    {
        lock (_lock) { TotalGear = SessionGear; TotalBody = SessionBody; Dirty = true; }
    }

    private sealed record Dto(long TotalGear, long TotalBody);

    public string ToJson()
    {
        lock (_lock)
        {
            Dirty = false;
            return JsonSerializer.Serialize(new Dto(TotalGear, TotalBody));
        }
    }

    /// <summary>Load the totals of earlier sessions; a broken or negative value loads as 0.</summary>
    public static SavingsLedger FromJson(string? json)
    {
        var ledger = new SavingsLedger();
        if (string.IsNullOrWhiteSpace(json)) return ledger;
        try
        {
            var dto = JsonSerializer.Deserialize<Dto>(json);
            if (dto != null)
            {
                ledger.TotalGear = Math.Max(0, dto.TotalGear);
                ledger.TotalBody = Math.Max(0, dto.TotalBody);
            }
        }
        catch (Exception)
        {
            // starts at 0
        }
        return ledger;
    }
}
