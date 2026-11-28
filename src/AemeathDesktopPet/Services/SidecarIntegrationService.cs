using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Host-level coordinator governing live lifecycle, Bearer authentication, config sync,
/// and strict ExecutionProfile isolation for the optional Python FastAPI/LangGraph sidecar.
/// </summary>
public sealed class SidecarIntegrationService : IDisposable
{
    private readonly ConfigService _config;
    private readonly AssistantDatabase _db;
    private readonly IDataRoot _dataRoot;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private BackendProcessManager? _manager;
    private SidecarHealthSnapshot _health = new(false, false, false, false, false, 0, false,
        "Not started (Local-Only profile guarantees zero external egress)");
    private bool _disposed;

    public BackendProcessManager? Manager => _manager;
    public SidecarHealthSnapshot Health => _health;

    public event Action<SidecarHealthSnapshot>? HealthChanged;

    public SidecarIntegrationService(
        ConfigService config,
        AssistantDatabase db,
        IDataRoot dataRoot)
    {
        _config = config;
        _db = db;
        _dataRoot = dataRoot;
    }

    public async Task<SidecarHealthSnapshot> StartOrReconnectAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            var profile = _config.Config.ResolveExecutionProfile();
            if (profile == ExecutionProfile.LocalOnly)
            {
                await StopCoreAsync();
                UpdateHealth(new SidecarHealthSnapshot(
                    false, false, false, false, false, 0, false,
                    "Blocked by Local-Only profile — switch to Hybrid or Cloud to start Python sidecar"));
                _db.AppendAudit("sidecar", "start", "denied", "Local-Only profile blocks sidecar launch");
                return _health;
            }

            if (_manager is { IsRunning: true, IsReady: true })
            {
                await _manager.SyncConfigAsync(_config.Config, ct);
                var snap = await _manager.ProbeReadinessAsync(ct);
                UpdateHealth(snap);
                return snap;
            }

            await StopCoreAsync();

            var cfgCopy = _config.Config.Backend;
            _manager = new BackendProcessManager(cfgCopy, () => _config.Config, _dataRoot.DirectoryPath);
            _manager.BackendReady += (_, _) =>
            {
                _ = Task.Run(async () =>
                {
                    if (_manager != null)
                    {
                        await _manager.SyncConfigAsync(_config.Config);
                        var snap = await _manager.ProbeReadinessAsync();
                        UpdateHealth(snap);
                    }
                });
            };
            _manager.BackendCrashed += (_, err) =>
            {
                UpdateHealth(new SidecarHealthSnapshot(
                    false, false, false, true, false, cfgCopy.Port, false,
                    $"Sidecar error: {err}"));
            };

            await _manager.StartAsync();
            var probed = await _manager.ProbeReadinessAsync(ct);
            if (probed.IsLive)
                await _manager.SyncConfigAsync(_config.Config, ct);

            UpdateHealth(probed);
            _db.AppendAudit("sidecar", "start", probed.IsLive ? "completed" : "failed", probed.StatusSummary);
            return probed;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task<SidecarHealthSnapshot> StopAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopCoreAsync();
            var profile = _config.Config.ResolveExecutionProfile();
            var summary = profile == ExecutionProfile.LocalOnly
                ? "Stopped (Local-Only profile guarantees zero external egress)"
                : "Sidecar stopped";
            UpdateHealth(new SidecarHealthSnapshot(false, false, false, false, false, 0, false, summary));
            _db.AppendAudit("sidecar", "stop", "completed", summary);
            return _health;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task EnforceExecutionProfileAsync(ExecutionProfile profile)
    {
        if (profile == ExecutionProfile.LocalOnly && _manager != null)
        {
            await StopAsync();
        }
        else if (profile == ExecutionProfile.LocalOnly)
        {
            UpdateHealth(new SidecarHealthSnapshot(
                false, false, false, false, false, 0, false,
                "Not started (Local-Only profile guarantees zero external egress)"));
        }
    }

    public async Task<SidecarHealthSnapshot> ProbeAsync(CancellationToken ct = default)
    {
        if (_manager == null)
        {
            var profile = _config.Config.ResolveExecutionProfile();
            var summary = profile == ExecutionProfile.LocalOnly
                ? "Not started (Local-Only profile guarantees zero external egress)"
                : "Sidecar not running — click Start Sidecar to connect";
            UpdateHealth(new SidecarHealthSnapshot(false, false, false, false, false, 0, false, summary));
            return _health;
        }

        var snap = await _manager.ProbeReadinessAsync(ct);
        UpdateHealth(snap);
        return snap;
    }

    public IChatService? CreateLiveChatService(Func<AemeathStats>? statsProvider = null)
    {
        if (_manager is not { IsReady: true })
            return null;
        if (_config.Config.ResolveExecutionProfile() == ExecutionProfile.LocalOnly)
            return null;

        if (string.IsNullOrEmpty(_config.Config.AgentThreadId))
        {
            _config.Config.AgentThreadId = Guid.NewGuid().ToString("N")[..12];
            _config.Save();
        }

        return new BackendAgentService(
            _manager,
            statsProvider ?? (() => new AemeathStats()),
            _config.Config.AgentThreadId);
    }

    public ISpeechToTextService? CreateLiveSttService()
    {
        if (_manager is not { IsReady: true })
            return null;
        return new BackendSttService(_manager);
    }

    private async Task StopCoreAsync()
    {
        if (_manager != null)
        {
            await _manager.StopAsync();
            _manager.Dispose();
            _manager = null;
        }
    }

    private void UpdateHealth(SidecarHealthSnapshot next)
    {
        _health = next;
        HealthChanged?.Invoke(next);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            StopCoreAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // Best-effort cleanup
        }
        _lifecycleLock.Dispose();
    }
}
