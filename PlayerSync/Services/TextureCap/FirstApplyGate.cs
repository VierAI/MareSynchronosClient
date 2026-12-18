using System.Collections.Concurrent;

namespace MareSynchronos.Services.TextureCap;

/// <summary>
/// 1.15.6.425: holds a pair's first apply until its texture cap job has decided (and made the smaller copies), for at most
/// <see cref="Wait"/>. Before, the first apply used full-size textures and the finished job sent a forced reapply a few seconds
/// later; that second apply redrew the player and restarted their sounds (a DJ's track started, then started again).
/// With the hold there is one apply, already using the smaller copies, and the job sends no reapply for it.
/// Pure (no game or service types) so it is tested.
/// </summary>
public sealed class FirstApplyGate
{
    /// <summary>How long a first apply waits for the cap job. Past this the apply goes ahead full size and the job reapplies (as before).</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _waiters = new(StringComparer.Ordinal);

    /// <summary>Hold only a pair's apply that changes its files, while the cap is on for it, it has textures and no decisions yet.</summary>
    public static bool ShouldHold(bool capActive, bool exempt, bool hasDecisions, bool hasTextures, bool updatesModdedPaths)
        => capActive && !exempt && !hasDecisions && hasTextures && updatesModdedPaths;

    /// <summary>The waiter for this pair (an apply already waiting shares it).</summary>
    public TaskCompletionSource<bool> Register(string uid)
        => _waiters.GetOrAdd(uid, _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));

    /// <summary>The cap job for this pair finished (its decisions are published). True when an apply was waiting for it: that apply
    /// uses the new caps, so the job must not send its own reapply.</summary>
    public bool Complete(string uid)
    {
        if (!_waiters.TryRemove(uid, out var tcs)) return false;
        tcs.TrySetResult(true);
        return true;
    }

    /// <summary>The wait timed out or was cancelled. True when the job had already completed it (then the apply has the decisions).</summary>
    public bool Abandon(string uid, TaskCompletionSource<bool> tcs)
    {
        if (_waiters.TryRemove(new KeyValuePair<string, TaskCompletionSource<bool>>(uid, tcs))) { tcs.TrySetResult(false); return false; }
        return tcs.Task.IsCompletedSuccessfully && tcs.Task.Result;
    }

    /// <summary>Wait for the job (bounded). True when the job finished in time.</summary>
    public async Task<bool> WaitAsync(string uid, TimeSpan timeout, CancellationToken ct)
    {
        var tcs = Register(uid);
        try
        {
            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout, ct)).ConfigureAwait(false);
            if (done == tcs.Task) return tcs.Task.Result;
        }
        catch (OperationCanceledException)
        {
            // fall through: the apply is cancelled by the caller's token
        }
        return Abandon(uid, tcs);
    }

    public void Clear()
    {
        foreach (var uid in _waiters.Keys.ToList())
            if (_waiters.TryRemove(uid, out var tcs)) tcs.TrySetResult(false);
    }
}
