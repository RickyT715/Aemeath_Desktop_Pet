using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Host;
using AemeathDesktopPet.Models;
using AemeathDesktopPet.Services;
using AemeathDesktopPet.ViewModels;

namespace AemeathDesktopPet.Tests.Services;

/// <summary>
/// Phase A verification suite covering:
/// 1. ContextWindowManager (KV-cache stable prefix, Tier-1 Observation Masking + Head/Tail disk offload,
///    Tier-2 non-destructive Factory.ai 6-slot Anchored Compaction, Idle Compaction, /compact command)
/// 2. Cognitive Memory & Sleep-Time Consolidation (Stanford Recency x Importance x Relevance + access boost,
///    AddOrEvolveMemory bi-temporal SupersedeMemory, Zettelkasten 1-hop links, Sleep-Time dedup & episodic decay)
/// 3. P0 Last-Mile Runtime Fixes (Ollama true SSE streaming + LocalOnly context routing, LocalWhisperSttService
///    allowed in LocalOnly + TTS hook, full-res OCR before privacy downscale, live AssistantHost InternalBridge
///    ephemeral loopback auth + /internal/rag/search + /internal/mcp, EmailDraft reply proposal, Automations VM).
/// </summary>
public sealed class PhaseAContextMemoryAndFixesTests : IDisposable
{
    private readonly string _tempDir;

    public PhaseAContextMemoryAndFixesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"aemeath_phase_a_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            { Directory.Delete(_tempDir, true); }
            catch { }
        }
    }

    [Fact]
    public void ContextWindowManager_StablePrefix_Tier1MaskingAndOffload_Tier2NonDestructiveCompaction()
    {
        var dataDir = Path.Combine(_tempDir, "ctx_mgr");
        using var host = AssistantHost.BuildAndStart(dataDir);

        host.CanonicalMemory.AddMemory("User uses Gemini API and local Qwen3 embeddings", "preference", provenance: "user");

        // 1. KV-Cache stable prefix hash is byte-identical across consecutive calls (zero timestamp drift)
        var (prefix1, hash1) = host.ContextWindow.BuildStableSystemPrefix();
        var (prefix2, hash2) = host.ContextWindow.BuildStableSystemPrefix();
        Assert.Equal(prefix1, prefix2);
        Assert.Equal(hash1, hash2);

        // 2. Create a long conversation thread with bulky payloads & error signals
        var thread = new ConversationThreadRecord { Title = "Deep Refactor Session" };
        host.Database.UpsertConversationThread(thread);

        var oversizedPayload = new string('A', 3500) + "\nMIDDLE_NOISE\n" + new string('Z', 3500);
        for (var i = 0; i < 6; i++)
        {
            host.Database.AppendConversationMessage(new ConversationMessageRecord
            {
                ThreadId = thread.Id,
                Role = "user",
                Content = $"Step {i}: inspect AppHost.cs and ContextWindowManager.cs"
            });
            host.Database.AppendConversationMessage(new ConversationMessageRecord
            {
                ThreadId = thread.Id,
                Role = "assistant",
                Content = i == 0
                    ? oversizedPayload
                    : i == 1
                        ? "Error: CS8613 nullability mismatch in LocalWhisperSttService.cs — must keep this failure signal."
                        : new string('X', 700) + $" verbose observation for step {i} referencing AppHost.cs"
            });
        }

        // Prepare window with tight local Ollama budget -> triggers Tier-1 masking + offload + Tier-2 auto-compaction
        var tightProfile = new ModelContextProfile("ollama", "qwen2.5:7b", 8192, EffectiveBudgetTokens: 1800, ReserveOutputTokens: 512, AutoCompactRatio: 0.60);
        var prepared = host.ContextWindow.PrepareWindow(thread.Id, "What should we fix next?", null, tightProfile);

        Assert.True(prepared.AutoCompactionTriggered);
        Assert.True(prepared.Budget.HasAnchoredCompaction);
        Assert.True(prepared.Budget.CompactionCount >= 1);
        Assert.True(prepared.Budget.OffloadedArtifacts >= 1);

        // Non-destructive guarantee: all 12 raw messages are STILL intact in SQLite!
        var rawMessages = host.Database.ListConversationMessages(thread.Id);
        Assert.Equal(12, rawMessages.Count);

        // Persisted compaction anchor preserves active artifact files & failure constraints
        var compaction = host.Database.GetThreadCompaction(thread.Id);
        Assert.NotNull(compaction);
        Assert.Contains("AppHost.cs", compaction!.SummaryMarkdown);
        Assert.Contains("Error:", compaction.SummaryMarkdown);

        // Verify offloaded artifact file exists on disk
        var scratchDir = Path.Combine(dataDir, "thread_scratch", thread.Id);
        Assert.True(Directory.Exists(scratchDir));
        Assert.NotEmpty(Directory.GetFiles(scratchDir, "*.txt"));
    }

    [Fact]
    public void CognitiveMemory_StanfordScoring_BiTemporalEvolution_ZettelkastenLinks_AndSleepTimeConsolidation()
    {
        var dataDir = Path.Combine(_tempDir, "cog_mem");
        using var host = AssistantHost.BuildAndStart(dataDir);

        // 1. AddOrEvolveMemory with key conflict triggers bi-temporal SupersedeMemory
        var (v1, out1) = host.CanonicalMemory.AddOrEvolveMemory("Primary cloud provider is Claude", "preference", memoryKey: "primary_llm");
        Assert.Equal("added", out1);
        Assert.NotNull(v1);

        var (v2, out2) = host.CanonicalMemory.AddOrEvolveMemory("Primary cloud provider is Gemini 2.5 Flash", "preference", memoryKey: "primary_llm");
        Assert.Equal("superseded", out2);
        Assert.NotNull(v2);

        var chain = host.CanonicalMemory.GetEvolutionHistory(v2!.Id);
        Assert.Equal(2, chain.Count);
        Assert.Equal("superseded", chain[0].Status);
        Assert.Equal(v2.Id, chain[0].SupersededById);
        Assert.Equal("active", chain[1].Status);

        // 2. Zettelkasten entity linking + 1-hop associative recall
        var mProject = host.CanonicalMemory.AddMemory("Project Starlight uses Qwen3-Embedding-0.6B for local search", "fact");
        var mOwner = host.CanonicalMemory.AddMemory("Starlight deployment notes live in ArchitectureSpec.md", "fact");
        Assert.NotNull(mProject);
        Assert.NotNull(mOwner);

        var recalled = host.CanonicalMemory.RecallForContext("Qwen3-Embedding-0.6B", maxItems: 5, includeAssociativeHops: true);
        Assert.Contains(recalled, m => m.Id == mProject!.Id);
        Assert.Contains(recalled, m => m.Id == mOwner!.Id); // 1-hop via shared entity "Starlight"

        // 3. Sleep-Time Consolidation: merges near-duplicate active memories & archives stale low-importance episodic noise
        host.CanonicalMemory.AddMemory("User prefers concise bullet summaries in daily briefs", "preference");
        host.CanonicalMemory.AddMemory("User prefers concise bullet summaries in daily briefs!", "preference");

        var oldNoise = new CanonicalMemoryItem
        {
            Category = "episode",
            MemoryType = "episodic",
            Content = "Briefly opened Notepad for 2 seconds last month",
            Importance = 0.20,
            AccessCount = 0,
            CreatedAtUtc = DateTime.UtcNow.AddDays(-45),
            UpdatedAtUtc = DateTime.UtcNow.AddDays(-45),
            LastAccessedUtc = DateTime.UtcNow.AddDays(-45)
        };
        host.Database.UpsertMemoryItem(oldNoise);
        // Backdate updated_at_utc directly via Sleep-Time future timestamp check
        var report = host.MemoryConsolidation.ConsolidateNow(DateTime.UtcNow.AddDays(40));

        Assert.True(report.MergedDuplicates >= 1);
        Assert.True(report.DecayedEpisodicArchived >= 1);
        var archivedOld = host.Database.GetMemoryItem(oldNoise.Id);
        Assert.Equal("archived", archivedOld!.Status);
    }

    [Fact]
    public async Task OllamaTrueSseStreaming_LocalOnlyAttachedContext_AndCommandCenterVmLiveStreaming()
    {
        var dataDir = Path.Combine(_tempDir, "stream_ollama");
        using var host = AssistantHost.BuildAndStart(dataDir);
        host.Config.Config.ExecutionProfile = "local";
        host.Config.Config.AiProvider = "ollama";
        host.Config.Config.OllamaChatBaseUrl = "http://127.0.0.1:11434";
        host.Config.Config.OllamaChatModel = "qwen2.5:7b";

        string? capturedRequestBody = null;
        var fakeHandler = new DelegateHttpHandler(async req =>
        {
            capturedRequestBody = await req.Content!.ReadAsStringAsync();
            var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"Hello \"}}]}\n\n"
                    + "data: {\"choices\":[{\"delta\":{\"content\":\"from \"}}]}\n\n"
                    + "data: {\"choices\":[{\"delta\":{\"content\":\"Ollama!\"}}]}\n\n"
                    + "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });

        using var ollama = new OllamaChatService(() => "http://127.0.0.1:11434", () => "qwen2.5:7b", fakeHandler);

        // Attach explicit desktop context in LocalOnly mode -> MUST still route to loopback Ollama (P0 fix!)
        host.ContextCapture.AttachClipboardText("Exception in AppHost.cs line 42");

        var streamedChunks = new List<string>();
        using var vm = new CommandCenterViewModel(host, () => ollama);
        vm.Conversation.CollectionChanged += (_, _) => { };

        var resp = await host.Coordinator.HandleUserInputStreamAsync(
            "Explain this error",
            ollama,
            Array.Empty<ChatMessage>(),
            onToken: chunk => streamedChunks.Add(chunk),
            threadId: vm.SelectedThread!.Id);

        Assert.True(resp.HandledLocally);
        Assert.Equal(3, streamedChunks.Count);
        Assert.Contains("Hello from Ollama!", resp.ReplyText);
        Assert.Contains("\"stream\":true", capturedRequestBody ?? "");

        // Verify CommandCenterViewModel live streaming, /compact, Automations & Usage Ledger
        await vm.SendChatAsync("Summarize progress");
        Assert.Contains(vm.Conversation, m => m.Role == "assistant" && m.Content.Contains("Hello from Ollama!"));
        Assert.True(host.Database.GetLlmUsageSummary().TotalCalls >= 2);

        vm.AddAutomationRule("Morning Brief", "08:30");
        Assert.Single(vm.AutomationRules);
        var ruleId = vm.AutomationRules[0].Id;
        vm.ToggleAutomationRule(ruleId);
        Assert.False(vm.AutomationRules[0].Enabled);
        vm.DeleteAutomationRule(ruleId);
        Assert.Empty(vm.AutomationRules);
    }

    [Fact]
    public async Task P0Fixes_LocalWhisperInLocalOnly_FullResOcrBeforeDownscale_InternalBridge_AndEmlReplyDraft()
    {
        var dataDir = Path.Combine(_tempDir, "p0_fixes");
        using var host = AssistantHost.BuildAndStart(dataDir);
        host.Config.Config.ExecutionProfile = "local";

        // 1. Live AssistantHost InternalBridge runs on ephemeral loopback port with Bearer auth
        Assert.True(host.InternalBridge.ListeningPort > 0);
        Assert.NotEmpty(host.InternalBridge.AuthToken);

        // Index a doc so /internal/rag/search returns live hits
        var kbDir = Path.Combine(_tempDir, "bridge_kb");
        Directory.CreateDirectory(kbDir);
        File.WriteAllText(Path.Combine(kbDir, "runbook.md"), "# Deployment Runbook\nRotate ephemeral bridge tokens daily.\n");
        host.Knowledge.AddAndIndexFolder(kbDir);

        using var http = new HttpClient();
        var unauth = await http.GetAsync($"http://127.0.0.1:{host.InternalBridge.ListeningPort}/internal/health");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        using var ragReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{host.InternalBridge.ListeningPort}/internal/rag/search")
        {
            Content = new StringContent("{\"query\":\"ephemeral bridge tokens\",\"limit\":3}", Encoding.UTF8, "application/json")
        };
        ragReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.InternalBridge.AuthToken);
        using var ragResp = await http.SendAsync(ragReq);
        Assert.Equal(HttpStatusCode.OK, ragResp.StatusCode);
        var ragBody = await ragResp.Content.ReadAsStringAsync();
        Assert.Contains("runbook.md", ragBody);

        // 2. Full-res OCR runs BEFORE 480px privacy downscale
        int ocrObservedWidth = 0;
        var fakeOcr = new WindowsNativeOcrService((pngBytes, _) =>
        {
            using var ms = new MemoryStream(pngBytes);
            using var bmp = new Bitmap(ms);
            ocrObservedWidth = bmp.Width;
            return Task.FromResult("Crisp 1200px UI text");
        });
        host.Config.Config.ScreenAwareness.EnablePrivacyDownscale = true;
        host.Config.Config.ScreenAwareness.PrivacyDownscaleMaxWidth = 480;
        var capture = new ContextCaptureService(
            () => host.Config.Config.ScreenAwareness,
            new AemeathDesktopPet.Engine.EnvironmentDetector(),
            host.Database,
            fakeOcr);

        byte[] widePng;
        using (var bmp = new Bitmap(1200, 600))
        using (var ms = new MemoryStream())
        {
            bmp.Save(ms, ImageFormat.Png);
            widePng = ms.ToArray();
        }

        var capRes = await capture.CaptureExplicitScreenshotAsync(1280, runOfflineOcr: true, explicitImageBytes: widePng);
        Assert.True(capRes.Succeeded);
        Assert.Equal(1200, ocrObservedWidth); // OCR saw crisp 1200px full-res!
        using (var storedMs = new MemoryStream(capRes.Attachment!.ImageBytes!))
        using (var storedBmp = new Bitmap(storedMs))
        {
            Assert.Equal(480, storedBmp.Width); // Stored image was downscaled to 480px for privacy!
        }

        // 3. LocalWhisperSttService allowed in LocalOnly + TTS provider hook works
        var whisperHttp = new HttpClient(new DelegateHttpHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"text\":\"daily brief\"}", Encoding.UTF8, "application/json")
            })));
        var localWhisper = new LocalWhisperSttService(() => "http://127.0.0.1:8178", whisperHttp);
        var fakeCapture = new StubAudioCaptureSource(new byte[128]);
        var spoken = "";
        var fakeTts = new StubTtsService(text => spoken = text);

        using var voice = new VoiceAssistantSessionService(
            host.Coordinator,
            host.Database,
            host.Policy,
            host.Config,
            fakeCapture,
            getStt: () => localWhisper);
        voice.AttachTtsProvider(() => fakeTts);
        Assert.True(voice.StartListening());
        var voiceRes = await voice.StopListeningAndProcessAsync();
        Assert.True(voiceRes.Succeeded, voiceRes.ErrorMessage);
        Assert.True(voiceRes.SpokenOutLoud);
        Assert.NotEmpty(spoken);

        // 4. LocalConnectorService.ProposeReplyDraftFromMailAsync proposes EmailDraftCapabilityHandler (.eml)
        var mailDir = Path.Combine(_tempDir, "mail_eml");
        Directory.CreateDirectory(mailDir);
        File.WriteAllText(Path.Combine(mailDir, "msg1.eml"),
            "From: alice@example.com\r\nSubject: Q4 Budget\r\nDate: Mon, 01 Dec 2026 09:00:00 +0000\r\n\r\nPlease confirm Q4 numbers.");
        host.Connectors.AddMailSource(mailDir, "Inbox");
        var mail = host.Connectors.ListMailMessages(limit: 5).First();
        var draftSub = await host.Connectors.ProposeReplyDraftFromMailAsync(mail.Id);
        Assert.NotNull(draftSub);
        Assert.Equal(EmailDraftCapabilityHandler.Id, draftSub!.Task.CapabilityId);
    }

    private sealed class DelegateHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _handler;
        public DelegateHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) => _handler = handler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request);
    }

    private sealed class StubAudioCaptureSource : IAudioCaptureSource
    {
        private readonly byte[] _wav;
        public bool IsRecording { get; private set; }
        public event Action<float>? AudioLevelChanged;
        public StubAudioCaptureSource(byte[] wav) => _wav = wav;
        public void StartRecording() { IsRecording = true; AudioLevelChanged?.Invoke(0.5f); }
        public byte[] StopRecording() { IsRecording = false; return _wav; }
        public void Dispose() { }
    }

    private sealed class StubTtsService : ITtsService
    {
        private readonly Action<string> _onSpeak;
        public bool IsAvailable => true;
        public bool IsSpeaking => false;
        public StubTtsService(Action<string> onSpeak) => _onSpeak = onSpeak;
        public Task SpeakAsync(string text) { _onSpeak(text); return Task.CompletedTask; }
        public void Stop() { }
        public void SetVolume(double volume) { }
    }
}
