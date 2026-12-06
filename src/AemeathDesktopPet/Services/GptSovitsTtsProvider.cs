using System.Net.Http;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// GPT-SoVITS TTS provider — connects to a local GPT-SoVITS server.
/// Supports model profiles for switching GPT/SoVITS weights, reference audio,
/// and synthesis parameters. Falls back to legacy mode when no profile is active.
/// </summary>
internal class GptSovitsTtsProvider : ITtsProvider
{
    private readonly Func<TtsConfig> _getConfig;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private string? _lastLoadedProfile;

    public string Name => "GPT-SoVITS";

    public bool IsAvailable
    {
        get
        {
            var url = _getConfig().GptsovitsUrl;
            return OllamaChatService.IsLoopbackEndpoint(url);
        }
    }

    public GptSovitsTtsProvider(Func<TtsConfig> getConfig, HttpClient? httpClient = null)
    {
        _getConfig = getConfig;
        _ownsHttp = httpClient == null;
        _http = httpClient ?? new HttpClient(
            new HttpClientHandler { AllowAutoRedirect = false },
            disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(60)
        };
    }

    public async Task<byte[]?> SynthesizeAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var config = _getConfig();
        var baseUrl = (config.GptsovitsUrl ?? "").Trim().TrimEnd('/');
        if (!OllamaChatService.IsLoopbackEndpoint(baseUrl))
            throw new InvalidOperationException("GptSovitsTtsProvider only permits loopback endpoints (127.0.0.1 / localhost / ::1).");
        var profile = ResolveActiveProfile(config);

        if (profile != null)
        {
            await EnsureModelLoadedAsync(baseUrl, profile, ct);
            return await SynthesizeWithProfileAsync(baseUrl, text, profile, ct);
        }

        return await SynthesizeLegacyAsync(baseUrl, text, ct);
    }

    private static GptSovitsProfile? ResolveActiveProfile(TtsConfig config)
    {
        if (string.IsNullOrEmpty(config.GptsovitsActiveProfile)
            || config.GptsovitsProfiles == null
            || config.GptsovitsProfiles.Count == 0)
            return null;

        return config.GptsovitsProfiles
            .FirstOrDefault(p => p.Name == config.GptsovitsActiveProfile);
    }

    private async Task EnsureModelLoadedAsync(string baseUrl, GptSovitsProfile profile, CancellationToken ct)
    {
        if (profile.Name == _lastLoadedProfile)
            return;

        if (!string.IsNullOrWhiteSpace(profile.GptWeightsPath))
        {
            var url = $"{baseUrl}/set_gpt_weights?weights_path={Uri.EscapeDataString(profile.GptWeightsPath)}";
            var resp = await _http.GetAsync(url, ct);
            resp.EnsureSuccessStatusCode();
        }

        if (!string.IsNullOrWhiteSpace(profile.SovitsWeightsPath))
        {
            var url = $"{baseUrl}/set_sovits_weights?weights_path={Uri.EscapeDataString(profile.SovitsWeightsPath)}";
            var resp = await _http.GetAsync(url, ct);
            resp.EnsureSuccessStatusCode();
        }

        _lastLoadedProfile = profile.Name;
    }

    private async Task<byte[]?> SynthesizeWithProfileAsync(
        string baseUrl, string text, GptSovitsProfile profile, CancellationToken ct)
    {
        var payload = new Dictionary<string, object>
        {
            ["text"] = text,
            ["text_lang"] = string.IsNullOrWhiteSpace(profile.TextLang) ? "auto" : profile.TextLang,
            ["media_type"] = "wav"
        };

        if (!string.IsNullOrWhiteSpace(profile.RefAudioPath))
            payload["ref_audio_path"] = profile.RefAudioPath;

        if (!string.IsNullOrWhiteSpace(profile.PromptText))
            payload["prompt_text"] = profile.PromptText;

        if (!string.IsNullOrWhiteSpace(profile.PromptLang))
            payload["prompt_lang"] = profile.PromptLang;

        if (profile.SpeedFactor is > 0 and not 1.0)
            payload["speed_factor"] = profile.SpeedFactor;

        // GPT-SoVITS v2Pro / v3 / v4 api_v2.py synthesis tuning parameters
        payload["top_k"] = Math.Clamp(profile.TopK, 1, 100);
        payload["top_p"] = Math.Clamp(profile.TopP, 0.05, 1.0);
        payload["temperature"] = Math.Clamp(profile.Temperature, 0.05, 2.0);
        payload["text_split_method"] = string.IsNullOrWhiteSpace(profile.TextSplitMethod) ? "cut5" : profile.TextSplitMethod;
        payload["fragment_interval"] = Math.Clamp(profile.FragmentInterval, 0.01, 2.0);
        payload["parallel_infer"] = profile.ParallelInfer;
        payload["repetition_penalty"] = Math.Clamp(profile.RepetitionPenalty, 1.0, 2.5);

        var json = JsonSerializer.Serialize(payload);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        var response = await _http.PostAsync($"{baseUrl}/tts", content, ct);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    private async Task<byte[]?> SynthesizeLegacyAsync(string baseUrl, string text, CancellationToken ct)
    {
        var payload = new { text, text_language = "auto" };
        var json = JsonSerializer.Serialize(payload);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        var response = await _http.PostAsync($"{baseUrl}/tts", content, ct);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}
