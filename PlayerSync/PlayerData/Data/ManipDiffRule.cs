using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace MareSynchronos.PlayerData.Pairs;

/// <summary>
/// 1.15.6.427 (426 audit M-2): decides whether a manipulation-only diff needs a redraw. Penumbra meta changes for EQP, EQDP and IMC
/// reload through Glamourer's slot re-flag after the temp-mod change (no redraw needed). Changes to RSP (scale), EST (skeleton),
/// GMP, ATCH, SHP and ATR are not covered by that, so they redraw; no other type does. A blob that cannot be decoded redraws (the old behaviour).
/// Reads only; nothing is modified.
/// </summary>
public static class ManipDiffRule
{
    private const int MaxDecompressed = 32 * 1024 * 1024;
    private const string Tail = "<tail>"; // everything after the RSP section of a META0001 blob (GMP and newer types): never quiet

    // 1.15.6.427 (PFAF-27): a meta diff redraws ONLY for these types (and the tail of a META0001 blob, which holds GMP). Everything else
    // (EQP, EQDP, IMC, GlobalEqp, unknown names) never redraws on its own, so a tiny manip-only diff can't full-redraw a looping DJ.
    private static readonly HashSet<string> Loud = new(StringComparer.OrdinalIgnoreCase) { "Rsp", "Est", "Gmp", "Atch", "Shp", "Atr", Tail };

    /// <summary>True when the change from <paramref name="oldManip"/> to <paramref name="newManip"/> needs a redraw.</summary>
    public static bool NeedsRedraw(string? oldManip, string? newManip)
    {
        if (string.Equals(oldManip ?? string.Empty, newManip ?? string.Empty, StringComparison.Ordinal)) return false;
        try
        {
            var a = Decode(oldManip);
            var b = Decode(newManip);
            if (a == null || b == null) return true;
            // two non-empty blobs in different formats can't be compared per type
            if (a.Version.HasValue && b.Version.HasValue && a.Version != b.Version) return true;
            foreach (var key in a.Sets.Keys.Union(b.Sets.Keys, StringComparer.OrdinalIgnoreCase))
            {
                if (!Loud.Contains(key)) continue;
                a.Sets.TryGetValue(key, out var sa);
                b.Sets.TryGetValue(key, out var sb);
                var left = sa ?? [];
                var right = sb ?? [];
                if (!left.SetEquals(right)) return true;
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    private sealed class Decoded
    {
        public int? Version;
        public readonly Dictionary<string, HashSet<string>> Sets = new(StringComparer.OrdinalIgnoreCase);
    }

    private static Decoded? Decode(string? manip)
    {
        var d = new Decoded();
        if (string.IsNullOrWhiteSpace(manip)) return d;
        var bytes = Inflate(Convert.FromBase64String(manip));
        if (bytes.Length == 0) return null;
        if (bytes[0] == (byte)'[') // version-less JSON
        {
            d.Version = 0;
            ReadJson(bytes, 0, d);
            return d;
        }
        d.Version = bytes[0];
        switch (bytes[0])
        {
            case 0:
                ReadJson(bytes, 1, d);
                return d;
            case 1:
                ReadV1(bytes, d);
                return d;
            default:
                return null;
        }
    }

    private static byte[] Inflate(byte[] compressed)
    {
        using var input = new MemoryStream(compressed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
        {
            output.Write(buffer, 0, read);
            if (output.Length > MaxDecompressed) throw new InvalidDataException("Meta blob too large.");
        }
        return output.ToArray();
    }

    private static void ReadJson(byte[] bytes, int start, Decoded d)
    {
        using var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(bytes, start, bytes.Length - start));
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Meta JSON is not an array.");
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var type = item.GetProperty("Type").GetString();
            if (string.IsNullOrEmpty(type)) throw new InvalidDataException("Meta entry without a type.");
            var raw = item.TryGetProperty("Manipulation", out var m) ? m.GetRawText() : string.Empty;
            Add(d, type, raw);
        }
    }

    // Sections in order: IMC (8+6), EQP (4+8), EQDP (6+2), EST (6+2), RSP (2+4), then the rest.
    private static readonly (string Name, int Size)[] V1Sections = [("Imc", 14), ("Eqp", 12), ("Eqdp", 8), ("Est", 8), ("Rsp", 6)];

    private static void ReadV1(byte[] data, Decoded d)
    {
        if (data.Length < 9 || !Encoding.ASCII.GetString(data, 1, 8).Equals("META0001", StringComparison.Ordinal))
            throw new InvalidDataException("META0001 header not found.");
        var offset = 9;
        foreach (var (name, size) in V1Sections)
        {
            if (offset > data.Length - 4) throw new InvalidDataException("Meta section header out of range.");
            var count = BitConverter.ToInt32(data, offset);
            offset += 4;
            if (count < 0 || (long)count * size > data.Length - offset) throw new InvalidDataException("Meta section out of range.");
            for (var i = 0; i < count; i++)
            {
                Add(d, name, Convert.ToHexString(data, offset, size));
                offset += size;
            }
        }
        if (offset < data.Length) Add(d, Tail, Convert.ToHexString(data, offset, data.Length - offset));
    }

    private static void Add(Decoded d, string type, string value)
    {
        if (!d.Sets.TryGetValue(type, out var set)) d.Sets[type] = set = new HashSet<string>(StringComparer.Ordinal);
        set.Add(value);
    }
}

/// <summary>
/// 1.15.6.427 (426 audit M-1): which cached files a light reapply may rely on. A light reapply sends no mods and so never refetches a
/// missing file; it is only allowed when nothing marks the files as possibly gone. Per pair: a counter bumped on a cache eviction,
/// and a process-wide epoch bumped on a texture cap ClearAll or a cache cleanup. The pair records both when a full apply sets its files.
/// </summary>
public sealed class FilesDirtyTracker
{
    private static long _globalEpoch;
    private long _local;
    private long _appliedLocal = -1;
    private long _appliedGlobal = -1;

    public readonly record struct Snapshot(long Local, long Global);

    /// <summary>Process-wide: some cached files may be gone (cache cleanup, texture cap ClearAll).</summary>
    public static void BumpGlobal() => Interlocked.Increment(ref _globalEpoch);

    /// <summary>This pair's files may be gone (a cached file of the pair was evicted).</summary>
    public void MarkDirty() => Interlocked.Increment(ref _local);

    /// <summary>Taken before the apply starts, so a bump during the apply is not lost.</summary>
    public Snapshot Take() => new(Interlocked.Read(ref _local), Interlocked.Read(ref _globalEpoch));

    /// <summary>The apply set the pair's files mod from <paramref name="taken"/>: later bumps stay dirty.</summary>
    public void MarkApplied(Snapshot taken)
    {
        Interlocked.Exchange(ref _appliedLocal, taken.Local);
        Interlocked.Exchange(ref _appliedGlobal, taken.Global);
    }

    /// <summary>True when nothing was bumped since the last recorded apply (never applied counts as dirty).</summary>
    public bool IsDirty => Interlocked.Read(ref _local) != Interlocked.Read(ref _appliedLocal)
                           || Interlocked.Read(ref _globalEpoch) != Interlocked.Read(ref _appliedGlobal);
}
