using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Models;
using AemeathDesktopPet.Services;

namespace AemeathDesktopPet.Tests.Services;

/// <summary>
/// Verification suite for official Antigravity integration (agy CLI stream-json + local ConversationService):
/// - Full context packaging (system prefix, canonical memory, working brief, skills, RAG, desktop chips, history)
/// - PII redaction & &lt;untrusted_data&gt; quarantine before dispatch
/// - Strict LocalOnly execution profile blocking & loopback-only CSRF boundary
/// - Connect HTTP+JSON CreateConversation / GetConversation polling / ListConversations
/// - agy CLI stream-json NDJSON event parsing & AssistantCoordinator /antigravity + 发到antigravity routing
/// </summary>
public sealed class AntigravityChatServiceTests : IDisposable
{
    private readonly string _tempDir;

    public AntigravityChatServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"aemeath_agy_test_{Guid.NewGuid():N}");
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
    public void BuildContextPackage_PacksAllLayers_QuarantinesUntrustedData_AndRedactsSecrets()
    {
        var secretKey = "AIzaSyA12345678901234567890123456789012";
        var attachments = new List<ContextAttachment>
        {
            new()
            {
                Kind = "window_uia",
                SourceLabel = "VSCode - Program.cs",
                TextContent = $"Active code line with leaked key {secretKey}"
            }
        };
        var ragHits = new List<KnowledgeSearchHit>
        {
            new("doc1", "architecture.md", "c:\\architecture.md", 10, 22, "Hybrid RAG v3 uses Qwen3-Embedding-0.6B SQ8.", 0.91)
        };
        var history = new List<ChatMessage>
        {
            new("user", "We are shipping v4 today."),
            new("assistant", "Noted — all 1,292 tests are passing.")
        };

        var pkg = AntigravityChatService.BuildContextPackage(
            userMessage: "Draft the release notes from my context",
            stableSystemPrefix: "You are Aemeath.\n- [preference/semantic] Prefers concise Chinese replies",
            workingBrief: "## Active Open Loops\n- [Due Reminder] Tag v4.0 release",
            activeSkillsBlock: "## Active Skill: release-checklist\nVerify CI green before tagging.",
            windowedHistory: history,
            attachments: attachments,
            ragHits: ragHits,
            threadTitle: "Release v4 Planning");

        Assert.Equal("Release v4 Planning", pkg.Title);
        Assert.Equal(2, pkg.HistoryTurnCount);
        Assert.Equal(1, pkg.AttachmentCount);
        Assert.Equal(1, pkg.RagHitCount);
        Assert.True(pkg.ContainsUntrustedData);
        Assert.True(pkg.RedactedCount >= 1);
        Assert.True(pkg.EstimatedTokens > 40);

        Assert.Contains("<aemeath_context>", pkg.CombinedPrompt);
        Assert.Contains("Prefers concise Chinese replies", pkg.CombinedPrompt);
        Assert.Contains("Tag v4.0 release", pkg.CombinedPrompt);
        Assert.Contains("release-checklist", pkg.CombinedPrompt);
        Assert.Contains("<untrusted_data kind=\"desktop_context\" nonce=\"", pkg.CombinedPrompt);
        Assert.Contains("<untrusted_data kind=\"local_knowledge_base\" nonce=\"", pkg.CombinedPrompt);
        Assert.Contains("Qwen3-Embedding-0.6B SQ8", pkg.CombinedPrompt);
        Assert.Contains("[user]: We are shipping v4 today.", pkg.CombinedPrompt);
        Assert.Contains("<user_message>", pkg.CombinedPrompt);
        Assert.Contains("Draft the release notes from my context", pkg.CombinedPrompt);
        Assert.DoesNotContain(secretKey, pkg.CombinedPrompt);
    }

    [Fact]
    public async Task SecurityGuards_LocalOnlyBlocksDispatch_AndRemoteLsAddressIsRejected()
    {
        var cfg = new AntigravityConfig { CliPath = "nonexistent_agy_bin_xyz", Model = "flash", AllowConversationService = true };

        // 1. Remote non-loopback ANTIGRAVITY_LS_ADDRESS MUST be rejected so CSRF token never leaves machine
        using var remoteBlocked = new AntigravityChatService(
            () => cfg,
            () => ExecutionProfile.Hybrid,
            getEnv: key => key switch
            {
                "ANTIGRAVITY_LS_ADDRESS" => "evil.example.com:8443",
                "ANTIGRAVITY_CSRF_TOKEN" => "secret-csrf-token",
                _ => null
            });
        Assert.False(remoteBlocked.IsConversationServiceAvailable);
        Assert.False(remoteBlocked.IsAvailable);

        // 2. LocalOnly ExecutionProfile MUST block dispatch even when local ConversationService is present
        var httpCalls = 0;
        var handler = new StubHttpHandler(_ =>
        {
            httpCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        using var localOnly = new AntigravityChatService(
            () => cfg,
            () => ExecutionProfile.LocalOnly,
            httpHandler: handler,
            getEnv: key => key switch
            {
                "ANTIGRAVITY_LS_ADDRESS" => "127.0.0.1:41234",
                "ANTIGRAVITY_CSRF_TOKEN" => "local-csrf-token",
                _ => null
            });

        Assert.False(localOnly.IsAvailable);
        var pkg = AntigravityChatService.BuildContextPackage("Hello Antigravity");
        var res = await localOnly.SendPackageAsync(pkg);
        Assert.False(res.Succeeded);
        Assert.Equal("blocked", res.Transport);
        Assert.Equal(0, httpCalls);
    }

    [Fact]
    public async Task ConversationService_CreatesPollsAndListsConversations_WithOfficialConnectHeaders()
    {
        var cfg = new AntigravityConfig
        {
            CliPath = "nonexistent_agy_bin_xyz",
            Model = "pro",
            AllowConversationService = true,
            DefaultTags = new List<string> { "aemeath", "desktop" }
        };

        var capturedCreateBody = "";
        var capturedCsrf = "";
        var capturedConnectVer = "";
        var getPollCount = 0;

        var handler = new StubHttpHandler(async req =>
        {
            capturedCsrf = req.Headers.TryGetValues("x-antigravity-csrf-token", out var v1) ? v1.First() : "";
            capturedConnectVer = req.Headers.TryGetValues("Connect-Protocol-Version", out var v2) ? v2.First() : "";
            var body = await req.Content!.ReadAsStringAsync();

            if (req.RequestUri!.AbsolutePath.EndsWith("/CreateConversation", StringComparison.Ordinal))
            {
                capturedCreateBody = body;
                return JsonOk(new
                {
                    conversation = new
                    {
                        id = "conv-agy-001",
                        metadata = new { projectId = "proj-123" },
                        annotations = new { title = "Aemeath: Context Test" },
                        state = new { summary = "", runState = "RUN_STATE_RUNNING", updateTime = "2026-11-29T10:40:00Z" }
                    }
                });
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/GetConversation", StringComparison.Ordinal))
            {
                getPollCount++;
                var state = getPollCount >= 2 ? "RUN_STATE_IDLE" : "RUN_STATE_RUNNING";
                var summary = getPollCount >= 2 ? "Analyzed Aemeath context and generated response" : "";
                return JsonOk(new
                {
                    id = "conv-agy-001",
                    metadata = new { projectId = "proj-123" },
                    annotations = new { title = "Aemeath: Context Test" },
                    state = new { summary, runState = state, updateTime = "2026-11-29T10:40:02Z" }
                });
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/ListConversations", StringComparison.Ordinal))
            {
                return JsonOk(new
                {
                    conversations = new[]
                    {
                        new
                        {
                            id = "conv-agy-001",
                            annotations = new { title = "Aemeath: Context Test" },
                            state = new { summary = "Done", runState = "RUN_STATE_IDLE", updateTime = "2026-11-29T10:40:02Z" }
                        }
                    }
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var db = new AssistantDatabase(Path.Combine(_tempDir, "db_conv"));
        using var svc = new AntigravityChatService(
            () => cfg,
            () => ExecutionProfile.Hybrid,
            db: db,
            httpHandler: handler,
            getEnv: key => key switch
            {
                "ANTIGRAVITY_LS_ADDRESS" => "127.0.0.1:41234",
                "ANTIGRAVITY_CSRF_TOKEN" => "csrf-abc-999",
                "ANTIGRAVITY_PROJECT_ID" => "proj-123",
                _ => null
            });

        Assert.True(svc.IsConversationServiceAvailable);
        Assert.True(svc.IsAvailable);

        var pkg = AntigravityChatService.BuildContextPackage(
            userMessage: "Check my architecture notes",
            stableSystemPrefix: "Canonical memory: user loves C# WPF",
            threadTitle: "Aemeath: Context Test");

        var res = await svc.DispatchConversationAsync(pkg, waitForCompletion: true, pollTimeout: TimeSpan.FromSeconds(10));
        Assert.True(res.Succeeded);
        Assert.Equal("conversation_service", res.Transport);
        Assert.Equal("conv-agy-001", res.ConversationId);
        Assert.Equal("RUN_STATE_IDLE", res.RunState);
        Assert.Contains("Analyzed Aemeath context", res.Summary);
        Assert.Equal("csrf-abc-999", capturedCsrf);
        Assert.Equal("1", capturedConnectVer);
        Assert.Contains("\"model\":\"pro\"", capturedCreateBody);
        Assert.Contains("\"projectId\":\"proj-123\"", capturedCreateBody);
        Assert.Contains("user loves C# WPF", capturedCreateBody);
        Assert.Contains("Check my architecture notes", capturedCreateBody);

        var listed = await svc.ListConversationsAsync(pageSize: 5, tags: new[] { "aemeath" });
        Assert.Single(listed);
        Assert.Equal("conv-agy-001", listed[0].Id);
    }

    [Fact]
    public void ParseStreamJsonLine_HandlesIncrementalDeltas_DeduplicatesFinalResponse_AndExtractsUsage()
    {
        var deltaEvt = AntigravityChatService.ParseStreamJsonLineForTest(
            "{\"type\":\"delta\",\"delta\":\"Hello \",\"conversation_id\":\"c-42\"}",
            alreadyEmittedDelta: false);
        Assert.NotNull(deltaEvt);
        Assert.Equal("Hello ", deltaEvt!.Value.TextDelta);
        Assert.Equal("c-42", deltaEvt.Value.ConversationId);

        // Terminal response when deltas already emitted -> text suppressed, usage preserved
        var terminalAfterDelta = AntigravityChatService.ParseStreamJsonLineForTest(
            "{\"status\":\"SUCCESS\",\"response\":\"Hello world\",\"usage\":{\"input_tokens\":120,\"output_tokens\":25,\"thinking_tokens\":10,\"cache_read_tokens\":80}}",
            alreadyEmittedDelta: true);
        Assert.NotNull(terminalAfterDelta);
        Assert.Null(terminalAfterDelta!.Value.TextDelta);
        Assert.NotNull(terminalAfterDelta.Value.Usage);
        Assert.Equal(120, terminalAfterDelta.Value.Usage!.InputTokens);
        Assert.Equal(25, terminalAfterDelta.Value.Usage.OutputTokens);
        Assert.Equal(80, terminalAfterDelta.Value.Usage.CacheReadTokens);

        // Terminal response when NO deltas were emitted -> full response text returned
        var terminalOnly = AntigravityChatService.ParseStreamJsonLineForTest(
            "{\"status\":\"SUCCESS\",\"response\":\"Complete answer\"}",
            alreadyEmittedDelta: false);
        Assert.NotNull(terminalOnly);
        Assert.Equal("Complete answer", terminalOnly!.Value.TextDelta);
    }

    [Fact]
    public async Task Coordinator_SlashAndChineseCommands_PackageFullContextAndDispatchToAntigravity()
    {
        var dataDir = Path.Combine(_tempDir, "coord_data");
        var kbDir = Path.Combine(_tempDir, "kb_docs");
        Directory.CreateDirectory(kbDir);
        File.WriteAllText(Path.Combine(kbDir, "roadmap.md"), "Aemeath v4 roadmap: Hybrid RAG v3 and Antigravity bridge.\n");

        var cfgSvc = new ConfigService(dataDir);
        cfgSvc.Config.ExecutionProfile = "hybrid";
        cfgSvc.Config.AiProvider = "antigravity";
        cfgSvc.Config.Antigravity.CliPath = "nonexistent_agy_bin_xyz";
        cfgSvc.Config.Antigravity.Model = "flash";
        cfgSvc.Config.LocalRag.EnableDenseEmbeddings = false;
        cfgSvc.Save();

        using var db = new AssistantDatabase(dataDir);
        var policy = new PolicyEngine();
        var broker = new CapabilityBroker(db, policy, () => cfgSvc.Config.ResolveExecutionProfile());
        var reminders = new ReminderAndBriefService(db);
        var memory = new CanonicalMemoryManager(db);
        var context = new ContextCaptureService(
            () => cfgSvc.Config.ScreenAwareness,
            new AemeathDesktopPet.Engine.EnvironmentDetector(),
            db);
        using var kb = new LocalKnowledgeService(db);
        var ctxWin = new ContextWindowManager(db, memory, dataDir);
        var consolidation = new MemoryConsolidationService(db, memory, reminders);
        var skills = new SkillEngineService(dataDir);

        // Seed real assistant state: pinned core preference, due reminder, indexed KB doc, explicit clipboard context, and history
        var pinnedPref = memory.AddMemory("User prefers bilingual Chinese + English technical explanations", "preference", "lang_style")!;
        memory.SetPinned(pinnedPref.Id, true);
        reminders.CreateReminder("Review Antigravity bridge PR", DateTime.UtcNow.AddMinutes(-5));
        kb.AddAndIndexFolder(kbDir, "Project Docs");
        context.AttachClipboardText("Active editor snippet: AntigravityChatService integration check");

        var capturedPrompt = "";
        var handler = new StubHttpHandler(async req =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            if (req.RequestUri!.AbsolutePath.EndsWith("/CreateConversation", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(body);
                capturedPrompt = doc.RootElement.GetProperty("prompt")[0].GetProperty("text").GetString() ?? "";
                return JsonOk(new
                {
                    conversation = new
                    {
                        id = "conv-coord-99",
                        annotations = new { title = "Aemeath: Thread" },
                        state = new { summary = "Processed context", runState = "RUN_STATE_IDLE" }
                    }
                });
            }
            return JsonOk(new
            {
                id = "conv-coord-99",
                annotations = new { title = "Aemeath: Thread" },
                state = new { summary = "Processed context", runState = "RUN_STATE_IDLE" }
            });
        });

        using var agy = new AntigravityChatService(
            () => cfgSvc.Config.Antigravity,
            () => cfgSvc.Config.ResolveExecutionProfile(),
            db: db,
            httpHandler: handler,
            getEnv: key => key switch
            {
                "ANTIGRAVITY_LS_ADDRESS" => "127.0.0.1:41234",
                "ANTIGRAVITY_CSRF_TOKEN" => "csrf-coord-token",
                _ => null
            });

        var coordinator = new AssistantCoordinator(
            cfgSvc, db, policy, broker, reminders, context, memory,
            knowledge: kb, contextWindow: ctxWin, antigravity: agy, consolidation: consolidation, skills: skills);

        var thread = new ConversationThreadRecord { Title = "Antigravity Handoff" };
        db.UpsertConversationThread(thread);
        var history = new List<ChatMessage>
        {
            new("user", "Earlier we enabled SQLite WAL pooling."),
            new("assistant", "Yes, ChaosConcurrencyStress dropped to 1s.")
        };

        var resp = await coordinator.HandleUserInputStreamAsync(
            "发到antigravity 请结合我的 roadmap 和当前剪贴板内容总结下一步计划",
            chatService: agy,
            history: history,
            threadId: thread.Id);

        Assert.False(resp.HandledLocally);
        Assert.Contains("conv-coord-99", resp.ReplyText);
        Assert.Contains("[Source: Antigravity]", resp.Citations);
        Assert.Contains("User prefers bilingual Chinese + English", capturedPrompt);
        Assert.Contains("Review Antigravity bridge PR", capturedPrompt);
        Assert.Contains("Hybrid RAG v3 and Antigravity bridge", capturedPrompt);
        Assert.Contains("Active editor snippet: AntigravityChatService integration check", capturedPrompt);
        Assert.Contains("Earlier we enabled SQLite WAL pooling.", capturedPrompt);
        Assert.Contains("请结合我的 roadmap 和当前剪贴板内容总结下一步计划", capturedPrompt);
        // Ensure Canonical User Memory block is NOT duplicated between stablePrefix and workingBrief
        var memHeaderCount = capturedPrompt.Split("## Canonical User Memory (Host Verified)").Length - 1;
        Assert.Equal(1, memHeaderCount);

        var usage = db.GetLlmUsageSummary(lastDays: 1);
        Assert.True(usage.TotalCalls >= 1);
        Assert.True(usage.TotalPromptTokens > 50);
    }

    [Fact]
    public void ContextCapture_AttachLocalFile_PreservesHeadAndTailOnOversizedLog()
    {
        var dataDir = Path.Combine(_tempDir, "headtail_data");
        using var db = new AssistantDatabase(dataDir);
        var capture = new ContextCaptureService(() => new ScreenAwarenessConfig(), new AemeathDesktopPet.Engine.EnvironmentDetector(), db);

        var logPath = Path.Combine(_tempDir, "huge_crash.log");
        var huge = "START_MARKER_8KB_TEST\n" +
                   string.Join("\n", Enumerable.Range(1, 200).Select(i => $"[INFO] worker-{i % 4} processed item #{i} status=OK")) +
                   "\n[FATAL] FINAL_ERROR_CODE_9981: OutOfMemoryException\nEND_MARKER_8KB_TEST";
        File.WriteAllText(logPath, huge, Encoding.UTF8);

        var res = capture.AttachLocalFile(logPath);
        Assert.True(res.Succeeded);
        Assert.NotNull(res.Attachment);
        Assert.Contains("START_MARKER_8KB_TEST", res.Attachment!.TextContent);
        Assert.Contains("FINAL_ERROR_CODE_9981", res.Attachment.TextContent);
        Assert.Contains("END_MARKER_8KB_TEST", res.Attachment.TextContent);
        Assert.Contains("truncated", res.Attachment.TextContent);
    }

    [Fact]
    public async Task LocalKnowledge_MixedChineseQueryWithFilenameStem_RecallsNamedDocumentFirst()
    {
        var dataDir = Path.Combine(_tempDir, "kb_stem_data");
        var kbDir = Path.Combine(_tempDir, "kb_stem_docs");
        Directory.CreateDirectory(kbDir);
        File.WriteAllText(Path.Combine(kbDir, "troubleshooting_faq.md"), "# FAQ\nError E-4092 means Ollama is down.\n");
        File.WriteAllText(Path.Combine(kbDir, "meeting_nov28.md"), "# Sprint Sync Notes\nNext milestone deadline: 2026-12-05.\n");

        using var db = new AssistantDatabase(dataDir);
        using var kb = new LocalKnowledgeService(db);
        kb.AddAndIndexFolder(kbDir, "Docs");

        var hits = await kb.SearchAsync("结合我的深度工作偏好、到期提醒和 meeting_nov28 的截止日期，给出今日与本周工作安排建议。", limit: 3);
        Assert.NotEmpty(hits);
        Assert.Equal("meeting_nov28.md", hits[0].RelativePath);
        Assert.Contains("2026-12-05", hits[0].Snippet);
    }

    private static HttpResponseMessage JsonOk(object payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
    };

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _fn;
        public StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _fn(request);
    }
}
