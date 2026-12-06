using AemeathDesktopPet.Engine;
using AemeathDesktopPet.Models;
using AemeathDesktopPet.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AemeathDesktopPet.Host;

/// <summary>
/// Hosted background scheduler checking local due reminders every 15 seconds (100% offline).
/// </summary>
public sealed class ReminderSchedulerService : BackgroundService
{
    private readonly ReminderAndBriefService _reminders;
    private readonly ProactiveAutomationService? _automations;
    private readonly MemoryConsolidationService? _consolidation;
    private readonly LocalRagResourceGovernor? _ragGovernor;
    private readonly ILocalEmbeddingProvider? _embedder;
    private readonly AssistantDatabase? _db;
    private readonly ContextWindowManager? _contextWindow;
    private readonly ConfigService? _config;
    private readonly BuiltInActivityTrackerService? _activityTracker;
    private readonly CrossDeviceSyncService? _crossDeviceSync;
    private readonly MemoryVectorIndexService? _vectorIndex;
    private readonly CanonicalMemoryManager? _canonicalMemory;
    private readonly HashSet<string> _notifiedKeys = new(StringComparer.Ordinal);
    private DateTime _lastIdleCompactionCheckUtc = DateTime.MinValue;
    private DateTime _lastSyncCheckUtc = DateTime.MinValue;

    public event Action<ReminderItem>? ReminderDue;

    public ReminderSchedulerService(
        ReminderAndBriefService reminders,
        ProactiveAutomationService? automations = null,
        MemoryConsolidationService? consolidation = null,
        LocalRagResourceGovernor? ragGovernor = null,
        ILocalEmbeddingProvider? embedder = null,
        AssistantDatabase? db = null,
        ContextWindowManager? contextWindow = null,
        ConfigService? config = null,
        BuiltInActivityTrackerService? activityTracker = null,
        CrossDeviceSyncService? crossDeviceSync = null,
        MemoryVectorIndexService? vectorIndex = null,
        CanonicalMemoryManager? canonicalMemory = null)
    {
        _reminders = reminders;
        _automations = automations;
        _consolidation = consolidation;
        _ragGovernor = ragGovernor;
        _embedder = embedder;
        _db = db;
        _contextWindow = contextWindow;
        _config = config;
        _activityTracker = activityTracker;
        _crossDeviceSync = crossDeviceSync;
        _vectorIndex = vectorIndex;
        _canonicalMemory = canonicalMemory;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                CheckDueReminders(now);
                _activityTracker?.SampleForegroundOnce(elapsedSeconds: 15.0, nowUtc: now);
                if (_automations != null)
                    await _automations.EvaluateDueRulesAsync(now, stoppingToken).ConfigureAwait(false);
                _consolidation?.RunIfDue(now);
                if (_vectorIndex != null)
                    await _vectorIndex.DrainDueQueueAsync(maxItems: 10, stoppingToken).ConfigureAwait(false);
                if (_canonicalMemory != null)
                    await _canonicalMemory.DrainPendingSidecarDeletesAsync(stoppingToken).ConfigureAwait(false);
                TryIdleThreadCompaction(now);
                TryCrossDeviceSync(now);
                if (_ragGovernor != null)
                    await _ragGovernor.EvictIfIdleAsync(_embedder, now, stoppingToken).ConfigureAwait(false);
            }
            catch
            {
                // Transient DB/notification errors must never crash the hosted scheduler
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                    break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal bool TryCrossDeviceSync(DateTime nowUtc)
    {
        if (_crossDeviceSync == null || !_crossDeviceSync.IsConfigured)
            return false;

        var intervalMins = Math.Clamp(_config?.Config.Sync.IntervalMinutes ?? 5, 1, 120);
        if ((nowUtc - _lastSyncCheckUtc) < TimeSpan.FromMinutes(intervalMins))
            return false;

        _lastSyncCheckUtc = nowUtc;
        return _crossDeviceSync.SyncNow().Succeeded;
    }

    internal int TryIdleThreadCompaction(DateTime nowUtc)
    {
        if (_db == null || _contextWindow == null || (nowUtc - _lastIdleCompactionCheckUtc) < TimeSpan.FromMinutes(10))
            return 0;

        _lastIdleCompactionCheckUtc = nowUtc;
        var provider = _config?.Config.AiProvider ?? "claude";
        var profile = ContextWindowManager.ResolveProfile(provider, _config?.Config.Antigravity.Model);
        var compacted = 0;

        foreach (var thread in _db.ListConversationThreads(limit: 3))
        {
            if (thread.IsIncognito)
                continue;
            if (_contextWindow.ShouldTriggerIdleCompaction(thread.Id, profile, nowUtc))
            {
                if (_contextWindow.CompactThread(thread.Id) != null)
                    compacted++;
            }
        }

        return compacted;
    }

    internal int CheckDueReminders(DateTime nowUtc)
    {
        var fired = 0;
        foreach (var item in _reminders.GetDueReminders(nowUtc))
        {
            var key = $"{item.Id}:{item.DueAtUtc:O}:{item.SnoozedUntilUtc:O}";
            if (_notifiedKeys.Add(key))
            {
                ReminderDue?.Invoke(item);
                fired++;
            }
        }
        return fired;
    }
}

/// <summary>
/// .NET Generic Host composition root for Aemeath's local-first assistant services.
/// Supports isolated data directories via AEMEATH_DATA_DIR or explicit path.
/// </summary>
public sealed class AssistantHost : IDisposable
{
    private readonly IHost _host;
    private volatile bool _disposed;

    public bool IsDisposed => _disposed;
    public IServiceProvider Services => _host.Services;
    public IDataRoot DataRoot => Services.GetRequiredService<IDataRoot>();
    public ConfigService Config => Services.GetRequiredService<ConfigService>();
    public AssistantDatabase Database => Services.GetRequiredService<AssistantDatabase>();
    public PolicyEngine Policy => Services.GetRequiredService<PolicyEngine>();
    public CapabilityBroker Broker => Services.GetRequiredService<CapabilityBroker>();
    public ReminderAndBriefService Reminders => Services.GetRequiredService<ReminderAndBriefService>();
    public ContextCaptureService ContextCapture => Services.GetRequiredService<ContextCaptureService>();
    public MemoryCryptoService MemoryCrypto => Services.GetRequiredService<MemoryCryptoService>();
    public MemoryVectorIndexService MemoryVectorIndex => Services.GetRequiredService<MemoryVectorIndexService>();
    public CanonicalMemoryManager CanonicalMemory => Services.GetRequiredService<CanonicalMemoryManager>();
    public LegacyMemoryMigrationService LegacyMigration => Services.GetRequiredService<LegacyMemoryMigrationService>();
    public PreferenceExtractionService PreferenceExtractor => Services.GetRequiredService<PreferenceExtractionService>();
    public LocalKnowledgeService Knowledge => Services.GetRequiredService<LocalKnowledgeService>();
    public LocalConnectorService Connectors => Services.GetRequiredService<LocalConnectorService>();
    public SidecarIntegrationService Sidecar => Services.GetRequiredService<SidecarIntegrationService>();
    public VoiceAssistantSessionService VoiceSession => Services.GetRequiredService<VoiceAssistantSessionService>();
    public WorkflowRecipeService Recipes => Services.GetRequiredService<WorkflowRecipeService>();
    public DataBackupService Backup => Services.GetRequiredService<DataBackupService>();
    public McpClientService McpClient => Services.GetRequiredService<McpClientService>();
    public ProactiveAutomationService Automations => Services.GetRequiredService<ProactiveAutomationService>();
    public ILocalOcrService Ocr => Services.GetRequiredService<ILocalOcrService>();
    public ContextWindowManager ContextWindow => Services.GetRequiredService<ContextWindowManager>();
    public MemoryConsolidationService MemoryConsolidation => Services.GetRequiredService<MemoryConsolidationService>();
    public LocalRagResourceGovernor RagGovernor => Services.GetRequiredService<LocalRagResourceGovernor>();
    public ILocalEmbeddingProvider EmbeddingProvider => Services.GetRequiredService<ILocalEmbeddingProvider>();
    public ILocalRerankerProvider RerankerProvider => Services.GetRequiredService<ILocalRerankerProvider>();
    public SkillEngineService Skills => Services.GetRequiredService<SkillEngineService>();
    public AgenticToolOrchestrator AgentOrchestrator => Services.GetRequiredService<AgenticToolOrchestrator>();
    public AntigravityChatService Antigravity => Services.GetRequiredService<AntigravityChatService>();
    public InternalApiServer InternalBridge => Services.GetRequiredService<InternalApiServer>();
    public DeviceProfileService DeviceProfile => Services.GetRequiredService<DeviceProfileService>();
    public IntegrationPluginService Plugins => Services.GetRequiredService<IntegrationPluginService>();
    public BuiltInActivityTrackerService ActivityTracker => Services.GetRequiredService<BuiltInActivityTrackerService>();
    public FeishuAssistantService Feishu => Services.GetRequiredService<FeishuAssistantService>();
    public DailyPlannerService DailyPlanner => Services.GetRequiredService<DailyPlannerService>();
    public CrossDeviceSyncService CrossDeviceSync => Services.GetRequiredService<CrossDeviceSyncService>();
    public AssistantCoordinator Coordinator => Services.GetRequiredService<AssistantCoordinator>();
    public ReminderSchedulerService Scheduler => Services.GetRequiredService<ReminderSchedulerService>();

    private AssistantHost(IHost host)
    {
        _host = host;
    }

    public static AssistantHost BuildAndStart(string? explicitDataDir = null)
    {
        var dataRoot = new AppDataRoot(explicitDataDir);
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();

        builder.Services.AddSingleton<IDataRoot>(dataRoot);
        builder.Services.AddSingleton<ISecretStore>(_ => new DpapiSecretStore(dataRoot.DirectoryPath));
        builder.Services.AddSingleton<ConfigService>(sp =>
        {
            var cfg = new ConfigService(dataRoot.DirectoryPath, sp.GetRequiredService<ISecretStore>());
            cfg.Load();
            return cfg;
        });
        builder.Services.AddSingleton<AssistantDatabase>(_ => new AssistantDatabase(dataRoot.DirectoryPath));
        builder.Services.AddSingleton<EnvironmentDetector>();
        builder.Services.AddSingleton<ILocalOcrService>(_ => new WindowsNativeOcrService());
        builder.Services.AddSingleton<PolicyEngine>();
        builder.Services.AddSingleton<McpClientService>();
        builder.Services.AddSingleton<DeviceProfileService>(_ => new DeviceProfileService(dataRoot.DirectoryPath));
        builder.Services.AddSingleton<IntegrationPluginService>(sp =>
            new IntegrationPluginService(
                dataRoot.DirectoryPath,
                sp.GetRequiredService<DeviceProfileService>(),
                sp.GetRequiredService<AssistantDatabase>()));
        builder.Services.AddSingleton<BuiltInActivityTrackerService>(sp =>
            new BuiltInActivityTrackerService(
                sp.GetRequiredService<AssistantDatabase>(),
                sp.GetRequiredService<EnvironmentDetector>(),
                sp.GetRequiredService<IntegrationPluginService>(),
                () => sp.GetRequiredService<ConfigService>().Config.ScreenAwareness));
        builder.Services.AddSingleton<FeishuAssistantService>(sp =>
            new FeishuAssistantService(
                () => sp.GetRequiredService<ConfigService>().Config,
                sp.GetRequiredService<AssistantDatabase>(),
                sp.GetRequiredService<PolicyEngine>(),
                sp.GetRequiredService<IntegrationPluginService>()));
        builder.Services.AddSingleton<ReminderAndBriefService>();
        builder.Services.AddSingleton<CapabilityBroker>(sp =>
        {
            var db = sp.GetRequiredService<AssistantDatabase>();
            var policy = sp.GetRequiredService<PolicyEngine>();
            var cfg = sp.GetRequiredService<ConfigService>();
            var broker = new CapabilityBroker(db, policy, () => cfg.Config.ResolveExecutionProfile());
            broker.Register(new ScratchNoteCapabilityHandler(db, dataRoot.DirectoryPath));
            broker.Register(new PatchNoteCapabilityHandler(dataRoot.DirectoryPath));
            broker.Register(new FileOrganizeCapabilityHandler(db, dataRoot.DirectoryPath));
            broker.Register(new CalendarEventExportCapabilityHandler(
                sp.GetRequiredService<ReminderAndBriefService>(), dataRoot.DirectoryPath));
            broker.Register(new EmailDraftCapabilityHandler(dataRoot.DirectoryPath));
            broker.Register(new AppLaunchCapabilityHandler(db, dataRoot.DirectoryPath));
            broker.Register(new McpToolCapabilityHandler(sp.GetRequiredService<McpClientService>(), db));
            broker.Register(new FeishuSendMessageCapabilityHandler(sp.GetRequiredService<FeishuAssistantService>()));
            return broker;
        });
        builder.Services.AddSingleton<ContextCaptureService>(sp =>
            new ContextCaptureService(
                () => sp.GetRequiredService<ConfigService>().Config.ScreenAwareness,
                sp.GetRequiredService<EnvironmentDetector>(),
                sp.GetRequiredService<AssistantDatabase>(),
                sp.GetRequiredService<ILocalOcrService>()));
        builder.Services.AddSingleton<SidecarIntegrationService>(sp =>
            new SidecarIntegrationService(
                sp.GetRequiredService<ConfigService>(),
                sp.GetRequiredService<AssistantDatabase>(),
                sp.GetRequiredService<IDataRoot>(),
                getWpfBridge: () =>
                {
                    var bridge = sp.GetRequiredService<InternalApiServer>();
                    return (bridge.ListeningPort, bridge.AuthToken);
                }));
        builder.Services.AddSingleton<LocalRagResourceGovernor>(sp =>
            new LocalRagResourceGovernor(() => sp.GetRequiredService<ConfigService>().Config.LocalRag));
        builder.Services.AddSingleton<ILocalEmbeddingProvider>(sp =>
            new Qwen3EmbeddingProvider(() => sp.GetRequiredService<ConfigService>().Config.LocalRag));
        builder.Services.AddSingleton<ILocalRerankerProvider>(sp =>
            new Qwen3RerankerProvider(() => sp.GetRequiredService<ConfigService>().Config.LocalRag));
        builder.Services.AddSingleton<MemoryCryptoService>(sp =>
            new MemoryCryptoService(sp.GetRequiredService<ISecretStore>()));
        builder.Services.AddSingleton<MemoryVectorIndexService>(sp =>
            new MemoryVectorIndexService(
                sp.GetRequiredService<AssistantDatabase>(),
                sp.GetRequiredService<ILocalEmbeddingProvider>(),
                sp.GetRequiredService<LocalRagResourceGovernor>()));
        builder.Services.AddSingleton<CanonicalMemoryManager>(sp =>
            new CanonicalMemoryManager(
                sp.GetRequiredService<AssistantDatabase>(),
                () => sp.GetRequiredService<SidecarIntegrationService>().Manager,
                httpHandler: null,
                crypto: sp.GetRequiredService<MemoryCryptoService>(),
                vectorIndex: sp.GetRequiredService<MemoryVectorIndexService>(),
                reranker: sp.GetRequiredService<ILocalRerankerProvider>()));
        builder.Services.AddSingleton<LegacyMemoryMigrationService>(sp =>
            new LegacyMemoryMigrationService(
                sp.GetRequiredService<AssistantDatabase>(),
                sp.GetRequiredService<CanonicalMemoryManager>(),
                dataRoot.DirectoryPath));
        builder.Services.AddSingleton<PreferenceExtractionService>(sp =>
            new PreferenceExtractionService(
                sp.GetRequiredService<CanonicalMemoryManager>(),
                sp.GetRequiredService<AssistantDatabase>()));
        builder.Services.AddSingleton<LocalKnowledgeService>(sp =>
            new LocalKnowledgeService(
                sp.GetRequiredService<AssistantDatabase>(),
                sp.GetRequiredService<ILocalEmbeddingProvider>(),
                sp.GetRequiredService<ILocalRerankerProvider>(),
                sp.GetRequiredService<LocalRagResourceGovernor>(),
                () => sp.GetRequiredService<ConfigService>().Config.LocalRag,
                sp.GetRequiredService<EnvironmentDetector>()));
        builder.Services.AddSingleton<InternalApiServer>(sp =>
            new InternalApiServer(
                port: 0,
                stats: null,
                music: null,
                behavior: null,
                pomodoro: null,
                authToken: InternalApiServer.GenerateEphemeralToken(),
                knowledge: sp.GetRequiredService<LocalKnowledgeService>(),
                memory: sp.GetRequiredService<CanonicalMemoryManager>(),
                isWorkModeProvider: () =>
                {
                    var cfg = sp.GetRequiredService<ConfigService>().Config;
                    return !cfg.EnableDesktopPet && !cfg.EnableProactiveChatter;
                }));
        builder.Services.AddSingleton<LocalConnectorService>();
        builder.Services.AddSingleton<WorkflowRecipeService>();
        builder.Services.AddSingleton<ProactiveAutomationService>();
        builder.Services.AddSingleton<DataBackupService>();
        builder.Services.AddSingleton<ContextWindowManager>(sp =>
            new ContextWindowManager(
                sp.GetRequiredService<AssistantDatabase>(),
                sp.GetRequiredService<CanonicalMemoryManager>(),
                dataRoot.DirectoryPath,
                () => sp.GetRequiredService<ConfigService>().Config));
        builder.Services.AddSingleton<SkillEngineService>(_ => new SkillEngineService(dataRoot.DirectoryPath));
        builder.Services.AddSingleton<AgenticToolOrchestrator>();
        builder.Services.AddSingleton<MemoryConsolidationService>();
        builder.Services.AddSingleton<DailyPlannerService>(sp =>
            new DailyPlannerService(
                sp.GetRequiredService<ReminderAndBriefService>(),
                sp.GetRequiredService<LocalConnectorService>(),
                sp.GetRequiredService<CanonicalMemoryManager>(),
                sp.GetRequiredService<CapabilityBroker>(),
                sp.GetRequiredService<BuiltInActivityTrackerService>(),
                sp.GetRequiredService<PolicyEngine>(),
                () => sp.GetRequiredService<ConfigService>().Config));
        builder.Services.AddSingleton<CrossDeviceSyncService>(sp =>
            new CrossDeviceSyncService(
                sp.GetRequiredService<AssistantDatabase>(),
                sp.GetRequiredService<ConfigService>(),
                sp.GetRequiredService<DeviceProfileService>(),
                dataRoot.DirectoryPath,
                sp.GetRequiredService<MemoryCryptoService>()));
        builder.Services.AddSingleton<AntigravityChatService>(sp =>
            new AntigravityChatService(
                () => sp.GetRequiredService<ConfigService>().Config.Antigravity,
                () => sp.GetRequiredService<ConfigService>().Config.ResolveExecutionProfile(),
                sp.GetRequiredService<AssistantDatabase>()));
        builder.Services.AddSingleton<AssistantCoordinator>(sp =>
            new AssistantCoordinator(
                sp.GetRequiredService<ConfigService>(),
                sp.GetRequiredService<AssistantDatabase>(),
                sp.GetRequiredService<PolicyEngine>(),
                sp.GetRequiredService<CapabilityBroker>(),
                sp.GetRequiredService<ReminderAndBriefService>(),
                sp.GetRequiredService<ContextCaptureService>(),
                sp.GetRequiredService<CanonicalMemoryManager>(),
                sp.GetRequiredService<LocalKnowledgeService>(),
                sp.GetRequiredService<LocalConnectorService>(),
                sp.GetRequiredService<WorkflowRecipeService>(),
                sp.GetRequiredService<ContextWindowManager>(),
                sp.GetRequiredService<AntigravityChatService>(),
                sp.GetRequiredService<MemoryConsolidationService>(),
                sp.GetRequiredService<SkillEngineService>(),
                sp.GetRequiredService<DailyPlannerService>(),
                sp.GetRequiredService<FeishuAssistantService>(),
                sp.GetRequiredService<BuiltInActivityTrackerService>(),
                sp.GetRequiredService<CrossDeviceSyncService>(),
                sp.GetRequiredService<PreferenceExtractionService>()));
        builder.Services.AddSingleton<VoiceAssistantSessionService>(sp =>
        {
            var cfg = sp.GetRequiredService<ConfigService>();
            var sidecar = sp.GetRequiredService<SidecarIntegrationService>();
            return new VoiceAssistantSessionService(
                sp.GetRequiredService<AssistantCoordinator>(),
                sp.GetRequiredService<AssistantDatabase>(),
                sp.GetRequiredService<PolicyEngine>(),
                cfg,
                getStt: () =>
                {
                    var vi = cfg.Config.VoiceInput;
                    var profile = cfg.Config.ResolveExecutionProfile();
                    if (string.Equals(vi.SttProvider, "local_whisper", StringComparison.OrdinalIgnoreCase))
                        return new LocalWhisperSttService(() => cfg.Config.VoiceInput.LocalWhisperUrl);
                    // V8.1.1 Round 4 P0-08: Under LocalOnly, ONLY loopback LocalWhisperSttService is permitted;
                    // NEVER select BackendSttService (which forwards to OpenAI Whisper) or cloud STT!
                    if (profile == ExecutionProfile.LocalOnly)
                        return null;
                    var liveStt = sidecar.CreateLiveSttService();
                    if (liveStt != null)
                        return liveStt;
                    if (!vi.Enabled)
                        return null;
                    return vi.SttProvider == "gemini"
                        ? new GeminiSttService(() => cfg.Config.GeminiApiKey)
                        : new WhisperSttService(() => vi.SttApiKey);
                },
                getChat: () => sidecar.CreateLiveChatService());
        });
        builder.Services.AddSingleton<ReminderSchedulerService>(sp =>
            new ReminderSchedulerService(
                sp.GetRequiredService<ReminderAndBriefService>(),
                sp.GetRequiredService<ProactiveAutomationService>(),
                sp.GetRequiredService<MemoryConsolidationService>(),
                sp.GetRequiredService<LocalRagResourceGovernor>(),
                sp.GetRequiredService<ILocalEmbeddingProvider>(),
                sp.GetRequiredService<AssistantDatabase>(),
                sp.GetRequiredService<ContextWindowManager>(),
                sp.GetRequiredService<ConfigService>(),
                sp.GetRequiredService<BuiltInActivityTrackerService>(),
                sp.GetRequiredService<CrossDeviceSyncService>(),
                sp.GetRequiredService<MemoryVectorIndexService>(),
                sp.GetRequiredService<CanonicalMemoryManager>()));
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ReminderSchedulerService>());

        var host = builder.Build();
        host.Start();
        var instance = new AssistantHost(host);
        try
        {
            instance.InternalBridge.StartAsync();
        }
        catch
        {
            // Ephemeral loopback bridge is best-effort in restricted test sandboxes
        }
        AemeathDesktopPet.Services.McpServer.AemeathPetTools.InitializeAssistant(instance);
        try
        {
            // One-time idempotent unification of legacy JSON memory stores -> canonical SQLite assistant.db
            instance.LegacyMigration.RunOnceIfNeeded();
        }
        catch
        {
            // Non-fatal on startup
        }
        instance.Knowledge.EnableLiveWatching();
        instance.Automations.RefreshFolderWatchers();
        return instance;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        AemeathDesktopPet.Services.McpServer.AemeathPetTools.ClearAssistantIfSame(this);
        try
        {
            // Run StopAsync on ThreadPool so WPF DispatcherSynchronizationContext never deadlocks
            Task.Run(async () => await _host.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false))
                .GetAwaiter()
                .GetResult();
        }
        catch
        {
            // Best-effort graceful host shutdown
        }
        _host.Dispose();
    }
}
