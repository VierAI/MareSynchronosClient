using MareSynchronos.MareConfiguration.Configurations;

namespace MareSynchronos.MareConfiguration;

public interface IConfigService<out T> : IDisposable where T : IMareConfiguration
{
    T Current { get; }
    string ConfigurationName { get; }
    string ConfigurationPath { get; }
    public event EventHandler? ConfigSave;
    void UpdateLastWriteTime();
    // 1.15.6.440: per-config save debounce, formatting and backup cadence (defaults keep existing behaviour for small configs).
    TimeSpan MinSaveInterval => TimeSpan.Zero;
    bool WriteIndented => true;
    TimeSpan MinBackupInterval => TimeSpan.Zero;
}
