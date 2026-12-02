using System.IO;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public sealed record LegacyMigrationReport(
    bool AlreadyCompleted,
    int ImportedItems,
    int SkippedOrDuplicateItems,
    List<string> BackedUpFiles);

/// <summary>
/// One-time idempotent migration engine that unifies the legacy split-brain JSON memory files
/// (core_memory.json, procedural_memory.json, observation_buffer.json, memory_store.json, memory_blocks.json)
/// into the single canonical SQLite assistant.db (Schema v7), encrypting any L2 sensitive items at rest,
/// honoring prevent_relearn tombstones, and safely backing up migrated JSON files as *.migrated.bak.
/// </summary>
public sealed class LegacyMemoryMigrationService
{
    public const string MarkerKey = "v7_legacy_json_to_sqlite";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly AssistantDatabase _db;
    private readonly CanonicalMemoryManager _memory;
    private readonly string _dataDir;

    public LegacyMemoryMigrationService(
        AssistantDatabase db,
        CanonicalMemoryManager memory,
        string dataDir)
    {
        _db = db;
        _memory = memory;
        _dataDir = dataDir;
    }

    public LegacyMigrationReport RunOnceIfNeeded()
    {
        if (_db.HasMigrationMarker(MarkerKey))
            return new LegacyMigrationReport(true, 0, 0, new List<string>());

        var imported = 0;
        var skipped = 0;
        var backedUp = new List<string>();

        void ImportFact(string content, string category, string memoryKey = "", string? memoryType = null, double? importance = null, int? ttlDays = null)
        {
            if (string.IsNullOrWhiteSpace(content))
                return;
            var (item, outcome) = _memory.AddOrEvolveMemory(
                content: content.Trim(),
                category: category,
                memoryKey: memoryKey,
                provenance: "legacy_v6_migration",
                memoryType: memoryType,
                importance: importance,
                ttlDays: ttlDays);
            if (item != null && outcome is "added" or "superseded")
                imported++;
            else
                skipped++;
        }

        // 1. core_memory.json
        var corePath = Path.Combine(_dataDir, "core_memory.json");
        if (File.Exists(corePath))
        {
            try
            {
                var core = JsonSerializer.Deserialize<CoreMemory>(File.ReadAllText(corePath), JsonOpts);
                if (core != null)
                {
                    if (!string.IsNullOrWhiteSpace(core.UserProfile.Name))
                        ImportFact($"我叫{core.UserProfile.Name}", "profile", "user_name", "semantic", 0.90);
                    if (!string.IsNullOrWhiteSpace(core.UserProfile.Nickname))
                        ImportFact($"用户昵称是{core.UserProfile.Nickname}", "profile", "user_nickname", "semantic", 0.85);
                    if (!string.IsNullOrWhiteSpace(core.UserProfile.AgeRange))
                        ImportFact($"用户年龄段：{core.UserProfile.AgeRange}", "profile", "user_age_range", "semantic", 0.72);
                    if (!string.IsNullOrWhiteSpace(core.UserProfile.Occupation))
                        ImportFact($"用户职业：{core.UserProfile.Occupation}", "profile", "user_occupation", "semantic", 0.85);
                    if (core.UserProfile.Languages.Count > 0)
                        ImportFact($"用户常用语言：{string.Join("、", core.UserProfile.Languages)}", "profile", "user_languages", "semantic", 0.78);
                    foreach (var fact in core.UserProfile.KeyFacts)
                        ImportFact(fact, "fact", "", "semantic", 0.75);

                    if (!string.IsNullOrWhiteSpace(core.Personality.CommunicationStyle))
                        ImportFact($"用户沟通风格偏好：{core.Personality.CommunicationStyle}", "preference", "communication_style", "belief", 0.82);
                    if (!string.IsNullOrWhiteSpace(core.Personality.MoodPatterns))
                        ImportFact($"用户情绪模式：{core.Personality.MoodPatterns}", "profile", "mood_patterns", "belief", 0.72);
                    foreach (var interest in core.Personality.Interests)
                        ImportFact($"用户喜欢：{interest}", "preference", "", "belief", 0.78);
                    foreach (var dislike in core.Personality.Dislikes)
                        ImportFact($"用户不喜欢：{dislike}", "preference", "", "belief", 0.80);

                    if (!string.IsNullOrWhiteSpace(core.Relationship.Stage) && core.Relationship.Stage != "new")
                        ImportFact($"与爱弥斯的关系阶段：{core.Relationship.Stage}", "profile", "relationship_stage", "semantic", 0.75);
                    foreach (var joke in core.Relationship.InsideJokes)
                        ImportFact($"共同梗：{joke}", "episode", "", "episodic", 0.70);
                    foreach (var milestone in core.Relationship.Milestones)
                        ImportFact($"重要里程碑：{milestone}", "episode", "", "episodic", 0.78);
                }

                if (TryBackupLegacyFile(corePath, out var bak))
                    backedUp.Add(bak);
            }
            catch
            {
                // Corrupt legacy file does not block startup
            }
        }

        // 2. procedural_memory.json
        var procPath = Path.Combine(_dataDir, "procedural_memory.json");
        if (File.Exists(procPath))
        {
            try
            {
                var proc = JsonSerializer.Deserialize<ProceduralMemory>(File.ReadAllText(procPath), JsonOpts);
                if (proc != null)
                {
                    foreach (var routine in proc.Routines)
                        ImportFact(routine.Pattern, "procedure", "", "procedural", Math.Clamp(routine.Confidence, 0.5, 0.95));
                    foreach (var ev in proc.ScheduledEvents)
                        ImportFact($"{ev.Date}: {ev.Event}".Trim(':', ' '), "event", "", "episodic", 0.72, ttlDays: 30);
                    foreach (var pref in proc.LearnedPreferences)
                        ImportFact(pref.Preference, "preference", "", "belief", Math.Clamp(pref.Confidence, 0.55, 0.95));
                }

                if (TryBackupLegacyFile(procPath, out var bak))
                    backedUp.Add(bak);
            }
            catch
            {
                // Non-critical
            }
        }

        // 3. observation_buffer.json
        var obsPath = Path.Combine(_dataDir, "observation_buffer.json");
        if (File.Exists(obsPath))
        {
            try
            {
                var obs = JsonSerializer.Deserialize<ObservationBuffer>(File.ReadAllText(obsPath), JsonOpts);
                if (obs != null)
                {
                    foreach (var entry in obs.Entries.Where(e => !e.IsExpired))
                    {
                        var text = string.IsNullOrWhiteSpace(entry.ActivityContext)
                            ? entry.Content
                            : $"[{entry.ActivityContext}] {entry.Content}";
                        ImportFact(text, "episode", "", "episodic", 0.50, ttlDays: 7);
                    }
                }

                if (TryBackupLegacyFile(obsPath, out var bak))
                    backedUp.Add(bak);
            }
            catch
            {
                // Non-critical
            }
        }

        // 4. Python legacy memory_store.json
        var pyStorePath = Path.Combine(_dataDir, "memory_store.json");
        if (File.Exists(pyStorePath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(pyStorePath));
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        var content = el.TryGetProperty("content", out var cProp) ? cProp.GetString() : null;
                        var category = el.TryGetProperty("category", out var catProp) ? catProp.GetString() ?? "fact" : "fact";
                        if (!string.IsNullOrWhiteSpace(content))
                            ImportFact(content, category);
                    }
                }
                if (TryBackupLegacyFile(pyStorePath, out var bak))
                    backedUp.Add(bak);
            }
            catch
            {
                // Non-critical
            }
        }

        // 5. Python legacy memory_blocks.json
        var pyBlocksPath = Path.Combine(_dataDir, "memory_blocks.json");
        if (File.Exists(pyBlocksPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(pyBlocksPath));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        var val = prop.Value.ValueKind == JsonValueKind.String
                            ? prop.Value.GetString()
                            : prop.Value.TryGetProperty("value", out var vProp) ? vProp.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(val))
                            ImportFact(val, "profile", $"block_{prop.Name}", "semantic", 0.80);
                    }
                }
                if (TryBackupLegacyFile(pyBlocksPath, out var bak))
                    backedUp.Add(bak);
            }
            catch
            {
                // Non-critical
            }
        }

        var details = $"imported={imported}, skipped={skipped}, files={backedUp.Count}";
        _db.SetMigrationMarker(MarkerKey, details);
        _db.AppendAudit("memory_migration", "v7_one_time_unification", "completed", details);

        return new LegacyMigrationReport(false, imported, skipped, backedUp);
    }

    private static bool TryBackupLegacyFile(string sourcePath, out string backupPath)
    {
        backupPath = sourcePath + ".migrated.bak";
        try
        {
            if (File.Exists(backupPath))
                backupPath = $"{sourcePath}.{DateTime.UtcNow:yyyyMMddHHmmss}.migrated.bak";
            File.Move(sourcePath, backupPath);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
