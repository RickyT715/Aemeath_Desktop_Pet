using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Claude API chat service with streaming support.
/// Falls back to OfflineResponses when no API key is configured.
/// </summary>
public class ClaudeApiService : IChatService, IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Func<AppConfig> _getConfig;
    private readonly Func<AemeathStats> _getStats;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public ClaudeApiService(
        Func<AppConfig> getConfig,
        Func<AemeathStats> getStats,
        HttpMessageHandler? httpHandler = null)
    {
        _getConfig = getConfig;
        _getStats = getStats;
        _ownsHttp = httpHandler == null;
        _http = httpHandler != null
            ? new HttpClient(httpHandler, disposeHandler: false)
            {
                BaseAddress = new Uri("https://api.anthropic.com"),
                Timeout = TimeSpan.FromSeconds(30)
            }
            : new HttpClient
            {
                BaseAddress = new Uri("https://api.anthropic.com"),
                Timeout = TimeSpan.FromSeconds(30)
            };
    }

    public bool IsAvailable => !string.IsNullOrWhiteSpace(_getConfig().ApiKey);

    public async Task<string> SendMessageAsync(string userMessage, IReadOnlyList<ChatMessage> history)
    {
        if (!IsAvailable)
            return OfflineResponses.GetContextual(_getStats(), DateTime.Now);

        try
        {
            var payload = BuildPayload(userMessage, history, stream: false);
            var response = await PostAsync(payload);
            return ExtractContent(response);
        }
        catch
        {
            return OfflineResponses.GetContextual(_getStats(), DateTime.Now);
        }
    }

    public async IAsyncEnumerable<string> StreamMessageAsync(
        string userMessage,
        IReadOnlyList<ChatMessage> history)
    {
        if (!IsAvailable)
        {
            yield return OfflineResponses.GetContextual(_getStats(), DateTime.Now);
            yield break;
        }

        var channel = Channel.CreateUnbounded<string>();

        _ = Task.Run(async () =>
        {
            HttpResponseMessage? httpResponse = null;
            try
            {
                var config = _getConfig();
                string payload = BuildPayload(userMessage, history, stream: true);
                var request = new HttpRequestMessage(HttpMethod.Post, "/v1/messages")
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                request.Headers.Add("x-api-key", config.ApiKey);
                request.Headers.Add("anthropic-version", "2023-06-01");

                httpResponse = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                httpResponse.EnsureSuccessStatusCode();

                using var stream = await httpResponse.Content.ReadAsStreamAsync();
                using var reader = new StreamReader(stream);

                while (!reader.EndOfStream)
                {
                    var line = await reader.ReadLineAsync();
                    if (line is null)
                        break;

                    if (line.StartsWith("data: ", StringComparison.Ordinal))
                    {
                        var data = line["data: ".Length..];
                        if (data == "[DONE]")
                            break;

                        try
                        {
                            using var doc = JsonDocument.Parse(data);
                            var root = doc.RootElement;
                            if (root.TryGetProperty("type", out var typeProp))
                            {
                                if (typeProp.GetString() == "content_block_delta" &&
                                    root.TryGetProperty("delta", out var delta) &&
                                    delta.TryGetProperty("text", out var text))
                                {
                                    await channel.Writer.WriteAsync(text.GetString() ?? "");
                                }
                            }
                        }
                        catch { /* skip malformed SSE events */ }
                    }
                }
            }
            catch
            {
                // On error, yield an offline fallback
                await channel.Writer.WriteAsync(
                    OfflineResponses.GetContextual(_getStats(), DateTime.Now));
            }
            finally
            {
                httpResponse?.Dispose();
                channel.Writer.Complete();
            }
        });

        await foreach (var chunk in channel.Reader.ReadAllAsync())
        {
            yield return chunk;
        }
    }

    private string BuildPayload(
        string userMessage,
        IReadOnlyList<ChatMessage> history,
        bool stream,
        byte[]? screenshot = null,
        MemoryContext? memoryContext = null)
    {
        var config = _getConfig();
        var stats = _getStats();
        // V8.1.1 P1: Keep privileged system prompt strictly free of recalled memories;
        // place recalled memory context into a Spotlighted user-role data block instead!
        var systemPrompt = ChatPromptBuilder.BuildSystemPrompt(stats, config, memory: null);
        var memoryUserBlock = ChatPromptBuilder.BuildSpotlightedMemoryUserMessage(memoryContext);

        var messages = new List<object>();
        var isWorkMode = ContextWindowManager.IsWorkModeActive(config);
        var historyMap = new PseudonymMap();
        foreach (var msg in history)
        {
            // V8.1.1 Round 5/6 P0-02: Defense-in-depth scrubbing of outbound history messages to Claude cloud API (respecting Work Mode)
            var safeHist = ContextWindowManager.ScrubTextForCloudHistory(msg.Content, isWorkMode, historyMap);
            messages.Add(new { role = msg.Role, content = safeHist });
        }

        var combinedUserText = string.IsNullOrWhiteSpace(memoryUserBlock)
            ? userMessage
            : $"{memoryUserBlock}\n\n{userMessage}";

        // Build user message content — with optional screenshot
        if (screenshot is { Length: > 0 })
        {
            var contentParts = new object[]
            {
                new { type = "image", source = new { type = "base64", media_type = ScreenCaptureService.DetectImageMimeType(screenshot), data = Convert.ToBase64String(screenshot) } },
                new { type = "text", text = combinedUserText }
            };
            messages.Add(new { role = "user", content = contentParts });
        }
        else
        {
            messages.Add(new { role = "user", content = combinedUserText });
        }

        // Pin static system prompt with Anthropic ephemeral cache_control for KV-cache savings
        var systemBlocks = new object[]
        {
            new
            {
                type = "text",
                text = systemPrompt,
                cache_control = new { type = "ephemeral" }
            }
        };

        var payload = new
        {
            model = "claude-sonnet-4-5-20250929",
            max_tokens = 2048,
            system = systemBlocks,
            messages,
            stream,
        };

        return JsonSerializer.Serialize(payload, JsonOpts);
    }

    private async Task<string> PostAsync(string payload)
    {
        var config = _getConfig();
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/messages")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("x-api-key", config.ApiKey);
        request.Headers.Add("anthropic-version", "2023-06-01");

        var response = await _http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    private static string ExtractContent(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var content = doc.RootElement.GetProperty("content");
            if (content.GetArrayLength() > 0)
            {
                return content[0].GetProperty("text").GetString() ?? "";
            }
        }
        catch { }
        return "";
    }

    public async Task<string> SendMessageAsync(string userMessage, IReadOnlyList<ChatMessage> history, byte[]? screenshot)
    {
        if (!IsAvailable)
            return OfflineResponses.GetContextual(_getStats(), DateTime.Now);

        try
        {
            var payload = BuildPayload(userMessage, history, stream: false, screenshot);
            var response = await PostAsync(payload);
            return ExtractContent(response);
        }
        catch
        {
            return OfflineResponses.GetContextual(_getStats(), DateTime.Now);
        }
    }

    public async IAsyncEnumerable<string> StreamMessageAsync(
        string userMessage,
        IReadOnlyList<ChatMessage> history,
        byte[]? screenshot)
    {
        await foreach (var chunk in StreamMessageAsync(userMessage, history, screenshot, null))
            yield return chunk;
    }

    public async IAsyncEnumerable<string> StreamMessageAsync(
        string userMessage,
        IReadOnlyList<ChatMessage> history,
        byte[]? screenshot,
        MemoryContext? memoryContext)
    {
        if (!IsAvailable)
        {
            yield return OfflineResponses.GetContextual(_getStats(), DateTime.Now);
            yield break;
        }

        var channel = Channel.CreateUnbounded<string>();

        _ = Task.Run(async () =>
        {
            HttpResponseMessage? httpResponse = null;
            try
            {
                var config = _getConfig();
                string payload = BuildPayload(userMessage, history, stream: true, screenshot, memoryContext);
                var request = new HttpRequestMessage(HttpMethod.Post, "/v1/messages")
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                request.Headers.Add("x-api-key", config.ApiKey);
                request.Headers.Add("anthropic-version", "2023-06-01");

                httpResponse = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                httpResponse.EnsureSuccessStatusCode();

                using var stream = await httpResponse.Content.ReadAsStreamAsync();
                using var reader = new StreamReader(stream);

                while (!reader.EndOfStream)
                {
                    var line = await reader.ReadLineAsync();
                    if (line is null)
                        break;

                    if (line.StartsWith("data: ", StringComparison.Ordinal))
                    {
                        var data = line["data: ".Length..];
                        if (data == "[DONE]")
                            break;

                        try
                        {
                            using var doc = JsonDocument.Parse(data);
                            var root = doc.RootElement;
                            if (root.TryGetProperty("type", out var typeProp))
                            {
                                if (typeProp.GetString() == "content_block_delta" &&
                                    root.TryGetProperty("delta", out var delta) &&
                                    delta.TryGetProperty("text", out var text))
                                {
                                    await channel.Writer.WriteAsync(text.GetString() ?? "");
                                }
                            }
                        }
                        catch { /* skip malformed SSE events */ }
                    }
                }
            }
            catch
            {
                await channel.Writer.WriteAsync(
                    OfflineResponses.GetContextual(_getStats(), DateTime.Now));
            }
            finally
            {
                httpResponse?.Dispose();
                channel.Writer.Complete();
            }
        });

        await foreach (var chunk in channel.Reader.ReadAllAsync())
        {
            yield return chunk;
        }
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
        GC.SuppressFinalize(this);
    }
}
