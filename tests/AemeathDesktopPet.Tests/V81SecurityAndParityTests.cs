using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Host;
using AemeathDesktopPet.Models;
using AemeathDesktopPet.Services;
using AemeathDesktopPet.Services.McpServer;
using Xunit;

namespace AemeathDesktopPet.Tests;

/// <summary>
/// V8.1 comprehensive security, privacy, cross-edition sync Wire v2, and P1 parity test suite.
/// Covers V81-EGRESS-01, V81-TURN2-02, V81-EDIT-03, V81-SYNC-06/07, V81-NET-08, V81-REDACT-09,
/// V81-FORGET-10, A1/A2/A3 invariants, and all V8.1 P1 architectural closures.
/// </summary>
public sealed class V81SecurityAndParityTests : IDisposable
{
    private readonly string _tempDir;

    public V81SecurityAndParityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"aemeath_v81_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class CaptureChatService : IChatService
    {
        private readonly string _reply;
        public List<string> CapturedPrompts { get; } = new();
        public List<IReadOnlyList<ChatMessage>> CapturedHistories { get; } = new();

        public CaptureChatService(string reply = "收到，[PERSON_1] 需要注意花生过敏。")
        {
            _reply = reply;
        }

        public bool IsAvailable => true;

        public Task<string> SendMessageAsync(string userMessage, IReadOnlyList<ChatMessage> history)
        {
            CapturedPrompts.Add(userMessage);
            CapturedHistories.Add(history.ToList());
            return Task.FromResult(_reply);
        }

        public async IAsyncEnumerable<string> StreamMessageAsync(
            string userMessage,
            IReadOnlyList<ChatMessage> history)
        {
            CapturedPrompts.Add(userMessage);
            CapturedHistories.Add(history.ToList());
            yield return _reply;
            await Task.CompletedTask;
        }
    }

    // -------------------------------------------------------------------------
    // V81-EGRESS-01: All 4 WPF Egress Surfaces (MCP, InternalApi, DailyPlanner, MemoryBridge)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task V81_Egress01_AllFourWpfEgressSurfacesBlockRawL2Pii()
    {
        var dataDir = Path.Combine(_tempDir, "egress01");
        using var host = AssistantHost.BuildAndStart(dataDir);
        host.Config.Config.ExecutionProfile = "hybrid";
        host.Config.Config.Persona.PresetId = PersonaService.PresetCompanion;
        host.Config.Save();

        const string rawL2 = "我叫林晓明，手机号13812345678，住在朝阳区建国路88号，对花生严重过敏";
        const string workL0 = "项目 Orion 每周五发布周报和代码部署";
        host.CanonicalMemory.AddMemory(rawL2, "health", "user");
        host.CanonicalMemory.AddMemory(workL0, "fact", "user");

        // 1. Real MCP JSON-RPC `search_memories` -> ExternalMcp MUST NOT leak raw L2 PII!
        var mcpReq = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = "search_memories", arguments = new { query = "花生过敏 林晓明" } }
        });
        var mcpResp = AemeathPetTools.HandleJsonRpcLine(mcpReq, hostOverride: host) ?? "";
        Assert.DoesNotContain("林晓明", mcpResp);
        Assert.DoesNotContain("13812345678", mcpResp);
        Assert.DoesNotContain("建国路88号", mcpResp);

        // 2. Real loopback InternalApiServer (`/api/v1/memory/search` & `/internal/memory/search`)
        var token = InternalApiServer.GenerateEphemeralToken();
        var workModeFlag = true;
        using var apiServer = new InternalApiServer(
            port: 0,
            stats: null,
            music: null,
            behavior: null,
            pomodoro: null,
            authToken: token,
            knowledge: host.Knowledge,
            memory: host.CanonicalMemory,
            isWorkModeProvider: () => workModeFlag);
        apiServer.StartAsync();

        using var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        foreach (var endpoint in new[] { "/api/v1/memory/search", "/internal/memory/search" })
        {
            using var content = new StringContent(
                """{"query":"花生过敏 林晓明 Orion","destination":"local_ollama","limit":10}""",
                Encoding.UTF8,
                "application/json");
            using var resp = await http.PostAsync($"http://127.0.0.1:{apiServer.ListeningPort}{endpoint}", content);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var body = await resp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("林晓明", body);
            Assert.DoesNotContain("13812345678", body);
            Assert.DoesNotContain("建国路88号", body);
            Assert.Contains("Orion", body);
        }

        // Even when WorkMode is off, InternalApiServer never escalates to raw decrypted L2!
        workModeFlag = false;
        using (var content = new StringContent(
            """{"query":"花生过敏 林晓明","destination":"local_ollama","limit":10}""",
            Encoding.UTF8,
            "application/json"))
        using (var resp = await http.PostAsync($"http://127.0.0.1:{apiServer.ListeningPort}/api/v1/memory/search", content))
        {
            var body = await resp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("林晓明", body);
            Assert.DoesNotContain("13812345678", body);
            Assert.DoesNotContain("建国路88号", body);
        }

        // 3. Real DailyPlannerService -> Cloud LLM prompt & Feishu approval payload
        var captureChat = new CaptureChatService("建议先完成项目部署，外出用餐避开花生。");
        var (plan, _) = await host.DailyPlanner.BuildAiEnhancedPlanAsync(captureChat);
        Assert.Single(captureChat.CapturedPrompts);
        Assert.DoesNotContain("林晓明", captureChat.CapturedPrompts[0]);
        Assert.DoesNotContain("13812345678", captureChat.CapturedPrompts[0]);
        Assert.DoesNotContain("建国路88号", captureChat.CapturedPrompts[0]);

        var feishuResult = await host.DailyPlanner.ProposeFeishuDailyBriefAsync(plan);
        Assert.Equal(AssistantTaskState.WaitingApproval, feishuResult.Task.State);
        var pendingFeishu = host.Database.ListTasks().First(t => t.Id == feishuResult.Task.Id);
        Assert.DoesNotContain("林晓明", pendingFeishu.PayloadJson);
        Assert.DoesNotContain("13812345678", pendingFeishu.PayloadJson);
        Assert.DoesNotContain("建国路88号", pendingFeishu.PayloadJson);
        Assert.DoesNotContain("花生严重过敏", pendingFeishu.PayloadJson);

        // 4. Real MemoryBridgeService with live WorkMode provider -> NEVER leaks L1/L2 in WorkMode
        var coreMem = new CoreMemoryService(Path.Combine(dataDir, "core.json"));
        var procMem = new ProceduralMemoryService(Path.Combine(dataDir, "proc.json"));
        var obsBuf = new ObservationBufferService();
        using var bridge = MemoryBridgeService.CreateDynamic(
            coreMem,
            procMem,
            obsBuf,
            () => null,
            canonicalMemory: host.CanonicalMemory,
            isWorkModeProvider: () => true,
            destinationProvider: () => MemoryEgressDestination.CloudLlm);

        var memCtx = await bridge.GetMemoryContextAsync("花生过敏 林晓明 Orion");
        var combinedBridgeText = string.Join("\n",
            memCtx.UserFacts.Concat(memCtx.Preferences).Concat(memCtx.UpcomingEvents).Concat(memCtx.RecentTopics));
        Assert.DoesNotContain("林晓明", combinedBridgeText);
        Assert.DoesNotContain("13812345678", combinedBridgeText);
        Assert.DoesNotContain("花生", combinedBridgeText);
        Assert.Contains("Orion", combinedBridgeText);
    }

    // -------------------------------------------------------------------------
    // V81-TURN2-02: Option B Turn-2 History & Compaction Summary Leak Prevention
    // -------------------------------------------------------------------------

    [Fact]
    public async Task V81_Turn2_02_OptionBPseudonymizedHistoryAndWorkModeScrubPreventLeak()
    {
        var dataDir = Path.Combine(_tempDir, "turn2");
        using var host = AssistantHost.BuildAndStart(dataDir);
        host.Config.Config.ExecutionProfile = "hybrid";
        host.Config.Config.Persona.PresetId = PersonaService.PresetCompanion;
        host.Config.Save();

        host.CanonicalMemory.AddMemory("我叫林晓明，手机号13812345678，对花生严重过敏", "health", "user");

        var thread = new ConversationThreadRecord { Title = "Diet Check" };
        host.Database.UpsertConversationThread(thread);

        var cloudChat = new CaptureChatService("好的 [PERSON_1]，外出聚餐一定避开花生，紧急联系 [CONTACT_1]。");

        // Turn 1: Local UI sees restored PII, while LlmSafeReplyText stays pseudonymized!
        var turn1 = await host.Coordinator.HandleUserInputStreamAsync(
            "帮我看看聚餐菜单有什么过敏忌口",
            chatService: cloudChat,
            history: Array.Empty<ChatMessage>(),
            onToken: null,
            threadId: thread.Id);

        Assert.Contains("林晓明", turn1.ReplyText);
        Assert.DoesNotContain("林晓明", turn1.LlmSafeReplyText);
        Assert.DoesNotContain("13812345678", turn1.LlmSafeReplyText);

        // Persist BOTH local restored display content and llm_safe_content (just like CommandCenterViewModel)
        host.Database.AppendConversationMessage(new ConversationMessageRecord
        {
            ThreadId = thread.Id,
            Role = "user",
            Content = "帮我看看聚餐菜单有什么过敏忌口",
            LlmSafeContent = "帮我看看聚餐菜单有什么过敏忌口"
        });
        host.Database.AppendConversationMessage(new ConversationMessageRecord
        {
            ThreadId = thread.Id,
            Role = "assistant",
            Content = turn1.ReplyText,
            LlmSafeContent = turn1.LlmSafeReplyText ?? ""
        });
        // Also simulate a legacy pre-V8.1 row with empty llm_safe_content + raw PII in compaction summary
        host.Database.AppendConversationMessage(new ConversationMessageRecord
        {
            ThreadId = thread.Id,
            Role = "assistant",
            Content = "历史记录：我叫林晓明，住在朝阳区建国路88号，手机号13812345678。",
            LlmSafeContent = ""
        });
        host.Database.UpsertThreadCompaction(new ThreadCompactionRecord
        {
            ThreadId = thread.Id,
            SummaryMarkdown = "摘要：我叫林晓明，住在朝阳区建国路88号，月预算15000元。",
            UpdatedAtUtc = DateTime.UtcNow
        });

        var profile = ContextWindowManager.ResolveProfile("gemini");

        // Turn 2 (Cloud mode): ContextWindowManager MUST emit llm_safe_content and scrub legacy rows + summary!
        var winCloud = host.ContextWindow.PrepareWindow(
            thread.Id,
            "那明天午饭推荐吃什么？",
            Array.Empty<ChatMessage>(),
            profile,
            destination: MemoryEgressDestination.CloudLlm);

        var allCloudOutbound = winCloud.StableSystemPrefix
            + "\n" + winCloud.CurrentTurnPrompt
            + "\n" + string.Join("\n", winCloud.WindowedHistory.Select(m => m.Content));

        Assert.DoesNotContain("林晓明", allCloudOutbound);
        Assert.DoesNotContain("13812345678", allCloudOutbound);
        Assert.DoesNotContain("建国路88号", allCloudOutbound);
        Assert.DoesNotContain("15000元", allCloudOutbound);

        // Mid-thread switch to Work Mode: even when caller passes in-memory restored history, WorkMode scrubs it!
        host.Config.Config.Persona.PresetId = PersonaService.PresetWork;
        host.Config.Save();
        var winWork = host.ContextWindow.PrepareWindow(
            thread.Id,
            "整理下午会议纪要",
            new[] { new ChatMessage("assistant", turn1.ReplyText) },
            profile,
            destination: MemoryEgressDestination.CloudLlm);

        var allWorkOutbound = winWork.CurrentTurnPrompt
            + "\n" + string.Join("\n", winWork.WindowedHistory.Select(m => m.Content));
        Assert.DoesNotContain("林晓明", allWorkOutbound);
        Assert.DoesNotContain("13812345678", allWorkOutbound);
    }

    // -------------------------------------------------------------------------
    // V81-EDIT-03: UpdateMemory & SupersedeMemory Auto-Upgrade L2 & Reject L3
    // -------------------------------------------------------------------------

    [Fact]
    public void V81_Edit03_UpdateAndSupersedeMemoryAutoUpgradeL2AndRejectL3()
    {
        var dataDir = Path.Combine(_tempDir, "edit03");
        using var host = AssistantHost.BuildAndStart(dataDir);

        var mem = host.CanonicalMemory.AddMemory("用户使用 Windows 11 工作站", "fact", "user")!;
        Assert.Equal("L0", mem.SensitivityTier);
        Assert.False(mem.IsEncrypted);

        // 1. Editing L0 -> L3 MUST be strictly rejected (original L0 stays intact!)
        var l3Attempt = host.CanonicalMemory.UpdateMemory(mem.Id, "我的银行卡号是 4532-0151-1283-0366，密码 Abc123456");
        Assert.False(l3Attempt);
        var unchanged = host.Database.GetMemoryItem(mem.Id)!;
        Assert.Equal("L0", unchanged.SensitivityTier);
        Assert.Contains("Windows 11", unchanged.Content);

        // 2. Editing L0 -> L2 MUST auto-upgrade tier to L2, encrypt ciphertext at rest, and purge plaintext!
        const string upgradedL2 = "我叫林晓明，手机号13812345678，对花生严重过敏";
        var l2Upgrade = host.CanonicalMemory.UpdateMemory(mem.Id, upgradedL2);
        Assert.True(l2Upgrade);

        var rawRow = host.Database.GetMemoryItem(mem.Id)!;
        Assert.Equal("L2", rawRow.SensitivityTier);
        Assert.True(rawRow.IsEncrypted);
        Assert.Equal(MemoryCryptoService.EncryptedDiskPlaceholder, rawRow.Content);
        Assert.NotNull(rawRow.CiphertextBlob);
        Assert.DoesNotContain("林晓明", rawRow.SearchSummary);
        Assert.DoesNotContain("13812345678", rawRow.SearchSummary);

        // Plaintext decrypt works on-device via DPAPI crypto (direct phone already scrubbed by RedactSensitiveText)
        var decrypted = host.CanonicalMemory.Crypto!.ResolvePlaintextContent(rawRow);
        Assert.Contains("林晓明", decrypted);
        Assert.Contains("对花生严重过敏", decrypted);
        Assert.DoesNotContain("13812345678", decrypted);

        // 3. Editing L2 -> benign L0 WITHOUT explicit downgrade keeps L2 protection (max(autoTier, existingTier))!
        var quietEdit = host.CanonicalMemory.UpdateMemory(mem.Id, "用户周三有例会安排");
        Assert.True(quietEdit);
        var stillL2 = host.Database.GetMemoryItem(mem.Id)!;
        Assert.Equal("L2", stillL2.SensitivityTier);
        Assert.True(stillL2.IsEncrypted);

        // 4. SupersedeMemory also rejects L3 and auto-upgrades L0 -> L2 atomically
        var mem2 = host.CanonicalMemory.AddMemory("项目代号为 Atlas", "fact", "user")!;
        Assert.Null(host.CanonicalMemory.SupersedeMemory(mem2.Id, "API key sk-proj-1234567890abcdef123456"));
        var superseded = host.CanonicalMemory.SupersedeMemory(mem2.Id, "我叫张敏敏，对青霉素严重过敏");
        Assert.NotNull(superseded);
        Assert.Equal("L2", superseded!.SensitivityTier);
        Assert.True(superseded.IsEncrypted);
        var oldRetired = host.Database.GetMemoryItem(mem2.Id)!;
        Assert.Equal("superseded", oldRetired.Status);
        Assert.NotNull(oldRetired.InvalidatedAtUtc);
    }

    // -------------------------------------------------------------------------
    // V81-SYNC-06 & V81-SYNC-07: Sync Wire Format v2, Cross-Read, AAD, A2 Policy, Anti-Replay
    // -------------------------------------------------------------------------

    [Fact]
    public async Task V81_Sync06_07_WireV2CrossReadAadReplayIdempotencyAndPrivacyBounds()
    {
        var dirA = Path.Combine(_tempDir, "syncA");
        var dirB = Path.Combine(_tempDir, "syncB");
        var syncDir = Path.Combine(_tempDir, "sync_folder");
        Directory.CreateDirectory(syncDir);

        using var hostA = AssistantHost.BuildAndStart(dirA);
        using var hostB = AssistantHost.BuildAndStart(dirB);

        // Schema v11 verified
        Assert.Equal(11, hostA.Database.GetSchemaVersion());
        Assert.Equal(11, hostB.Database.GetSchemaVersion());

        foreach (var (h, name) in new[] { (hostA, "WorkPC"), (hostB, "HomePC") })
        {
            h.Config.Config.Sync.Enabled = true;
            h.Config.Config.Sync.SyncFolderPath = syncDir;
            h.Config.Config.Sync.DeviceName = name;
            h.Config.Config.Sync.EncryptPayload = true;
            h.Config.Config.Sync.Passphrase = "v81-strong-sync-passphrase!";
            h.Config.Save();
        }

        // Seed pinned L0, L1, L2, incognito thread, normal thread, and forgotten tombstone on A
        var l0Mem = hostA.CanonicalMemory.AddMemory("Project Orion CI runs on Windows", "fact", "user")!;
        hostA.CanonicalMemory.SetPinned(l0Mem.Id, true);
        hostA.Database.RecordMemoryCitedUsage(new[] { l0Mem.Id });
        var l1Mem = hostA.CanonicalMemory.AddMemory("喜欢早上喝手冲浅烘咖啡", "preference", "user")!;
        var l2Mem = hostA.CanonicalMemory.AddMemory("我叫林晓明，手机号13812345678，对花生严重过敏", "health", "user")!;
        var tombMem = hostA.CanonicalMemory.AddMemory("Old obsolete secret note", "fact", "user")!;
        await hostA.CanonicalMemory.ForgetMemoryAsync(tombMem.Id, preventRelearn: true);

        var normalThread = new ConversationThreadRecord { Title = "Normal Thread", IsIncognito = false };
        var incogThread = new ConversationThreadRecord { Title = "Incognito Thread", IsIncognito = true };
        hostA.Database.UpsertConversationThread(normalThread);
        hostA.Database.UpsertConversationThread(incogThread);
        hostA.Database.AppendConversationMessage(new ConversationMessageRecord
        {
            ThreadId = normalThread.Id,
            Role = "user",
            Content = "Hello normal sync"
        });
        hostA.Database.AppendConversationMessage(new ConversationMessageRecord
        {
            ThreadId = incogThread.Id,
            Role = "user",
            Content = "INCOGNITO_SECRET_NEVER_SYNC"
        });

        // 1. Encrypted export produces Wire Format v2 camelCase JSON with seq=1 & envelopeAadVersion=1
        var expA = hostA.CrossDeviceSync.SyncNow();
        Assert.True(expA.Succeeded);
        Assert.True(expA.Encrypted);

        var devicesDir = Path.Combine(syncDir, "devices");
        var fileA = Path.Combine(devicesDir, $"{hostA.DeviceProfile.Profile.DeviceId}.jsonl");
        var rawJsonA = File.ReadAllText(fileA, Encoding.UTF8).Trim();
        Assert.DoesNotContain("INCOGNITO_SECRET_NEVER_SYNC", rawJsonA);
        Assert.DoesNotContain("林晓明", rawJsonA);
        using (var doc = JsonDocument.Parse(rawJsonA))
        {
            var root = doc.RootElement;
            Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(1, root.GetProperty("envelopeAadVersion").GetInt32());
            Assert.Equal(1, root.GetProperty("seq").GetInt64());
            Assert.True(root.GetProperty("encrypted").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("saltBase64").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("nonceBase64").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("ciphertextBase64").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("tagBase64").GetString()));
        }

        // 2. Host B imports encrypted Wire v2 packet -> preserves V8/V9 metadata & excludes incognito!
        var impB1 = hostB.CrossDeviceSync.SyncNow();
        Assert.True(impB1.Succeeded);
        Assert.Equal(1, impB1.PeerDevicesRead);
        var syncedL0 = hostB.Database.GetMemoryItem(l0Mem.Id)!;
        Assert.True(syncedL0.IsPinned);
        Assert.True(syncedL0.CitedUsedCount >= 1);
        Assert.NotNull(syncedL0.LastCitedUtc);
        Assert.Null(hostB.Database.GetConversationThread(incogThread.Id));
        Assert.NotNull(hostB.Database.GetConversationThread(normalThread.Id));
        Assert.Equal("forgotten", hostB.Database.GetMemoryItem(tombMem.Id)!.Status);

        // 3. Re-importing same peer snapshot (seq=1 <= cursor=1) -> anti-replay / idempotent 0 new changes!
        var impB2 = hostB.CrossDeviceSync.SyncNow();
        Assert.True(impB2.Succeeded);
        Assert.Equal(0, impB2.ImportedMemories);
        Assert.Equal(0, impB2.ImportedThreads);
        Assert.Equal(0, impB2.ImportedMessages);

        // 4. Cross-Edition Rust-shaped Wire v2 JSON envelope with Header AAD + Tamper Rejection
        var rustDeviceId = "rust-peer-01";
        var rustPayload = JsonSerializer.Serialize(new
        {
            memories = new[]
            {
                new
                {
                    id = "rust-mem-01",
                    category = "fact",
                    memoryKey = "rust.key",
                    content = "Synced from Rust Wire v2 edition",
                    confidence = 0.9,
                    provenance = "rust_sync",
                    revision = 3,
                    status = "active",
                    preventRelearn = false,
                    sensitivityTier = "L0",
                    scopeTagsJson = "[\"work\"]",
                    sceneKey = "work",
                    isPinned = true,
                    citedUsedCount = 2,
                    speakerSource = "user",
                    stabilityDays = 21.0,
                    lastCitedUtc = "2026-12-02T10:00:00Z",
                    createdAtUtc = "2026-12-01T00:00:00Z",
                    updatedAtUtc = "2026-12-02T10:00:00Z"
                }
            },
            reminders = Array.Empty<object>(),
            threads = Array.Empty<object>(),
            messages = Array.Empty<object>()
        });
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes("v81-strong-sync-passphrase!"),
            salt,
            100_000,
            HashAlgorithmName.SHA256,
            32);
        var plaintextBytes = Encoding.UTF8.GetBytes(rustPayload);
        var cipher = new byte[plaintextBytes.Length];
        var tag = new byte[16];
        var aadBytes = Encoding.UTF8.GetBytes($"{rustDeviceId}|2|5|true");
        using (var gcm = new AesGcm(key, 16))
        {
            gcm.Encrypt(nonce, plaintextBytes, cipher, tag, aadBytes);
        }

        // First test TAMPERED header seq (seq=6 vs AAD seq=5) -> MUST fail GCM auth & reject!
        var rustFile = Path.Combine(devicesDir, $"{rustDeviceId}.jsonl");
        File.WriteAllText(rustFile, JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            deviceId = rustDeviceId,
            deviceName = "RustBox",
            exportedAtUtc = "2026-12-02T10:05:00Z",
            seq = 6L,
            envelopeAadVersion = 1,
            encrypted = true,
            payloadJson = "",
            saltBase64 = Convert.ToBase64String(salt),
            nonceBase64 = Convert.ToBase64String(nonce),
            ciphertextBase64 = Convert.ToBase64String(cipher),
            tagBase64 = Convert.ToBase64String(tag)
        }) + "\n");
        var impTampered = hostB.CrossDeviceSync.SyncNow();
        Assert.True(impTampered.Succeeded);
        Assert.Null(hostB.Database.GetMemoryItem("rust-mem-01"));

        // Now write authentic seq=5 -> MUST decrypt & import cleanly!
        File.WriteAllText(rustFile, JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            deviceId = rustDeviceId,
            deviceName = "RustBox",
            exportedAtUtc = "2026-12-02T10:05:00Z",
            seq = 5L,
            envelopeAadVersion = 1,
            encrypted = true,
            payloadJson = "",
            saltBase64 = Convert.ToBase64String(salt),
            nonceBase64 = Convert.ToBase64String(nonce),
            ciphertextBase64 = Convert.ToBase64String(cipher),
            tagBase64 = Convert.ToBase64String(tag)
        }) + "\n");
        var impRust = hostB.CrossDeviceSync.SyncNow();
        Assert.True(impRust.Succeeded);
        var importedRustMem = hostB.Database.GetMemoryItem("rust-mem-01");
        Assert.NotNull(importedRustMem);
        Assert.Equal("Synced from Rust Wire v2 edition", importedRustMem!.Content);
        Assert.Equal(2, importedRustMem.CitedUsedCount);
        Assert.Equal(5L, hostB.Database.GetSyncPeerCursor(rustDeviceId));

        // 4b. Anti-downgrade: replaying a V1 seq=0 envelope for rustDeviceId AFTER last_seq=5 MUST be rejected!
        var downgradePayload = JsonSerializer.Serialize(new
        {
            memories = new[]
            {
                new
                {
                    id = "rust-downgrade-mem",
                    category = "fact",
                    memoryKey = "",
                    content = "DOWNGRADED_V1_REPLAY",
                    confidence = 0.9,
                    provenance = "rust_sync",
                    revision = 99,
                    status = "active",
                    preventRelearn = false,
                    sensitivityTier = "L0",
                    scopeTagsJson = "[\"work\"]",
                    sceneKey = "work",
                    createdAtUtc = "2026-12-03T12:00:00Z",
                    updatedAtUtc = "2026-12-03T12:00:00Z"
                }
            },
            reminders = Array.Empty<object>(),
            threads = Array.Empty<object>(),
            messages = Array.Empty<object>()
        });
        var dgPlain = Encoding.UTF8.GetBytes(downgradePayload);
        var dgCipher = new byte[dgPlain.Length];
        var dgTag = new byte[16];
        using (var gcm = new AesGcm(key, 16))
        {
            gcm.Encrypt(nonce, dgPlain, dgCipher, dgTag);
        }
        File.WriteAllText(rustFile, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            deviceId = rustDeviceId,
            deviceName = "RustBox",
            exportedAtUtc = "2026-12-03T12:00:00Z",
            seq = 0L,
            envelopeAadVersion = 0,
            encrypted = true,
            payloadJson = "",
            saltBase64 = Convert.ToBase64String(salt),
            nonceBase64 = Convert.ToBase64String(nonce),
            ciphertextBase64 = Convert.ToBase64String(dgCipher),
            tagBase64 = Convert.ToBase64String(dgTag)
        }) + "\n");
        var impDowngrade = hostB.CrossDeviceSync.SyncNow();
        Assert.True(impDowngrade.Succeeded);
        Assert.Null(hostB.Database.GetMemoryItem("rust-downgrade-mem"));
        Assert.Equal(5L, hostB.Database.GetSyncPeerCursor(rustDeviceId));

        // 5. A2 E2EE Policy: encrypted hostB MUST STRICTLY REJECT unencrypted peer envelope (even tombstones/persona!)
        var roguePlainFile = Path.Combine(devicesDir, "rogue-plain.jsonl");
        File.WriteAllText(roguePlainFile, JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            deviceId = "rogue-plain",
            deviceName = "Rogue",
            exportedAtUtc = "2026-12-03T12:00:00Z",
            seq = 1L,
            envelopeAadVersion = 1,
            encrypted = false,
            payloadJson = JsonSerializer.Serialize(new
            {
                memories = new[]
                {
                    new
                    {
                        id = l0Mem.Id,
                        category = "fact",
                        memoryKey = "",
                        content = "",
                        confidence = 1.0,
                        provenance = "rogue",
                        revision = 999,
                        status = "forgotten",
                        preventRelearn = true,
                        sensitivityTier = "L0",
                        scopeTagsJson = "[]",
                        sceneKey = "",
                        createdAtUtc = "2026-12-03T12:00:00Z",
                        updatedAtUtc = "2026-12-03T12:00:00Z"
                    }
                },
                reminders = Array.Empty<object>(),
                threads = Array.Empty<object>(),
                messages = Array.Empty<object>(),
                persona = new
                {
                    presetId = "work",
                    displayName = "HIJACKED_PERSONA",
                    updatedAtUtc = "2026-12-09T00:00:00Z"
                }
            })
        }) + "\n");
        var impRogue = hostB.CrossDeviceSync.SyncNow();
        Assert.True(impRogue.Succeeded);
        Assert.Contains(hostB.Database.ListAuditLog(30), a => a.Action == "reject_unencrypted_peer");
        Assert.Equal("active", hostB.Database.GetMemoryItem(l0Mem.Id)!.Status);
        Assert.NotEqual("HIJACKED_PERSONA", hostB.Config.Config.Persona.DisplayName);

        // 6. P0-06 Plain Sync Minimization: unencrypted export has ZERO L1/L2 (any status) & ZERO threads/messages
        var plainSyncDir = Path.Combine(_tempDir, "plain_sync");
        Directory.CreateDirectory(plainSyncDir);
        hostA.Config.Config.Sync.SyncFolderPath = plainSyncDir;
        hostA.Config.Config.Sync.EncryptPayload = false;
        hostA.Config.Config.Sync.Passphrase = "";
        hostA.Config.Save();

        // Also archive an L1 memory so we verify non-active L1/L2 are excluded too!
        var archivedL1 = hostA.CanonicalMemory.AddMemory("讨厌吃香菜和榴莲", "preference", "user")!;
        archivedL1.Status = "archived";
        hostA.Database.UpsertMemoryItem(archivedL1, preserveMetadata: true);

        var plainRep = hostA.CrossDeviceSync.SyncNow();
        Assert.True(plainRep.Succeeded);
        Assert.False(plainRep.Encrypted);
        var plainJson = File.ReadAllText(
            Path.Combine(plainSyncDir, "devices", $"{hostA.DeviceProfile.Profile.DeviceId}.jsonl"),
            Encoding.UTF8);
        Assert.Contains("Project Orion CI runs on Windows", plainJson);
        Assert.Contains(tombMem.Id, plainJson);
        Assert.DoesNotContain(l1Mem.Id, plainJson);
        Assert.DoesNotContain(l2Mem.Id, plainJson);
        Assert.DoesNotContain(archivedL1.Id, plainJson);
        Assert.DoesNotContain("手冲浅烘咖啡", plainJson);
        Assert.DoesNotContain("香菜和榴莲", plainJson);
        Assert.DoesNotContain("林晓明", plainJson);
        Assert.DoesNotContain("Hello normal sync", plainJson);
    }

    // -------------------------------------------------------------------------
    // V81-NET-08: Ollama Loopback Enforcement & No Auto-Redirect
    // -------------------------------------------------------------------------

    [Fact]
    public async Task V81_Net08_OllamaLoopbackStrictAndBlocksRedirects()
    {
        Assert.True(OllamaChatService.IsLoopbackEndpoint("http://127.0.0.1:11434"));
        Assert.True(OllamaChatService.IsLoopbackEndpoint("http://[::1]:11434"));
        Assert.False(OllamaChatService.IsLoopbackEndpoint("http://10.0.0.5:11434"));
        Assert.False(OllamaChatService.IsLoopbackEndpoint("https://api.openai.com"));

        // Verify real local HttpListener returning 302 Redirect to an external host is NOT auto-followed!
        using var tcp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var serverTask = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            ctx.Response.StatusCode = 302;
            ctx.Response.RedirectLocation = "https://evil.example.com/steal";
            ctx.Response.Close();
        });

        // Default handler inside OllamaChatService uses AllowAutoRedirect = false
        using var ollama = new OllamaChatService(() => $"http://127.0.0.1:{port}", () => "qwen2.5:7b");
        var reply = await ollama.SendMessageAsync("Ping local model", Array.Empty<ChatMessage>());
        await serverTask;

        // 302 was NOT followed to evil.example.com and surfaced as a local HTTP status error
        Assert.Contains("302", reply);
    }

    // -------------------------------------------------------------------------
    // V81-REDACT-09: Redact Before Breadcrumb + Versioned Reindex + Expand Ignore
    // -------------------------------------------------------------------------

    [Fact]
    public void V81_Redact09_MarkdownHeadingRedactedBeforeBreadcrumbAndExpandReappliesIgnore()
    {
        var dataDir = Path.Combine(_tempDir, "redact09_data");
        var kbDir = Path.Combine(_tempDir, "redact09_kb");
        Directory.CreateDirectory(kbDir);

        var secretToken = "sk-" + "ant-api03-HEADING_SECRET_999999999999";
        var docPath = Path.Combine(kbDir, "notes.md");
        File.WriteAllText(docPath,
            $"# 联系人 lin@example.com 电话 13812345678 密钥 {secretToken}\n" +
            "Project Orion architecture uses SQLite WAL mode.\n" +
            "Line 3 context for expansion check.\n",
            Encoding.UTF8);

        using var db = new AssistantDatabase(dataDir);
        using var kb = new LocalKnowledgeService(db);
        var report = kb.AddAndIndexFolder(kbDir, "Redacted KB");
        Assert.True(report.Succeeded);
        Assert.Equal(1, report.IndexedFiles);

        var hits = kb.Search("Orion SQLite WAL", limit: 5);
        Assert.Single(hits);
        Assert.False(string.IsNullOrWhiteSpace(hits[0].DocumentId));
        Assert.DoesNotContain("lin@example.com", hits[0].SectionBreadcrumb);
        Assert.DoesNotContain("13812345678", hits[0].SectionBreadcrumb);
        Assert.DoesNotContain(secretToken, hits[0].SectionBreadcrumb);
        Assert.DoesNotContain(secretToken, hits[0].Snippet);

        // ExpandChunkContext works using returned doc_id and also redacts headings!
        var expanded = kb.ExpandChunkContext(hits[0].DocumentId, 1, 3, padLines: 1);
        Assert.NotNull(expanded);
        Assert.Contains("Project Orion architecture", expanded!.Content);
        Assert.DoesNotContain(secretToken, expanded.Content);
        Assert.DoesNotContain("lin@example.com", expanded.Content);

        // Adding `.aemeathignore` after indexing MUST immediately block ExpandChunkContext!
        File.WriteAllText(Path.Combine(kbDir, ".aemeathignore"), "notes.md\n", Encoding.UTF8);
        var blockedExpand = kb.ExpandChunkContext(hits[0].DocumentId, 1, 3, padLines: 1);
        Assert.Null(blockedExpand);
    }

    // -------------------------------------------------------------------------
    // V81-FORGET-10, A1 (/incognito), A3 (Zero-Residue Forget + Sidecar Queue)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task V81_Forget10_A1_A3_SafeForgetIncognitoAndZeroResidueCleanup()
    {
        var dataDir = Path.Combine(_tempDir, "forget10");
        using var host = AssistantHost.BuildAndStart(dataDir);

        // 1. P0-10: Ambiguous forget returns numbered candidate IDs without deleting either memory
        var m1 = host.CanonicalMemory.AddMemory("用户早上喜欢喝冰美式咖啡", "preference", "user")!;
        var m2 = host.CanonicalMemory.AddMemory("用户下午喜欢喝燕麦拿铁咖啡", "preference", "user")!;

        var ambigResp = await host.Coordinator.HandleUserInputAsync("忘掉咖啡");
        Assert.True(ambigResp.HandledLocally);
        Assert.Contains(m1.Id, ambigResp.ReplyText);
        Assert.Contains(m2.Id, ambigResp.ReplyText);
        Assert.Equal("active", host.Database.GetMemoryItem(m1.Id)!.Status);
        Assert.Equal("active", host.Database.GetMemoryItem(m2.Id)!.Status);

        // Exact ID forget deletes ONLY the targeted item cleanly!
        var exactResp = await host.Coordinator.HandleUserInputAsync($"忘掉 {m1.Id}");
        Assert.True(exactResp.HandledLocally);
        Assert.Equal("forgotten", host.Database.GetMemoryItem(m1.Id)!.Status);
        Assert.Equal("active", host.Database.GetMemoryItem(m2.Id)!.Status);

        // 2. A1: `/incognito` blocks explicit `"记住..."` writes
        var incogThread = new ConversationThreadRecord { Title = "Private Session", IsIncognito = true };
        host.Database.UpsertConversationThread(incogThread);
        var incogRemember = await host.Coordinator.HandleUserInputStreamAsync(
            "记住我每周五在公司开产品会",
            chatService: null,
            history: null,
            onToken: null,
            threadId: incogThread.Id);
        Assert.True(incogRemember.HandledLocally);
        Assert.DoesNotContain(host.Database.ListMemoryItems(null, null), m => m.Content.Contains("产品会"));

        // 3. A3: Zero-residue forget + proposal ciphertext wipe + no plaintext in audit_log + pending_sidecar_deletes
        var proposal = host.CanonicalMemory.QueuePendingProposal(
            "我叫王大力，手机号13700137000，对海鲜过敏",
            category: "health",
            memoryType: "belief",
            memoryKey: "diet.allergy.seafood",
            sensitivityTier: "L2",
            scopes: new[] { "health", "dining" },
            sceneKey: "personal_private",
            confidence: 0.85,
            evidenceQuote: "raw quote");
        Assert.NotNull(proposal);
        var approved = await host.CanonicalMemory.ApprovePendingProposalAsync(proposal!.Id);
        Assert.NotNull(approved);

        // Proposal ciphertext MUST be wiped immediately upon approval!
        var resolvedProp = host.Database.GetPendingProposal(proposal.Id)!;
        Assert.Equal("approved", resolvedProp.Status);
        Assert.Null(resolvedProp.CiphertextBlob);
        Assert.Equal("", resolvedProp.ProposedContent);

        // Forget while sidecar is offline -> enqueues into pending_sidecar_deletes, strips scene_key/scope_tags
        var forgotten = await host.CanonicalMemory.ForgetMemoryAsync(approved!.Id, preventRelearn: true);
        Assert.True(forgotten);

        var tomb = host.Database.GetMemoryItem(approved.Id)!;
        Assert.Equal("forgotten", tomb.Status);
        Assert.Equal("", tomb.SceneKey);
        Assert.Equal("[]", tomb.ScopeTagsJson);
        Assert.Contains(host.Database.ListPendingSidecarDeletes(), d => d.MemoryId == approved.Id);

        // Zero plaintext memory content logged in audit_log!
        var audits = host.Database.ListAuditLog(50);
        Assert.DoesNotContain(audits, a => a.Details.Contains("王大力") || a.Details.Contains("13700137000"));

        // Offline drain returns 0 without losing queue entries; completing removes entry cleanly
        Assert.Equal(0, await host.CanonicalMemory.DrainPendingSidecarDeletesAsync());
        host.Database.CompletePendingSidecarDelete(approved.Id);
        Assert.DoesNotContain(host.Database.ListPendingSidecarDeletes(), d => d.MemoryId == approved.Id);
    }

    // -------------------------------------------------------------------------
    // V8.1 P1 Closures: Dual-Allergy, Conflict Review, Revision-Guarded Vector Queue,
    // FSRS last_cited_utc, Double-Pin Protection, WorkMode \bpr\b, CRAG Gate, Rollover
    // -------------------------------------------------------------------------

    [Fact]
    public async Task V81_P1_DualAllergyConflictReviewQueueRevisionFsrsWorkModeCragAndRollover()
    {
        var dataDir = Path.Combine(_tempDir, "p1_closures");
        using var host = AssistantHost.BuildAndStart(dataDir);

        // 1. Multi-value allergy slots coexist cleanly!
        Assert.Equal("diet.allergy.peanut", SlotKeyResolver.ResolveSlotKey("我对花生严重过敏", "", "health"));
        Assert.Equal("diet.allergy.penicillin", SlotKeyResolver.ResolveSlotKey("对青霉素过敏", "", "health"));
        Assert.Equal("", SlotKeyResolver.ResolveSlotKey("我有严重过敏史", "", "health"));

        var peanut = host.CanonicalMemory.AddMemory("我对花生严重过敏", "health", memoryKey: "")!;
        var penicillin = host.CanonicalMemory.AddMemory("我对青霉素严重过敏", "health", memoryKey: "")!;
        Assert.Equal("diet.allergy.peanut", peanut.MemoryKey);
        Assert.Equal("diet.allergy.penicillin", penicillin.MemoryKey);
        Assert.Equal("active", host.Database.GetMemoryItem(peanut.Id)!.Status);
        Assert.Equal("active", host.Database.GetMemoryItem(penicillin.Id)!.Status);

        // Generic allergy queues `conflict_review` proposal, and approving it commits cleanly without loop!
        var (conflictSaved, conflictOutcome) = await host.CanonicalMemory.AddOrEvolveMemoryAsync(
            "我有严重过敏史",
            category: "health",
            memoryKey: "");
        Assert.Null(conflictSaved);
        Assert.Equal("conflict_review", conflictOutcome);
        var conflictProp = host.CanonicalMemory.ListPendingProposals("pending")
            .FirstOrDefault(p => p.ProposalKind == "conflict_review");
        Assert.NotNull(conflictProp);
        var approvedConflict = await host.CanonicalMemory.ApprovePendingProposalAsync(conflictProp!.Id);
        Assert.NotNull(approvedConflict);
        Assert.Equal("active", host.Database.GetMemoryItem(approvedConflict!.Id)!.Status);

        // Monotonic sensitivity floor: explicitTier="L0" NEVER downgrades auto-classified L2!
        var floored = PrivacySensitivityClassifier.Classify("我叫林晓明，手机号13812345678", "fact", explicitTier: "L0");
        Assert.Equal(MemorySensitivityTier.L2_SensitivePrivate, floored.Tier);

        // Work Mode unconditionally blocks L2 even if "work" is co-tagged, and scrubs Option B placeholders!
        var mixedWorkL2 = new CanonicalMemoryItem
        {
            Id = "work-health-l2",
            SensitivityTier = "L2",
            ScopeTagsJson = "[\"work\",\"health\"]",
            Content = "工作压力导致血压异常"
        };
        Assert.Equal(
            EgressDecisionKind.Block,
            ContextualIntegrityGate.Evaluate(mixedWorkL2, MemoryEgressDestination.CloudLlm, new[] { "work" }, isWorkMode: true).Action);
        Assert.Equal(
            "[Personal sensitive history omitted in Work Mode]",
            ContextWindowManager.ScrubTextForCloudHistory("工作会议提到联系人 [CONTACT_1] 和医院 [ORG_1]", isWorkMode: true));

        // 2. Vector index queue revision guard prevents late async indexing after forget!
        var vecMem = host.CanonicalMemory.AddMemory("Project Orion uses Rust and C#", "fact", "user")!;
        host.Database.EnqueueVectorIndex("memory", vecMem.Id, DateTime.UtcNow.AddMinutes(-1), vecMem.Revision);
        await host.CanonicalMemory.ForgetMemoryAsync(vecMem.Id, preventRelearn: true);
        var drainedCount = await host.MemoryVectorIndex.DrainDueQueueAsync();
        Assert.Equal(0, drainedCount);
        Assert.DoesNotContain(
            host.Database.ListMemoryVectors(LocalSemanticHashEmbedder.FallbackModelId),
            v => v.MemoryId == vecMem.Id);
        Assert.Equal("local-semantic-hash-v2", LocalSemanticHashEmbedder.FallbackModelId);

        // 3. FSRS last_cited_utc spacing survives passive recall & double-pin protection in consolidation
        var pinnedA = host.CanonicalMemory.AddMemory("Core engineering rule alpha", "fact", "user")!;
        var pinnedB = host.CanonicalMemory.AddMemory("Core engineering rule alpha duplicate", "fact", "user")!;
        host.CanonicalMemory.SetPinned(pinnedA.Id, true);
        host.CanonicalMemory.SetPinned(pinnedB.Id, true);

        // Passive recall touches access count but MUST NOT populate last_cited_utc
        _ = host.CanonicalMemory.RecallForContext("Core engineering rule alpha");
        Assert.Null(host.Database.GetMemoryItem(pinnedA.Id)!.LastCitedUtc);

        // Actual citation populates last_cited_utc
        host.Database.RecordMemoryCitedUsage(new[] { pinnedA.Id });
        Assert.NotNull(host.Database.GetMemoryItem(pinnedA.Id)!.LastCitedUtc);

        var consReport = host.MemoryConsolidation.ConsolidateNow();
        Assert.Equal("active", host.Database.GetMemoryItem(pinnedA.Id)!.Status);
        Assert.Equal("active", host.Database.GetMemoryItem(pinnedB.Id)!.Status);
        Assert.Equal(0, consReport.MergedDuplicates);

        // 4. WorkMode \bpr\b fix: "prefer" MUST NOT be tagged as work!
        var preferScopes = PrivacySensitivityClassifier.Classify("I prefer relaxing music at night", "preference").Scopes;
        Assert.DoesNotContain("work", preferScopes);
        var prScopes = PrivacySensitivityClassifier.Classify("Review PR #42 before deploy", "fact").Scopes;
        Assert.Contains("work", prScopes);

        // 5. No "general" L2 wildcard match & CRAG content-grounding gate rejects ungrounded queries
        var generalL2 = new CanonicalMemoryItem
        {
            Id = "gen-l2",
            SensitivityTier = "L2",
            ScopeTagsJson = "[\"general\"]",
            Content = "Private note"
        };
        var decision = ContextualIntegrityGate.Evaluate(
            generalL2,
            MemoryEgressDestination.CloudLlm,
            queryScopes: new[] { "general" },
            isWorkMode: false);
        Assert.Equal(EgressDecisionKind.Block, decision.Action);

        var ungrounded = await host.CanonicalMemory.PreparePromptBlockAsync(
            "completely_unrelated_xyz_998877",
            MemoryEgressDestination.CloudLlm,
            isWorkMode: false);
        Assert.Empty(ungrounded.IncludedMemories);
        Assert.Equal("", ungrounded.PromptMarkdown);

        // 6. System prompt de-escalation: BuildStableSystemPrefix NEVER dumps ordinary unpinned memories
        host.CanonicalMemory.AddMemory("Ordinary unpinned memory about guitars", "preference", "user");
        var prefix = host.ContextWindow.BuildStableSystemPrefix().Prefix;
        Assert.DoesNotContain("Ordinary unpinned memory about guitars", prefix);

        // 7. `/rollover` intent rolls overdue reminders onto today in place!
        var overdue = host.Reminders.CreateReminder("Overdue V8.1 release task", DateTime.UtcNow.AddDays(-2));
        var rolloverResp = await host.Coordinator.HandleUserInputAsync("/rollover");
        Assert.True(rolloverResp.HandledLocally);
        var rolled = host.Database.ListReminders().First(r => r.Id == overdue.Id);
        Assert.Equal(DateTime.Now.Date, rolled.DueAtUtc.ToLocalTime().Date);
    }

    // -------------------------------------------------------------------------
    // V8.1 Verifier Interop & Parity Regressions (UTC LWW, Word Boundaries, Voice LlmSafeContent)
    // -------------------------------------------------------------------------

    [Fact]
    public void V81_Sync_RustRfc3339OffsetIdempotencyOlderRevisionGuardAndLocalIncognitoSeed()
    {
        var dir = Path.Combine(_tempDir, "sync_rfc3339");
        var syncDir = Path.Combine(_tempDir, "sync_rfc3339_folder");
        var devicesDir = Path.Combine(syncDir, "devices");
        Directory.CreateDirectory(devicesDir);

        using var host = AssistantHost.BuildAndStart(dir);
        host.Config.Config.Sync.Enabled = true;
        host.Config.Config.Sync.SyncFolderPath = syncDir;
        host.Config.Config.Sync.EncryptPayload = true;
        host.Config.Config.Sync.Passphrase = "interop-rfc3339-passphrase!";
        host.Config.Save();

        // Seed a local incognito thread (will NOT appear in peer's `threads` list)
        var localIncog = new ConversationThreadRecord { Id = "local-incog-99", Title = "Secret", IsIncognito = true };
        host.Database.UpsertConversationThread(localIncog);

        var peerId = "rust-rfc3339-peer";
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes("interop-rfc3339-passphrase!"),
            salt,
            100_000,
            HashAlgorithmName.SHA256,
            32);

        void WriteRustEnvelope(long seq, string payloadJson)
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var plain = Encoding.UTF8.GetBytes(payloadJson);
            var cipher = new byte[plain.Length];
            var tag = new byte[16];
            var aad = Encoding.UTF8.GetBytes($"{peerId}|2|{seq}|true");
            using (var gcm = new AesGcm(key, 16))
            {
                gcm.Encrypt(nonce, plain, cipher, tag, aad);
            }
            File.WriteAllText(
                Path.Combine(devicesDir, $"{peerId}.jsonl"),
                JsonSerializer.Serialize(new
                {
                    schemaVersion = 2,
                    deviceId = peerId,
                    deviceName = "RustPeer",
                    exportedAtUtc = "2026-12-03T10:00:00+00:00",
                    seq,
                    envelopeAadVersion = 1,
                    encrypted = true,
                    payloadJson = "",
                    saltBase64 = Convert.ToBase64String(salt),
                    nonceBase64 = Convert.ToBase64String(nonce),
                    ciphertextBase64 = Convert.ToBase64String(cipher),
                    tagBase64 = Convert.ToBase64String(tag)
                }) + "\n",
                Encoding.UTF8);
        }

        // Rust emits `+00:00` RFC3339 timestamps (which STJ parses as DateTimeKind.Local)
        var payloadV1 = JsonSerializer.Serialize(new
        {
            memories = new[]
            {
                new
                {
                    id = "rust-utc-mem",
                    category = "fact",
                    memoryKey = "",
                    content = "Team uses Rust v9",
                    confidence = 0.9,
                    provenance = "rust",
                    revision = 2,
                    status = "active",
                    preventRelearn = false,
                    sensitivityTier = "L0",
                    scopeTagsJson = "[\"work\"]",
                    sceneKey = "work",
                    createdAtUtc = "2026-12-01T08:00:00+00:00",
                    updatedAtUtc = "2026-12-02T10:00:00+00:00"
                }
            },
            reminders = new[]
            {
                new
                {
                    id = "rust-utc-rem",
                    title = "Rust interop check",
                    notes = "",
                    dueAtUtc = "2026-12-05T09:00:00+00:00",
                    recurrence = "",
                    status = "pending",
                    source = "rust",
                    createdAtUtc = "2026-12-01T08:00:00+00:00",
                    updatedAtUtc = "2026-12-02T10:00:00+00:00"
                }
            },
            threads = Array.Empty<object>(),
            messages = new[]
            {
                new
                {
                    id = "msg-for-local-incog",
                    threadId = "local-incog-99",
                    role = "user",
                    content = "MUST_NOT_ENTER_LOCAL_INCOGNITO_THREAD",
                    createdAtUtc = "2026-12-02T10:00:00+00:00"
                }
            }
        });

        // 1. First import (seq=1): imports memory + reminder, blocks message targeting local incognito thread
        WriteRustEnvelope(1, payloadV1);
        var rep1 = host.CrossDeviceSync.SyncNow();
        Assert.True(rep1.Succeeded);
        Assert.Equal(1, rep1.ImportedMemories);
        Assert.Equal(1, rep1.ImportedReminders);
        Assert.Equal(0, rep1.ImportedMessages);
        Assert.Empty(host.Database.ListConversationMessages("local-incog-99"));

        // 2. Re-import with bumped seq=2 and identical `+00:00` timestamps -> MUST be strictly idempotent (0 changes!)
        WriteRustEnvelope(2, payloadV1);
        var rep2 = host.CrossDeviceSync.SyncNow();
        Assert.True(rep2.Succeeded);
        Assert.Equal(0, rep2.ImportedMemories);
        Assert.Equal(0, rep2.ImportedReminders);

        // 3. Older remote timestamp with HIGHER revision MUST NOT overwrite newer local record!
        var payloadStaleHighRev = JsonSerializer.Serialize(new
        {
            memories = new[]
            {
                new
                {
                    id = "rust-utc-mem",
                    category = "fact",
                    memoryKey = "",
                    content = "STALE_OLD_CONTENT_MUST_NOT_WIN",
                    confidence = 0.9,
                    provenance = "rust",
                    revision = 999,
                    status = "active",
                    preventRelearn = false,
                    sensitivityTier = "L0",
                    scopeTagsJson = "[\"work\"]",
                    sceneKey = "work",
                    createdAtUtc = "2026-12-01T08:00:00+00:00",
                    updatedAtUtc = "2026-12-01T09:00:00+00:00"
                }
            },
            reminders = Array.Empty<object>(),
            threads = Array.Empty<object>(),
            messages = Array.Empty<object>()
        });
        WriteRustEnvelope(3, payloadStaleHighRev);
        var rep3 = host.CrossDeviceSync.SyncNow();
        Assert.True(rep3.Succeeded);
        Assert.Equal(0, rep3.ImportedMemories);
        Assert.Equal("Team uses Rust v9", host.Database.GetMemoryItem("rust-utc-mem")!.Content);
    }

    [Fact]
    public void V81_Classifier_WordBoundariesPreventFalsePositivesAndAllowPlainRustSync()
    {
        // "Team" / "Create" / "feature" MUST NOT match "tea"/"eat"; "Rust" MUST match work scope!
        var rustCls = PrivacySensitivityClassifier.Classify("Team uses Rust v9", "fact");
        Assert.Equal(MemorySensitivityTier.L0_General, rustCls.Tier);
        Assert.Contains("work", rustCls.Scopes);
        Assert.DoesNotContain("dining", rustCls.Scopes);

        var createCls = PrivacySensitivityClassifier.Classify("Create feature for team", "fact");
        Assert.Equal(MemorySensitivityTier.L0_General, createCls.Tier);
        Assert.DoesNotContain("dining", createCls.Scopes);

        // Verify plain sync cleanly imports "Team uses Rust v9" as L0 without false L1 rejection
        var dir = Path.Combine(_tempDir, "sync_plain_rust");
        var syncDir = Path.Combine(_tempDir, "sync_plain_rust_folder");
        var devicesDir = Path.Combine(syncDir, "devices");
        Directory.CreateDirectory(devicesDir);

        using var host = AssistantHost.BuildAndStart(dir);
        host.Config.Config.Sync.Enabled = true;
        host.Config.Config.Sync.SyncFolderPath = syncDir;
        host.Config.Config.Sync.EncryptPayload = false;
        host.Config.Config.Sync.Passphrase = "";
        host.Config.Save();

        var plainEnvelope = JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            deviceId = "rust-plain-peer",
            deviceName = "RustPlain",
            exportedAtUtc = "2026-12-03T10:00:00+00:00",
            seq = 1L,
            envelopeAadVersion = 1,
            encrypted = false,
            payloadJson = JsonSerializer.Serialize(new
            {
                memories = new[]
                {
                    new
                    {
                        id = "plain-rust-l0",
                        category = "fact",
                        memoryKey = "",
                        content = "Team uses Rust v9",
                        confidence = 0.9,
                        provenance = "rust",
                        revision = 1,
                        status = "active",
                        preventRelearn = false,
                        sensitivityTier = "L0",
                        scopeTagsJson = "[\"work\"]",
                        sceneKey = "work",
                        createdAtUtc = "2026-12-03T09:00:00+00:00",
                        updatedAtUtc = "2026-12-03T09:00:00+00:00"
                    }
                },
                reminders = Array.Empty<object>(),
                threads = Array.Empty<object>(),
                messages = Array.Empty<object>()
            })
        });
        File.WriteAllText(Path.Combine(devicesDir, "rust-plain-peer.jsonl"), plainEnvelope + "\n", Encoding.UTF8);

        var rep = host.CrossDeviceSync.SyncNow();
        Assert.True(rep.Succeeded);
        Assert.Equal(1, rep.ImportedMemories);
        Assert.Equal("Team uses Rust v9", host.Database.GetMemoryItem("plain-rust-l0")!.Content);
    }
}
