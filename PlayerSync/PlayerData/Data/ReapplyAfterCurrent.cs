namespace MareSynchronos.PlayerData.Pairs;

/// <summary>
/// 1.15.6.423: a cached reapply that cannot start because another application for the same pair is still running
/// (for example an unmute arriving while the mute's forced redraw waits for the draw) is remembered here and run once
/// when that application ends. Requests made meanwhile collapse into one run; "by user" (unmute, Reapply Last Data)
/// and "forced" are kept if any of them asked for it. The run reads the filter state at that time, so the latest mute state wins.
/// Not thread-safe by itself: every call is made under the owner's application lock.
/// </summary>
internal sealed class ReapplyAfterCurrent
{
    private bool _pending;
    private bool _byUser;
    private bool _force;
    // 1.15.6.440 (B1): preserve Light/CapRefresh when a reapply queues behind a running apply; Full always wins over Light.
    private bool _light;
    private bool _full;
    private bool _capRefresh;

    public bool Pending => _pending;

    /// <summary>1.15.6.424 (423 audit I-3): the requested force is kept (OR-ed over the collapsed requests), so a request that
    /// was not forced (permission change, Noises toggle, pair re-add) does not turn into a forced apply when it runs.
    /// 1.15.6.440 (B1): preserves Light/CapRefresh; any user reapply or forced non-light request marks Full, which wins over Light.</summary>
    public void Queue(bool byUser, bool force = true, bool light = false, bool capRefresh = false)
    {
        _pending = true;
        _byUser |= byUser;
        _force |= force;
        if (byUser || (force && !light)) _full = true;
        if (light) _light = true;
        if (capRefresh) _capRefresh = true;
    }

    /// <summary>Called when the running application ends: true once per queued batch, then nothing until queued again.</summary>
    public bool TryTake(out bool byUser, out bool force)
        => TryTake(out byUser, out force, out _, out _);

    /// <summary>1.15.6.440 (B1): returns the merged flags including Light and CapRefresh (Full wins over Light).</summary>
    public bool TryTake(out bool byUser, out bool force, out bool light, out bool capRefresh)
    {
        byUser = _byUser;
        force = _force;
        light = _light && !_full;
        capRefresh = _capRefresh && !_full;
        if (!_pending) return false;
        _pending = false;
        _byUser = false;
        _force = false;
        _light = false;
        _full = false;
        _capRefresh = false;
        return true;
    }
}
