namespace MareSynchronos.MareConfiguration;

/// <summary>
/// 1.15.6.440: pure debounce &amp; backup-interval gate for periodic config saves (e.g. xivdatastorage.json: 60 s save
/// interval, 1 h backup interval, plus forced final save on shutdown/dispose). Injectable clock so tests verify timing
/// deterministically without sleeping.
/// </summary>
public sealed class DebouncedSaveGate
{
    private readonly Func<DateTime> _utcNow;
    private DateTime? _lastSaveUtc;
    private DateTime? _lastBackupUtc;
    private bool _dirty;

    public DebouncedSaveGate(TimeSpan minSaveInterval, TimeSpan minBackupInterval, Func<DateTime>? utcNow = null)
    {
        MinSaveInterval = minSaveInterval < TimeSpan.Zero ? TimeSpan.Zero : minSaveInterval;
        MinBackupInterval = minBackupInterval < TimeSpan.Zero ? TimeSpan.Zero : minBackupInterval;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public TimeSpan MinSaveInterval { get; }
    public TimeSpan MinBackupInterval { get; }
    public bool IsDirty => _dirty;

    public void MarkDirty() => _dirty = true;

    /// <summary>True when dirty and either forced (shutdown/dispose) or at least MinSaveInterval passed since the last save.</summary>
    public bool ShouldSave(bool force = false)
    {
        if (!_dirty) return false;
        if (force || MinSaveInterval <= TimeSpan.Zero || _lastSaveUtc == null) return true;
        return _utcNow() - _lastSaveUtc.Value >= MinSaveInterval;
    }

    public void MarkSaved()
    {
        _dirty = false;
        _lastSaveUtc = _utcNow();
    }

    /// <summary>True when a backup copy should be written before saving (never more than once per MinBackupInterval).</summary>
    public bool ShouldBackup(DateTime? existingLatestBackupUtc = null)
    {
        if (MinBackupInterval <= TimeSpan.Zero) return true;
        var reference = _lastBackupUtc;
        if (existingLatestBackupUtc.HasValue && (!reference.HasValue || existingLatestBackupUtc.Value > reference.Value))
            reference = existingLatestBackupUtc.Value;
        if (reference == null) return true;
        return _utcNow() - reference.Value >= MinBackupInterval;
    }

    public void MarkBackedUp() => _lastBackupUtc = _utcNow();
}
