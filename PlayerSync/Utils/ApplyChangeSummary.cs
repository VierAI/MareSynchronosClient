using System.Security.Cryptography;
using System.Text;

namespace MareSynchronos.Utils;

/// <summary>
/// 1.15.6.413: helpers for the internal apply diagnostics (path-safe summaries, short hashes).
/// No diagnostic tag lives in this file, so a public build can include it.
/// </summary>
internal static class ApplyChangeSummary
{
    public const int MaxPathChars = 80;
    public const int MaxExtensions = 8;

    /// <summary>True for a game path (forward slashes, not a drive or Unix absolute path).</summary>
    public static bool IsSafeGamePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var p = path.Trim();
        if (p.IndexOf((char)92) >= 0) return false;
        if (p.StartsWith('/') || p.StartsWith("//", StringComparison.Ordinal)) return false;
        if (p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':') return false;
        return true;
    }

    /// <summary>A short game path for a log line, or "-" when the path is missing or looks local.</summary>
    public static string TruncateGamePath(string? path)
    {
        if (!IsSafeGamePath(path)) return "-";
        var p = path!.Trim();
        if (p.Length <= MaxPathChars) return p;
        return "…" + p[^(MaxPathChars - 1)..];
    }

    /// <summary>Lower-case extension without the dot, or "none".</summary>
    public static string ExtensionKey(string path)
    {
        var name = path;
        var slash = name.LastIndexOf('/');
        if (slash >= 0) name = name[(slash + 1)..];
        var dot = name.LastIndexOf('.');
        if (dot < 0 || dot == name.Length - 1) return "none";
        var ext = name[(dot + 1)..].ToLowerInvariant();
        return ext.Length > 8 ? ext[..8] : ext;
    }

    /// <summary>Changed game paths as "scd:12:chara/.../foo.scd,tex:1:chara/.../bar.tex", or "-".</summary>
    public static string FormatExtCounts(IEnumerable<string> gamePaths)
    {
        var groups = new Dictionary<string, (int n, string example)>(StringComparer.Ordinal);
        foreach (var raw in gamePaths)
        {
            if (!IsSafeGamePath(raw)) continue;
            var ext = ExtensionKey(raw);
            if (!groups.TryGetValue(ext, out var g))
                groups[ext] = (1, TruncateGamePath(raw));
            else
                groups[ext] = (g.n + 1, g.example);
        }

        if (groups.Count == 0) return "-";
        return string.Join(',', groups.OrderBy(g => g.Key, StringComparer.Ordinal).Take(MaxExtensions)
            .Select(g => $"{g.Key}:{g.Value.n}:{g.Value.example}"));
    }

    /// <summary>First 8 hex characters of SHA-256, or "0" for an empty string.</summary>
    public static string ShortHash(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "0";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes, 0, 4);
    }

    public static string DiffWord(bool? differed) => differed is null ? "n/a" : differed.Value ? "diff" : "same";
}
