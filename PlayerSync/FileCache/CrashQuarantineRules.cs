using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace PlayerSync.FileCache;

/// <summary>
/// 1.15.6.415 (VierAI): rules for the crash quarantine. Kept free of game and plugin types so the tests can run them.
/// - One crash with a file in flight only marks it as a suspect (it is still used). A second crash with the same file in flight
///   blocks it for 7 days. Before 415 every model of a pair that was loading at a crash was blocked after one crash, even when
///   another plugin crashed the game.
/// - A crash whose stack points at another plugin's code skips the quarantine for that crash.
/// - Pre-415 single-crash blocks are turned back into suspects on start (they were never a second crash).
/// </summary>
internal static class CrashQuarantineRule
{
    internal const string SuspectReasonPrefix = "crash suspect";
    internal const string BodyModelMarkerPrefix = "~";
    /// <summary>The reason pre-415 builds wrote for a single-crash block (the migration looks for exactly this text).</summary>
    internal const string LegacySingleCrashReason = "crash quarantine: the game closed while this file was being applied";
    internal const string LegacyBodySecondCrashReason = LegacySingleCrashReason + " (body model, second crash)";
    internal const string SecondCrashReason = "crash quarantine: the game closed twice while this file was being applied";
    internal const string SuspectReason = SuspectReasonPrefix + ": was loading when the game closed once; blocked if it happens again";
    internal const string MigratedSuspectReason = SuspectReasonPrefix + ": blocked after a single crash by an older build; now only a suspect";

    internal enum Action
    {
        /// <summary>First crash with this file in flight: remember it, keep using it.</summary>
        Suspect,
        /// <summary>Second crash with this file in flight (it was already a suspect): block it.</summary>
        Block,
        /// <summary>Already blocked for another reason (failed validation, or an earlier second crash): leave it alone.</summary>
        AlreadyBlocked,
    }

    public static bool IsSuspect(string? reason) => reason != null && reason.StartsWith(SuspectReasonPrefix, StringComparison.Ordinal);

    /// <summary>What a crash with this file in flight does, given its current row reason (null = no row).</summary>
    public static Action Decide(string? existingReason)
    {
        if (existingReason == null) return Action.Suspect;
        return IsSuspect(existingReason) ? Action.Block : Action.AlreadyBlocked;
    }

    public static string ReasonFor(Action action) => action == Action.Block ? SecondCrashReason : SuspectReason;

    /// <summary>Strips the pre-415 "~" body-model marker; every model is handled the same way now.</summary>
    public static string NormalizeMarkerHash(string raw)
    {
        var hash = raw.StartsWith(BodyModelMarkerPrefix, StringComparison.Ordinal) ? raw[BodyModelMarkerPrefix.Length..] : raw;
        return hash.Trim().ToUpperInvariant();
    }

    /// <summary>A pre-415 block from a single crash, to be turned back into a suspect.</summary>
    public static bool IsLegacySingleCrashBlock(string? reason) => string.Equals(reason, LegacySingleCrashReason, StringComparison.Ordinal);
}

/// <summary>1.15.6.415: who the Dalamud crash log blames.</summary>
internal readonly record struct CrashBlameResult(bool Foreign, string Culprit, string Reason);

internal static class CrashBlame
{
    // Runtime, Dalamud and game-binding frames say nothing about which plugin crashed.
    private static readonly string[] NeutralPrefixes =
    [
        "System.", "Microsoft.", "Dalamud.", "FFXIVClientStructs.", "ILStubClass", "Interop.", "Internal.", "<", "Windows.",
        "Reloaded.", "Iced.", "SharpDX.", "TerraFX.", "ImGuiNET.", "Hexa.", "Serilog.", "Newtonsoft.", "JetBrains.",
    ];

    // PSync itself, and Penumbra's model/resource loading (the path a bad model file crashes through).
    private static readonly string[] OwnOrModelPrefixes =
    [
        "MareSynchronos.", "MareSempiterne.", "PlayerSync.", "Penumbra.",
    ];

    // 1.15.6.417 (415 audit I-2): exactly three leading spaces. 1.15.6.419: real Dalamud logs put these in Additional Information, not under a "Stack:" header.
    private static readonly Regex ManagedAt = new(@"^   at\s+(?<f>[^\s(]+)", RegexOptions.CultureInvariant);
    private static readonly Regex CallStackFrame = new(@"^\s*\[\d+\]\s+(?<f>[^\s(]+)", RegexOptions.CultureInvariant);
    // 1.15.6.419 (417 audit L-1): allow an optional argument list, and require a dot so a native symbol like (RaiseException) is not a managed frame.
    // 1.15.6.421 (419 audit L-2): also allow compiler-generated names (lambdas, async state machines, nested and generic types):
    // < > + ` [ ] as in MareSynchronos.X+<>c.<Tick>b__3_0 or MareSynchronos.X.<Run>d__5.MoveNext.
    private static readonly Regex CallStackManaged = new(@"^\s*\[\d+\]\s+.*\((?<m>[A-Za-z_<][A-Za-z0-9_.<>+`\[\]]*\.[A-Za-z0-9_.<>+`\[\]]*)(\(.*\))?\)\s*$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Reads the managed frames of a crash log ("Stack:" lines, else the "Call Stack" block). Only the crashing thread is
    /// used (the log is cut at "All threads follow"). The crash is "foreign" only when there are managed frames, none of
    /// them is PSync or Penumbra, and the topmost non-runtime frame belongs to another plugin. A native-only crash, an
    /// unreadable log, or any PSync/Penumbra frame on the crashing thread keeps the quarantine (as suspects).
    /// </summary>
    public static CrashBlameResult Classify(string? crashLog)
    {
        if (string.IsNullOrWhiteSpace(crashLog)) return new CrashBlameResult(false, string.Empty, "no crash log");
        var text = crashLog.Replace("\r", string.Empty, StringComparison.Ordinal);
        // 1.15.6.417 (415 audit M-1): other threads' frames must not decide blame (a native model crash plus an idle plugin thread was treated as foreign).
        var allThreads = text.IndexOf("All threads follow", StringComparison.OrdinalIgnoreCase);
        if (allThreads >= 0) text = text[..allThreads];
        var lines = text.Split('\n');
        var frames = CollectManagedAt(lines, additionalInformation: true);
        // Invented/event-log "Stack:" section, kept for older fixtures; real Dalamud logs have no such header (417 audit L-2).
        if (frames.Count == 0) frames = CollectManagedAt(lines, additionalInformation: false);
        if (frames.Count == 0)
        {
            var inCall = false;
            foreach (var line in lines)
            {
                if (line.TrimStart().StartsWith("Call Stack", StringComparison.Ordinal)) { inCall = true; continue; }
                if (inCall && line.Trim() == "}") break; // first Call Stack block only (the crashing thread)
                if (!inCall) continue;
                var managed = CallStackManaged.Match(line);
                if (managed.Success)
                {
                    frames.Add(managed.Groups["m"].Value);
                    continue;
                }
                var m = CallStackFrame.Match(line);
                if (!m.Success) continue;
                var f = m.Groups["f"].Value;
                // native frames look like "module.dll+1234" or a bare address
                if (f.Contains('+', StringComparison.Ordinal) || !f.Contains('.', StringComparison.Ordinal) || f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    || f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                frames.Add(f);
            }
        }

        if (frames.Count == 0) return new CrashBlameResult(false, string.Empty, "no managed frames (native crash)");
        if (frames.Any(IsOwnOrModel)) return new CrashBlameResult(false, string.Empty, "PSync or Penumbra frame in the stack");
        var top = frames.FirstOrDefault(f => !IsNeutral(f));
        if (top == null) return new CrashBlameResult(false, string.Empty, "only runtime frames");
        var culprit = top.Split('.')[0];
        return new CrashBlameResult(true, culprit, "crash in another plugin (" + culprit + ")");
    }

    /// <summary>
    /// 1.15.6.419 (417 audit L-2): real Dalamud CLR crashes put <c>   at Type.Method()</c> lines in the Additional Information
    /// block (the exception ToString), with no "Stack:" header. When <paramref name="additionalInformation"/> is true, that
    /// block is read until "Call Stack". Otherwise only the "Stack:" ... } section is read (exactly three leading spaces).
    /// </summary>
    private static List<string> CollectManagedAt(string[] lines, bool additionalInformation)
    {
        var frames = new List<string>();
        var inSection = false;
        foreach (var line in lines)
        {
            var trim = line.Trim();
            if (additionalInformation)
            {
                if (trim.StartsWith("Additional Information", StringComparison.Ordinal)) { inSection = true; continue; }
                if (inSection && trim.StartsWith("Call Stack", StringComparison.Ordinal)) break;
            }
            else
            {
                if (trim == "Stack:") { inSection = true; continue; }
                if (inSection && trim == "}") break;
            }
            if (!inSection) continue;
            var m = ManagedAt.Match(line);
            if (m.Success) frames.Add(m.Groups["f"].Value);
        }
        return frames;
    }

    private static bool IsNeutral(string frame) => NeutralPrefixes.Any(p => frame.StartsWith(p, StringComparison.Ordinal));
    private static bool IsOwnOrModel(string frame) => OwnOrModelPrefixes.Any(p => frame.StartsWith(p, StringComparison.Ordinal));

    /// <summary>
    /// The crash log that belongs to the apply markers: the earliest dalamud_appcrash_*.log written at or after the newest marker
    /// (with 10 s of slack) and not in the future. Null when there is none (the game was closed another way).
    /// </summary>
    public static string? PickCrashLog(IEnumerable<(string Path, DateTime WriteUtc)> logs, DateTime newestMarkerUtc, DateTime nowUtc)
    {
        var from = newestMarkerUtc - TimeSpan.FromSeconds(10);
        static string Name(string p) => p[(p.LastIndexOfAny(['\\', '/']) + 1)..];
        return logs.Where(l => Name(l.Path).StartsWith("dalamud_appcrash_", StringComparison.OrdinalIgnoreCase)
                               && l.Path.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
                               && l.WriteUtc >= from && l.WriteUtc <= nowUtc + TimeSpan.FromMinutes(1))
                   .OrderBy(l => l.WriteUtc)
                   .Select(l => l.Path)
                   .FirstOrDefault();
    }
}

/// <summary>1.15.6.415: one "files skipped as blocked" notice per pair per interval.</summary>
internal sealed class BlockedNoticeLimiter
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(30);
    public static readonly BlockedNoticeLimiter Shared = new(DefaultInterval);

    private readonly TimeSpan _interval;
    private readonly Dictionary<string, DateTime> _last = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    public BlockedNoticeLimiter(TimeSpan interval) => _interval = interval;

    public bool ShouldNotify(string pairUid, int skippedCount, DateTime nowUtc)
    {
        if (skippedCount <= 0 || string.IsNullOrEmpty(pairUid)) return false;
        lock (_lock)
        {
            if (_last.TryGetValue(pairUid, out var last) && nowUtc - last < _interval) return false;
            if (_last.Count > 2000) _last.Clear();
            _last[pairUid] = nowUtc;
            return true;
        }
    }

    /// <summary>After an unblock the next skip (if any) is reported again.</summary>
    public void Reset()
    {
        lock (_lock) _last.Clear();
    }

    public static string Text(string who, int count)
        => $"{who}: {count} blocked file(s) were skipped, so parts of them may be missing. See Settings > VierAI > Pairs & Files > Blocked files.";
}

/// <summary>
/// 1.15.6.415: a counter bumped whenever blocked files are unblocked, cleared, expire or are turned back into suspects. The
/// auto-fix of every pair resets its "not trying again for this data" state when it sees a new value.
/// </summary>
internal static class BlockedListGeneration
{
    private static long s_value;

    public static long Current => Interlocked.Read(ref s_value);

    public static long Bump() => Interlocked.Increment(ref s_value);

    /// <summary>True (and updates <paramref name="seen"/>) when the blocked list shrank since the pair last looked.</summary>
    public static bool TakeChanged(ref long seen)
    {
        var now = Current;
        if (now == Interlocked.Read(ref seen)) return false;
        Interlocked.Exchange(ref seen, now);
        return true;
    }
}
