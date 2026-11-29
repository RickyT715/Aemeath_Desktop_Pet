using System.Net.Http;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Strictly loopback-only local neural TTS provider compatible with kokoro-fastapi,
/// sherpa-onnx local HTTP server, or any OpenAI-compatible local `/v1/audio/speech` server.
/// Permitted inside LocalOnly execution profile (zero cloud egress).
/// </summary>
public sealed class LocalTtsProvider : ITtsProvider
{
    private readonly Func<TtsConfig> _getConfig;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public string Name => "Local Neural TTS";

    public bool IsAvailable
    {
        get
        {
            var raw = (_getConfig().LocalTtsUrl ?? "").Trim();
            return Uri.TryCreate(raw, UriKind.Absolute, out var uri) && OllamaChatService.IsLoopbackUri(uri);
        }
    }

    public LocalTtsProvider(Func<TtsConfig> getConfig, HttpClient? httpClient = null)
    {
        _getConfig = getConfig;
        _ownsHttp = httpClient == null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
    }

    public async Task<byte[]?> SynthesizeAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var cfg = _getConfig();
        var rawBase = (cfg.LocalTtsUrl ?? "").Trim().TrimEnd('/');
        if (!Uri.TryCreate(rawBase, UriKind.Absolute, out var uri) || !OllamaChatService.IsLoopbackUri(uri))
            throw new InvalidOperationException("LocalTtsProvider only permits loopback endpoints (127.0.0.1 / localhost / ::1).");

        var endpoint = rawBase.EndsWith("/v1/audio/speech", StringComparison.OrdinalIgnoreCase)
            ? rawBase
            : $"{rawBase}/v1/audio/speech";

        var payload = new
        {
            model = "kokoro",
            input = text,
            voice = string.IsNullOrWhiteSpace(cfg.LocalTtsVoice) ? "af_bella" : cfg.LocalTtsVoice.Trim(),
            response_format = "mp3"
        };

        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(endpoint, content, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return null;

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return bytes.Length > 0 ? bytes : null;
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}
