using System.Text.Json.Serialization;

namespace AemeathDesktopPet.Models;

/// <summary>
/// 4-tier Contextual Integrity sensitivity classification for personal memory items:
/// - L0: General / work-safe facts &amp; technical preferences
/// - L1: Personal lifestyle preferences (food, hobbies, schedule rhythm)
/// - L2: Sensitive private information (health/allergies, finance, address, family/emotions) — AES-256-GCM encrypted at rest, pseudonymized before Cloud LLM
/// - L3: Verbatim ultra-sensitive vault (IDs, credentials, private secrets) — isolated Knowledge Vault, zero vectors, zero auto-recall
/// </summary>
public enum MemorySensitivityTier
{
    L0_General = 0,
    L1_PersonalPreference = 1,
    L2_SensitivePrivate = 2,
    L3_VaultSecret = 3
}

public static class MemorySensitivityHelper
{
    public static string ToCode(MemorySensitivityTier tier) => tier switch
    {
        MemorySensitivityTier.L1_PersonalPreference => "L1",
        MemorySensitivityTier.L2_SensitivePrivate => "L2",
        MemorySensitivityTier.L3_VaultSecret => "L3",
        _ => "L0"
    };

    public static MemorySensitivityTier Parse(string? raw) => (raw ?? "L0").Trim().ToUpperInvariant() switch
    {
        "L1" or "PERSONAL" or "PREFERENCE" => MemorySensitivityTier.L1_PersonalPreference,
        "L2" or "SENSITIVE" or "PRIVATE" => MemorySensitivityTier.L2_SensitivePrivate,
        "L3" or "VAULT" or "SECRET" => MemorySensitivityTier.L3_VaultSecret,
        _ => MemorySensitivityTier.L0_General
    };
}

public enum MemoryEgressDestination
{
    LocalOllama,
    CloudLlm,
    Antigravity,
    WorkFeishu,
    ExternalMcp,
    CrossDeviceSyncPlain,
    CrossDeviceSyncEncrypted
}

public enum EgressDecisionKind
{
    AllowDirect,
    AllowScoped,
    Pseudonymize,
    Block
}

public sealed record MemoryEgressDecision(
    EgressDecisionKind Action,
    string Reason);

/// <summary>
/// EverMemOS-inspired thematic profile cluster (MemScene) distilled by AutoDream consolidation.
/// </summary>
public sealed class MemorySceneRecord
{
    public string SceneKey { get; set; } = "";
    public string Title { get; set; } = "";
    public string ScopeTag { get; set; } = "general";
    public string MaxSensitivityTier { get; set; } = "L0";
    public string SummaryMarkdown { get; set; } = "";
    public string SourceMemoryIdsJson { get; set; } = "[]";
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// MIRIX-2.0 L3 Knowledge Vault entry — fully AES-256-GCM encrypted at rest,
/// zero vector embeddings, zero FTS5 indexing, never auto-recalled into LLM prompts.
/// </summary>
public sealed class KnowledgeVaultEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Title { get; set; } = "";
    public string Category { get; set; } = "private_note"; // "private_note", "id_doc", "medical", "contact", "credential"
    public byte[] CiphertextBlob { get; set; } = Array.Empty<byte>();
    public string NonceB64 { get; set; } = "";
    public string TagB64 { get; set; } = "";
    public int AadVersion { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    [JsonIgnore]
    public string UnlockedPlaintext { get; set; } = "";

    [JsonIgnore]
    public bool IsUnlocked => !string.IsNullOrEmpty(UnlockedPlaintext);

    public string UpdatedDisplayLocal => UpdatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

/// <summary>
/// Option A confirmation queue item: automatically extracted L2 sensitive personal info waits here
/// (encrypted at rest) until the user explicitly approves, downgrades, or rejects &amp; blocks re-learning.
/// </summary>
public sealed class PendingMemoryProposal
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string ProposedContent { get; set; } = ""; // Masked preview on disk when IsEncrypted == true; decrypted in UI RAM
    public string Category { get; set; } = "preference";
    public string MemoryType { get; set; } = "belief"; // "semantic", "episodic", "procedural", "belief"
    public string MemoryKey { get; set; } = "";
    public string SensitivityTier { get; set; } = "L2";
    public string ScopeTagsJson { get; set; } = "[\"general\"]";
    public string SceneKey { get; set; } = "personal_private";
    public double Confidence { get; set; } = 0.72;
    public string EvidenceQuote { get; set; } = "";
    public bool IsEncrypted { get; set; }
    public byte[]? CiphertextBlob { get; set; }
    public string NonceB64 { get; set; } = "";
    public string TagB64 { get; set; } = "";
    public string ProposalKind { get; set; } = "sensitive_l2"; // "sensitive_l2" | "conflict_review"
    public string ConflictingMemoryId { get; set; } = "";
    public int AadVersion { get; set; }
    public string Status { get; set; } = "pending"; // "pending", "approved", "rejected"
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ResolvedAtUtc { get; set; }

    public string CreatedDisplayLocal => CreatedAtUtc.ToLocalTime().ToString("MM-dd HH:mm");
}

public sealed class VectorIndexQueueRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string TargetKind { get; set; } = "memory";
    public string TargetId { get; set; } = "";
    public long TargetRevision { get; set; }
    public int Attempts { get; set; }
    public DateTime NextRetryUtc { get; set; } = DateTime.UtcNow;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class PendingSidecarDeleteRecord
{
    public string MemoryId { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public DateTime QueuedAtUtc { get; set; } = DateTime.UtcNow;
    public int Attempts { get; set; }
    public string LastError { get; set; } = "";
}

public sealed class MemoryForesightRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string? MemoryId { get; set; }
    public string TriggerCue { get; set; } = "";
    public DateTime? ExpiresAtUtc { get; set; }
    public string Status { get; set; } = "active";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed record MemoryVectorRecord(
    string MemoryId,
    string Model,
    int Dimensions,
    string Quantization,
    float Scale,
    byte[] VectorBlob);

public sealed record MemoryRecallTelemetry(
    int TotalMs,
    string EmbeddingModelUsed,
    bool UsedDenseVectors,
    bool UsedFts5,
    bool UsedGraphHops,
    bool UsedReranker,
    IReadOnlyList<string> InferredScopes,
    int CandidateCount,
    int ReturnedCount,
    int PseudonymizedCount,
    int BlockedCount)
{
    public string SummaryLabel =>
        $"{(UsedDenseVectors ? EmbeddingModelUsed : "FTS5+Graph")} + RRF" +
        (UsedReranker ? " + Rerank" : "") +
        (PseudonymizedCount > 0 ? $" · {PseudonymizedCount} L2 pseudo" : "") +
        $" · {TotalMs} ms";
}

/// <summary>
/// Ephemeral per-turn reversible pseudonymization map (Option B).
/// Maps safe placeholders like [PERSON_1], [ADDRESS_1], [AMOUNT_1] back to the real values
/// ONLY inside the local UI after a cloud LLM response returns.
/// </summary>
public sealed class PseudonymMap
{
    private readonly Dictionary<string, string> _placeholderToOriginal = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _originalToPlaceholder = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _counters = new(StringComparer.Ordinal);

    public int Count => _placeholderToOriginal.Count;

    public string GetOrCreatePlaceholder(string entityKind, string originalValue)
    {
        var key = originalValue.Trim();
        if (string.IsNullOrEmpty(key))
            return originalValue;

        if (_originalToPlaceholder.TryGetValue(key, out var existing))
            return existing;

        var next = _counters.GetValueOrDefault(entityKind) + 1;
        _counters[entityKind] = next;
        var placeholder = $"[{entityKind}_{next}]";
        _originalToPlaceholder[key] = placeholder;
        _placeholderToOriginal[placeholder] = key;
        return placeholder;
    }

    public string Restore(string? cloudResponse)
    {
        if (string.IsNullOrEmpty(cloudResponse) || _placeholderToOriginal.Count == 0)
            return cloudResponse ?? "";

        var result = cloudResponse;
        foreach (var (placeholder, original) in _placeholderToOriginal)
        {
            result = result.Replace(placeholder, original, StringComparison.Ordinal);
        }
        return result;
    }

    public IReadOnlyDictionary<string, string> Snapshot() =>
        new Dictionary<string, string>(_placeholderToOriginal, StringComparer.Ordinal);
}

public sealed record PreparedMemoryPromptBlock(
    string PromptMarkdown,
    PseudonymMap PseudonymMap,
    IReadOnlyList<CanonicalMemoryItem> IncludedMemories,
    int PseudonymizedCount,
    int BlockedCount,
    MemoryRecallTelemetry? Telemetry = null);
