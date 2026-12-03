using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Engine;
using AemeathDesktopPet.Host;
using AemeathDesktopPet.Models;
using AemeathDesktopPet.Services;

namespace AemeathDesktopPet.Tests.Services;

public sealed class V6PersonaPluginsFeishuSyncTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    private string CreateTempDir(string prefix = "aemeath_v6_")
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Ignore temp cleanup race
            }
        }
    }

    // --- 1. Unified Persona ---

    [Fact]
    public void UnifiedPersona_CompanionWorkAndCustomPresets_AreConsistentAndKvCacheStable()
    {
        var dir = CreateTempDir();
        using var db = new AssistantDatabase(dir);
        var mem = new CanonicalMemoryManager(db);
        var cfg = new AppConfig();
        var ctxMgr = new ContextWindowManager(db, mem, dir, () => cfg);

        // Default companion persona matches across Pet Chat and Command Center
        var (prefix1, hash1) = ctxMgr.BuildStableSystemPrefix();
        var (prefix2, hash2) = ctxMgr.BuildStableSystemPrefix();
        Assert.Equal(hash1, hash2);
        Assert.Contains("Aemeath", prefix1);
        Assert.Contains("Startorch Academy", prefix1);

        var petPrompt = ChatPromptBuilder.BuildSystemPrompt(new AemeathStats(), cfg);
        Assert.Contains("Startorch Academy", petPrompt);
        Assert.Contains("Fleet Snowfluff", petPrompt);

        // Work Focus preset removes roleplay emotes while preserving unified Aemeath identity
        cfg.Persona.PresetId = PersonaService.PresetWork;
        cfg.Persona.UseRoleplayEmotes = false;
        var (workPrefix, workHash) = ctxMgr.BuildStableSystemPrefix();
        Assert.NotEqual(hash1, workHash);
        Assert.Contains("Work Focus", workPrefix);
        Assert.DoesNotContain("*twirls microphone*", workPrefix);

        // Custom persona applies identically to both Pet Chat & Command Center
        cfg.Persona.PresetId = PersonaService.PresetCustom;
        cfg.Persona.CustomSystemPrompt = "You are Aemeath Prime, a focused engineering partner.";
        var (customPrefix, _) = ctxMgr.BuildStableSystemPrefix();
        var customPet = ChatPromptBuilder.BuildSystemPrompt(new AemeathStats(), cfg);
        Assert.Contains("Aemeath Prime", customPrefix);
        Assert.Contains("Aemeath Prime", customPet);
    }

    // --- 2. Fullscreen Defaults & Non-Skipping ---

    [Fact]
    public void FullscreenDefaults_NeverSkipFullscreenGamesOrVideosByDefault()
    {
        var cfg = new AppConfig();

        Assert.False(cfg.ScreenAwareness.SkipFullscreenApps);
        Assert.False(cfg.Tts.AutoMuteFullscreen);
        Assert.False(cfg.LocalRag.PauseIndexingOnFullscreen);
        Assert.False(cfg.DeferRemindersInFullscreen);

        var env = new EnvironmentDetector();
        using var sa = new ScreenAwarenessService(
            () => cfg.ScreenAwareness,
            () => new AemeathStats(),
            () => cfg.CatName,
            env,
            () => cfg.Persona);

        // With default SkipFullscreenApps = false, ShouldSkipFullscreen is always false
        Assert.False(sa.ShouldSkipFullscreen(cfg.ScreenAwareness));
    }

    // --- 3. Plug-and-Play Plugins & Work PC Mode Isolation ---

    [Fact]
    public void Plugins_SeedBuiltIns_DiscoverCustomManifest_AndIsolateWorkVsHomeDevices()
    {
        var workDir = CreateTempDir("v6_work_");
        var homeDir = CreateTempDir("v6_home_");

        var workProfile = new DeviceProfileService(workDir);
        var workPlugins = new IntegrationPluginService(workDir, workProfile);

        var homeProfile = new DeviceProfileService(homeDir);
        var homePlugins = new IntegrationPluginService(homeDir, homeProfile);

        // 4 built-in plug-and-play manifests seeded automatically
        var initial = workPlugins.ListPlugins();
        Assert.Equal(4, initial.Count);
        Assert.Contains(initial, p => p.Manifest.Id == IntegrationPluginService.BuiltInActivityTrackerId);
        Assert.Contains(initial, p => p.Manifest.Id == IntegrationPluginService.ExternalChromeMonitorId);
        Assert.Contains(initial, p => p.Manifest.Id == IntegrationPluginService.ExternalPomodoroPipeId);
        Assert.Contains(initial, p => p.Manifest.Id == IntegrationPluginService.FeishuAssistantId);

        // Drop in a custom user plugin manifest on Work PC only
        var customDir = Path.Combine(workPlugins.PluginsDirectory, "custom-jira-helper");
        Directory.CreateDirectory(customDir);
        File.WriteAllText(Path.Combine(customDir, "plugin.json"), """
            {
              "id": "custom-jira-helper",
              "name": "Jira Sprint Helper",
              "version": "1.0.0",
              "kind": "custom",
              "category": "productivity",
              "description": "Custom work-PC plugin",
              "defaultEnabled": true,
              "defaultEnabledInWorkMode": true,
              "requiresNetwork": true
            }
            """);
        // Drop a malicious traversal manifest — must be rejected!
        var badDir = Path.Combine(workPlugins.PluginsDirectory, "bad-plugin");
        Directory.CreateDirectory(badDir);
        File.WriteAllText(Path.Combine(badDir, "plugin.json"), """
            {
              "id": "bad-plugin",
              "name": "Bad Traversal",
              "entryPoint": "..\\..\\evil.exe"
            }
            """);

        workPlugins.Reload();
        Assert.NotNull(workPlugins.GetPlugin("custom-jira-helper"));
        Assert.Null(workPlugins.GetPlugin("bad-plugin"));
        Assert.Null(homePlugins.GetPlugin("custom-jira-helper"));

        // Apply Work Mode on Work PC vs Home Mode on Home PC
        var workCfg = new AppConfig();
        workPlugins.ApplyDeviceMode("work", workCfg);
        workPlugins.SetPluginEnabled(IntegrationPluginService.FeishuAssistantId, true);

        var homeCfg = new AppConfig();
        homePlugins.ApplyDeviceMode("home", homeCfg);

        Assert.False(workCfg.EnableDesktopPet);
        Assert.False(workCfg.EnableProactiveChatter);
        Assert.False(workCfg.ScreenAwareness.Enabled);
        Assert.Equal(PersonaService.PresetWork, workCfg.Persona.PresetId);
        Assert.False(workPlugins.IsPluginEnabled(IntegrationPluginService.BuiltInActivityTrackerId));
        Assert.True(workPlugins.IsPluginEnabled(IntegrationPluginService.FeishuAssistantId));

        Assert.True(homeCfg.EnableDesktopPet);
        Assert.True(homeCfg.EnableProactiveChatter);
        Assert.Equal(PersonaService.PresetCompanion, homeCfg.Persona.PresetId);
        Assert.True(homePlugins.IsPluginEnabled(IntegrationPluginService.BuiltInActivityTrackerId));
        Assert.False(homePlugins.IsPluginEnabled(IntegrationPluginService.FeishuAssistantId));
    }

    // --- 4. Built-In Activity Tracker Plugin (Schema v6) ---

    [Fact]
    public void BuiltInActivityTracker_RecordsRedactsMerges_AndStopsWhenDisabled()
    {
        var dir = CreateTempDir();
        using var db = new AssistantDatabase(dir);
        var profile = new DeviceProfileService(dir);
        var plugins = new IntegrationPluginService(dir, profile, db);
        var cfg = new AppConfig();
        var tracker = new BuiltInActivityTrackerService(db, new EnvironmentDetector(), plugins, () => cfg.ScreenAwareness);

        Assert.True(tracker.IsEnabled);

        var now = DateTime.UtcNow;
        var syntheticKey = "sk-" + "ant-api03-secretvalue1234567890abcdef";
        // Record two contiguous coding samples with an API secret in window title -> must merge & redact!
        Assert.True(tracker.RecordSample("Code.exe", $"main.cs - {syntheticKey}", 15, now.AddSeconds(-30)));
        Assert.True(tracker.RecordSample("Code.exe", $"main.cs - {syntheticKey}", 15, now.AddSeconds(-15)));
        Assert.True(tracker.RecordSample("Feishu.exe", "Product Sync", 60, now));

        var sessions = tracker.ListRecentSessions(TimeSpan.FromHours(1), now.AddSeconds(5));
        Assert.Equal(2, sessions.Count);
        var codeSession = sessions.Single(s => s.ProcessName == "Code");
        Assert.Equal("coding", codeSession.Category);
        Assert.Equal(30, codeSession.DurationSeconds);
        Assert.DoesNotContain(syntheticKey[..12], codeSession.WindowTitle);

        var summary = tracker.GetRecentActivitySummary(TimeSpan.FromHours(1), now.AddSeconds(5));
        Assert.Contains("coding", summary);
        Assert.Contains("communication", summary);

        // Disable plugin on Work PC -> refuses new samples & returns empty summary
        plugins.SetPluginEnabled(IntegrationPluginService.BuiltInActivityTrackerId, false);
        Assert.False(tracker.IsEnabled);
        Assert.False(tracker.RecordSample("chrome.exe", "Docs", 15, now.AddSeconds(15)));
        Assert.Equal("", tracker.GetRecentActivitySummary(TimeSpan.FromHours(1), now.AddSeconds(20)));
    }

    // --- 5. Feishu Assistant Plugin (Webhook HMAC + Calendar v4 Sync + R3 Approval) ---

    [Fact]
    public async Task FeishuAssistant_EnforcesLocalOnly_SignsWebhook_SyncsCalendar_AndRequiresR3Approval()
    {
        var dir = CreateTempDir();
        using var db = new AssistantDatabase(dir);
        var policy = new PolicyEngine();
        var profile = new DeviceProfileService(dir);
        var plugins = new IntegrationPluginService(dir, profile, db);
        plugins.SetPluginEnabled(IntegrationPluginService.FeishuAssistantId, true);

        var cfg = new AppConfig
        {
            ExecutionProfile = "local",
            Feishu = new FeishuConfig
            {
                Enabled = true,
                BaseUrl = "https://open.feishu.cn",
                AppId = "cli_test_app",
                AppSecret = "test_app_secret",
                CalendarId = "primary",
                WebhookUrl = "https://open.feishu.cn/open-apis/bot/v2/hook/test-hook",
                WebhookSignSecret = "my_webhook_secret"
            }
        };

        var authCalls = 0;
        var webhookRequests = new List<string>();
        var todayNoonUnix = new DateTimeOffset(DateTime.Today.AddHours(14)).ToUnixTimeSeconds();
        var todayEndUnix = new DateTimeOffset(DateTime.Today.AddHours(15)).ToUnixTimeSeconds();

        var syntheticOpenAi = "sk-" + "proj-1234567890abcdefghijklmnop";
        var syntheticAnthropic = "sk-" + "ant-api03-123456789012345678901234";

        using var handler = new StubHttpMessageHandler((req, body) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/auth/v3/tenant_access_token/internal", StringComparison.Ordinal))
            {
                authCalls++;
                return JsonResponse("""{"code":0,"tenant_access_token":"t-cached-token","expire":7200}""");
            }

            if (url.Contains("/calendar/v4/calendars/primary/events", StringComparison.Ordinal))
            {
                Assert.Equal("Bearer", req.Headers.Authorization?.Scheme);
                Assert.Equal("t-cached-token", req.Headers.Authorization?.Parameter);
                var json = $$"""
                    {
                      "code": 0,
                      "data": {
                        "items": [
                          {
                            "event_id": "evt-001",
                            "summary": "Feishu Weekly Architecture Review",
                            "description": "Agenda token {{syntheticOpenAi}}",
                            "status": "confirmed",
                            "location": { "name": "Room 402" },
                            "start_time": { "timestamp": "{{todayNoonUnix}}" },
                            "end_time": { "timestamp": "{{todayEndUnix}}" }
                          },
                          {
                            "event_id": "evt-cancelled",
                            "summary": "Cancelled Sync",
                            "status": "cancelled",
                            "start_time": { "timestamp": "{{todayNoonUnix}}" }
                          }
                        ]
                      }
                    }
                    """;
                return JsonResponse(json);
            }

            if (url.Contains("/bot/v2/hook/", StringComparison.Ordinal))
            {
                webhookRequests.Add(body);
                return JsonResponse("""{"code":0,"msg":"success"}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var feishu = new FeishuAssistantService(() => cfg, db, policy, plugins, handler);

        // 1. Blocked strictly in LocalOnly!
        var blockedWebhook = await feishu.SendWebhookMessageAsync("Brief", "Hello");
        Assert.False(blockedWebhook.Succeeded);
        Assert.Contains("LocalOnly", blockedWebhook.Message);
        Assert.Empty(webhookRequests);

        var blockedCal = await feishu.SyncCalendarReadOnlyAsync();
        Assert.False(blockedCal.Succeeded);
        Assert.Equal(0, authCalls);

        // 2. Switch to Hybrid -> Calendar v4 syncs & caches tenant token across repeated calls
        cfg.ExecutionProfile = "hybrid";
        var sync1 = await feishu.SyncCalendarReadOnlyAsync();
        var sync2 = await feishu.SyncCalendarReadOnlyAsync();
        Assert.True(sync1.Succeeded);
        Assert.Equal(1, sync1.ItemsSynced);
        Assert.True(sync2.Succeeded);
        Assert.Equal(1, authCalls); // Token cached!

        var events = db.ListConnectorItems("calendar_event", limit: 10);
        var feishuEvt = Assert.Single(events);
        Assert.Equal("Feishu Weekly Architecture Review", feishuEvt.Title);
        Assert.Equal("Room 402", feishuEvt.Location);
        Assert.DoesNotContain(syntheticOpenAi, feishuEvt.PreviewText); // Secret redacted!

        // 3. HMAC-SHA256 signature verification
        var sig1 = FeishuAssistantService.ComputeWebhookSign(1700000000, "my_webhook_secret");
        var sig2 = FeishuAssistantService.ComputeWebhookSign(1700000000, "my_webhook_secret");
        Assert.Equal(sig1, sig2);
        Assert.NotEmpty(sig1);

        // 4. R3 Approval-Gated Send via CapabilityBroker
        var broker = new CapabilityBroker(db, policy, () => cfg.ResolveExecutionProfile());
        var capHandler = new FeishuSendMessageCapabilityHandler(feishu);
        broker.Register(capHandler);
        Assert.Equal(RiskClass.R3_MutateExternal, capHandler.RiskClass);

        var payloadJson = JsonSerializer.Serialize(new FeishuSendMessagePayload(
            "Daily Plan",
            $"Ship v6! Do not leak {syntheticAnthropic}",
            AsInteractiveCard: true));
        var submit = await broker.SubmitAsync(FeishuSendMessageCapabilityHandler.Id, "Send Feishu brief", payloadJson);
        Assert.Equal(AssistantTaskState.WaitingApproval, submit.Task.State);
        Assert.Empty(webhookRequests); // Must NOT send before approval!

        var receipt = await broker.ApproveAndExecuteAsync(submit.Task.Id);
        Assert.NotNull(receipt);
        Assert.Equal(AssistantTaskState.Completed, db.GetTask(submit.Task.Id)!.State);
        var sentBody = Assert.Single(webhookRequests);
        Assert.Contains("\"msg_type\":\"interactive\"", sentBody);
        Assert.Contains("\"sign\":", sentBody);
        Assert.DoesNotContain(syntheticAnthropic, sentBody);
    }

    // --- 6. AI Daily Schedule Planner ---

    [Fact]
    public async Task DailyPlanner_CombinesRemindersAndCalendar_DetectsConflicts_AndProposesApprovals()
    {
        var dir = CreateTempDir();
        using var host = AssistantHost.BuildAndStart(dir);

        var today = DateTime.Today;
        // Add overdue reminder + two overlapping items at 10:00 and 10:15
        host.Reminders.CreateReminder("Submit expense report", today.AddDays(-1).AddHours(17).ToUniversalTime());
        host.Reminders.CreateReminder("Code review PR #22", today.AddHours(10).ToUniversalTime());

        // Inject a Feishu calendar event at 10:15 (conflicts with 10:00-10:30 reminder!)
        var src = new ConnectorSourceRecord
        {
            Kind = "feishu_calendar",
            SourcePath = "feishu://calendar/primary",
            DisplayName = "Feishu Calendar (primary)",
            Enabled = true
        };
        host.Database.UpsertConnectorSource(src);
        host.Database.UpsertConnectorItem(new ConnectorItemRecord
        {
            SourceId = src.Id,
            ExternalUid = "feishu-1",
            Kind = "calendar_event",
            Title = "Sprint Standup",
            Sender = "Feishu Calendar",
            Location = "Feishu Meeting",
            TimestampUtc = today.AddHours(10).AddMinutes(15).ToUniversalTime()
        });

        var plan = host.DailyPlanner.BuildDailyPlan(today);
        Assert.Single(plan.OverdueReminders);
        Assert.Equal(2, plan.Blocks.Count);
        Assert.All(plan.Blocks, b => Assert.True(b.HasConflict));
        Assert.NotEmpty(plan.FreeSlots);
        Assert.Contains("Submit expense report", plan.MarkdownSummary);
        Assert.Contains("Sprint Standup", plan.MarkdownSummary);
        Assert.Contains("[CONFLICT]", plan.MarkdownSummary);

        // Propose reversible R1 note (allowed offline in LocalOnly)
        var noteSubmit = await host.DailyPlanner.ProposePlanScratchNoteAsync(plan);
        Assert.Equal(AssistantTaskState.WaitingApproval, noteSubmit.Task.State);

        // R3 Feishu brief is blocked by PolicyEngine in LocalOnly (zero cloud egress)
        var blockedFeishu = await host.DailyPlanner.ProposeFeishuDailyBriefAsync(plan);
        Assert.Equal(AssistantTaskState.Cancelled, blockedFeishu.Task.State);

        // Once opted into Hybrid, R3 Feishu brief queues cleanly for explicit human approval
        host.Config.Config.ExecutionProfile = "hybrid";
        var feishuSubmit = await host.DailyPlanner.ProposeFeishuDailyBriefAsync(plan);
        Assert.Equal(AssistantTaskState.WaitingApproval, feishuSubmit.Task.State);
    }

    // --- 7. Cross-Device Sync (Plain + AES-256-GCM + Tombstone-Wins + Zero Secret Leakage) ---

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrossDeviceSync_SyncsTwoDevices_TombstoneWins_AndNeverLeaksSecretsOrDeviceProfile(bool encrypt)
    {
        var dirA = CreateTempDir("v6_devA_");
        var dirB = CreateTempDir("v6_devB_");
        var syncFolder = CreateTempDir("v6_sync_");

        using var hostA = AssistantHost.BuildAndStart(dirA);
        using var hostB = AssistantHost.BuildAndStart(dirB);

        var syntheticApiKey = "sk-" + "ant-api03-SUPER_SECRET_ANTHROPIC_KEY";
        // Configure shared sync folder + secrets on Device A and Device B
        foreach (var (h, name) in new[] { (hostA, "WorkPC"), (hostB, "HomePC") })
        {
            h.Config.Config.Sync.Enabled = true;
            h.Config.Config.Sync.SyncFolderPath = syncFolder;
            h.Config.Config.Sync.DeviceName = name;
            h.Config.Config.Sync.EncryptPayload = encrypt;
            h.Config.Config.Sync.Passphrase = encrypt ? "strong-sync-passphrase-2026" : "";
            h.Config.Config.Feishu.AppSecret = "SUPER_SECRET_FEISHU_KEY_DO_NOT_SYNC";
            h.Config.Config.ApiKey = syntheticApiKey;
            h.Config.Save();
        }

        // Device A creates a memory, a forgotten tombstone memory, a reminder, a thread/message, and updates persona
        var activeMem = hostA.CanonicalMemory.AddMemory("User prefers 9:30 AM deep work blocks", "preference", "user")!;
        var secretMem = hostA.CanonicalMemory.AddMemory("Temporary project codename Orion", "fact", "user")!;
        var remA = hostA.Reminders.CreateReminder("Prepare weekly demo", DateTime.UtcNow.AddHours(3));
        var threadA = new ConversationThreadRecord { Title = "Architecture Notes" };
        hostA.Database.UpsertConversationThread(threadA);
        hostA.Database.AppendConversationMessage(new ConversationMessageRecord
        {
            ThreadId = threadA.Id,
            Role = "user",
            Content = "Let's finalize the plugin schema."
        });
        hostA.Config.Config.Persona.PresetId = PersonaService.PresetWork;
        hostA.Config.Config.Persona.DisplayName = "Aemeath Synced";
        hostA.Config.Config.Persona.UpdatedAtUtc = DateTime.UtcNow.AddMinutes(2);
        hostA.Config.Save();

        // Sync A -> B
        var repA1 = hostA.CrossDeviceSync.SyncNow();
        Assert.True(repA1.Succeeded);
        Assert.Equal(encrypt, repA1.Encrypted);

        var repB1 = hostB.CrossDeviceSync.SyncNow();
        Assert.True(repB1.Succeeded);
        Assert.Equal(1, repB1.PeerDevicesRead);
        Assert.True(repB1.ImportedReminders >= 1);
        Assert.True(repB1.PersonaUpdated);
        if (encrypt)
        {
            Assert.True(repB1.ImportedMemories >= 2);
            Assert.True(repB1.ImportedThreads >= 1);
            Assert.True(repB1.ImportedMessages >= 1);
        }
        else
        {
            // V8.1 P0-06: Plain sync exports ONLY L0 memories + tombstones; never L1/L2 or threads/messages!
            Assert.True(repB1.ImportedMemories >= 1);
            Assert.Equal(0, repB1.ImportedThreads);
            Assert.Equal(0, repB1.ImportedMessages);
        }

        Assert.Equal("Aemeath Synced", hostB.Config.Config.Persona.DisplayName);
        Assert.Contains(hostB.Reminders.ListActiveReminders(), r => r.Id == remA.Id);

        // Now Device A forgets secretMem with PreventRelearn = true; Device B syncs and MUST honor tombstone!
        await hostA.CanonicalMemory.ForgetMemoryAsync(secretMem.Id, preventRelearn: true);
        Assert.True(hostA.CrossDeviceSync.SyncNow().Succeeded);
        Assert.True(hostB.CrossDeviceSync.SyncNow().Succeeded);

        var memB = hostB.Database.GetMemoryItem(secretMem.Id);
        Assert.NotNull(memB);
        Assert.Equal("forgotten", memB!.Status);
        Assert.True(memB.PreventRelearn);

        // Even if Device B writes back, activeMem remains active and secretMem remains forgotten on A!
        Assert.True(hostA.CrossDeviceSync.SyncNow().Succeeded);
        var memAAfter = hostA.Database.GetMemoryItem(secretMem.Id);
        Assert.Equal("forgotten", memAAfter!.Status);
        Assert.NotNull(hostA.Database.GetMemoryItem(activeMem.Id));

        // Security invariant: ZERO secrets & ZERO device-profile.json leaked into sync folder!
        var allSyncFiles = Directory.GetFiles(syncFolder, "*", SearchOption.AllDirectories);
        Assert.DoesNotContain(allSyncFiles, f => f.EndsWith("secrets.vault", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(allSyncFiles, f => f.EndsWith("device-profile.json", StringComparison.OrdinalIgnoreCase));
        foreach (var file in allSyncFiles)
        {
            var raw = File.ReadAllText(file);
            Assert.DoesNotContain("SUPER_SECRET_FEISHU_KEY_DO_NOT_SYNC", raw);
            Assert.DoesNotContain("SUPER_SECRET_ANTHROPIC_KEY", raw);
            Assert.DoesNotContain("strong-sync-passphrase-2026", raw);
            if (encrypt)
                Assert.DoesNotContain("User prefers 9:30 AM deep work blocks", raw);
        }
    }

    // --- 8. SOTA Aemeath TTS Provider Upgrades ---

    [Fact]
    public async Task TtsProviders_FishAudioS1_GptSovitsV4_AndLocalCosyVoice2IndexTts2_SendExpectedPayloads()
    {
        var captured = new List<(string Url, string Body, string? ModelHeader)>();
        using var handler = new StubHttpMessageHandler((req, body) =>
        {
            var modelHdr = req.Headers.TryGetValues("model", out var vals) ? vals.FirstOrDefault() : null;
            captured.Add((req.RequestUri!.ToString(), body, modelHdr));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.ASCII.GetBytes("RIFF1234WAVE"))
            };
        });
        using var client = new HttpClient(handler, disposeHandler: false);

        // 1. Fish Audio S1
        var fishCfg = new TtsConfig
        {
            FishAudioApiKey = "fish-key",
            FishAudioModelId = "aemeath-ref-001",
            FishAudioEngineModel = "s1",
            FishAudioBaseUrl = "https://api.fish.audio"
        };
        using (var fish = new FishAudioTtsProvider(() => fishCfg, client))
        {
            var audio = await fish.SynthesizeAsync("你好，我是爱弥斯~", CancellationToken.None);
            Assert.NotNull(audio);
        }
        Assert.Equal("s1", captured[0].ModelHeader);
        Assert.Contains("\"reference_id\":\"aemeath-ref-001\"", captured[0].Body);
        Assert.Contains("\"latency\":\"balanced\"", captured[0].Body);

        // 2. GPT-SoVITS v2Pro / v4 profile parameters
        var sovitsCfg = new TtsConfig
        {
            GptsovitsUrl = "http://127.0.0.1:9880",
            GptsovitsActiveProfile = "Aemeath-v4",
            GptsovitsProfiles = new List<GptSovitsProfile>
            {
                new()
                {
                    Name = "Aemeath-v4",
                    RefAudioPath = @"D:\voices\aemeath_ref.wav",
                    PromptText = "星炬学院的大家，今天也要加油哦~",
                    PromptLang = "zh",
                    TextLang = "auto",
                    TopK = 12,
                    Temperature = 0.9,
                    TextSplitMethod = "cut5",
                    ParallelInfer = true,
                    RepetitionPenalty = 1.35
                }
            }
        };
        using (var sovits = new GptSovitsTtsProvider(() => sovitsCfg, client))
        {
            var audio = await sovits.SynthesizeAsync("测试语音合成", CancellationToken.None);
            Assert.NotNull(audio);
        }
        var sovitsReq = captured.Last();
        Assert.Contains("\"top_k\":12", sovitsReq.Body);
        Assert.Contains("\"text_split_method\":\"cut5\"", sovitsReq.Body);
        Assert.Contains("\"parallel_infer\":true", sovitsReq.Body);
        Assert.Contains("\"repetition_penalty\":1.35", sovitsReq.Body);

        // 3. LocalTtsProvider — CosyVoice 2 & IndexTTS2 loopback
        var cosyCfg = new TtsConfig
        {
            LocalTtsUrl = "http://127.0.0.1:50000",
            LocalTtsEngine = "cosyvoice2",
            LocalTtsRefAudioPath = @"D:\voices\aemeath_5s.wav",
            LocalTtsPromptText = "今天也要元气满满哦"
        };
        using (var cosy = new LocalTtsProvider(() => cosyCfg, client))
        {
            Assert.Equal("Local CosyVoice 2", cosy.Name);
            var audio = await cosy.SynthesizeAsync("晚上好~", CancellationToken.None);
            Assert.NotNull(audio);
        }
        Assert.EndsWith("/inference_zero_shot", captured.Last().Url);
        Assert.Contains("\"tts_text\":", captured.Last().Body);

        var idxCfg = new TtsConfig
        {
            LocalTtsUrl = "http://127.0.0.1:7860",
            LocalTtsEngine = "indextts2",
            LocalTtsRefAudioPath = @"D:\voices\aemeath_5s.wav",
            LocalTtsEmotionScale = 0.75
        };
        using (var idx = new LocalTtsProvider(() => idxCfg, client))
        {
            Assert.Equal("Local IndexTTS2", idx.Name);
            var audio = await idx.SynthesizeAsync("好耶！", CancellationToken.None);
            Assert.NotNull(audio);
        }
        Assert.EndsWith("/tts", captured.Last().Url);
        Assert.Contains("\"emo_alpha\":0.75", captured.Last().Body);
    }

    // --- 9. DPAPI Secret Migration for V6 Secrets ---

    [Fact]
    public void SecretVaultMigration_ProtectsFeishuSecretsAndSyncPassphrase_NeverPlaintextOnDisk()
    {
        var dir = CreateTempDir();
        var vault = new DpapiSecretStore(dir);
        var cfg = new AppConfig();
        cfg.Feishu.AppSecret = "feishu_secret_xyz";
        cfg.Feishu.WebhookUrl = "https://open.feishu.cn/open-apis/bot/v2/hook/secret-id";
        cfg.Feishu.WebhookSignSecret = "sign_secret_abc";
        cfg.Sync.Passphrase = "my_sync_passphrase";

        SecretMigrationHelper.PersistSecretsToVault(cfg, vault);
        var sanitized = SecretMigrationHelper.CreateSanitizedCopyForDisk(cfg, new JsonSerializerOptions { WriteIndented = true });

        Assert.Equal("", sanitized.Feishu.AppSecret);
        Assert.Equal("", sanitized.Feishu.WebhookUrl);
        Assert.Equal("", sanitized.Feishu.WebhookSignSecret);
        Assert.Equal("", sanitized.Sync.Passphrase);

        // Re-hydrate from DPAPI vault restores all 4 secrets cleanly
        var reloaded = new AppConfig();
        SecretMigrationHelper.MigrateAndHydrate(reloaded, vault);
        Assert.Equal("feishu_secret_xyz", reloaded.Feishu.AppSecret);
        Assert.Equal("https://open.feishu.cn/open-apis/bot/v2/hook/secret-id", reloaded.Feishu.WebhookUrl);
        Assert.Equal("sign_secret_abc", reloaded.Feishu.WebhookSignSecret);
        Assert.Equal("my_sync_passphrase", reloaded.Sync.Passphrase);
    }

    // --- 10. Natural Language Intents in AssistantCoordinator ---

    [Fact]
    public async Task AssistantCoordinator_RoutesDailyPlannerFeishuActivityAndSyncIntents()
    {
        var dir = CreateTempDir();
        using var host = AssistantHost.BuildAndStart(dir);

        var planResp = await host.Coordinator.HandleUserInputAsync("规划今天");
        Assert.True(planResp.HandledLocally);
        Assert.Contains("Daily Schedule", planResp.ReplyText);

        var feishuResp = await host.Coordinator.HandleUserInputAsync("发飞书: 下午三点同步接口文档");
        Assert.True(feishuResp.HandledLocally);
        Assert.NotNull(feishuResp.CreatedApprovalTask);
        Assert.Equal(FeishuSendMessageCapabilityHandler.Id, feishuResp.CreatedApprovalTask!.CapabilityId);

        var actResp = await host.Coordinator.HandleUserInputAsync("最近干了什么");
        Assert.True(actResp.HandledLocally);

        var syncResp = await host.Coordinator.HandleUserInputAsync("跨机同步");
        Assert.True(syncResp.HandledLocally);
        Assert.Contains("disabled", syncResp.ReplyText, StringComparison.OrdinalIgnoreCase);
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, string, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : "";
            return _handler(request, body);
        }
    }
}
