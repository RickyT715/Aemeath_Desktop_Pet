using System.Net;
using System.Net.Http;
using System.Text;
using AemeathDesktopPet.Models;
using AemeathDesktopPet.Services;

namespace AemeathDesktopPet.Tests.Services;

public class DataRootAndBackendContractTests
{
    [Fact]
    public void ResolveDataDirectory_ExplicitOverridesEnv()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aemeath_root_{Guid.NewGuid():N}");
        var resolved = AppDataRoot.ResolveDataDirectory(tempDir);
        Assert.Equal(Path.GetFullPath(tempDir), resolved);
    }

    [Fact]
    public void GetSingleInstanceMutexName_DiffersPerDataDirectory()
    {
        var m1 = AppDataRoot.GetSingleInstanceMutexName(@"C:\Temp\AemeathA");
        var m2 = AppDataRoot.GetSingleInstanceMutexName(@"C:\Temp\AemeathB");
        var m1Again = AppDataRoot.GetSingleInstanceMutexName(@"c:\temp\aemeatha\");

        Assert.NotEqual(m1, m2);
        Assert.Equal(m1, m1Again);
    }

    [Fact]
    public void WriteAllTextAtomic_ReplacesFileCleanlyWithoutLeavingTempFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aemeath_atomic_{Guid.NewGuid():N}");
        try
        {
            var file = Path.Combine(dir, "state.json");
            AppDataRoot.WriteAllTextAtomic(file, "{\"v\":1}");
            AppDataRoot.WriteAllTextAtomic(file, "{\"v\":2}");

            Assert.Equal("{\"v\":2}", File.ReadAllText(file));
            Assert.Single(Directory.GetFiles(dir));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task BackendAgentService_ReadsReplyFieldAndSendsBearerHeader()
    {
        var capturedAuth = "";
        var handler = new StubHttpHandler(req =>
        {
            capturedAuth = req.Headers.Authorization?.ToString() ?? "";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"reply\":\"Hello from v2 sidecar\",\"tool_calls\":[],\"thread_id\":\"t1\"}",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        using var backend = new BackendProcessManager(new BackendConfig { Port = 19991 });
        // Simulate ready backend with token via reflection for isolated contract verification
        typeof(BackendProcessManager).GetProperty(nameof(BackendProcessManager.IsReady))!
            .SetValue(backend, true);
        typeof(BackendProcessManager).GetProperty(nameof(BackendProcessManager.AuthToken))!
            .SetValue(backend, "ephemeral-secret-token");

        var service = new BackendAgentService(backend, () => new AemeathStats(), "t1", handler);
        var reply = await service.SendMessageAsync("Hi", Array.Empty<ChatMessage>());

        Assert.Equal("Hello from v2 sidecar", reply);
        Assert.Equal("Bearer ephemeral-secret-token", capturedAuth);
    }

    [Fact]
    public async Task BackendAgentService_StreamsTokensAndToolCallsFromStandardSse()
    {
        var sseBody =
            "data: {\"type\":\"token\",\"content\":\"Hello \"}\n\n" +
            "data: {\"type\":\"tool_call\",\"content\":\"get_weather\",\"data\":{\"name\":\"get_weather\"}}\n\n" +
            "data: {\"type\":\"token\",\"content\":\"world!\"}\n\n" +
            "data: {\"type\":\"done\"}\n\n";

        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sseBody, Encoding.UTF8, "text/event-stream")
        });

        using var backend = new BackendProcessManager(new BackendConfig { Port = 19992 });
        typeof(BackendProcessManager).GetProperty(nameof(BackendProcessManager.IsReady))!
            .SetValue(backend, true);

        var service = new BackendAgentService(backend, () => new AemeathStats(), "t2", handler);
        var chunks = new List<string>();
        await foreach (var chunk in service.StreamMessageAsync("Weather?", Array.Empty<ChatMessage>()))
        {
            chunks.Add(chunk);
        }

        var full = string.Concat(chunks);
        Assert.Contains("Hello ", full);
        Assert.Contains("[Using tool: get_weather...]", full);
        Assert.Contains("world!", full);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(responder(request));
        }
    }
}
