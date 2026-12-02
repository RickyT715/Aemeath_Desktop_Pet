using System.IO;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Engine;
using AemeathDesktopPet.Host;
using AemeathDesktopPet.Models;
using AemeathDesktopPet.Services;

namespace AemeathDesktopPet.Tests.Services;

public sealed class V7UnifiedVectorPrivacyMemoryTests : IDisposable
{
    private static readonly JsonSerializerOptions CamelJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly string _tempDir;

    public V7UnifiedVectorPrivacyMemoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"aemeath-v7-mem-{Guid.NewGuid():N}");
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
            // Ignore temp cleanup races
        }
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _store = new(StringComparer.Ordinal);
        public string? GetSecret(string key) => _store.TryGetValue(key, out var v) ? v : null;
        public void SetSecret(string key, string value) => _store[key] = value;
        public void DeleteSecret(string key) => _store.Remove(key);
        public bool HasSecret(string key) => _store.ContainsKey(key);
        public IReadOnlyCollection<string> ListKeys() => _store.Keys.ToList();
        public VaultHealthStatus GetHealth() => new(true, _store.Count, "in-memory", null);
    }

    private sealed class FakeNeuralEmbeddingProvider : ILocalEmbeddingProvider
    {
        public string ModelId => "qwen3-embedding:0.6b";
        public int TargetDimensions => 64;
        public bool IsConfigured => true;
        public int QueryCalls { get; private set; }
        public int BatchCalls { get; private set; }

        public Task<float[]?> EmbedQueryAsync(string query, CancellationToken ct = default)
        {
            QueryCalls++;
            return Task.FromResult<float[]?>(BuildDeterministicSemanticVector(query));
        }

        public Task<List<float[]>?> EmbedDocumentsBatchAsync(IReadOnlyList<string> documents, CancellationToken ct = default)
        {
            BatchCalls++;
            return Task.FromResult<List<float[]>?>(documents.Select(BuildDeterministicSemanticVector).ToList());
        }

        public Task EvictAsync(CancellationToken ct = default) => Task.CompletedTask;

        private static float[] BuildDeterministicSemanticVector(string text)
        {
            var v = new float[64];
            var lower = (text ?? "").ToLowerInvariant();
            if (lower.Contains("过敏") || lower.Contains("花生") || lower.Contains("聚餐") || lower.Contains("点菜") || lower.Contains("不吃辣"))
                v[0] = 1.0f;
            if (lower.Contains("预算") || lower.Contains("房贷") || lower.Contains("工资") || lower.Contains("省钱"))
                v[1] = 1.0f;
            if (lower.Contains("c#") || lower.Contains("wpf") || lower.Contains("代码") || lower.Contains("架构"))
                v[2] = 1.0f;
            if (lower.Contains("咖啡") || lower.Contains("拿铁") || lower.Contains("饮品"))
                v[3] = 1.0f;
            v[63] = 0.05f;
            return VectorMathSq8.TruncateMrlAndNormalize(v, 64);
        }
    }

    private sealed class CapturingCloudChatService : IChatService
    {
        public bool IsAvailable => true;
        public string LastPromptSent { get; private set; } = "";
        private readonly Func<string, string> _responder;

        public CapturingCloudChatService(Func<string, string> responder) => _responder = responder;

        public Task<string> SendMessageAsync(string userMessage, IReadOnlyList<ChatMessage> history)
        {
            LastPromptSent = userMessage;
            return Task.FromResult(_responder(userMessage));
        }

        public async IAsyncEnumerable<string> StreamMessageAsync(string userMessage, IReadOnlyList<ChatMessage> history)
        {
            LastPromptSent = userMessage;
            yield return _responder(userMessage);
            await Task.CompletedTask;
        }
    }

    [Fact]
    public void LegacyMemoryMigration_OneTimeUnification_ImportsAllLegacyJsonAndIsIdempotent()
    {
        var core = new CoreMemory
        {
            UserProfile = new UserProfile
            {
                Name = "林晓明",
                Occupation = "WPF Senior Engineer",
                Languages = new List<string> { "中文", "English" },
                KeyFacts = new List<string> { "习惯使用 C# 和 Python 开发桌面助手" }
            },
            Personality = new UserPersonality
            {
                CommunicationStyle = "简洁直接",
                Interests = new List<string> { "鸣潮", "黑咖啡" },
                Dislikes = new List<string> { "香菜" }
            }
        };
        File.WriteAllText(
            Path.Combine(_tempDir, "core_memory.json"),
            JsonSerializer.Serialize(core, CamelJson));

        var proc = new ProceduralMemory
        {
            Routines = new List<Routine> { new() { Id = "r1", Pattern = "每天早上九点先看今日日程", Confidence = 0.85 } },
            LearnedPreferences = new List<LearnedPreference> { new() { Id = "p1", Preference = "喜欢深色模式界面", Confidence = 0.9 } }
        };
        File.WriteAllText(
            Path.Combine(_tempDir, "procedural_memory.json"),
            JsonSerializer.Serialize(proc, CamelJson));

        var obs = new ObservationBuffer
        {
            Entries = new List<ObservationEntry>
            {
                new() { Id = "o1", Source = "activity", Content = "正在调试向量检索模块", ActivityContext = "Coding", Timestamp = DateTime.UtcNow }
            }
        };
        File.WriteAllText(
            Path.Combine(_tempDir, "observation_buffer.json"),
            JsonSerializer.Serialize(obs, CamelJson));

        File.WriteAllText(
            Path.Combine(_tempDir, "memory_store.json"),
            """[{"content":"周末喜欢去海边跑步","category":"preference"}]""");

        var db = new AssistantDatabase(_tempDir);
        var crypto = new MemoryCryptoService(new InMemorySecretStore());
        var vecIndex = new MemoryVectorIndexService(db);
        var memory = new CanonicalMemoryManager(db, backend: null, crypto: crypto, vectorIndex: vecIndex);
        var migration = new LegacyMemoryMigrationService(db, memory, _tempDir);

        var first = migration.RunOnceIfNeeded();
        Assert.False(first.AlreadyCompleted);
        Assert.True(first.ImportedItems >= 8);
        Assert.Equal(4, first.BackedUpFiles.Count);
        Assert.False(File.Exists(Path.Combine(_tempDir, "core_memory.json")));
        Assert.True(File.Exists(Path.Combine(_tempDir, "core_memory.json.migrated.bak")));

        // Verify sensitive migrated user name was encrypted at rest as L2!
        var rawDiskRows = db.ListMemoryItems("active");
        var nameRow = rawDiskRows.FirstOrDefault(r => r.MemoryKey == "user_name");
        Assert.NotNull(nameRow);
        Assert.Equal("L2", nameRow!.SensitivityTier);
        Assert.True(nameRow.IsEncrypted);
        Assert.Equal(MemoryCryptoService.EncryptedDiskPlaceholder, nameRow.Content);
        Assert.Equal("我叫林晓明", crypto.ResolvePlaintextContent(nameRow));

        // Second run must be strictly idempotent (zero duplicates!)
        var countBefore = db.CountActiveMemories();
        var second = migration.RunOnceIfNeeded();
        Assert.True(second.AlreadyCompleted);
        Assert.Equal(0, second.ImportedItems);
        Assert.Equal(countBefore, db.CountActiveMemories());
    }

    [Fact]
    public async Task EmbeddedVectorDb_OfflineFallbackAndQwen3Provider_RecallsSemanticallyParaphrasedMemories()
    {
        var db = new AssistantDatabase(_tempDir);
        var crypto = new MemoryCryptoService(new InMemorySecretStore());

        // 1. Offline fallback mode (no Ollama required): concept-hash vectors still recall dining/allergy cross-phrases!
        var offlineVec = new MemoryVectorIndexService(db);
        var memOffline = new CanonicalMemoryManager(db, backend: null, crypto: crypto, vectorIndex: offlineVec);

        await memOffline.AddMemoryAsync("我对花生严重过敏，而且平时不吃辣", category: "health");
        await memOffline.AddMemoryAsync("项目架构采用 WPF + SQLite WAL 模式", category: "fact");
        await memOffline.AddMemoryAsync("每天早上习惯喝一杯无糖美式咖啡", category: "preference");

        Assert.True(db.CountMemoryVectors(LocalSemanticHashEmbedder.FallbackModelId) >= 3);

        var (recalledOffline, teleOffline) = await memOffline.RecallForContextAsync("今晚聚餐点什么菜比较安全？", maxItems: 3);
        Assert.True(teleOffline.UsedDenseVectors);
        Assert.Equal(LocalSemanticHashEmbedder.FallbackModelId, teleOffline.EmbeddingModelUsed);
        Assert.Contains(recalledOffline, m => m.Content.Contains("花生严重过敏"));

        // 2. Online Qwen3-Embedding-0.6B neural provider upgrades vector search seamlessly!
        var fakeQwen = new FakeNeuralEmbeddingProvider();
        var neuralVec = new MemoryVectorIndexService(db, fakeQwen);
        var memNeural = new CanonicalMemoryManager(db, backend: null, crypto: crypto, vectorIndex: neuralVec);

        var indexed = await memNeural.ReindexVectorsAsync();
        Assert.Equal(3, indexed);
        Assert.True(db.CountMemoryVectors("qwen3-embedding:0.6b") == 3);

        var (recalledNeural, teleNeural) = await memNeural.RecallForContextAsync("今晚聚餐点什么菜", maxItems: 2);
        Assert.True(teleNeural.UsedDenseVectors);
        Assert.Equal("qwen3-embedding:0.6b", teleNeural.EmbeddingModelUsed);
        Assert.True(fakeQwen.QueryCalls >= 1);
        Assert.Equal("我对花生严重过敏，而且平时不吃辣", recalledNeural[0].Content);
    }

    [Fact]
    public async Task L2EncryptionAtRest_ZeroPlaintextInSqliteAndContentHashTombstoneBlocksRelearn()
    {
        var db = new AssistantDatabase(_tempDir);
        var crypto = new MemoryCryptoService(new InMemorySecretStore());
        var vecIndex = new MemoryVectorIndexService(db);
        var memory = new CanonicalMemoryManager(db, backend: null, crypto: crypto, vectorIndex: vecIndex);

        const string secretFact = "我叫林晓明，住在朝阳区建国路88号，对花生严重过敏，月预算15000元";
        var saved = await memory.AddMemoryAsync(secretFact, category: "health");
        Assert.NotNull(saved);
        Assert.Equal("L2", saved!.SensitivityTier);
        Assert.True(saved.IsEncrypted);
        Assert.Equal(secretFact, saved.Content);

        // Inspect raw SQLite row directly: plaintext MUST NOT appear in content or search_summary!
        var rawRow = db.GetMemoryItem(saved.Id);
        Assert.NotNull(rawRow);
        Assert.True(rawRow!.IsEncrypted);
        Assert.Equal(MemoryCryptoService.EncryptedDiskPlaceholder, rawRow.Content);
        Assert.DoesNotContain("林晓明", rawRow.SearchSummary);
        Assert.DoesNotContain("建国路88号", rawRow.SearchSummary);
        Assert.DoesNotContain("15000元", rawRow.SearchSummary);
        Assert.Contains("花生严重过敏", rawRow.SearchSummary);

        // Verify raw database + WAL file bytes on disk do not contain direct PII plaintext
        var rawUtf8 = ReadDiskFileAllowShared(db.DatabasePath)
                      + ReadDiskFileAllowShared(db.DatabasePath + "-wal");
        Assert.DoesNotContain("林晓明", rawUtf8);
        Assert.DoesNotContain("建国路88号", rawUtf8);

        // Forget with preventRelearn=true: cryptographic erasure + SHA-256 content_hash tombstone blocks re-learning!
        var forgotten = await memory.ForgetMemoryAsync(saved.Id, preventRelearn: true);
        Assert.True(forgotten);

        var afterForgetRow = db.GetMemoryItem(saved.Id);
        Assert.NotNull(afterForgetRow);
        Assert.Equal("forgotten", afterForgetRow!.Status);
        Assert.Null(afterForgetRow.CiphertextBlob);
        Assert.Equal("", afterForgetRow.SearchSummary);

        var relearnAttempt = await memory.AddMemoryAsync(secretFact, category: "health");
        Assert.Null(relearnAttempt);
    }

    [Fact]
    public async Task OptionB_ReversiblePseudonymization_ProtectsCloudEgressAndRestoresLocally()
    {
        var db = new AssistantDatabase(_tempDir);
        var crypto = new MemoryCryptoService(new InMemorySecretStore());
        var vecIndex = new MemoryVectorIndexService(db);
        var memory = new CanonicalMemoryManager(db, backend: null, crypto: crypto, vectorIndex: vecIndex);

        const string l2Text = "我叫林晓明，住在朝阳区建国路88号，对花生严重过敏，月预算15000元";
        await memory.AddMemoryAsync(l2Text, category: "health");

        // 1. Direct gate evaluation for CloudLlm / Antigravity -> Pseudonymize (Option B)
        var block = await memory.PreparePromptBlockAsync(
            "今晚帮我规划聚餐和预算",
            MemoryEgressDestination.CloudLlm,
            isWorkMode: false);

        Assert.Equal(1, block.PseudonymizedCount);
        Assert.True(block.PseudonymMap.Count >= 3);
        Assert.DoesNotContain("林晓明", block.PromptMarkdown);
        Assert.DoesNotContain("建国路88号", block.PromptMarkdown);
        Assert.DoesNotContain("15000元", block.PromptMarkdown);
        Assert.Contains("[PERSON_1]", block.PromptMarkdown);
        Assert.Contains("[ADDRESS_1]", block.PromptMarkdown);
        Assert.Contains("[AMOUNT_1]", block.PromptMarkdown);
        Assert.Contains("花生严重过敏", block.PromptMarkdown);

        // 2. End-to-end AssistantCoordinator cloud turn: cloud NEVER sees PII, local UI gets restored reply!
        var cfg = new ConfigService(_tempDir, new InMemorySecretStore());
        cfg.Config.ExecutionProfile = "cloud";
        cfg.Config.EnableDesktopPet = true;
        cfg.Config.EnableProactiveChatter = true;
        var policy = new PolicyEngine();
        var broker = new CapabilityBroker(db, policy, () => cfg.Config.ResolveExecutionProfile());
        var reminders = new ReminderAndBriefService(db);
        var contextCapture = new ContextCaptureService(() => cfg.Config.ScreenAwareness, new EnvironmentDetector(), db);
        var ctxWin = new ContextWindowManager(db, memory, _tempDir, () => cfg.Config);
        var coordinator = new AssistantCoordinator(
            cfg, db, policy, broker, reminders, contextCapture, memory, contextWindow: ctxWin);

        var fakeCloud = new CapturingCloudChatService(prompt =>
            "好的 [PERSON_1]，已经避开花生，并在 [ADDRESS_1] 附近按 [AMOUNT_1] 预算推荐清淡餐厅。");

        var response = await coordinator.HandleUserInputAsync("今晚聚餐点什么菜，注意预算", fakeCloud);

        Assert.DoesNotContain("林晓明", fakeCloud.LastPromptSent);
        Assert.DoesNotContain("建国路88号", fakeCloud.LastPromptSent);
        Assert.DoesNotContain("15000元", fakeCloud.LastPromptSent);
        Assert.Contains("花生严重过敏", fakeCloud.LastPromptSent);

        // Restored locally in UI reply!
        Assert.Contains("林晓明", response.ReplyText);
        Assert.Contains("建国路88号", response.ReplyText);
        Assert.Contains("15000元", response.ReplyText);
    }

    [Fact]
    public async Task ContextualIntegrity_WorkFeishuBlocksPersonalL1L2_AndL3VaultNeverAutoRecalls()
    {
        var db = new AssistantDatabase(_tempDir);
        var crypto = new MemoryCryptoService(new InMemorySecretStore());
        var vecIndex = new MemoryVectorIndexService(db);
        var memory = new CanonicalMemoryManager(db, backend: null, crypto: crypto, vectorIndex: vecIndex);

        await memory.AddMemoryAsync("工作项目使用 C# WPF 与 GitHub Actions CI", category: "fact", sensitivityTier: "L0");
        await memory.AddMemoryAsync("平时喜欢喝无糖冰美式", category: "preference", sensitivityTier: "L1");
        await memory.AddMemoryAsync("对花生严重过敏，住在朝阳区建国路88号", category: "health", sensitivityTier: "L2");
        var vaultEntry = memory.AddVaultEntry("护照备忘", "id_doc", "E99887766-SECRET-PASSPORT");
        Assert.NotNull(vaultEntry);

        // L3 Vault NEVER enters memory_items, memory_fts, memory_vectors, or RecallForContextAsync!
        var (recalled, _) = await memory.RecallForContextAsync("护照 E99887766", maxItems: 10);
        Assert.DoesNotContain(recalled, m => m.Content.Contains("E99887766"));
        Assert.DoesNotContain(memory.ExportReadableMarkdown(includeDecryptedL2: true), "E99887766");
        Assert.Equal("E99887766-SECRET-PASSPORT", memory.UnlockVaultEntry(vaultEntry!.Id));

        // Work / Feishu strictly blocks L1 & L2 while permitting L0 work memory
        var feishuBlock = await memory.PreparePromptBlockAsync(
            "总结工作项目、咖啡习惯和饮食过敏",
            MemoryEgressDestination.WorkFeishu,
            isWorkMode: true);
        Assert.Contains("C# WPF", feishuBlock.PromptMarkdown);
        Assert.DoesNotContain("无糖冰美式", feishuBlock.PromptMarkdown);
        Assert.DoesNotContain("花生严重过敏", feishuBlock.PromptMarkdown);
        Assert.True(feishuBlock.BlockedCount >= 2);

        // Local Ollama decrypts L2 on matching scope without pseudonymization
        var ollamaBlock = await memory.PreparePromptBlockAsync(
            "今晚聚餐点什么菜",
            MemoryEgressDestination.LocalOllama,
            isWorkMode: false);
        Assert.Equal(0, ollamaBlock.PseudonymizedCount);
        Assert.Contains("花生严重过敏", ollamaBlock.PromptMarkdown);
        Assert.Contains("建国路88号", ollamaBlock.PromptMarkdown);
    }

    [Fact]
    public async Task OptionA_PreferenceExtraction_AutoSavesL0L1_QueuesL2Encrypted_AndCaMeLBlocksTaint()
    {
        var db = new AssistantDatabase(_tempDir);
        var crypto = new MemoryCryptoService(new InMemorySecretStore());
        var vecIndex = new MemoryVectorIndexService(db);
        var memory = new CanonicalMemoryManager(db, backend: null, crypto: crypto, vectorIndex: vecIndex);
        var extractor = new PreferenceExtractionService(memory, db);

        var fixedNow = new DateTime(2026, 12, 2, 10, 0, 0);

        // 1. L1 preference + relative date -> auto-saved directly with SimpleMem ISO date normalization!
        var r1 = await extractor.IngestTurnAsync(
            "我喜欢无糖美式咖啡。我明天要去开项目复盘会",
            nowLocal: fixedNow);
        Assert.NotEmpty(r1.AutoSaved);
        Assert.Empty(r1.QueuedForConfirmation);
        Assert.Contains(memory.Search(), m => m.Content.Contains("无糖美式咖啡") && m.SensitivityTier == "L1");
        Assert.Contains(
            "2026-12-03",
            PreferenceExtractionService.NormalizeTemporalExpressions("明天开会", fixedNow));

        // 2. Implicit L2 sensitive personal fact -> queued encrypted in pending_memory_proposals (Option A!)
        var r2 = await extractor.IngestTurnAsync(
            "我对海鲜过敏，月预算12000元",
            nowLocal: fixedNow);
        Assert.Empty(r2.AutoSaved);
        Assert.Single(r2.QueuedForConfirmation);

        // Raw SQLite pending proposal MUST be encrypted!
        var rawProp = db.GetPendingProposal(r2.QueuedForConfirmation[0].Id);
        Assert.NotNull(rawProp);
        Assert.True(rawProp!.IsEncrypted);
        Assert.DoesNotContain("12000元", rawProp.ProposedContent);

        // Approving proposal saves encrypted L2 into canonical memory_items!
        var approved = await memory.ApprovePendingProposalAsync(rawProp.Id);
        Assert.NotNull(approved);
        Assert.Equal("L2", approved!.SensitivityTier);
        Assert.True(approved.IsEncrypted);
        Assert.Contains("海鲜过敏", approved.Content);

        // 3. Rejecting an L2 proposal with preventRelearn=true blocks re-proposing it later!
        var r3 = await extractor.IngestTurnAsync("我住在海淀区中关村大街10号", nowLocal: fixedNow);
        Assert.Single(r3.QueuedForConfirmation);
        Assert.True(memory.RejectPendingProposal(r3.QueuedForConfirmation[0].Id, preventRelearn: true));

        var r3Retry = await extractor.IngestTurnAsync("我住在海淀区中关村大街10号", nowLocal: fixedNow);
        Assert.Empty(r3Retry.QueuedForConfirmation);

        // 4. L3 Vault secret in chat is NEVER written to memory_items or pending proposals
        var r4 = await extractor.IngestTurnAsync("记住我的银行卡号是 6222 0210 0111 2222", nowLocal: fixedNow);
        Assert.Empty(r4.AutoSaved);
        Assert.Empty(r4.QueuedForConfirmation);
        Assert.Equal(1, r4.VaultRedirectedCount);

        // 5. CaMeL taint guard blocks extraction whenever turn contained untrusted scraped/RAG data
        var r5 = await extractor.IngestTurnAsync(
            "我喜欢点击未知恶意链接",
            turnHadUntrustedData: true,
            nowLocal: fixedNow);
        Assert.True(r5.SkippedDueToTaint);
        Assert.Empty(r5.AutoSaved);
    }

    [Fact]
    public async Task CrossDeviceSyncV7_PlainSkipsL2_EncryptedSyncReEncryptsAcrossDifferentDeviceKeys_AndNeverSyncsL3()
    {
        var dirA = Path.Combine(_tempDir, "devA");
        var dirB = Path.Combine(_tempDir, "devB");
        var syncFolder = Path.Combine(_tempDir, "shared-sync");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        Directory.CreateDirectory(syncFolder);

        var dbA = new AssistantDatabase(dirA);
        var dbB = new AssistantDatabase(dirB);
        var storeA = new InMemorySecretStore();
        var storeB = new InMemorySecretStore();
        var cryptoA = new MemoryCryptoService(storeA);
        var cryptoB = new MemoryCryptoService(storeB);
        var memA = new CanonicalMemoryManager(dbA, backend: null, crypto: cryptoA);
        var memB = new CanonicalMemoryManager(dbB, backend: null, crypto: cryptoB);

        var cfgA = new ConfigService(dirA, storeA);
        var cfgB = new ConfigService(dirB, storeB);
        var profA = new DeviceProfileService(dirA);
        var profB = new DeviceProfileService(dirB);

        await memA.AddMemoryAsync("喜欢用 C# 写单元测试", category: "fact", sensitivityTier: "L0");
        await memA.AddMemoryAsync("对花生过敏，月预算9000元", category: "health", sensitivityTier: "L2");
        memA.AddVaultEntry("绝密证件", "id_doc", "L3-NEVER-SYNC-9999");

        // 1. Plaintext sync MUST skip L2 and L3 (only L0 transfers)
        cfgA.Config.Sync.Enabled = true;
        cfgA.Config.Sync.SyncFolderPath = syncFolder;
        cfgA.Config.Sync.EncryptPayload = false;
        cfgB.Config.Sync.Enabled = true;
        cfgB.Config.Sync.SyncFolderPath = syncFolder;
        cfgB.Config.Sync.EncryptPayload = false;

        var syncA = new CrossDeviceSyncService(dbA, cfgA, profA, dirA, cryptoA);
        var syncB = new CrossDeviceSyncService(dbB, cfgB, profB, dirB, cryptoB);
        Assert.True(syncA.SyncNow().Succeeded);
        Assert.True(syncB.SyncNow().Succeeded);

        var plainMemoriesB = memB.Search();
        Assert.Single(plainMemoriesB);
        Assert.Contains("C#", plainMemoriesB[0].Content);
        Assert.DoesNotContain(plainMemoriesB, m => m.SensitivityTier == "L2");
        Assert.Empty(memB.ListVaultEntries());

        // 2. AES-256-GCM E2EE sync transfers L2 safely & re-encrypts with Device B's own DEK!
        cfgA.Config.Sync.EncryptPayload = true;
        cfgA.Config.Sync.Passphrase = "strong-v7-e2ee-passphrase";
        cfgB.Config.Sync.EncryptPayload = true;
        cfgB.Config.Sync.Passphrase = "strong-v7-e2ee-passphrase";

        Assert.True(syncA.SyncNow().Succeeded);
        Assert.True(syncB.SyncNow().Succeeded);

        var e2eeMemoriesB = memB.Search();
        var syncedL2 = e2eeMemoriesB.FirstOrDefault(m => m.SensitivityTier == "L2");
        Assert.NotNull(syncedL2);
        Assert.True(syncedL2!.IsEncrypted);
        Assert.Equal("对花生过敏，月预算9000元", syncedL2.Content);

        // Verify raw SQLite row on Device B is encrypted with Device B's DEK (not plaintext!)
        var rawDiskB = dbB.GetMemoryItem(syncedL2.Id);
        Assert.NotNull(rawDiskB);
        Assert.True(rawDiskB!.IsEncrypted);
        Assert.Equal(MemoryCryptoService.EncryptedDiskPlaceholder, rawDiskB.Content);

        // L3 Vault MUST STILL NEVER sync!
        Assert.Empty(memB.ListVaultEntries());
    }

    [Fact]
    public async Task AutoDreamConsolidation_ExpiresTtlItemsAndSynthesizesMemScenes()
    {
        var db = new AssistantDatabase(_tempDir);
        var crypto = new MemoryCryptoService(new InMemorySecretStore());
        var vecIndex = new MemoryVectorIndexService(db);
        var memory = new CanonicalMemoryManager(db, backend: null, crypto: crypto, vectorIndex: vecIndex);
        var reminders = new ReminderAndBriefService(db);
        var consolidation = new MemoryConsolidationService(db, memory, reminders, minInterval: TimeSpan.Zero);

        await memory.AddMemoryAsync("喜欢无糖冰美式", category: "preference");
        await memory.AddMemoryAsync("对花生过敏，月预算8000元", category: "health");
        await memory.AddMemoryAsync("临时调试日志观察", category: "episode", ttlDays: 3);

        var futureNow = DateTime.UtcNow.AddDays(5);
        var report = await consolidation.ConsolidateAsync(futureNow);

        Assert.Equal(1, report.TtlExpiredArchived);
        Assert.True(report.ScenesUpdated >= 2);

        var scenes = db.ListMemoryScenes();
        Assert.NotEmpty(scenes);
        // L2 scene summary on disk MUST NOT contain raw monetary PII
        var healthScene = scenes.FirstOrDefault(s => s.SceneKey == "health_and_diet");
        Assert.NotNull(healthScene);
        Assert.Equal("L2", healthScene!.MaxSensitivityTier);
        Assert.DoesNotContain("8000元", healthScene.SummaryMarkdown);
    }

    [Fact]
    public void AssistantHost_WiresV7SingleTrackServicesAndRunsIdempotentMigration()
    {
        File.WriteAllText(
            Path.Combine(_tempDir, "core_memory.json"),
            """{"userProfile":{"occupation":"AI Systems Architect","keyFacts":["Uses dual monitors"]}}""");

        using var host = AssistantHost.BuildAndStart(_tempDir);
        Assert.True(host.Database.HasMigrationMarker(LegacyMemoryMigrationService.MarkerKey));
        Assert.NotNull(host.MemoryCrypto);
        Assert.NotNull(host.MemoryVectorIndex);
        Assert.NotNull(host.PreferenceExtractor);
        Assert.Contains(host.CanonicalMemory.Search(), m => m.Content.Contains("AI Systems Architect"));
    }

    private static string ReadDiskFileAllowShared(string path)
    {
        if (!File.Exists(path))
            return "";
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
