using System.Net.Http;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Strictly loopback-only local neural TTS provider compatible with:
/// - "openai_compat": Kokoro-FastAPI / Sherpa-ONNX / OpenAI-compatible `/v1/audio/speech`
/// - "cosyvoice2": Alibaba CosyVoice 2 local FastAPI server (zero-shot / instruct streaming)
/// - "indextts2": Bilibili IndexTTS2 local server (decoupled emotion scale + reference speaker)
/// Permitted inside LocalOnly execution profile (zero cloud egress).
/// </summary>
public sealed class LocalTtsProvider : ITtsProvider
{
    private readonly Func<TtsConfig> _getConfig;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public string Name => (_getConfig().LocalTtsEngine ?? "openai_compat").Trim().ToLowerInvariant() switch
    {
        "cosyvoice2" => "Local CosyVoice 2",
        "indextts2" => "Local IndexTTS2",
        _ => "Local Neural TTS"
    };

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
        _http = httpClient ?? new HttpClient(
            new HttpClientHandler { AllowAutoRedirect = false },
            disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public async Task<byte[]?> SynthesizeAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var cfg = _getConfig();
        var rawBase = (cfg.LocalTtsUrl ?? "").Trim().TrimEnd('/');
        if (!Uri.TryCreate(rawBase, UriKind.Absolute, out var uri) || !OllamaChatService.IsLoopbackUri(uri))
            throw new InvalidOperationException("LocalTtsProvider only permits loopback endpoints (127.0.0.1 / localhost / ::1).");

        var engine = (cfg.LocalTtsEngine ?? "openai_compat").Trim().ToLowerInvariant();
        string endpoint;
        object payload;

        if (engine == "cosyvoice2")
        {
            endpoint = rawBase.EndsWith("/tts", StringComparison.OrdinalIgnoreCase) ||
                       rawBase.Contains("/inference_", StringComparison.OrdinalIgnoreCase)
                ? rawBase
                : $"{rawBase}/inference_zero_shot";
            payload = new Dictionary<string, object>
            {
                ["tts_text"] = text,
                ["prompt_text"] = cfg.LocalTtsPromptText ?? "",
                ["prompt_wav"] = cfg.LocalTtsRefAudioPath ?? "",
                ["speaker"] = string.IsNullOrWhiteSpace(cfg.LocalTtsVoice) ? "aemeath" : cfg.LocalTtsVoice.Trim(),
                ["format"] = "wav"
            };
        }
        else if (engine == "indextts2")
        {
            endpoint = rawBase.EndsWith("/tts", StringComparison.OrdinalIgnoreCase)
                ? rawBase
                : $"{rawBase}/tts";
            payload = new Dictionary<string, object>
            {
                ["text"] = text,
                ["spk_audio_prompt"] = cfg.LocalTtsRefAudioPath ?? "",
                ["emo_alpha"] = Math.Clamp(cfg.LocalTtsEmotionScale, 0.0, 1.0),
                ["format"] = "wav"
            };
        }
        else
        {
            endpoint = rawBase.EndsWith("/v1/audio/speech", StringComparison.OrdinalIgnoreCase)
                ? rawBase
                : $"{rawBase}/v1/audio/speech";
            payload = new
            {
                model = string.IsNullOrWhiteSpace(cfg.LocalTtsModel) ? "kokoro" : cfg.LocalTtsModel.Trim(),
                input = text,
                voice = string.IsNullOrWhiteSpace(cfg.LocalTtsVoice) ? "af_bella" : cfg.LocalTtsVoice.Trim(),
                response_format = "mp3"
            };
        }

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
