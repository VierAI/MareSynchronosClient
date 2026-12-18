using MareSynchronos.MareConfiguration;
using System.Collections.Concurrent;

namespace MareSynchronos.Services.TextureCap;

/// <summary>
/// Fork (texture size cap): shrunk texture copies live in &lt;cache&gt;/downscaled/&lt;HASH&gt;_&lt;cap&gt;.tex. The key is the hash of
/// the file actually applied (after any compressed-alternate swap). Originals in the cache are never touched; the main
/// cache scanners only look at the top level of the cache folder, so this subfolder is invisible to them.
/// </summary>
public sealed class DownscaledTextureCache
{
    public const string FolderName = "downscaled";

    private readonly MareConfigService _config;
    private readonly ConcurrentDictionary<string, long> _sizes = new(StringComparer.OrdinalIgnoreCase); // "HASH_cap" -> bytes, -1 = missing
    private readonly ConcurrentDictionary<string, string> _failed = new(StringComparer.OrdinalIgnoreCase); // "HASH_cap" -> reason

    public DownscaledTextureCache(MareConfigService config) => _config = config;

    public string Folder => Path.Combine(_config.Current.CacheFolder, FolderName);

    /// <summary>
    /// 1.15.6.419: eye-capped copies use HASH_eyeN so they cannot collide with a tier copy at the same px.
    /// 1.15.6.421: copies the clamp decided below 4k use HASH_clampN (1024/2048), so they never share a file with a tier copy;
    /// a 4k clamp keeps HASH_4096 (no tier is 4096), so copies made by 416-420 are reused.
    /// </summary>
    public static string Key(string hash, int cap, bool eye = false, bool clamp = false)
        => eye ? $"{hash.ToUpperInvariant()}_eye{cap}"
            : clamp && cap != TextureCapTiers.Clamp4KPx ? $"{hash.ToUpperInvariant()}_clamp{cap}"
            : $"{hash.ToUpperInvariant()}_{cap}";

    public string PathFor(string hash, int cap, bool eye = false, bool clamp = false) => Path.Combine(Folder, Key(hash, cap, eye, clamp) + ".tex");

    /// <summary>Path and size of an existing shrunk copy, if there is one.</summary>
    public bool TryGet(string hash, int cap, out string path, out long size, bool eye = false, bool clamp = false)
    {
        path = PathFor(hash, cap, eye, clamp);
        var key = Key(hash, cap, eye, clamp);
        if (!_sizes.TryGetValue(key, out size))
        {
            try
            {
                var fi = new FileInfo(path);
                size = fi.Exists ? fi.Length : -1;
            }
            catch
            {
                size = -1;
            }
            // Only remember hits; a miss may become a hit once the worker finishes.
            if (size > 0) _sizes[key] = size;
        }
        return size > 0;
    }

    public void Record(string hash, int cap, long size, bool eye = false, bool clamp = false) => _sizes[Key(hash, cap, eye, clamp)] = size;

    public void MarkFailed(string hash, int cap, string reason, bool eye = false, bool clamp = false) => _failed[Key(hash, cap, eye, clamp)] = reason;

    public bool HasFailed(string hash, int cap, bool eye = false, bool clamp = false) => _failed.ContainsKey(Key(hash, cap, eye, clamp));

    /// <summary>1.15.6.421 (419 audit L-3): the downscaled folder is limited to this size; the oldest copies go first.</summary>
    public const long MaxFolderBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>1.15.6.421 (419 audit L-3): copies not written for this long are deleted at startup (made again when needed).</summary>
    public static readonly TimeSpan MaxCopyAge = TimeSpan.FromDays(30);

    /// <summary>
    /// 1.15.6.421 (419 audit L-3): run once at startup, before any pair is applied, so no copy in use is removed. Deletes old
    /// leftover temp files, copies older than <see cref="MaxCopyAge"/>, then the oldest copies until the folder is under
    /// <see cref="MaxFolderBytes"/>. Returns how many files were deleted.
    /// </summary>
    public int EvictAtStartup(DateTime nowUtc)
    {
        try
        {
            if (!Directory.Exists(Folder)) return 0;
            var files = new DirectoryInfo(Folder).GetFiles()
                .Where(f => f.Name.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) || f.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                .Select(f => (f.FullName, f.Length, f.LastWriteTimeUtc)).ToList();
            var removed = 0;
            foreach (var path in TextureCapTiers.PickEvictions(files, nowUtc, MaxFolderBytes, MaxCopyAge))
            {
                try { File.Delete(path); removed++; } catch { /* in use; next start */ }
            }
            _sizes.Clear();
            if (removed > 0) MareSynchronos.PlayerData.Pairs.FilesDirtyTracker.BumpGlobal(); // 1.15.6.427 (426 audit M-1)
            return removed;
        }
        catch
        {
            return 0;
        }
    }

    public int FailedCount => _failed.Count;

    public (int Files, long Bytes) DiskUsage()
    {
        try
        {
            if (!Directory.Exists(Folder)) return (0, 0);
            var files = new DirectoryInfo(Folder).GetFiles("*.tex");
            return (files.Length, files.Sum(f => f.Length));
        }
        catch
        {
            return (0, 0);
        }
    }

    /// <summary>Deletes all shrunk copies (originals are untouched). Pairs pick up full-size textures on their next apply.</summary>
    public void Clear()
    {
        _sizes.Clear();
        _failed.Clear();
        try
        {
            if (Directory.Exists(Folder))
                foreach (var f in Directory.EnumerateFiles(Folder))
                {
                    // 1.15.6.426: only the copies; the decision store and the savings totals (.json) stay
                    if (!f.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                    try { File.Delete(f); } catch { /* in use; next clear */ }
                }
            MareSynchronos.PlayerData.Pairs.FilesDirtyTracker.BumpGlobal(); // 1.15.6.427 (426 audit M-1)
        }
        catch
        {
            // ignore
        }
    }
}
