using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Strictly loopback-only offline Speech-to-Text provider compatible with local whisper.cpp
/// (`whisper-server`), faster-whisper-server, or sherpa-onnx OpenAI-compatible audio endpoints.
/// Permitted inside LocalOnly execution profile because non-loopback hosts are hard-blocked.
/// </summary>
public sealed class LocalWhisperSttService : ISpeechToTextService, IDisposable
{
    private readonly Func<string> _getBaseUrl;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public bool IsAvailable
    {
        get
        {
            var raw = (_getBaseUrl() ?? "").Trim();
            return Uri.TryCreate(raw, UriKind.Absolute, out var uri) && OllamaChatService.IsLoopbackUri(uri);
        }
    }

    public LocalWhisperSttService(Func<string> getBaseUrl, HttpClient? httpClient = null)
    {
        _getBaseUrl = getBaseUrl;
        _ownsHttp = httpClient == null;
        // V8.1.1 Round 3: Disable auto-redirects so LocalOnly loopback audio POSTs can NEVER
        // be redirected off loopback via 307/308!
        _http = httpClient ?? new HttpClient(
            new HttpClientHandler { AllowAutoRedirect = false },
            disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    internal LocalWhisperSttService(Func<string> getBaseUrl, HttpMessageHandler httpHandler)
    {
        _getBaseUrl = getBaseUrl;
        _ownsHttp = true;
        _http = new HttpClient(httpHandler, disposeHandler: false)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public async Task<string> TranscribeAsync(byte[] audioWav, string language = "en")
    {
        if (audioWav == null || audioWav.Length == 0)
            return "";

        var rawBase = (_getBaseUrl() ?? "").Trim().TrimEnd('/');
        if (!Uri.TryCreate(rawBase, UriKind.Absolute, out var uri) || !OllamaChatService.IsLoopbackUri(uri))
            throw new InvalidOperationException("LocalWhisperSttService only permits loopback endpoints (127.0.0.1 / localhost / ::1).");

        var endpoint = rawBase.EndsWith("/inference", StringComparison.OrdinalIgnoreCase) ||
                       rawBase.EndsWith("/v1/audio/transcriptions", StringComparison.OrdinalIgnoreCase)
            ? rawBase
            : $"{rawBase}/v1/audio/transcriptions";

        using var form = new MultipartFormDataContent();
        var audioContent = new ByteArrayContent(audioWav);
        audioContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audioContent, "file", "audio.wav");
        form.Add(new StringContent("whisper-1"), "model");
        if (!string.IsNullOrWhiteSpace(language))
            form.Add(new StringContent(language), "language");

        using var resp = await _http.PostAsync(endpoint, form).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
            return "";

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("text", out var textProp))
                return textProp.GetString()?.Trim() ?? "";
        }
        catch
        {
            return body.Trim();
        }

        return "";
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}
