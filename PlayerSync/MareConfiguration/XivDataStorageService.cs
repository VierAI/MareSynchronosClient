using MareSynchronos.MareConfiguration.Configurations;

namespace MareSynchronos.MareConfiguration;

public class XivDataStorageService : ConfigurationServiceBase<XivDataStorageConfig>
{
    public const string ConfigName = "xivdatastorage.json";
    // 1.15.6.440: xivdatastorage.json grows large; save at most once per 60 s (plus final save on shutdown/dispose),
    // write without indentation, and keep backups at most once per hour.
    public static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan BackupInterval = TimeSpan.FromHours(1);

    public XivDataStorageService(string configDir) : base(configDir) { }

    public override string ConfigurationName => ConfigName;
    public override TimeSpan MinSaveInterval => SaveInterval;
    public override bool WriteIndented => false;
    public override TimeSpan MinBackupInterval => BackupInterval;
}
