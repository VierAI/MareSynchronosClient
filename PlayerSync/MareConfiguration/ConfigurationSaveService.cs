using MareSynchronos.MareConfiguration.Configurations;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Numerics;
using System.Reflection;
using System.Text.Json;

namespace MareSynchronos.MareConfiguration;

public class ConfigurationSaveService : IHostedService, IDisposable
{
    private readonly HashSet<object> _configsToSave = [];
    // 1.15.6.440: per-config debounce & backup-interval gates (e.g. xivdatastorage.json: 60 s save, 1 h backup).
    private readonly Dictionary<object, DebouncedSaveGate> _gates = [];
    private readonly ILogger<ConfigurationSaveService> _logger;
    private readonly SemaphoreSlim _configSaveSemaphore = new(1, 1);
    private readonly CancellationTokenSource _configSaveCheckCts = new();
    public const string BackupFolder = "config_backup";
    private readonly MethodInfo _saveMethod;
    private int _disposed;

    public ConfigurationSaveService(ILogger<ConfigurationSaveService> logger, IEnumerable<IConfigService<IMareConfiguration>> configs)
    {
        foreach (var config in configs)
        {
            config.ConfigSave += OnConfigurationSave;
            _gates[config] = new DebouncedSaveGate(config.MinSaveInterval, config.MinBackupInterval);
        }
        _logger = logger;
#pragma warning disable S3011 // Reflection should not be used to increase accessibility of classes, methods, or fields
        _saveMethod = GetType().GetMethod(nameof(SaveConfig), BindingFlags.Instance | BindingFlags.NonPublic)!;
#pragma warning restore S3011 // Reflection should not be used to increase accessibility of classes, methods, or fields
    }

    private void OnConfigurationSave(object? sender, EventArgs e)
    {
        if (sender == null) return;
        _configSaveSemaphore.Wait();
        try
        {
            _configsToSave.Add(sender);
            if (_gates.TryGetValue(sender, out var gate))
                gate.MarkDirty();
        }
        finally
        {
            _configSaveSemaphore.Release();
        }
    }

    private async Task PeriodicSaveCheck(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await SaveConfigs(force: false).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during SaveConfigs");
            }

            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
    }

    private async Task SaveConfigs(bool force = false)
    {
        List<object> configList;
        await _configSaveSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_configsToSave.Count == 0) return;
            configList = new List<object>(_configsToSave.Count);
            foreach (var cfg in _configsToSave)
            {
                if (_gates.TryGetValue(cfg, out var gate) && !gate.ShouldSave(force))
                    continue;
                configList.Add(cfg);
            }
            foreach (var cfg in configList)
                _configsToSave.Remove(cfg);
        }
        finally
        {
            _configSaveSemaphore.Release();
        }

        foreach (var config in configList)
        {
            var expectedType = config.GetType().BaseType!.GetGenericArguments()[0];
            var save = _saveMethod.MakeGenericMethod(expectedType);
            await ((Task)save.Invoke(this, [config])!).ConfigureAwait(false);
        }
    }

    private async Task SaveConfig<T>(IConfigService<T> config) where T : IMareConfiguration
    {
        _logger.LogTrace("Saving {configName}", config.ConfigurationName);
        var configDir = config.ConfigurationPath.Replace(config.ConfigurationName, string.Empty);
        _gates.TryGetValue(config, out var gate);

        try
        {
            if (File.Exists(config.ConfigurationPath))
            {
                var configBackupFolder = Path.Join(configDir, BackupFolder);
                if (!Directory.Exists(configBackupFolder))
                    Directory.CreateDirectory(configBackupFolder);

                var configNameSplit = config.ConfigurationName.Split(".");
                var existingConfigs = Directory.EnumerateFiles(
                    configBackupFolder,
                    configNameSplit[0] + "*")
                    .Select(c => new FileInfo(c))
                    .OrderByDescending(c => c.LastWriteTimeUtc).ToList();

                DateTime? latestBackupUtc = existingConfigs.Count > 0 ? existingConfigs[0].LastWriteTimeUtc : null;
                if (gate == null || gate.ShouldBackup(latestBackupUtc))
                {
                    if (existingConfigs.Skip(10).Any())
                    {
                        foreach (var oldBak in existingConfigs.Skip(10).ToList())
                        {
                            oldBak.Delete();
                        }
                    }

                    string backupPath = Path.Combine(configBackupFolder, configNameSplit[0] + "." + DateTime.Now.ToString("yyyyMMddHHmmss") + "." + configNameSplit[1]);
                    _logger.LogTrace("Backing up current config to {backupPath}", backupPath);
                    File.Copy(config.ConfigurationPath, backupPath, overwrite: true);
                    FileInfo fi = new(backupPath);
                    fi.LastWriteTimeUtc = DateTime.UtcNow;
                    gate?.MarkBackedUp();
                }
            }
        }
        catch (Exception ex)
        {
            // ignore if file cannot be backupped
            _logger.LogWarning(ex, "Could not create backup for {config}", config.ConfigurationPath);
        }

        var temp = config.ConfigurationPath + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(config.Current, typeof(T), new JsonSerializerOptions()
            {
                WriteIndented = config.WriteIndented,
                Converters = { new Vector4JsonConverter() }
            })).ConfigureAwait(false);
            File.Move(temp, config.ConfigurationPath, true);
            config.UpdateLastWriteTime();
            if (gate != null)
            {
                await _configSaveSemaphore.WaitAsync().ConfigureAwait(false);
                try
                {
                    gate.MarkSaved();
                    // If another Save() arrived while we were writing, keep dirty set for the next cycle.
                    if (_configsToSave.Contains(config)) gate.MarkDirty();
                }
                finally
                {
                    _configSaveSemaphore.Release();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during config save of {config}", config.ConfigurationName);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = Task.Run(() => PeriodicSaveCheck(_configSaveCheckCts.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _configSaveCheckCts.CancelAsync().ConfigureAwait(false);
        await SaveConfigs(force: true).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        try { _configSaveCheckCts.Cancel(); } catch { }
        try { SaveConfigs(force: true).GetAwaiter().GetResult(); } catch { }
        _configSaveCheckCts.Dispose();
        _configSaveSemaphore.Dispose();
    }
}
