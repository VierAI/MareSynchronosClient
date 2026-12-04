namespace MareSynchronos.PlayerData.Pairs;

/// <summary>
/// 1.15.6.423: a cached reapply that cannot start because another application for the same pair is still running
/// (for example an unmute arriving while the mute's forced redraw waits for the draw) is remembered here and run once
/// when that application ends. Requests made meanwhile collapse into one run; "by user" (unmute, Reapply Last Data)
/// is kept if any of them asked for it. The run reads the filter state at that time, so the latest mute state wins.
/// Not thread-safe by itself: every call is made under the owner's application lock.
/// </summary>
internal sealed class ReapplyAfterCurrent
{
    private bool _pending;
    private bool _byUser;

    public bool Pending => _pending;

    public void Queue(bool byUser)
    {
        _pending = true;
        _byUser |= byUser;
    }

    /// <summary>Called when the running application ends: true once per queued batch, then nothing until queued again.</summary>
    public bool TryTake(out bool byUser)
    {
        byUser = _byUser;
        if (!_pending) return false;
        _pending = false;
        _byUser = false;
        return true;
    }

    public void Clear()
    {
        _pending = false;
        _byUser = false;
    }
}
