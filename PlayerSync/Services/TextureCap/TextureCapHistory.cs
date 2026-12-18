using System.Text.Json;

namespace MareSynchronos.Services.TextureCap;

/// <summary>1.15.6.442: a settings-change vertical marker on the savings-over-time graph.</summary>
public readonly record struct SettingsChangeMarker(long TimestampUnixSec, string Label);

/// <summary>
/// 1.15.6.442: preallocated ring buffer holding the last 2 hours (720 samples at 10 s intervals) of live
/// texture-cap savings, % of total VRAM, optional adapter VRAM usage, and settings-change markers.
/// Hot-path sampling performs zero heap allocations. Thread-safe via a single internal lock.
/// </summary>
public sealed class TextureCapHistory
{
    public const int SampleIntervalSeconds = 10;
    public static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(SampleIntervalSeconds);
    public const int Capacity = 720; // 2 hours at 10 s intervals
    public const int MaxMarkers = 64;
    public const long WindowSeconds = Capacity * SampleIntervalSeconds; // 7200 s
    private const double BytesPerMiB = 1024.0 * 1024.0;

    private readonly Lock _lock = new();
    private readonly long[] _ts = new long[Capacity];
    private readonly float[] _savedMiB = new float[Capacity];
    private readonly float[] _savedPct = new float[Capacity]; // < 0 when total VRAM is unknown
    private readonly float[] _vramUsedMiB = new float[Capacity]; // < 0 when unavailable
    private readonly float[] _vramBudgetMiB = new float[Capacity]; // < 0 when unavailable
    private readonly int[] _players = new int[Capacity];
    private int _head; // next write slot
    private int _count;

    private readonly SettingsChangeMarker[] _markers = new SettingsChangeMarker[MaxMarkers];
    private int _markerHead;
    private int _markerCount;

    private long _version;

    public int Count { get { lock (_lock) return _count; } }
    public int MarkerCount { get { lock (_lock) return _markerCount; } }
    public long Version => Volatile.Read(ref _version);

    /// <summary>
    /// 1.15.6.442: pure % of total VRAM helper. Returns null when total VRAM is unknown (&lt;= 0) or savedBytes is negative.
    /// </summary>
    public static double? ComputeSavedPercent(long savedBytes, long totalVramBytes)
    {
        if (totalVramBytes <= 0 || savedBytes < 0) return null;
        return Math.Clamp(savedBytes * 100.0 / totalVramBytes, 0.0, 100.0);
    }

    /// <summary>Record one sample into the preallocated ring buffer (zero allocations).</summary>
    public void AddSample(
        long timestampUnixSec,
        long savedBytes,
        long totalVramBytes,
        long vramUsedBytes,
        long vramBudgetBytes,
        int presentPlayers)
    {
        float savedMiB = savedBytes > 0 ? (float)(savedBytes / BytesPerMiB) : 0f;
        var pct = ComputeSavedPercent(Math.Max(0, savedBytes), totalVramBytes);
        float pctVal = pct.HasValue ? (float)pct.Value : -1f;
        float usedMiB = vramUsedBytes > 0 ? (float)(vramUsedBytes / BytesPerMiB) : -1f;
        float budgetMiB = vramBudgetBytes > 0 ? (float)(vramBudgetBytes / BytesPerMiB) : -1f;
        int players = Math.Max(0, presentPlayers);

        lock (_lock)
        {
            _ts[_head] = timestampUnixSec;
            _savedMiB[_head] = savedMiB;
            _savedPct[_head] = pctVal;
            _vramUsedMiB[_head] = usedMiB;
            _vramBudgetMiB[_head] = budgetMiB;
            _players[_head] = players;
            _head = (_head + 1) % Capacity;
            if (_count < Capacity) _count++;
            Interlocked.Increment(ref _version);
        }
    }

    /// <summary>Record a settings-change marker at <paramref name="timestampUnixSec"/>.</summary>
    public void AddMarker(long timestampUnixSec, string label)
    {
        var clean = string.IsNullOrWhiteSpace(label) ? "Settings changed" : label.Trim();
        if (clean.Length > 80) clean = clean[..80];
        lock (_lock)
        {
            _markers[_markerHead] = new SettingsChangeMarker(timestampUnixSec, clean);
            _markerHead = (_markerHead + 1) % MaxMarkers;
            if (_markerCount < MaxMarkers) _markerCount++;
            Interlocked.Increment(ref _version);
        }
    }

    /// <summary>
    /// Copy samples in chronological order (oldest to newest) into caller-owned preallocated buffers.
    /// X values are minutes relative to <paramref name="nowUnixSec"/> (e.g. -120.0 .. 0.0).
    /// Returns the number of samples copied.
    /// </summary>
    public int CopySamples(
        double[] xsMinutesAgo,
        double[] savedMiB,
        double[] savedPct,
        double[] vramUsedMiB,
        int[] players,
        long nowUnixSec,
        out long oldestUnixSec,
        out long newestUnixSec,
        out bool hasPct,
        out bool hasVramUsage)
    {
        oldestUnixSec = 0;
        newestUnixSec = 0;
        hasPct = false;
        hasVramUsage = false;

        lock (_lock)
        {
            int n = Math.Min(_count, Math.Min(xsMinutesAgo.Length, Math.Min(savedMiB.Length, Math.Min(savedPct.Length, Math.Min(vramUsedMiB.Length, players.Length)))));
            if (n <= 0) return 0;

            int start = (_head - _count + Capacity) % Capacity;
            // If caller buffer is smaller than _count, copy the most recent n entries.
            if (n < _count) start = (start + (_count - n)) % Capacity;

            for (int i = 0; i < n; i++)
            {
                int idx = (start + i) % Capacity;
                long ts = _ts[idx];
                if (i == 0) oldestUnixSec = ts;
                if (i == n - 1) newestUnixSec = ts;
                xsMinutesAgo[i] = (ts - nowUnixSec) / 60.0;
                savedMiB[i] = _savedMiB[idx];
                float p = _savedPct[idx];
                if (p >= 0f)
                {
                    hasPct = true;
                    savedPct[i] = p;
                }
                else
                {
                    savedPct[i] = double.NaN;
                }
                float u = _vramUsedMiB[idx];
                if (u >= 0f)
                {
                    hasVramUsage = true;
                    vramUsedMiB[i] = u;
                }
                else
                {
                    vramUsedMiB[i] = double.NaN;
                }
                players[i] = _players[idx];
            }
            return n;
        }
    }

    /// <summary>
    /// Copy settings-change markers within [<paramref name="minUnixSec"/>, <paramref name="nowUnixSec"/> + 10]
    /// in chronological order into caller-owned preallocated buffers.
    /// </summary>
    public int CopyMarkers(double[] markerXsMinutesAgo, string[] markerLabels, long nowUnixSec, long minUnixSec)
    {
        lock (_lock)
        {
            if (_markerCount == 0) return 0;
            int maxOut = Math.Min(markerXsMinutesAgo.Length, markerLabels.Length);
            if (maxOut <= 0) return 0;

            int start = (_markerHead - _markerCount + MaxMarkers) % MaxMarkers;
            int written = 0;
            for (int i = 0; i < _markerCount && written < maxOut; i++)
            {
                var m = _markers[(start + i) % MaxMarkers];
                if (m.TimestampUnixSec < minUnixSec || m.TimestampUnixSec > nowUnixSec + SampleIntervalSeconds) continue;
                markerXsMinutesAgo[written] = (m.TimestampUnixSec - nowUnixSec) / 60.0;
                markerLabels[written] = m.Label;
                written++;
            }
            return written;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _head = 0;
            _count = 0;
            _markerHead = 0;
            _markerCount = 0;
            Interlocked.Increment(ref _version);
        }
    }

    private sealed record SampleDto(long T, float M, float P, float U, float B, int N);
    private sealed record MarkerDto(long T, string L);
    private sealed record HistoryDto(int Version, List<SampleDto> Samples, List<MarkerDto> Markers);

    /// <summary>Serialize current ring buffer to compact JSON (snapshot under lock, serialize outside lock).</summary>
    public string ToJson()
    {
        List<SampleDto> samples;
        List<MarkerDto> markers;
        lock (_lock)
        {
            samples = new List<SampleDto>(_count);
            int start = (_head - _count + Capacity) % Capacity;
            for (int i = 0; i < _count; i++)
            {
                int idx = (start + i) % Capacity;
                samples.Add(new SampleDto(_ts[idx], _savedMiB[idx], _savedPct[idx], _vramUsedMiB[idx], _vramBudgetMiB[idx], _players[idx]));
            }
            markers = new List<MarkerDto>(_markerCount);
            int mStart = (_markerHead - _markerCount + MaxMarkers) % MaxMarkers;
            for (int i = 0; i < _markerCount; i++)
            {
                var m = _markers[(mStart + i) % MaxMarkers];
                markers.Add(new MarkerDto(m.TimestampUnixSec, m.Label));
            }
        }
        return JsonSerializer.Serialize(new HistoryDto(1, samples, markers));
    }

    /// <summary>
    /// Load persisted history, dropping entries older than 2 hours relative to <paramref name="nowUnixSec"/>.
    /// Malformed JSON returns an empty history.
    /// </summary>
    public static TextureCapHistory FromJson(string? json, long nowUnixSec)
    {
        var history = new TextureCapHistory();
        if (string.IsNullOrWhiteSpace(json)) return history;
        try
        {
            var dto = JsonSerializer.Deserialize<HistoryDto>(json);
            if (dto == null) return history;
            long cutoff = nowUnixSec - WindowSeconds;
            if (dto.Samples != null)
            {
                foreach (var s in dto.Samples)
                {
                    if (s == null || s.T < cutoff || s.T > nowUnixSec + 60) continue;
                    if (!float.IsFinite(s.M) || s.M < 0f) continue;
                    float pct = float.IsFinite(s.P) && s.P >= 0f && s.P <= 100f ? s.P : -1f;
                    float used = float.IsFinite(s.U) && s.U >= 0f ? s.U : -1f;
                    float budget = float.IsFinite(s.B) && s.B >= 0f ? s.B : -1f;
                    int players = Math.Max(0, s.N);

                    history._ts[history._head] = s.T;
                    history._savedMiB[history._head] = s.M;
                    history._savedPct[history._head] = pct;
                    history._vramUsedMiB[history._head] = used;
                    history._vramBudgetMiB[history._head] = budget;
                    history._players[history._head] = players;
                    history._head = (history._head + 1) % Capacity;
                    if (history._count < Capacity) history._count++;
                }
            }
            if (dto.Markers != null)
            {
                foreach (var m in dto.Markers)
                {
                    if (m == null || m.T < cutoff || m.T > nowUnixSec + 60) continue;
                    history.AddMarker(m.T, m.L ?? "Settings changed");
                }
            }
            return history;
        }
        catch
        {
            return new TextureCapHistory();
        }
    }
}
