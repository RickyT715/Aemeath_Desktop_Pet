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
    private readonly Func<(int Port, string Token)>? _getWpfBridge;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private BackendProcessManager? _manager;
    private BackendAgentService? _cachedChatService;
    private BackendSttService? _cachedSttService;
    private SidecarHealthSnapshot _health = new(false, false, false, false, false, 0, false,
        "Not started (Local-Only profile guarantees zero external egress)");
    private bool _disposed;

    public BackendProcessManager? Manager => _manager;
    public SidecarHealthSnapshot Health => _health;

    public event Action<SidecarHealthSnapshot>? HealthChanged;

    public SidecarIntegrationService(
        ConfigService config,
        AssistantDatabase db,
        IDataRoot dataRoot,
        Func<(int Port, string Token)>? getWpfBridge = null)
    {
        _config = config;
        _db = db;
        _dataRoot = dataRoot;
        _getWpfBridge = getWpfBridge;
    }

    private Task<bool> SyncManagerConfigAsync(BackendProcessManager mgr, CancellationToken ct = default)
    {
        int? bridgePort = null;
        string? bridgeToken = null;
        if (_getWpfBridge != null)
        {
            var (port, token) = _getWpfBridge();
            if (port > 0)
            {
                bridgePort = port;
                bridgeToken = token;
            }
        }
        return mgr.SyncConfigAsync(_config.Config, ct, bridgePort, bridgeToken);
    }

    public async Task<SidecarHealthSnapshot> StartOrReconnectAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var profile = _config.Config.ResolveExecutionProfile();
            if (profile == ExecutionProfile.LocalOnly)
            {
                await StopCoreAsync().ConfigureAwait(false);
                UpdateHealth(new SidecarHealthSnapshot(
                    false, false, false, false, false, 0, false,
                    "Blocked by Local-Only profile — switch to Hybrid or Cloud to start Python sidecar"));
                _db.AppendAudit("sidecar", "start", "denied", "Local-Only profile blocks sidecar launch");
                return _health;
            }

            if (_manager is { IsRunning: true, IsReady: true })
            {
                await SyncManagerConfigAsync(_manager, ct).ConfigureAwait(false);
                var snap = await _manager.ProbeReadinessAsync(ct).ConfigureAwait(false);
                UpdateHealth(snap);
                return snap;
            }

            await StopCoreAsync().ConfigureAwait(false);

            var cfgCopy = _config.Config.Backend;
            var mgr = new BackendProcessManager(
                cfgCopy,
                () => _config.Config,
                _dataRoot.DirectoryPath,
                httpHandler: null,
                getWpfBridge: _getWpfBridge);
            _manager = mgr;
            mgr.BackendReady += (_, _) =>
            {
                _ = Task.Run(async () =>
                {
                    if (ReferenceEquals(_manager, mgr) && mgr.IsRunning)
                    {
                        await SyncManagerConfigAsync(mgr).ConfigureAwait(false);
                        var snap = await mgr.ProbeReadinessAsync().ConfigureAwait(false);
                        if (ReferenceEquals(_manager, mgr))
                            UpdateHealth(snap);
                    }
                });
            };
            mgr.BackendCrashed += (_, err) =>
            {
                if (ReferenceEquals(_manager, mgr))
                {
                    UpdateHealth(new SidecarHealthSnapshot(
                        false, false, false, true, false, cfgCopy.Port, false,
                        $"Sidecar error: {err}"));
                }
            };

            await mgr.StartAsync().ConfigureAwait(false);
            var probed = await mgr.ProbeReadinessAsync(ct).ConfigureAwait(false);
            if (probed.IsLive)
                await SyncManagerConfigAsync(mgr, ct).ConfigureAwait(false);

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
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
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
            await StopAsync().ConfigureAwait(false);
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
        var mgr = _manager;
        if (mgr == null)
        {
            var profile = _config.Config.ResolveExecutionProfile();
            var summary = profile == ExecutionProfile.LocalOnly
                ? "Not started (Local-Only profile guarantees zero external egress)"
                : "Sidecar not running — click Start Sidecar to connect";
            UpdateHealth(new SidecarHealthSnapshot(false, false, false, false, false, 0, false, summary));
            return _health;
        }

        var snap = await mgr.ProbeReadinessAsync(ct).ConfigureAwait(false);
        UpdateHealth(snap);
        return snap;
    }

    public IChatService? CreateLiveChatService(
        Func<AemeathStats>? statsProvider = null,
        string? threadId = null)
    {
        var mgr = _manager;
        if (mgr is not { IsReady: true, IsDegraded: false })
            return null;
        if (_config.Config.ResolveExecutionProfile() == ExecutionProfile.LocalOnly)
            return null;

        bool IsWorkMode() => !_config.Config.EnableDesktopPet && !_config.Config.EnableProactiveChatter;
        // V8.1.1 NEW-1: Treat Sidecar as local_ollama ONLY when its live /health / /v1/readiness
        // truthfully reported provider == "ollama" with a verified loopback llm_base_url!
        string ResolveDestination() => mgr.IsVerifiedLocalOllama ? "local_ollama" : "cloud_llm";

        // V8.1 P0-04: when caller supplies an explicit WPF threadId, return a thread-scoped BackendAgentService
        // instead of reusing one shared fixed _threadId across distinct WPF threads!
        if (!string.IsNullOrWhiteSpace(threadId))
        {
            return new BackendAgentService(
                mgr,
                statsProvider ?? (() => new AemeathStats()),
                threadId.Trim(),
                httpHandler: null,
                isWorkModeProvider: IsWorkMode,
                destinationProvider: ResolveDestination);
        }

        if (_cachedChatService != null)
            return _cachedChatService;

        if (string.IsNullOrEmpty(_config.Config.AgentThreadId))
        {
            _config.Config.AgentThreadId = Guid.NewGuid().ToString("N")[..12];
            _config.Save();
        }

        _cachedChatService = new BackendAgentService(
            mgr,
            statsProvider ?? (() => new AemeathStats()),
            _config.Config.AgentThreadId,
            httpHandler: null,
            isWorkModeProvider: IsWorkMode,
            destinationProvider: ResolveDestination);
        return _cachedChatService;
    }

    public ISpeechToTextService? CreateLiveSttService()
    {
        // V8.1.1 Round 4 P0-08: Never expose sidecar cloud Whisper STT under LocalOnly profile!
        if (_config.Config.ResolveExecutionProfile() == ExecutionProfile.LocalOnly)
            return null;

        var mgr = _manager;
        if (mgr is not { IsReady: true })
            return null;

        _cachedSttService ??= new BackendSttService(mgr, () => _config.Config.ResolveExecutionProfile());
        return _cachedSttService;
    }

    private async Task StopCoreAsync()
    {
        _cachedChatService = null;
        _cachedSttService = null;
        var mgr = _manager;
        _manager = null;
        if (mgr != null)
        {
            await mgr.StopAsync().ConfigureAwait(false);
            mgr.Dispose();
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
            // Execute off WPF SynchronizationContext to prevent UI-thread deadlock on exit
            Task.Run(async () => await StopCoreAsync().ConfigureAwait(false))
                .GetAwaiter()
                .GetResult();
        }
        catch
        {
            // Best-effort cleanup
        }
        _lifecycleLock.Dispose();
    }
}
