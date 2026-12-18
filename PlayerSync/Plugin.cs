using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using MareSynchronos.FileCache;
using MareSynchronos.Interop;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Configurations;
using MareSynchronos.PlayerData.Factories;
using MareSynchronos.PlayerData.Handlers;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.PlayerData.Services;
using MareSynchronos.Services;
using MareSynchronos.Services.CharaData;
using MareSynchronos.Services.EmoteSync;
using MareSynchronos.Services.Events;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.ServerConfiguration;
using MareSynchronos.UI;
using MareSynchronos.UI.Components;
using MareSynchronos.UI.Components.Popup;
using MareSynchronos.UI.Handlers;
using MareSynchronos.UI.ModernUi;
using MareSynchronos.WebAPI;
using MareSynchronos.WebAPI.Files;
using MareSynchronos.WebAPI.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NReco.Logging.File;
using PlayerSync.FileCache;
using PlayerSync.Interop;
using PlayerSync.PlayerData.Pairs;
using PlayerSync.PlayerData.Services;
using PlayerSync.Services;
using PlayerSync.Validation;

namespace MareSynchronos;

public sealed class Plugin : IDalamudPlugin
{
    private readonly IHost _host;

    public Plugin(IDalamudPluginInterface pluginInterface, ICommandManager commandManager, IDataManager gameData,
        IFramework framework, IObjectTable objectTable, IClientState clientState, IPlayerState playerState, ICondition condition, IChatGui chatGui,
        IGameGui gameGui, IDtrBar dtrBar, IPluginLog pluginLog, ITargetManager targetManager, INotificationManager notificationManager,
        ITextureProvider textureProvider, IContextMenu contextMenu, IGameInteropProvider gameInteropProvider, IGameConfig gameConfig,
        ISigScanner sigScanner, INamePlateGui namePlateGui, IDataManager dataManager)
    {
        if (!Directory.Exists(pluginInterface.ConfigDirectory.FullName))
            Directory.CreateDirectory(pluginInterface.ConfigDirectory.FullName);
        MareSynchronos.Services.SoundChannelState.Attach(gameConfig); // 1.15.6.202: Noises hides sounds on muted game channels
        MareSynchronos.Services.ScdInfo.AttachGameData(dataManager); // 1.15.6.205: sounds not on disk are checked against the game data
        var traceDir = Path.Join(pluginInterface.ConfigDirectory.FullName, "tracelog");
        if (!Directory.Exists(traceDir))
            Directory.CreateDirectory(traceDir);

        foreach (var file in Directory.EnumerateFiles(traceDir)
            .Select(f => new FileInfo(f))
            .OrderByDescending(f => f.LastWriteTimeUtc).Skip(9))
        {
            int attempts = 0;
            bool deleted = false;
            while (!deleted && attempts < 5)
            {
                try
                {
                    file.Delete();
                    deleted = true;
                }
                catch
                {
                    attempts++;
                    Thread.Sleep(500);
                }
            }
        }

        FileValidation.Initialize(pluginInterface);
        VierAIConfigStore.Initialize(pluginInterface.ConfigDirectory.FullName); // fork-only settings (vierai-config.json), before any shared config can be rewritten
        MareSynchronos.PlayerData.Pairs.CacheTruncationCheck.InitializeMemo(pluginInterface.ConfigDirectory.FullName);

        _host = new HostBuilder()
        .UseContentRoot(pluginInterface.ConfigDirectory.FullName)
        .ConfigureLogging(lb =>
        {
            lb.ClearProviders();
            lb.AddDalamudLogging(pluginLog, gameData.HasModifiedGameDataFiles);
            lb.AddFile(Path.Combine(traceDir, $"mare-trace-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.log"), (opt) =>
            {
                opt.Append = true;
                opt.RollingFilesConvention = FileLoggerOptions.FileRollingConvention.Ascending;
                opt.MinLevel = LogLevel.Trace;
                opt.FileSizeLimitBytes = 50 * 1024 * 1024;
            });
            lb.SetMinimumLevel(LogLevel.Trace);
        })
        .ConfigureServices(collection =>
        {
            collection.AddSingleton(new WindowSystem("PlayerSync"));
            collection.AddSingleton<FileDialogManager>();
            collection.AddSingleton(new Dalamud.Localization("PlayerSync.Localization.", "", useEmbedded: true));
            collection.AddSingleton<HttpClientProvider>();
            
            collection.AddSingleton(pluginInterface);
            collection.AddSingleton(gameData);
            collection.AddSingleton(gameInteropProvider);
            collection.AddSingleton(sigScanner);
            collection.AddSingleton(framework);
            collection.AddSingleton(clientState);
            collection.AddSingleton(playerState);
            collection.AddSingleton(dataManager);

            collection.AddSingleton<IDatabaseProvider<FileCacheDbContext>>((s) => 
                new DatabaseProvider<FileCacheDbContext>(s.GetRequiredService<ILogger<DatabaseProvider<FileCacheDbContext>>>(), 
                pluginInterface.ConfigDirectory.FullName, "FileCache", options => new FileCacheDbContext(options)));

            // add mare related singletons
            collection.AddSingleton<MareMediator>();
            collection.AddSingleton<FileCacheManager>();
        collection.AddSingleton<PSyncFileSafetyStore>(); // 1.15.5.1415
            collection.AddSingleton<ServerConfigurationManager>();
            collection.AddSingleton<ApiController>();
            collection.AddSingleton<PerformanceCollectorService>();
            collection.AddSingleton<HubFactory>();
            collection.AddSingleton<FileUploadManager>();
            collection.AddSingleton<InGameFriendService>();
            collection.AddSingleton<DownloadPriorityQueue>();
            collection.AddSingleton<SoundActivityTracker>();
#if PSYNC_INTERNAL
            collection.AddSingleton((s) => new PSyncSyncDump(s.GetRequiredService<ILogger<PSyncSyncDump>>(), s.GetRequiredService<MareMediator>(),
                s.GetRequiredService<MareConfigService>(), s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<PairManager>(),
                s.GetRequiredService<IpcManager>(), s.GetRequiredService<SoundActivityTracker>(), s.GetRequiredService<MareSynchronos.Services.Events.EventAggregator>(),
                objectTable, clientState, gameConfig, chatGui)); // 1.15.5.1703: Dump all sync info
#endif
            collection.AddSingleton<AutoAnimationSync>(); // fork 1210
            collection.AddSingleton<MareSynchronos.Services.PSyncCrowdService>(); // 1.15.5.1217
            collection.AddSingleton<FileTransferOrchestrator>();
            collection.AddSingleton((s) => new PreloaderService(
                s.GetRequiredService<FileCacheManager>(), s.GetRequiredService<FileUploadManager>(),
                s.GetRequiredService<IpcManager>(), s.GetRequiredService<MareMediator>(),
                s.GetRequiredService<ILogger<PreloaderService>>()));
            collection.AddSingleton<MarePlugin>();
            collection.AddSingleton<MareProfileManager>();
            collection.AddSingleton<GameObjectHandlerFactory>();
            collection.AddSingleton<FileDownloadManagerFactory>();
            collection.AddSingleton<PairHandlerFactory>();
            collection.AddSingleton<PairDataApplicationHandlerFactory>();
            collection.AddSingleton<PairFactory>();
            collection.AddSingleton<XivDataAnalyzer>();
            collection.AddSingleton<CharacterAnalyzer>();
            collection.AddSingleton<TokenProvider>();
            collection.AddSingleton<PluginWarningNotificationService>();
            collection.AddSingleton<BackgroundDiskWorker>();
            collection.AddSingleton<FileCompactor>();
            collection.AddSingleton<TagHandler>();
            collection.AddSingleton<IdDisplayHandler>();
            collection.AddSingleton<PlayerPerformanceService>();
            collection.AddSingleton<TransientResourceManager>();
            collection.AddSingleton<CompressedAlternateManager>();
            collection.AddSingleton<ICompressedAlternateManager, CompressedAlternateManager>(services => services.GetRequiredService<CompressedAlternateManager>());
            collection.AddHostedService(services => services.GetRequiredService<CompressedAlternateManager>());
            collection.AddSingleton<MareSynchronos.Services.TextureCap.TextureCapService>();
            collection.AddHostedService(services => services.GetRequiredService<MareSynchronos.Services.TextureCap.TextureCapService>());
            collection.AddSingleton<StageDisplayService>();
            collection.AddSingleton<IStageDisplayService>(services => services.GetRequiredService<StageDisplayService>());
            collection.AddHostedService(services => services.GetRequiredService<StageDisplayService>());

            collection.AddSingleton<CharaDataManager>();
            collection.AddSingleton<CharaDataFileHandler>();
            collection.AddSingleton<CharaDataCharacterHandler>();
            collection.AddSingleton<CharaDataNearbyManager>();
            collection.AddSingleton<CharaDataGposeTogetherManager>();

            collection.AddSingleton(s => new VfxSpawnManager(s.GetRequiredService<ILogger<VfxSpawnManager>>(),
                gameInteropProvider, s.GetRequiredService<MareMediator>()));
            collection.AddSingleton((s) => new BlockedCharacterHandler(s.GetRequiredService<ILogger<BlockedCharacterHandler>>(), gameInteropProvider));
            collection.AddSingleton((s) => new AnimationBindGuard(s.GetRequiredService<ILogger<AnimationBindGuard>>(), gameInteropProvider, s.GetRequiredService<MareConfigService>()));
            collection.AddSingleton((s) => new IpcProvider(s.GetRequiredService<ILogger<IpcProvider>>(),
                pluginInterface,
                s.GetRequiredService<CharaDataManager>(),
                s.GetRequiredService<MareMediator>(),
                s.GetRequiredService<DalamudUtilService>()));
            collection.AddSingleton<SelectPairForTagUi>();
            collection.AddSingleton((s) => new EventAggregator(pluginInterface.ConfigDirectory.FullName,
                s.GetRequiredService<ILogger<EventAggregator>>(), s.GetRequiredService<MareMediator>()));
            collection.AddSingleton((s) => new DalamudUtilService(s.GetRequiredService<ILogger<DalamudUtilService>>(),
                clientState, objectTable, framework, gameGui, condition, gameData, targetManager, gameConfig, gameInteropProvider,
                s.GetRequiredService<BlockedCharacterHandler>(), s.GetRequiredService<MareMediator>(), s.GetRequiredService<PerformanceCollectorService>(),
                s.GetRequiredService<MareConfigService>()));
            collection.AddSingleton(s => new PairManager(s.GetRequiredService<ILogger<PairManager>>(), s.GetRequiredService<PairFactory>(), s.GetRequiredService<MareConfigService>(), 
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<ServerConfigurationManager>(), s.GetRequiredService<MareMediator>()));
            collection.AddSingleton(s => new PairDataApplicationManager(s.GetRequiredService<ILogger<PairDataApplicationManager>>(), s.GetRequiredService<DalamudUtilService>(),
                s.GetRequiredService<IpcManager>(), s.GetRequiredService<MareConfigService>(), s.GetRequiredService<ServerConfigurationManager>(), s.GetRequiredService<MareMediator>(), s.GetRequiredService<PairManager>()));
            collection.AddSingleton(s => new NamePlateManagerService(s.GetRequiredService<ILogger<NamePlateManagerService>>(), s.GetRequiredService<MareMediator>(), 
                namePlateGui, s.GetRequiredService<PairManager>(), s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<MareConfigService>()));
            collection.AddSingleton<IBroadcastManager, BroadcastManager>(s => new BroadcastManager(s.GetRequiredService<ILogger<BroadcastManager>>(),
                s.GetRequiredService<MareMediator>(), s.GetRequiredService<ApiController>(), s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<PairManager>(), s.GetRequiredService<MareConfigService>()));
            collection.AddSingleton((s) => new GroupZoneSyncManager(s.GetRequiredService<ILogger<GroupZoneSyncManager>>(),
                s.GetRequiredService<MareMediator>(), s.GetRequiredService<ApiController>(), s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<ZoneSyncConfigService>(), s.GetRequiredService<PairManager>()));
            collection.AddSingleton((s) => new PairInviteManager(s.GetRequiredService<ILogger<PairInviteManager>>(), s.GetRequiredService<MareMediator>(), contextMenu, s.GetRequiredService<MareConfigService>(),
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<PairManager>(), s.GetRequiredService<ApiController>(), s.GetRequiredService<ServerConfigurationManager>()));
            collection.AddSingleton((s) => new EmoteSyncManagerService(s.GetRequiredService<ILogger<EmoteSyncManagerService>>(), s.GetRequiredService<MareMediator>(), gameData, s.GetRequiredService<ApiController>(),
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<PairManager>()));
            collection.AddSingleton((s) => new JsonDataTypeHandlerService(s.GetRequiredService<ILogger<JsonDataTypeHandlerService>>(), s.GetRequiredService<MareMediator>(), s.GetRequiredService<MareConfigService>(),
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<PairManager>(), s.GetRequiredService<ApiController>(), s.GetRequiredService<IpcManager>(), chatGui));
            collection.AddSingleton((s) => new PlayerIdleStatusService(s.GetRequiredService<ILogger<PlayerIdleStatusService>>(), s.GetRequiredService<MareMediator>(), s.GetRequiredService<DalamudUtilService>(),
                s.GetRequiredService<MareConfigService>()));
            collection.AddSingleton((s) => new PairContextMenuHandler(s.GetRequiredService<ILogger<PairContextMenuHandler>>(), s.GetRequiredService<MareMediator>(), contextMenu, s.GetRequiredService<MareConfigService>(),
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<PairManager>(), s.GetRequiredService<ApiController>(), s.GetRequiredService<ServerConfigurationManager>(), 
                s.GetRequiredService<PairInviteManager>(), s.GetRequiredService<PlayerPerformanceConfigService>(), s.GetRequiredService<IpcManager>()));
            collection.AddSingleton((s) => new DtrEntry(s.GetRequiredService<ILogger<DtrEntry>>(), dtrBar, s.GetRequiredService<MareConfigService>(),
                s.GetRequiredService<MareMediator>(), s.GetRequiredService<PairManager>(), s.GetRequiredService<IBroadcastManager>(), s.GetRequiredService<ApiController>()));
            collection.AddSingleton((s) => new IpcCallerPenumbra(s.GetRequiredService<ILogger<IpcCallerPenumbra>>(), pluginInterface,
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<MareMediator>()));
            collection.AddSingleton((s) => new IpcCallerGlamourer(s.GetRequiredService<ILogger<IpcCallerGlamourer>>(), pluginInterface,
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<MareMediator>()));
            collection.AddSingleton((s) => new IpcCallerCustomize(s.GetRequiredService<ILogger<IpcCallerCustomize>>(), pluginInterface,
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<MareMediator>()));
            collection.AddSingleton((s) => new IpcCallerHeels(s.GetRequiredService<ILogger<IpcCallerHeels>>(), pluginInterface,
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<MareMediator>()));
            collection.AddSingleton((s) => new IpcCallerHonorific(s.GetRequiredService<ILogger<IpcCallerHonorific>>(), pluginInterface,
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<MareMediator>()));
            collection.AddSingleton((s) => new IpcCallerMoodles(s.GetRequiredService<ILogger<IpcCallerMoodles>>(), pluginInterface,
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<MareMediator>()));
            collection.AddSingleton((s) => new IpcCallerPetNames(s.GetRequiredService<ILogger<IpcCallerPetNames>>(), pluginInterface,
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<MareMediator>()));
            collection.AddSingleton((s) => new IpcCallerBrio(s.GetRequiredService<ILogger<IpcCallerBrio>>(), pluginInterface,
                s.GetRequiredService<DalamudUtilService>()));
            collection.AddSingleton((s) => new IpcCallerLoci(s.GetRequiredService<ILogger<IpcCallerLoci>>(), pluginInterface,
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<MareMediator>()));
            collection.AddSingleton((s) => new IpcCallerLifestream(s.GetRequiredService<ILogger<IpcCallerLifestream>>(), pluginInterface,
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<MareMediator>()));
            collection.AddSingleton<IpcCallerStagehand>();
            collection.AddSingleton((s) => new IpcManager(s.GetRequiredService<ILogger<IpcManager>>(), s.GetRequiredService<MareMediator>(),
                s.GetRequiredService<IpcCallerPenumbra>(), s.GetRequiredService<IpcCallerGlamourer>(), s.GetRequiredService<IpcCallerCustomize>(),
                s.GetRequiredService<IpcCallerHeels>(), s.GetRequiredService<IpcCallerHonorific>(), s.GetRequiredService<IpcCallerMoodles>(),
                s.GetRequiredService<IpcCallerPetNames>(), s.GetRequiredService<IpcCallerBrio>(), s.GetRequiredService<IpcCallerLoci>(),
                s.GetRequiredService<IpcCallerLifestream>(), s.GetRequiredService<IpcCallerStagehand>()));
            collection.AddSingleton((s) => new NotificationService(s.GetRequiredService<ILogger<NotificationService>>(),
                s.GetRequiredService<MareMediator>(), s.GetRequiredService<DalamudUtilService>(),
                notificationManager, chatGui, s.GetRequiredService<MareConfigService>(), s.GetRequiredService<StageConfigService>()));
            collection.AddSingleton((s) => new FileImageTransferHandler(s.GetRequiredService<ILogger<FileImageTransferHandler>>(), s.GetRequiredService<FileTransferOrchestrator>()));
            collection.AddSingleton((s) => new MareConfigService(pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton((s) => new ServerConfigService(pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton((s) => new NotesConfigService(pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton((s) => new ServerTagConfigService(pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton((s) => new TransientConfigService(pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton((s) => new XivDataStorageService(pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton((s) => new PlayerPerformanceConfigService(pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton((s) => new ZoneSyncConfigService(pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton((s) => new CharaDataConfigService(pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton(s => new StageConfigService(pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton<IConfigService<IMareConfiguration>>(s => s.GetRequiredService<MareConfigService>());
            collection.AddSingleton<IConfigService<IMareConfiguration>>(s => s.GetRequiredService<ServerConfigService>());
            collection.AddSingleton<IConfigService<IMareConfiguration>>(s => s.GetRequiredService<NotesConfigService>());
            collection.AddSingleton<IConfigService<IMareConfiguration>>(s => s.GetRequiredService<ServerTagConfigService>());
            collection.AddSingleton<IConfigService<IMareConfiguration>>(s => s.GetRequiredService<TransientConfigService>());
            collection.AddSingleton<IConfigService<IMareConfiguration>>(s => s.GetRequiredService<XivDataStorageService>());
            collection.AddSingleton<IConfigService<IMareConfiguration>>(s => s.GetRequiredService<PlayerPerformanceConfigService>());
            collection.AddSingleton<IConfigService<IMareConfiguration>>(s => s.GetRequiredService<ZoneSyncConfigService>());
            collection.AddSingleton<IConfigService<IMareConfiguration>>(s => s.GetRequiredService<CharaDataConfigService>());
            collection.AddSingleton<IConfigService<IMareConfiguration>>(s => s.GetRequiredService<StageConfigService>());
            collection.AddSingleton<ConfigurationMigrator>();
            collection.AddSingleton<ConfigurationSaveService>();
            collection.AddSingleton<VierAIConfigService>();
            collection.AddSingleton<UiTheme>();

            collection.AddSingleton<VersionUpdateCheckService>();
            collection.AddSingleton<CacheMonitor>();
            //collection.AddSingleton<HubFactory>(); why was this added twice?

            // add scoped services
            collection.AddScoped<DrawEntityFactory>();
            collection.AddScoped<UiFactory>();
            collection.AddScoped<SelectTagForPairUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, SettingsUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, CompactUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, IntroUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, DownloadUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, PopoutProfileUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, DataAnalysisUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, HelpUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, EmoteSyncUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, JoinSyncshellUI>();
            collection.AddScoped<WindowMediatorSubscriberBase, CreateSyncshellUI>();
            collection.AddScoped<WindowMediatorSubscriberBase, EventViewerUI>();
            collection.AddScoped<WindowMediatorSubscriberBase, CharaDataHubUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, PairAnalysisViewerUI>();
            collection.AddScoped<WindowMediatorSubscriberBase, NoiseMakersUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, UsageUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, TextureCapStatsUi>(); // 1.15.6.442
            collection.AddScoped<WindowMediatorSubscriberBase, PairingRequestsUi>();
            // 1.15.5.1417: PairingRequestsNoticeUi (pair request pill) removed; PairingRequestsUi opens by itself.
            collection.AddScoped<WindowMediatorSubscriberBase, EditProfileUi>((s) => new EditProfileUi(s.GetRequiredService<ILogger<EditProfileUi>>(),
                s.GetRequiredService<MareMediator>(), s.GetRequiredService<ApiController>(), s.GetRequiredService<UiSharedService>(), s.GetRequiredService<FileDialogManager>(),
                s.GetRequiredService<MareProfileManager>(), s.GetRequiredService<PerformanceCollectorService>(), s.GetRequiredService<UiTheme>(), 
                s.GetRequiredService<FileImageTransferHandler>()));
            collection.AddScoped<WindowMediatorSubscriberBase, PopupHandler>();
            collection.AddScoped<WindowMediatorSubscriberBase, MyStagesWindow>();
            collection.AddScoped<IPopupHandler, BanUserPopupHandler>();
            collection.AddScoped<IPopupHandler, BlockUserPopupHandler>();
            collection.AddScoped<IPopupHandler, PauseUserPopupHandler>();
            collection.AddScoped<CacheCreationService>();
            collection.AddScoped<PlayerDataFactory>();
            collection.AddScoped<VisibleUserDataDistributorService>();
            collection.AddScoped((s) => new UiService(s.GetRequiredService<ILogger<UiService>>(), pluginInterface.UiBuilder, s.GetRequiredService<MareConfigService>(),
                s.GetRequiredService<StageConfigService>(), s.GetRequiredService<WindowSystem>(), s.GetServices<WindowMediatorSubscriberBase>(),
                s.GetRequiredService<UiFactory>(),
                s.GetRequiredService<FileDialogManager>(), s.GetRequiredService<MareMediator>(), s.GetRequiredService<ApiController>()));
            collection.AddScoped((s) => new CommandManagerService(commandManager, s.GetRequiredService<PerformanceCollectorService>(),
                s.GetRequiredService<ServerConfigurationManager>(), s.GetRequiredService<CacheMonitor>(), s.GetRequiredService<ApiController>(),
                s.GetRequiredService<MareMediator>(), s.GetRequiredService<MareConfigService>(), s.GetRequiredService<ZoneSyncConfigService>(), chatGui, pluginLog));
            collection.AddScoped((s) => new UiSharedService(s.GetRequiredService<ILogger<UiSharedService>>(), s.GetRequiredService<IpcManager>(), s.GetRequiredService<ApiController>(),
                s.GetRequiredService<CacheMonitor>(), s.GetRequiredService<FileDialogManager>(), s.GetRequiredService<MareConfigService>(), s.GetRequiredService<DalamudUtilService>(),
                pluginInterface, textureProvider, s.GetRequiredService<Dalamud.Localization>(), s.GetRequiredService<ServerConfigurationManager>(), s.GetRequiredService<TokenProvider>(),
                s.GetRequiredService<MareMediator>(), dataManager));
            collection.AddHostedService(p => p.GetRequiredService<ConfigurationSaveService>());
            collection.AddHostedService(p => p.GetRequiredService<VierAIConfigService>());
            collection.AddSingleton<MareSynchronos.Services.Usage.TransferUsageService>();
            collection.AddHostedService(p => p.GetRequiredService<MareSynchronos.Services.Usage.TransferUsageService>());
            collection.AddHostedService(p => p.GetRequiredService<MareMediator>());
            collection.AddHostedService(p => p.GetRequiredService<NotificationService>());
            collection.AddHostedService(p => p.GetRequiredService<NamePlateManagerService>());
            collection.AddHostedService(p => p.GetRequiredService<SoundActivityTracker>());
#if PSYNC_INTERNAL
            collection.AddHostedService(p => p.GetRequiredService<PSyncSyncDump>()); // 1.15.5.1703
#endif
            collection.AddHostedService(p => p.GetRequiredService<InGameFriendService>());
            collection.AddHostedService(p => p.GetRequiredService<FileCacheManager>());
        collection.AddHostedService(p => p.GetRequiredService<PSyncFileSafetyStore>()); // 1.15.5.1415: after FileCacheManager (migrations)
            collection.AddHostedService(p => p.GetRequiredService<ConfigurationMigrator>());
            collection.AddHostedService(p => p.GetRequiredService<DalamudUtilService>());
            collection.AddHostedService(p => p.GetRequiredService<PerformanceCollectorService>());
            collection.AddHostedService(p => p.GetRequiredService<DtrEntry>());
            collection.AddHostedService(p => p.GetRequiredService<EventAggregator>());
            collection.AddHostedService(p => p.GetRequiredService<IpcProvider>());
            collection.AddHostedService(p => p.GetRequiredService<MarePlugin>());
            collection.AddHostedService(p => p.GetRequiredService<GroupZoneSyncManager>());
            collection.AddHostedService(p => p.GetRequiredService<PairInviteManager>());
            collection.AddHostedService(p => p.GetRequiredService<EmoteSyncManagerService>());
            collection.AddHostedService(p => p.GetRequiredService<PairContextMenuHandler>());
            collection.AddHostedService(p => p.GetRequiredService<JsonDataTypeHandlerService>());
            collection.AddHostedService(p => p.GetRequiredService<AnimationBindGuard>());
            collection.AddHostedService<StageSavedNotificationService>();
            collection.AddHostedService<CacheFolderHealthCheck>();
            collection.AddHostedService(p => p.GetRequiredService<AutoAnimationSync>()); // fork 1210
            collection.AddHostedService(p => p.GetRequiredService<MareSynchronos.Services.PSyncCrowdService>()); // 1.15.5.1217
            collection.AddHostedService(p => new MareSynchronos.Interop.Ipc.PSyncDebugIpc(p.GetRequiredService<ILogger<MareSynchronos.Interop.Ipc.PSyncDebugIpc>>(), pluginInterface,
                p.GetRequiredService<PairManager>(), p.GetRequiredService<DalamudUtilService>(), p.GetRequiredService<MareSynchronos.Services.Events.EventAggregator>(), p.GetRequiredService<MareMediator>(), p.GetRequiredService<ServerConfigurationManager>(), p.GetRequiredService<ApiController>())); // fork 1210, 1401 adds ApiController (1405: server state only)
            //collection.AddHostedService(p => p.GetRequiredService<PlayerIdleStatusService>());
            collection.AddHostedService<SkeletonMappingFix>();
        })
        .Build();

        _ = _host.StartAsync();
    }

    public void Dispose()
    {
        _host.StopAsync().GetAwaiter().GetResult();
        _host.Dispose();
        MareSynchronos.PlayerData.Pairs.CacheTruncationCheck.ShutdownMemo(); // 1.15.6.440: final flush + stop debounce timer
        MareSynchronos.Services.SoundChannelState.Detach();
        MareSynchronos.Services.ScdInfo.AttachGameData(null);
    }
}
