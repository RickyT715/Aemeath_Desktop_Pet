using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// OpenAI-compatible Chat Completions provider (OpenAI / DeepSeek / OpenRouter / LM Studio / vLLM).
/// Supports streaming SSE output and enforces LocalOnly egress boundary (blocks non-loopback in LocalOnly).
/// </summary>
public sealed class OpenAiCompatibleChatService : IChatService, IDisposable
{
    private readonly Func<string> _getBaseUrl;
    private readonly Func<string> _getModel;
    private readonly Func<string> _getApiKey;
    private readonly Func<ExecutionProfile> _getProfile;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public bool IsAvailable
    {
        get
        {
            var raw = (_getBaseUrl() ?? "").Trim();
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
                return false;
            var isLoopback = OllamaChatService.IsLoopbackUri(uri);
            if (_getProfile() == ExecutionProfile.LocalOnly && !isLoopback)
                return false;
            return isLoopback || !string.IsNullOrWhiteSpace(_getApiKey());
        }
    }

    public OpenAiCompatibleChatService(
        Func<string> getBaseUrl,
        Func<string> getModel,
        Func<string> getApiKey,
        Func<ExecutionProfile> getProfile,
        HttpClient? httpClient = null)
    {
        _getBaseUrl = getBaseUrl;
        _getModel = getModel;
        _getApiKey = getApiKey;
        _getProfile = getProfile;
        _ownsHttp = httpClient == null;
        // V8.1.1 P0-08: Disable HTTP auto-redirects so a loopback endpoint in LocalOnly mode
        // can NEVER bounce a POST body to an external host via 307/308 redirects!
        _http = httpClient ?? new HttpClient(
            new HttpClientHandler { AllowAutoRedirect = false },
            disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(60)
        };
    }

    public Task<string> SendMessageAsync(string userMessage, IReadOnlyList<ChatMessage> history)
        => SendMessageAsync(userMessage, history, extraContext: null, screenshot: null);

    public Task<string> SendMessageAsync(string userMessage, IReadOnlyList<ChatMessage> history, byte[]? screenshot)
        => SendMessageAsync(userMessage, history, extraContext: null, screenshot: screenshot);

    public IAsyncEnumerable<string> StreamMessageAsync(string userMessage, IReadOnlyList<ChatMessage> history)
        => StreamMessageAsync(userMessage, history, extraContext: null, screenshot: null, CancellationToken.None);

    public IAsyncEnumerable<string> StreamMessageAsync(string userMessage, IReadOnlyList<ChatMessage> history, byte[]? screenshot)
        => StreamMessageAsync(userMessage, history, extraContext: null, screenshot: screenshot, CancellationToken.None);

    public async Task<string> SendMessageAsync(
        string userMessage,
        IReadOnlyList<ChatMessage> history,
        string? extraContext,
        byte[]? screenshot = null)
    {
        var sb = new StringBuilder();
        await foreach (var chunk in StreamMessageAsync(userMessage, history, extraContext, screenshot).ConfigureAwait(false))
        {
            sb.Append(chunk);
        }
        return sb.ToString().Trim();
    }

    public async IAsyncEnumerable<string> StreamMessageAsync(
        string userMessage,
        IReadOnlyList<ChatMessage> history,
        string? extraContext = null,
        byte[]? screenshot = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var rawBase = (_getBaseUrl() ?? "").Trim().TrimEnd('/');
        if (!Uri.TryCreate(rawBase, UriKind.Absolute, out var baseUri))
            throw new InvalidOperationException("Invalid OpenAI-compatible base URL.");

        if (_getProfile() == ExecutionProfile.LocalOnly && !OllamaChatService.IsLoopbackUri(baseUri))
            throw new InvalidOperationException("Local-Only profile blocks external OpenAI-compatible API egress.");

        var endpoint = rawBase.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? $"{rawBase}/chat/completions"
            : $"{rawBase}/v1/chat/completions";

        var model = string.IsNullOrWhiteSpace(_getModel()) ? "gpt-4o-mini" : _getModel().Trim();
        var messages = new List<object>
        {
            new { role = "system", content = string.IsNullOrWhiteSpace(extraContext) ? "You are Aemeath, a helpful, concise personal AI assistant." : extraContext }
        };
        foreach (var m in history.TakeLast(16))
            messages.Add(new { role = m.Role == "user" ? "user" : "assistant", content = m.Content });

        if (screenshot is { Length: > 0 })
        {
            var mime = ScreenCaptureService.DetectImageMimeType(screenshot);
            var dataUri = $"data:{mime};base64,{Convert.ToBase64String(screenshot)}";
            messages.Add(new
            {
                role = "user",
                content = new object[]
                {
                    new { type = "text", text = userMessage },
                    new { type = "image_url", image_url = new { url = dataUri } }
                }
            });
        }
        else
        {
            messages.Add(new { role = "user", content = userMessage });
        }

        var payload = new { model, messages, stream = true, max_tokens = 2048, temperature = 0.4 };
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        var apiKey = (_getApiKey() ?? "").Trim();
        if (!string.IsNullOrEmpty(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
        if (mediaType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("message", out var msg) &&
                msg.TryGetProperty("content", out var content))
            {
                var full = content.GetString();
                if (!string.IsNullOrEmpty(full))
                    yield return full;
            }
            yield break;
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line == null)
                break;
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;
            var data = line[5..].Trim();
            if (data == "[DONE]" || string.IsNullOrEmpty(data))
                break;

            string? token = null;
            try
            {
                using var doc = JsonDocument.Parse(data);
                if (doc.RootElement.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
                {
                    var c0 = choices[0];
                    if (c0.TryGetProperty("delta", out var delta) && delta.TryGetProperty("content", out var dc))
                        token = dc.GetString();
                    else if (c0.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var mc))
                        token = mc.GetString();
                }
            }
            catch
            {
                // Skip malformed SSE frame
            }

            if (!string.IsNullOrEmpty(token))
                yield return token;
        }
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}
