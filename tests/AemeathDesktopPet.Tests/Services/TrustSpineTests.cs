using System.Text.Json;
using AemeathDesktopPet.Models;
using AemeathDesktopPet.Services;

namespace AemeathDesktopPet.Tests.Services;

public class TrustSpineTests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aemeath_trust_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void DpapiSecretStore_EncryptsOnDisk_AndMigratesLegacyPlaintextConfigWithZeroLeak()
    {
        var dir = CreateTempDir();
        const string canaryAnthropic = "AEMEATH_CANARY_SK_ANT_9f83e1c2b4a7";
        const string canaryGemini = "AEMEATH_CANARY_GEMINI_7a6c5d4e3f21";
        const string canaryTavily = "AEMEATH_CANARY_TAVILY_112233445566";

        try
        {
            // Seed legacy plaintext config.json as an upgrading V1 user would have
            var legacyConfigPath = Path.Combine(dir, "config.json");
            File.WriteAllText(legacyConfigPath, $$"""
                {
                  "apiKey": "{{canaryAnthropic}}",
                  "geminiApiKey": "{{canaryGemini}}",
                  "backend": {
                    "tavilyApiKey": "{{canaryTavily}}"
                  }
                }
                """);

            var configService = new ConfigService(dir);
            configService.Load();

            // Runtime config is transparently hydrated
            Assert.Equal(canaryAnthropic, configService.Config.ApiKey);
            Assert.Equal(canaryGemini, configService.Config.GeminiApiKey);
            Assert.Equal(canaryTavily, configService.Config.Backend.TavilyApiKey);
            Assert.True(configService.Config.SecretsStoredInVault);

            // On-disk config.json MUST NOT contain any plaintext secret canary
            var diskConfig = File.ReadAllText(legacyConfigPath);
            Assert.DoesNotContain(canaryAnthropic, diskConfig);
            Assert.DoesNotContain(canaryGemini, diskConfig);
            Assert.DoesNotContain(canaryTavily, diskConfig);

            // On-disk secrets.vault exists and MUST NOT contain plaintext secrets
            var vaultPath = Path.Combine(dir, "secrets.vault");
            Assert.True(File.Exists(vaultPath));
            var rawVaultText = File.ReadAllText(vaultPath);
            Assert.DoesNotContain(canaryAnthropic, rawVaultText);
            Assert.DoesNotContain(canaryGemini, rawVaultText);

            // Reload in a brand-new ConfigService instance (simulating restart) -> secrets survive via DPAPI
            var reloaded = new ConfigService(dir);
            reloaded.Load();
            Assert.Equal(canaryAnthropic, reloaded.Config.ApiKey);
            Assert.Equal(canaryGemini, reloaded.Config.GeminiApiKey);
            Assert.Equal(canaryTavily, reloaded.Config.Backend.TavilyApiKey);
            Assert.True(reloaded.SecretStore.GetHealth().IsHealthy);
            Assert.Equal(3, reloaded.SecretStore.GetHealth().StoredKeyCount);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void PolicyEngine_LocalOnly_StrictlyBlocksNetworkCapabilities_NoSilentCloudFallback()
    {
        var policy = new PolicyEngine();
        var externalRead = new CapabilityRequest(
            "web.search", "Search web", RiskClass.R2_ReadExternal, true, "{}", "preview", "k1");
        var localWrite = new CapabilityRequest(
            ScratchNoteCapabilityHandler.Id, "Write note", RiskClass.R1_WriteLocalReversible, false, "{}", "preview", "k2");
        var sysAdmin = new CapabilityRequest(
            "sys.exec", "Run shell", RiskClass.R4_SystemAdmin, false, "{}", "preview", "k3");

        Assert.Equal(PolicyDecisionKind.Deny, policy.Evaluate(externalRead, ExecutionProfile.LocalOnly).Decision);
        Assert.False(policy.IsCloudEgressAllowed(ExecutionProfile.LocalOnly));

        Assert.Equal(PolicyDecisionKind.Allow, policy.Evaluate(externalRead, ExecutionProfile.Hybrid).Decision);
        Assert.Equal(PolicyDecisionKind.RequireApproval, policy.Evaluate(localWrite, ExecutionProfile.LocalOnly).Decision);
        Assert.Equal(PolicyDecisionKind.Deny, policy.Evaluate(sysAdmin, ExecutionProfile.Cloud).Decision);
    }

    [Fact]
    public async Task CapabilityBroker_ScratchNote_SurvivesRestartWaitingApproval_IsIdempotent_AndUndoesCleanly()
    {
        var dir = CreateTempDir();
        try
        {
            // Instance 1: submit a ScratchNote task -> enters durable WaitingApproval (no file created yet)
            using var db1 = new AssistantDatabase(dir);
            var broker1 = new CapabilityBroker(db1, new PolicyEngine(), () => ExecutionProfile.LocalOnly);
            broker1.Register(new ScratchNoteCapabilityHandler(db1, dir));

            var payloadJson = JsonSerializer.Serialize(new ScratchNotePayload(
                "Weekly Standup",
                "- Shipped Slice 1 trust spine\n- Next: UI redesign"));
            var submit = await broker1.SubmitAsync(
                ScratchNoteCapabilityHandler.Id,
                "Save Weekly Standup note",
                payloadJson,
                idempotencyKey: "idem-note-001");

            Assert.Equal(PolicyDecisionKind.RequireApproval, submit.Policy.Decision);
            Assert.Equal(AssistantTaskState.WaitingApproval, submit.Task.State);
            Assert.Null(submit.Receipt);
            Assert.Contains("Create scratch note", submit.Task.PreviewText);
            Assert.False(File.Exists(Path.Combine(dir, "notes", "weekly-standup.md")));

            // Duplicate submission with same idempotency key returns same pending task without duplicating
            var duplicate = await broker1.SubmitAsync(
                ScratchNoteCapabilityHandler.Id,
                "Save Weekly Standup note",
                payloadJson,
                idempotencyKey: "idem-note-001");
            Assert.Equal(submit.Task.Id, duplicate.Task.Id);
            Assert.Single(db1.ListTasks(AssistantTaskState.WaitingApproval));

            // Instance 2 (simulating full app restart): task is still WaitingApproval -> approve -> executes
            using var db2 = new AssistantDatabase(dir);
            var broker2 = new CapabilityBroker(db2, new PolicyEngine(), () => ExecutionProfile.LocalOnly);
            broker2.Register(new ScratchNoteCapabilityHandler(db2, dir));

            var pending = db2.ListTasks(AssistantTaskState.WaitingApproval);
            Assert.Single(pending);
            Assert.Equal(submit.Task.Id, pending[0].Id);

            var receipt = await broker2.ApproveAndExecuteAsync(submit.Task.Id);
            Assert.NotNull(receipt);
            Assert.True(receipt!.IsUndoAvailable);

            var notePath = Path.Combine(dir, "notes", "weekly-standup.md");
            Assert.True(File.Exists(notePath));
            var noteText = File.ReadAllText(notePath);
            Assert.Contains("# Weekly Standup", noteText);
            Assert.Contains("Shipped Slice 1 trust spine", noteText);

            // Re-approving same task is idempotent and returns same receipt
            var replayReceipt = await broker2.ApproveAndExecuteAsync(submit.Task.Id);
            Assert.Equal(receipt.Id, replayReceipt!.Id);

            // Undo removes the newly created note and records Undone state
            var undone = await broker2.UndoReceiptAsync(receipt.Id);
            Assert.True(undone);
            Assert.False(File.Exists(notePath));
            Assert.Equal(AssistantTaskState.Undone, db2.GetTask(submit.Task.Id)!.State);
            Assert.False(db2.GetReceipt(receipt.Id)!.IsUndoAvailable);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void AssistantDatabase_CanonicalMemory_ForgetWithPreventRelearn_BlocksReinsertionAcrossRestart()
    {
        var dir = CreateTempDir();
        try
        {
            using var db = new AssistantDatabase(dir);
            var mem = new CanonicalMemoryItem
            {
                Category = "preference",
                MemoryKey = "drink",
                Content = "User prefers oat milk latte"
            };
            var rev1 = db.UpsertMemoryItem(mem);
            Assert.Equal(1, rev1);
            Assert.Single(db.ListMemoryItems("active"));

            var rev2 = db.ForgetMemoryItem(mem.Id, preventRelearn: true);
            Assert.Equal(2, rev2);
            Assert.Empty(db.ListMemoryItems("active"));

            // Simulate restart & attempted re-learning of forgotten fact
            using var dbReloaded = new AssistantDatabase(dir);
            var blockedRev = dbReloaded.UpsertMemoryItem(new CanonicalMemoryItem
            {
                Category = "preference",
                Content = "  user prefers oat milk latte  "
            });
            Assert.Equal(-1, blockedRev);
            Assert.Empty(dbReloaded.ListMemoryItems("active"));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }
}
