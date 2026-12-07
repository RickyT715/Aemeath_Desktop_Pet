using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Manages the Python FastAPI backend process lifecycle.
/// Auto-detects bundled exe vs dev mode, issues per-launch ephemeral auth tokens,
/// monitors readiness, and handles crash recovery.
/// </summary>
public class BackendProcessManager : IDisposable
{
    private readonly Models.BackendConfig _config;
    private readonly Func<Models.AppConfig?>? _getAppConfig;
    private readonly Func<(int Port, string Token)>? _getWpfBridge;
    private readonly string _dataDir;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Queue<string> _recentStderr = new();
    private readonly object _stderrLock = new();
    private Process? _process;
    private CancellationTokenSource? _cts;
    private int _crashCount;
    private bool _disposed;

    public bool IsReady { get; private set; }
    public bool IsLive { get; private set; }
    public bool IsDegraded { get; private set; }
    public bool IsRunning => _process is { HasExited: false };
    public int? ProcessId => _process is { HasExited: false } p ? p.Id : null;
    public int Port => _config.Port;
    public string AuthToken { get; private set; } = "";
    public string? LastError { get; private set; }

    /// <summary>
    /// V8.1.1 NEW-1: Provider actually instantiated by the live Sidecar agent, reported by Sidecar `/health`
    /// and `/v1/readiness` ("ollama", "claude", "gemini", "proxy", or "none"). Fail-closed to "none".
    /// </summary>
    public string EffectiveProvider { get; private set; } = "none";

    /// <summary>
    /// V8.1.1 NEW-1: Base URL reported by the live Sidecar `/health` and `/v1/readiness` endpoints.
    /// </summary>
    public string EffectiveLlmBaseUrl { get; private set; } = "";

    /// <summary>
    /// V8.1.1 NEW-1: True ONLY when the live Sidecar truthfully reported provider == "ollama"
    /// AND a verified loopback llm_base_url (127.0.0.0/8, ::1, localhost). Otherwise treated as CloudLlm!
    /// </summary>
    public bool IsVerifiedLocalOllama =>
        string.Equals(EffectiveProvider, "ollama", StringComparison.OrdinalIgnoreCase)
        && OllamaChatService.IsLoopbackEndpoint(EffectiveLlmBaseUrl);

    public IReadOnlyList<string> RecentStderrLines
    {
        get { lock (_stderrLock) return _recentStderr.ToList(); }
    }

    public event EventHandler? BackendReady;
    public event EventHandler<string>? BackendCrashed;

    public BackendProcessManager(
        Models.BackendConfig config,
        Func<Models.AppConfig?>? getAppConfig = null,
        string? dataDir = null,
        HttpMessageHandler? httpHandler = null,
        Func<(int Port, string Token)>? getWpfBridge = null)
    {
        _config = config;
        _getAppConfig = getAppConfig;
        _getWpfBridge = getWpfBridge;
        _dataDir = AppDataRoot.ResolveDataDirectory(dataDir);
        _ownsHttp = httpHandler == null;
        // V8.1.1 B6: Disable auto-redirects on WPF -> Sidecar loopback HTTP client (/config/sync carries secrets!)
        _http = httpHandler != null
            ? new HttpClient(httpHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(5) }
            : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(5) };
    }

    /// <summary>
    /// Queries Sidecar `GET /health` to refresh the live agent's actual provider and LLM base URL.
    /// Fail-closed: resets EffectiveProvider to "none" on error or missing fields.
    /// </summary>
    public async Task<(string Provider, string LlmBaseUrl)> RefreshHealthProviderAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Get,
                $"http://127.0.0.1:{_config.Port}/health");
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                EffectiveProvider = "none";
                EffectiveLlmBaseUrl = "";
                return (EffectiveProvider, EffectiveLlmBaseUrl);
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            ApplyReportedProvider(doc.RootElement);
            return (EffectiveProvider, EffectiveLlmBaseUrl);
        }
        catch
        {
            EffectiveProvider = "none";
            EffectiveLlmBaseUrl = "";
            return (EffectiveProvider, EffectiveLlmBaseUrl);
        }
    }

    internal void MarkReadyForTesting(string? authToken = null, bool isDegraded = false)
    {
        IsLive = true;
        IsReady = true;
        IsDegraded = isDegraded;
        if (authToken != null)
            AuthToken = authToken;
    }

    private void ApplyReportedProvider(JsonElement root)
    {
        var provider = root.TryGetProperty("provider", out var p) && p.ValueKind == JsonValueKind.String
            ? (p.GetString() ?? "").Trim().ToLowerInvariant()
            : "";
        var baseUrl = root.TryGetProperty("llm_base_url", out var u) && u.ValueKind == JsonValueKind.String
            ? (u.GetString() ?? "").Trim()
            : "";

        EffectiveProvider = string.IsNullOrWhiteSpace(provider) ? "none" : provider;
        EffectiveLlmBaseUrl = baseUrl;
    }

    public async Task StartAsync()
    {
        _cts = new CancellationTokenSource();
        _crashCount = 0;
        AuthToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        await LaunchProcessAsync();
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        IsReady = false;
        IsLive = false;
        IsDegraded = false;
        EffectiveProvider = "none";
        EffectiveLlmBaseUrl = "";

        if (_process is { HasExited: false })
        {
            // Try graceful authenticated shutdown first
            try
            {
                using var req = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"http://127.0.0.1:{_config.Port}/v1/runtime/shutdown");
                if (!string.IsNullOrEmpty(AuthToken))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AuthToken);
                }

                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                var exited = _process.WaitForExit(5000);
                if (!exited)
                    _process.Kill(entireProcessTree: true);
            }
            catch
            {
                try
                {
                    _process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Process already exited
                }
            }
        }

        _process?.Dispose();
        _process = null;
    }

    private async Task LaunchProcessAsync()
    {
        var (fileName, arguments) = ResolveStartInfo();

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = ResolveWorkingDirectory(fileName)
        };

        psi.EnvironmentVariables["AEMEATH_PORT"] = _config.Port.ToString();
        var bridge = _getWpfBridge?.Invoke() ?? (_config.InternalPort, "");
        psi.EnvironmentVariables["AEMEATH_WPF_INTERNAL_PORT"] =
            (bridge.Item1 > 0 ? bridge.Item1 : _config.InternalPort).ToString();
        if (!string.IsNullOrEmpty(bridge.Item2))
            psi.EnvironmentVariables["AEMEATH_WPF_INTERNAL_TOKEN"] = bridge.Item2;
        psi.EnvironmentVariables["AEMEATH_AUTH_TOKEN"] = AuthToken;
        psi.EnvironmentVariables["AEMEATH_DATA_DIR"] = _dataDir;

        var appConfig = _getAppConfig?.Invoke();
        if (appConfig != null)
        {
            psi.EnvironmentVariables["AEMEATH_AI_PROVIDER"] = appConfig.AiProvider;
            psi.EnvironmentVariables["AEMEATH_EXECUTION_PROFILE"] = appConfig.ExecutionProfile;
            if (!string.IsNullOrEmpty(appConfig.ApiKey))
                psi.EnvironmentVariables["AEMEATH_ANTHROPIC_API_KEY"] = appConfig.ApiKey;
            if (!string.IsNullOrEmpty(appConfig.GeminiApiKey))
                psi.EnvironmentVariables["AEMEATH_GOOGLE_API_KEY"] = appConfig.GeminiApiKey;
            if (!string.IsNullOrEmpty(appConfig.ProxyBaseUrl))
                psi.EnvironmentVariables["AEMEATH_PROXY_BASE_URL"] = appConfig.ProxyBaseUrl;
            if (!string.IsNullOrEmpty(appConfig.OllamaChatBaseUrl))
                psi.EnvironmentVariables["AEMEATH_OLLAMA_CHAT_BASE_URL"] = appConfig.OllamaChatBaseUrl;
            if (!string.IsNullOrEmpty(appConfig.OllamaChatModel))
                psi.EnvironmentVariables["AEMEATH_OLLAMA_CHAT_MODEL"] = appConfig.OllamaChatModel;
            if (!string.IsNullOrEmpty(appConfig.VoiceInput.SttApiKey))
                psi.EnvironmentVariables["AEMEATH_OPENAI_API_KEY"] = appConfig.VoiceInput.SttApiKey;
            psi.EnvironmentVariables["AEMEATH_PERSONA_PROMPT"] =
                PersonaService.BuildStablePersonaPrompt(appConfig.Persona, appConfig.CatName);
        }

        if (!string.IsNullOrEmpty(_config.TavilyApiKey))
            psi.EnvironmentVariables["AEMEATH_TAVILY_API_KEY"] = _config.TavilyApiKey;
        if (!string.IsNullOrEmpty(_config.OpenWeatherMapApiKey))
            psi.EnvironmentVariables["AEMEATH_OPENWEATHER_API_KEY"] = _config.OpenWeatherMapApiKey;

        try
        {
            _process = Process.Start(psi);
            if (_process == null)
            {
                LastError = "Failed to start backend process";
                BackendCrashed?.Invoke(this, LastError);
                return;
            }

            _process.EnableRaisingEvents = true;
            _process.Exited += OnProcessExited;

            // Drain both stdout and stderr asynchronously so OS pipe buffers never deadlock
            _ = ReadOutputAsync(_process);
            _ = ReadStderrAsync(_process);

            // Poll readiness endpoint
            await PollHealthAsync();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            BackendCrashed?.Invoke(this, LastError);
        }
    }

    public async Task<Models.SidecarHealthSnapshot> ProbeReadinessAsync(CancellationToken ct = default)
    {
        if (_process is not { HasExited: false })
        {
            return new Models.SidecarHealthSnapshot(
                false, false, false, false, false, _config.Port, false,
                "Sidecar stopped");
        }

        try
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Get,
                $"http://127.0.0.1:{_config.Port}/v1/readiness");
            if (!string.IsNullOrEmpty(AuthToken))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AuthToken);

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new Models.SidecarHealthSnapshot(
                    true, false, false, true, false, _config.Port, !string.IsNullOrEmpty(AuthToken),
                    $"Sidecar HTTP {(int)resp.StatusCode}");
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var agentReady = doc.RootElement.TryGetProperty("agent_ready", out var ar) && ar.GetBoolean();
            if (doc.RootElement.TryGetProperty("provider", out _))
                ApplyReportedProvider(doc.RootElement);
            else
                await RefreshHealthProviderAsync(ct).ConfigureAwait(false);
            IsLive = true;
            IsReady = true;
            IsDegraded = !agentReady;

            var summary = agentReady
                ? $"Ready on 127.0.0.1:{_config.Port} (Bearer auth active, agent ready)"
                : $"Live (degraded: no cloud key) on 127.0.0.1:{_config.Port} (Bearer auth active)";

            return new Models.SidecarHealthSnapshot(
                true, true, true, !agentReady, agentReady, _config.Port, !string.IsNullOrEmpty(AuthToken), summary);
        }
        catch (Exception ex)
        {
            return new Models.SidecarHealthSnapshot(
                true, false, false, true, false, _config.Port, !string.IsNullOrEmpty(AuthToken),
                $"Probe failed: {ex.Message}");
        }
    }

    public async Task<bool> SyncConfigAsync(
        Models.AppConfig cfg,
        CancellationToken ct = default,
        int? wpfBridgePort = null,
        string? wpfBridgeToken = null)
    {
        if (!IsReady && !IsLive)
            return false;

        // V8.1.1 NEW-1: Invalidate cached local-Ollama status BEFORE pushing /config/sync
        // so concurrent turns fail closed as CloudLlm until /health confirms the rebuilt provider.
        EffectiveProvider = "none";
        EffectiveLlmBaseUrl = "";

        try
        {
            var payload = new
            {
                ai_provider = cfg.AiProvider,
                execution_profile = cfg.ExecutionProfile,
                anthropic_api_key = cfg.ApiKey,
                google_api_key = cfg.GeminiApiKey,
                openai_api_key = cfg.VoiceInput.SttApiKey,
                tavily_api_key = cfg.Backend.TavilyApiKey,
                openweather_api_key = cfg.Backend.OpenWeatherMapApiKey,
                vision_provider = cfg.ScreenAwareness.VisionProvider,
                ollama_base_url = cfg.ScreenAwareness.OllamaBaseUrl,
                ollama_model_name = cfg.ScreenAwareness.OllamaModelName,
                ollama_chat_base_url = cfg.OllamaChatBaseUrl,
                ollama_chat_model = cfg.OllamaChatModel,
                proxy_base_url = cfg.ProxyBaseUrl,
                persona_prompt = PersonaService.BuildStablePersonaPrompt(cfg.Persona, cfg.CatName),
                wpf_internal_port = wpfBridgePort,
                wpf_internal_token = wpfBridgeToken
            };
            var json = JsonSerializer.Serialize(payload);
            using var req = new HttpRequestMessage(
                HttpMethod.Post,
                $"http://127.0.0.1:{_config.Port}/config/sync")
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrEmpty(AuthToken))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AuthToken);

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return false;
            await RefreshHealthProviderAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string? LocatePythonBackendDirectory()
    {
        var roots = new[] { AppDomain.CurrentDomain.BaseDirectory, Environment.CurrentDirectory };
        foreach (var start in roots)
        {
            var dir = start;
            for (var depth = 0; depth < 7 && !string.IsNullOrEmpty(dir); depth++)
            {
                var candidate = Path.Combine(dir, "python-backend");
                if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "pyproject.toml")))
                    return candidate;
                dir = Directory.GetParent(dir)?.FullName;
            }
        }
        return null;
    }

    private string ResolveWorkingDirectory(string fileName)
    {
        var backendDir = LocatePythonBackendDirectory();
        if (!string.IsNullOrEmpty(backendDir))
            return backendDir;

        if (Path.IsPathRooted(fileName))
            return Path.GetDirectoryName(fileName) ?? AppDomain.CurrentDomain.BaseDirectory;

        return AppDomain.CurrentDomain.BaseDirectory;
    }

    private (string fileName, string arguments) ResolveStartInfo()
    {
        var mode = _config.Mode;
        var portArgs = $"--host 127.0.0.1 --port {_config.Port}";
        var backendDir = LocatePythonBackendDirectory();

        if (mode == "auto" || mode == "bundled")
        {
            var bundledPath = Path.Combine(
                backendDir ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "python-backend"),
                "dist", "aemeath-agent", "aemeath-agent.exe");

            if (File.Exists(bundledPath) || mode == "bundled")
                return (bundledPath, portArgs);
        }

        // Prefer project-local clean virtualenv python if configured PythonPath is default "python"
        var pythonExe = _config.PythonPath;
        if (!string.IsNullOrEmpty(backendDir) &&
            (string.IsNullOrWhiteSpace(pythonExe) ||
             string.Equals(pythonExe, "python", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(pythonExe, "python3", StringComparison.OrdinalIgnoreCase)))
        {
            var venvPython = Path.Combine(backendDir, ".venv", "Scripts", "python.exe");
            if (File.Exists(venvPython))
                pythonExe = venvPython;
        }

        return (pythonExe, $"-m aemeath_agent.main {portArgs}");
    }

    private async Task ReadStderrAsync(Process process)
    {
        try
        {
            while (!process.HasExited && _cts is { IsCancellationRequested: false })
            {
                var line = await process.StandardError.ReadLineAsync();
                if (line == null)
                    break;
                lock (_stderrLock)
                {
                    if (_recentStderr.Count >= 40)
                        _recentStderr.Dequeue();
                    _recentStderr.Enqueue(line);
                }
            }
        }
        catch
        {
            // Process exited
        }
    }

    private async Task ReadOutputAsync(Process process)
    {
        try
        {
            // Keep draining stdout continuously until process exit so Windows 4 KB pipe buffer never deadlocks
            while (_cts is { IsCancellationRequested: false })
            {
                var line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                if (line == null)
                    break;
            }
        }
        catch
        {
            // Process exited or stream closed
        }
    }

    private async Task PollHealthAsync()
    {
        var delays = new[] { 200, 400, 800, 1600, 3200, 5000, 10000, 10000, 10000, 10000 };

        foreach (var delay in delays)
        {
            if (_cts is { IsCancellationRequested: true } || _process is not { HasExited: false })
                return;

            try
            {
                await Task.Delay(delay, _cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
                if (_process is not { HasExited: false })
                    return;

                using var req = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"http://127.0.0.1:{_config.Port}/v1/readiness");
                if (!string.IsNullOrEmpty(AuthToken))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AuthToken);
                }

                using var response = await _http.SendAsync(req, _cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(body);
                    var agentReady = doc.RootElement.TryGetProperty("agent_ready", out var ar) && ar.GetBoolean();
                    if (doc.RootElement.TryGetProperty("provider", out _))
                        ApplyReportedProvider(doc.RootElement);
                    else
                        await RefreshHealthProviderAsync(_cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
                    IsLive = true;
                    IsDegraded = !agentReady;
                    IsReady = true;
                    LastError = agentReady ? null : "Backend live in degraded mode";
                    BackendReady?.Invoke(this, EventArgs.Empty);
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                // Keep polling
            }
        }

        LastError = "Backend failed readiness check after all retries";
        BackendCrashed?.Invoke(this, LastError);
    }

    private async void OnProcessExited(object? sender, EventArgs e)
    {
        try
        {
            IsReady = false;
            IsLive = false;
            EffectiveProvider = "none";
            EffectiveLlmBaseUrl = "";
            _crashCount++;

            var exitCode = -1;
            try
            {
                if (sender is Process proc && proc.HasExited)
                    exitCode = proc.ExitCode;
            }
            catch
            {
                // Process already disposed
            }

            LastError = $"Backend process exited with code {exitCode}";

            if (_cts is { IsCancellationRequested: true } || _disposed)
                return;

            if (_crashCount <= _config.MaxRetries)
            {
                BackendCrashed?.Invoke(this, $"{LastError} (retry {_crashCount}/{_config.MaxRetries})");

                await Task.Delay(5000, _cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
                _process?.Dispose();
                _process = null;
                await LaunchProcessAsync().ConfigureAwait(false);
            }
            else
            {
                BackendCrashed?.Invoke(this, $"{LastError} (max retries exceeded)");
            }
        }
        catch
        {
            // Never allow unhandled exception out of async void process exit handler
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _cts?.Cancel();
        _cts?.Dispose();

        if (_process is { HasExited: false })
        {
            try
            { _process.Kill(entireProcessTree: true); }
            catch { }
        }
        _process?.Dispose();
        if (_ownsHttp)
            _http.Dispose();
        GC.SuppressFinalize(this);
    }
}
