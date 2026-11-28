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
    private readonly HashSet<string> _notifiedKeys = new(StringComparer.Ordinal);

    public event Action<ReminderItem>? ReminderDue;

    public ReminderSchedulerService(ReminderAndBriefService reminders)
    {
        _reminders = reminders;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (!stoppingToken.IsCancellationRequested)
        {
            CheckDueReminders(DateTime.UtcNow);
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                    break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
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
    private bool _disposed;

    public IServiceProvider Services => _host.Services;
    public IDataRoot DataRoot => Services.GetRequiredService<IDataRoot>();
    public ConfigService Config => Services.GetRequiredService<ConfigService>();
    public AssistantDatabase Database => Services.GetRequiredService<AssistantDatabase>();
    public PolicyEngine Policy => Services.GetRequiredService<PolicyEngine>();
    public CapabilityBroker Broker => Services.GetRequiredService<CapabilityBroker>();
    public ReminderAndBriefService Reminders => Services.GetRequiredService<ReminderAndBriefService>();
    public ContextCaptureService ContextCapture => Services.GetRequiredService<ContextCaptureService>();
    public CanonicalMemoryManager CanonicalMemory => Services.GetRequiredService<CanonicalMemoryManager>();
    public LocalKnowledgeService Knowledge => Services.GetRequiredService<LocalKnowledgeService>();
    public LocalConnectorService Connectors => Services.GetRequiredService<LocalConnectorService>();
    public SidecarIntegrationService Sidecar => Services.GetRequiredService<SidecarIntegrationService>();
    public VoiceAssistantSessionService VoiceSession => Services.GetRequiredService<VoiceAssistantSessionService>();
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
        builder.Services.AddSingleton<PolicyEngine>();
        builder.Services.AddSingleton<CapabilityBroker>(sp =>
        {
            var db = sp.GetRequiredService<AssistantDatabase>();
            var policy = sp.GetRequiredService<PolicyEngine>();
            var cfg = sp.GetRequiredService<ConfigService>();
            var broker = new CapabilityBroker(db, policy, () => cfg.Config.ResolveExecutionProfile());
            broker.Register(new ScratchNoteCapabilityHandler(db, dataRoot.DirectoryPath));
            return broker;
        });
        builder.Services.AddSingleton<ReminderAndBriefService>();
        builder.Services.AddSingleton<ContextCaptureService>(sp =>
            new ContextCaptureService(
                () => sp.GetRequiredService<ConfigService>().Config.ScreenAwareness,
                sp.GetRequiredService<EnvironmentDetector>(),
                sp.GetRequiredService<AssistantDatabase>()));
        builder.Services.AddSingleton<CanonicalMemoryManager>(sp =>
            new CanonicalMemoryManager(sp.GetRequiredService<AssistantDatabase>()));
        builder.Services.AddSingleton<LocalKnowledgeService>();
        builder.Services.AddSingleton<LocalConnectorService>();
        builder.Services.AddSingleton<SidecarIntegrationService>();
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
                sp.GetRequiredService<LocalConnectorService>()));
        builder.Services.AddSingleton<VoiceAssistantSessionService>(sp =>
            new VoiceAssistantSessionService(
                sp.GetRequiredService<AssistantCoordinator>(),
                sp.GetRequiredService<AssistantDatabase>(),
                sp.GetRequiredService<PolicyEngine>(),
                sp.GetRequiredService<ConfigService>(),
                getStt: () => sp.GetRequiredService<SidecarIntegrationService>().CreateLiveSttService(),
                getChat: () => sp.GetRequiredService<SidecarIntegrationService>().CreateLiveChatService()));
        builder.Services.AddSingleton<ReminderSchedulerService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ReminderSchedulerService>());

        var host = builder.Build();
        host.Start();
        return new AssistantHost(host);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            _host.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        }
        catch
        {
            // Best-effort graceful host shutdown
        }
        _host.Dispose();
    }
}
