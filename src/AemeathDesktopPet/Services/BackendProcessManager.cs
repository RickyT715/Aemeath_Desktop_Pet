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
    private readonly string _dataDir;
    private readonly HttpClient _http;
    private Process? _process;
    private CancellationTokenSource? _cts;
    private int _crashCount;
    private bool _disposed;

    public bool IsReady { get; private set; }
    public bool IsLive { get; private set; }
    public bool IsDegraded { get; private set; }
    public int Port => _config.Port;
    public string AuthToken { get; private set; } = "";
    public string? LastError { get; private set; }

    public event EventHandler? BackendReady;
    public event EventHandler<string>? BackendCrashed;

    public BackendProcessManager(
        Models.BackendConfig config,
        Func<Models.AppConfig?>? getAppConfig = null,
        string? dataDir = null)
    {
        _config = config;
        _getAppConfig = getAppConfig;
        _dataDir = AppDataRoot.ResolveDataDirectory(dataDir);
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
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

                await _http.SendAsync(req);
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
        psi.EnvironmentVariables["AEMEATH_WPF_INTERNAL_PORT"] = _config.InternalPort.ToString();
        psi.EnvironmentVariables["AEMEATH_AUTH_TOKEN"] = AuthToken;
        psi.EnvironmentVariables["AEMEATH_DATA_DIR"] = _dataDir;

        var appConfig = _getAppConfig?.Invoke();
        if (appConfig != null)
        {
            psi.EnvironmentVariables["AEMEATH_AI_PROVIDER"] = appConfig.AiProvider;
            if (!string.IsNullOrEmpty(appConfig.ApiKey))
                psi.EnvironmentVariables["AEMEATH_ANTHROPIC_API_KEY"] = appConfig.ApiKey;
            if (!string.IsNullOrEmpty(appConfig.GeminiApiKey))
                psi.EnvironmentVariables["AEMEATH_GOOGLE_API_KEY"] = appConfig.GeminiApiKey;
            if (!string.IsNullOrEmpty(appConfig.ProxyBaseUrl))
                psi.EnvironmentVariables["AEMEATH_PROXY_BASE_URL"] = appConfig.ProxyBaseUrl;
            if (!string.IsNullOrEmpty(appConfig.VoiceInput.SttApiKey))
                psi.EnvironmentVariables["AEMEATH_OPENAI_API_KEY"] = appConfig.VoiceInput.SttApiKey;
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

            // Read stdout for READY signal
            _ = ReadOutputAsync(_process);

            // Poll readiness endpoint
            await PollHealthAsync();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            BackendCrashed?.Invoke(this, LastError);
        }
    }

    private string ResolveWorkingDirectory(string fileName)
    {
        if (Path.IsPathRooted(fileName))
        {
            return Path.GetDirectoryName(fileName) ?? AppDomain.CurrentDomain.BaseDirectory;
        }

        var devBackendDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "python-backend");
        if (Directory.Exists(devBackendDir))
            return devBackendDir;

        return AppDomain.CurrentDomain.BaseDirectory;
    }

    private (string fileName, string arguments) ResolveStartInfo()
    {
        var mode = _config.Mode;
        var portArgs = $"--host 127.0.0.1 --port {_config.Port}";

        if (mode == "auto")
        {
            var bundledPath = Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory,
                "python-backend", "dist", "aemeath-agent", "aemeath-agent.exe");

            if (File.Exists(bundledPath))
                return (bundledPath, portArgs);

            return (_config.PythonPath, $"-m aemeath_agent.main {portArgs}");
        }

        if (mode == "bundled")
        {
            var bundledPath = Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory,
                "python-backend", "dist", "aemeath-agent", "aemeath-agent.exe");
            return (bundledPath, portArgs);
        }

        return (_config.PythonPath, $"-m aemeath_agent.main {portArgs}");
    }

    private async Task ReadOutputAsync(Process process)
    {
        try
        {
            while (!process.HasExited && _cts is { IsCancellationRequested: false })
            {
                var line = await process.StandardOutput.ReadLineAsync();
                if (line == null)
                    break;

                if (line.StartsWith("READY:", StringComparison.Ordinal))
                {
                    break;
                }
            }
        }
        catch
        {
            // Process exited
        }
    }

    private async Task PollHealthAsync()
    {
        var delays = new[] { 200, 400, 800, 1600, 3200, 5000, 10000, 10000, 10000, 10000 };

        foreach (var delay in delays)
        {
            if (_cts is { IsCancellationRequested: true })
                return;

            try
            {
                await Task.Delay(delay, _cts?.Token ?? CancellationToken.None);
                using var req = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"http://127.0.0.1:{_config.Port}/v1/readiness");
                if (!string.IsNullOrEmpty(AuthToken))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AuthToken);
                }

                var response = await _http.SendAsync(req);
                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(body);
                    var agentReady = doc.RootElement.TryGetProperty("agent_ready", out var ar) && ar.GetBoolean();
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
        IsReady = false;
        _crashCount++;

        var exitCode = _process?.ExitCode ?? -1;
        LastError = $"Backend process exited with code {exitCode}";

        if (_cts is { IsCancellationRequested: true })
            return;

        if (_crashCount <= _config.MaxRetries)
        {
            BackendCrashed?.Invoke(this, $"{LastError} (retry {_crashCount}/{_config.MaxRetries})");

            try
            {
                await Task.Delay(5000, _cts?.Token ?? CancellationToken.None);
                _process?.Dispose();
                _process = null;
                await LaunchProcessAsync();
            }
            catch (OperationCanceledException) { }
        }
        else
        {
            BackendCrashed?.Invoke(this, $"{LastError} (max retries exceeded)");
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
        _http.Dispose();
    }
}
