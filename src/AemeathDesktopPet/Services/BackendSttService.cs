using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Speech-to-text service that delegates to the Python FastAPI backend's /stt/transcribe endpoint.
/// Sends JSON payload matching the backend SttRequest contract with Bearer authentication.
/// Blocked under ExecutionProfile.LocalOnly because the sidecar STT endpoint forwards audio to cloud Whisper.
/// </summary>
public class BackendSttService : ISpeechToTextService, IDisposable
{
    private readonly BackendProcessManager _backend;
    private readonly Func<ExecutionProfile>? _getProfile;
    private readonly HttpClient _http;

    public BackendSttService(
        BackendProcessManager backend,
        Func<ExecutionProfile>? getProfile = null,
        HttpMessageHandler? httpHandler = null)
    {
        _backend = backend;
        _getProfile = getProfile;
        _http = httpHandler != null
            ? new HttpClient(httpHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) }
            : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public bool IsAvailable =>
        _backend.IsReady
        && _getProfile?.Invoke() != ExecutionProfile.LocalOnly;

    public async Task<string> TranscribeAsync(byte[] audioWav, string language = "en")
    {
        if (_getProfile?.Invoke() == ExecutionProfile.LocalOnly)
            throw new InvalidOperationException("BackendSttService is blocked under Local-Only execution profile because sidecar STT uploads audio to cloud Whisper.");

        if (!IsAvailable)
            return "";

        var payload = JsonSerializer.Serialize(new
        {
            audio_base64 = Convert.ToBase64String(audioWav),
            provider = "whisper",
            language
        });

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"http://127.0.0.1:{_backend.Port}/stt/transcribe")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrEmpty(_backend.AuthToken))
        {
            request.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", _backend.AuthToken);
        }

        var response = await _http.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("text").GetString() ?? "";
    }

    public void Dispose()
    {
        _http.Dispose();
        GC.SuppressFinalize(this);
    }
}
