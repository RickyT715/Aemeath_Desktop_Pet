using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Engine;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Loopback-only, Bearer-authenticated HTTP bridge exposing WPF app state to the Python sidecar.
/// Supports ephemeral port allocation (port = 0) so static unauthenticated port 18901 is never bound.
/// </summary>
public class InternalApiServer : IDisposable
{
    private int _port;
    private readonly string _authToken;
    private readonly StatsService _stats;
    private readonly MusicService _music;
    private readonly BehaviorEngine _behavior;
    private readonly PomodoroIntegrationService? _pomodoro;

    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false
    };

    public int ListeningPort => _port;
    public string AuthToken => _authToken;

    public InternalApiServer(
        int port,
        StatsService stats,
        MusicService music,
        BehaviorEngine behavior,
        PomodoroIntegrationService? pomodoro,
        string? authToken = null)
    {
        _port = port;
        _authToken = authToken ?? "";
        _stats = stats;
        _music = music;
        _behavior = behavior;
        _pomodoro = pomodoro;
    }

    public static string GenerateEphemeralToken()
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public void StartAsync()
    {
        if (_port <= 0)
            _port = PickEphemeralLoopbackPort();

        _cts = new CancellationTokenSource();
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
        _listener.Start();
        _listenTask = ListenLoop(_cts.Token);
    }

    public void Stop()
    {
        _cts?.Cancel();
        try
        { _listener?.Stop(); }
        catch { }
        try
        { _listener?.Close(); }
        catch { }
    }

    private static int PickEphemeralLoopbackPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var freePort = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return freePort;
    }

    private async Task ListenLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var context = await _listener!.GetContextAsync().ConfigureAwait(false);
                _ = HandleRequestAsync(context);
            }
            catch (HttpListenerException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                // Unexpected error, continue listening
            }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;

        try
        {
            if (!IsAuthorized(request))
            {
                response.StatusCode = 401;
                var unauthBytes = Encoding.UTF8.GetBytes("{\"error\":\"unauthorized\"}");
                response.ContentType = "application/json";
                response.ContentLength64 = unauthBytes.Length;
                await response.OutputStream.WriteAsync(unauthBytes).ConfigureAwait(false);
                return;
            }

            var path = request.Url?.AbsolutePath ?? "";
            var method = request.HttpMethod;

            string json = path switch
            {
                "/internal/health" when method == "GET" => "{\"status\":\"ok\"}",
                "/internal/stats" when method == "GET" => HandleGetStats(),
                "/internal/screen" when method == "GET" => HandleGetScreen(),
                "/internal/music/control" when method == "POST" => await HandleMusicControlAsync(request).ConfigureAwait(false),
                "/internal/pet/state" when method == "GET" => HandleGetPetState(),
                _ => throw new InvalidOperationException("Not found")
            };

            var bytes = Encoding.UTF8.GetBytes(json);
            response.ContentType = "application/json";
            response.StatusCode = 200;
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            response.StatusCode = 404;
            var bytes = Encoding.UTF8.GetBytes("{\"error\":\"not found\"}");
            response.ContentType = "application/json";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            response.StatusCode = 500;
            var errorJson = JsonSerializer.Serialize(new { error = ex.Message });
            var bytes = Encoding.UTF8.GetBytes(errorJson);
            response.ContentType = "application/json";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        }
        finally
        {
            response.Close();
        }
    }

    private bool IsAuthorized(HttpListenerRequest request)
    {
        if (string.IsNullOrEmpty(_authToken))
            return true;

        var header = request.Headers["Authorization"] ?? "";
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        var provided = header[prefix.Length..].Trim();
        var expectedBytes = Encoding.UTF8.GetBytes(_authToken);
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        return expectedBytes.Length == providedBytes.Length
               && CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    private string HandleGetStats()
    {
        var stats = _stats.Stats;
        var result = new
        {
            mood = stats.Mood,
            energy = stats.Energy,
            affection = stats.Affection,
            current_state = _behavior.CurrentState.ToString(),
            days_together = stats.DaysTogether,
            total_chats = stats.TotalChats
        };
        return JsonSerializer.Serialize(result, JsonOpts);
    }

    private string HandleGetScreen()
    {
        var screenshot = ScreenCaptureService.CaptureAndDownscale(1280);
        var result = new { image_base64 = Convert.ToBase64String(screenshot) };
        return JsonSerializer.Serialize(result, JsonOpts);
    }

    private async Task<string> HandleMusicControlAsync(HttpListenerRequest request)
    {
        using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
        var body = await reader.ReadToEndAsync().ConfigureAwait(false);
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        var action = doc.RootElement.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";

        switch (action.ToLowerInvariant())
        {
            case "play":
                _music.PlayRandom();
                break;
            case "pause":
            case "stop":
                _music.Stop();
                break;
            case "next":
            case "previous":
                _music.Stop();
                _music.PlayRandom();
                break;
            default:
                return JsonSerializer.Serialize(new { status = "error", message = $"Unknown music action: {action}" }, JsonOpts);
        }

        return JsonSerializer.Serialize(new
        {
            status = "ok",
            action,
            is_playing = _music.IsPlaying,
            current_song = _music.CurrentSongName ?? ""
        }, JsonOpts);
    }

    private string HandleGetPetState()
    {
        return JsonSerializer.Serialize(new
        {
            state = _behavior.CurrentState.ToString(),
            is_pomodoro_work = _pomodoro?.IsWorkMode ?? false,
            is_pomodoro_break = _pomodoro?.IsBreakMode ?? false,
            is_music_playing = _music.IsPlaying,
            current_song = _music.CurrentSongName
        }, JsonOpts);
    }

    public void Dispose()
    {
        Stop();
        _cts?.Dispose();
        GC.SuppressFinalize(this);
    }
}
