using System.Text.Json.Serialization;

namespace AemeathDesktopPet.Models;

/// <summary>
/// Explicit execution profile controlling whether external cloud egress is permitted.
/// LocalOnly guarantees zero silent fallback to cloud services.
/// </summary>
public enum ExecutionProfile
{
    LocalOnly,
    Hybrid,
    Cloud
}

/// <summary>
/// Risk classification for host-governed assistant capabilities.
/// </summary>
public enum RiskClass
{
    R0_ReadLocal,
    R1_WriteLocalReversible,
    R2_ReadExternal,
    R3_MutateExternal,
    R4_SystemAdmin
}

/// <summary>
/// Durable task lifecycle state stored in SQLite assistant.db.
/// </summary>
public enum AssistantTaskState
{
    Created,
    Planned,
    WaitingApproval,
    Executing,
    Completed,
    Failed,
    Cancelled,
    Undone
}

/// <summary>
/// User-visible assistant presentation state derived by a single reducer for Pet + Command Center.
/// </summary>
public enum AssistantVisualState
{
    OfflineReady,
    Ready,
    Thinking,
    NeedsApproval,
    CapturingContext,
    Paused,
    Error
}

public sealed record AssistantStatusSnapshot(
    AssistantVisualState State,
    string Label,
    string Detail,
    int PendingApprovalsCount,
    int DueRemindersCount,
    bool IsCapturingContext,
    ExecutionProfile Profile);

public sealed class ReminderItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Title { get; set; } = "";
    public string Notes { get; set; } = "";
    public DateTime DueAtUtc { get; set; } = DateTime.UtcNow.AddHours(1);
    public string Recurrence { get; set; } = ""; // "", "daily", "weekly"
    public string Status { get; set; } = "pending"; // "pending", "completed", "snoozed", "dismissed"
    public DateTime? SnoozedUntilUtc { get; set; }
    public string Source { get; set; } = "manual"; // "manual", "quick_input", "ics_import"
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public bool IsDue(DateTime nowUtc)
    {
        if (Status == "completed" || Status == "dismissed")
            return false;
        if (Status == "snoozed" && SnoozedUntilUtc.HasValue)
            return SnoozedUntilUtc.Value <= nowUtc;
        return DueAtUtc <= nowUtc;
    }

    public string DueDisplayLocal => DueAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

public sealed class CanonicalMemoryItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Category { get; set; } = "fact"; // "profile", "fact", "preference", "event", "episode"
    public string MemoryType { get; set; } = "semantic"; // CoALA taxonomy: "semantic", "episodic", "procedural"
    public string MemoryKey { get; set; } = "";
    public string Content { get; set; } = "";
    public double Confidence { get; set; } = 0.85;
    public double Importance { get; set; } = 0.65; // [0.0, 1.0] for Stanford Recency x Importance x Relevance
    public int AccessCount { get; set; }
    public DateTime? LastAccessedUtc { get; set; }
    public string EntitiesJson { get; set; } = "[]";
    public string Provenance { get; set; } = "user"; // "user", "conversation", "proposal"
    public long Revision { get; set; } = 1;
    public string Status { get; set; } = "active"; // "active", "pending_review", "archived", "superseded", "forgotten"
    public bool PreventRelearn { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
    public DateTime ValidFromUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ValidUntilUtc { get; set; }
    public string SupersededById { get; set; } = "";
    public string SensitivityTier { get; set; } = "L0"; // "L0", "L1", "L2", "L3"
    public string ScopeTagsJson { get; set; } = "[\"general\"]";
    public string SceneKey { get; set; } = "";
    public bool IsEncrypted { get; set; }
    public byte[]? CiphertextBlob { get; set; }
    public string NonceB64 { get; set; } = "";
    public string TagB64 { get; set; } = "";
    public string SearchSummary { get; set; } = "";
    public string EvidenceQuote { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public int? TtlDays { get; set; }
    public int AadVersion { get; set; }
    public double StabilityDays { get; set; } = 14.0;
    public int CitedUsedCount { get; set; }
    public DateTime? LastCitedUtc { get; set; }
    public bool IsPinned { get; set; }
    public int Polarity { get; set; } = 1;
    public string SpeakerSource { get; set; } = "user";
    public DateTime? InvalidatedAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public string TierBadge => (SensitivityTier ?? "L0").ToUpperInvariant() switch
    {
        "L2" => "L2 🔒 Private",
        "L1" => "L1 Preference",
        "L3" => "L3 🔐 Vault",
        _ => "L0 General"
    };
}

public sealed class AssistantTaskRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Title { get; set; } = "";
    public string CapabilityId { get; set; } = "";
    public RiskClass RiskClass { get; set; } = RiskClass.R1_WriteLocalReversible;
    public AssistantTaskState State { get; set; } = AssistantTaskState.Created;
    public string IdempotencyKey { get; set; } = Guid.NewGuid().ToString("N");
    public string PreviewText { get; set; } = "";
    public string PayloadJson { get; set; } = "{}";
    public string ResultSummary { get; set; } = "";
    public string ErrorMessage { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public string RiskBadge => RiskClass switch
    {
        RiskClass.R0_ReadLocal => "R0 Read",
        RiskClass.R1_WriteLocalReversible => "R1 Local",
        RiskClass.R2_ReadExternal => "R2 Net Read",
        RiskClass.R3_MutateExternal => "R3 External",
        RiskClass.R4_SystemAdmin => "R4 Admin",
        _ => "R1"
    };
}

public sealed class ApprovalDecisionRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string TaskId { get; set; } = "";
    public string Decision { get; set; } = "approved"; // "approved", "edited_approved", "rejected"
    public string? EditedPayloadJson { get; set; }
    public DateTime DecidedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class ExecutionReceiptRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string TaskId { get; set; } = "";
    public string CapabilityId { get; set; } = "";
    public string Summary { get; set; } = "";
    public string AffectedResource { get; set; } = "";
    public string UndoPayloadJson { get; set; } = "";
    public bool CanUndo { get; set; }
    public DateTime? UndoneAtUtc { get; set; }
    public DateTime ExecutedAtUtc { get; set; } = DateTime.UtcNow;

    public bool IsUndoAvailable => CanUndo && UndoneAtUtc == null;
}

public sealed class ScratchNoteRecord
{
    public string NoteId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public int CurrentVersion { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class ScratchNoteVersionRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string NoteId { get; set; } = "";
    public int Version { get; set; }
    public string Content { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class AuditLogEntry
{
    public long Id { get; set; }
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string Category { get; set; } = "";
    public string Action { get; set; } = "";
    public string Outcome { get; set; } = "";
    public string Details { get; set; } = "";

    public string TimestampLocal => TimestampUtc.ToLocalTime().ToString("HH:mm:ss");

    public string OutcomeSeverity
    {
        get
        {
            var o = (Outcome ?? "").Trim().ToLowerInvariant();
            if (o is "blocked" or "failed" or "denied" or "error" or "rejected")
                return "Error";
            if (o is "redacted" or "queued" or "pending" or "warning" or "deferred" or "skipped" or "recovered" or "degraded")
                return "Warning";
            if (o is "completed" or "healthy" or "approved" or "enabled" or "updated" or "synced" or "ok" or "success")
                return "Success";
            return "Info";
        }
    }
}

/// <summary>
/// Explicit user-selected desktop context snapshot attached to a single assistant query.
/// </summary>
public sealed class ContextAttachment
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Kind { get; set; } = "window_uia"; // "window_uia", "screenshot", "clipboard", "file"
    public string SourceLabel { get; set; } = "";
    public string TextContent { get; set; } = "";
    public byte[]? ImageBytes { get; set; }
    public bool WasRedacted { get; set; }
    public int RedactionCount { get; set; }
    public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAtUtc { get; set; } = DateTime.UtcNow.AddMinutes(10);

    public bool IsExpired(DateTime nowUtc) => ExpiresAtUtc <= nowUtc;

    public string CitationLabel => $"[Source: {SourceLabel}, {CapturedAtUtc.ToLocalTime():HH:mm:ss}]";
}

// --- Local Knowledge Base (RAG) Models ---

public sealed class KnowledgeRootRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string FolderPath { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public DateTime AddedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastIndexedUtc { get; set; } = DateTime.UtcNow;
    public int DocumentCount { get; set; }

    public string LastIndexedDisplay => LastIndexedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

public sealed record KnowledgeSearchHit(
    string DocumentId,
    string RelativePath,
    string FullPath,
    int StartLine,
    int EndLine,
    string Snippet,
    double Score,
    string SectionBreadcrumb = "")
{
    public string CitationLabel => string.IsNullOrWhiteSpace(SectionBreadcrumb)
        ? $"[Doc: {RelativePath}#L{StartLine}-L{EndLine}]"
        : $"[Doc: {RelativePath}#L{StartLine}-L{EndLine} | {SectionBreadcrumb}]";
}

// --- Read-Only Calendar & Mail Connector Models ---

public sealed class ConnectorSourceRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Kind { get; set; } = "ics_calendar"; // "ics_calendar" or "local_mail"
    public string SourcePath { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public DateTime LastSyncedUtc { get; set; } = DateTime.UtcNow;
    public int ItemCount { get; set; }

    public string KindBadge => Kind == "local_mail" ? "Mail (Read-Only)" : "Calendar (.ics)";
    public string LastSyncedDisplay => LastSyncedUtc.ToLocalTime().ToString("HH:mm:ss");
}

public sealed class ConnectorItemRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string SourceId { get; set; } = "";
    public string ExternalUid { get; set; } = "";
    public string Kind { get; set; } = "calendar_event"; // "calendar_event" or "mail_message"
    public string Title { get; set; } = "";
    public string Sender { get; set; } = "";
    public string Location { get; set; } = "";
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string PreviewText { get; set; } = "";
    public int RedactedCount { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public bool IsMail => Kind == "mail_message";
    public bool IsCalendarEvent => Kind == "calendar_event";
    public string TimestampDisplayLocal => TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string CitationLabel => IsMail
        ? $"[Mail: {Title} from {Sender}, {TimestampDisplayLocal}]"
        : $"[Calendar: {Title}, {TimestampDisplayLocal}]";
}

// --- Real-Time Voice Interaction Models ---

public enum VoiceSessionState
{
    Idle,
    Listening,
    Transcribing,
    Thinking,
    Speaking,
    Error
}

public sealed record VoiceTurnResult(
    bool Succeeded,
    string Transcript,
    string ReplyText,
    IReadOnlyList<string> Citations,
    bool SpokenOutLoud,
    string? ErrorMessage = null,
    string? LlmSafeReplyText = null,
    bool ContextWasTainted = false);

// --- Live Sidecar Readiness Model ---

public sealed record SidecarHealthSnapshot(
    bool IsRunning,
    bool IsLive,
    bool IsReady,
    bool IsDegraded,
    bool AgentReady,
    int Port,
    bool AuthActive,
    string StatusSummary);

// --- Schema v3: Multi-Thread Conversations, MCP Security Pins & Proactive Automations ---

public sealed class ConversationThreadRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Title { get; set; } = "New Conversation";
    public bool IsPinned { get; set; }
    public bool IsIncognito { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public string UpdatedDisplayLocal => UpdatedAtUtc.ToLocalTime().ToString("MM-dd HH:mm");
    public override string ToString() => Title;
}

public sealed class ConversationMessageRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string ThreadId { get; set; } = "";
    public string Role { get; set; } = "assistant";
    public string Content { get; set; } = "";
    public string LlmSafeContent { get; set; } = "";
    public string ProviderLabel { get; set; } = "Local";
    public int LatencyMs { get; set; }
    public string CitationsJson { get; set; } = "[]";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Schema v10: stamped at write time from the thread's incognito state and never cleared,
    /// so messages written while incognito are permanently excluded from sync/export.
    /// </summary>
    public bool IsIncognito { get; set; }

    /// <summary>
    /// Schema v11 (host-local, never serialized on Sync Wire v2):
    /// null = pre-v11 legacy row or Wire v2 imported peer message (unknown trust, fail-closed);
    /// false (0) = locally host-attested clean turn;
    /// true (1) = tainted turn (external RAG/KB/web/OCR/attachment/MCP evidence entered the turn).
    /// </summary>
    [JsonIgnore]
    public bool? EvidenceTainted { get; set; }
}

public sealed class McpToolPinRecord
{
    public string ServerId { get; set; } = "";
    public string ToolName { get; set; } = "";
    public string SchemaSha256 { get; set; } = "";
    public string PolicyMode { get; set; } = "ask"; // "allow", "ask", "deny"
    public DateTime PinnedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class AutomationRuleRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = "";
    public string TriggerKind { get; set; } = "interval"; // "interval", "daily_time", "folder_watch"
    public string ScheduleExpr { get; set; } = "60m"; // e.g. "30m", "08:30", or "*.pdf"
    public string TargetPath { get; set; } = "";
    public string ActionKind { get; set; } = "recipe"; // "recipe", "daily_brief", "propose_note"
    public string ActionPayload { get; set; } = "morning-standup";
    public bool Enabled { get; set; } = true;
    public DateTime? LastRunUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public string StatusSummary => Enabled
        ? $"{TriggerKind} ({ScheduleExpr}) -> {ActionKind}:{ActionPayload}"
        : $"Disabled · {TriggerKind} ({ScheduleExpr})";
}

// --- Schema v4: Cognitive Memory Links, Anchored Context Compaction & LLM Usage Ledger ---

public sealed class MemoryLinkRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string SourceMemoryId { get; set; } = "";
    public string TargetMemoryId { get; set; } = "";
    public string RelationType { get; set; } = "related_entity"; // "related_entity", "supersedes", "derived_from"
    public double Weight { get; set; } = 0.5;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Factory.ai-inspired 6-slot anchored summary state persisted non-destructively per thread.
/// </summary>
public sealed class AnchoredCompactionState
{
    public string SessionIntent { get; set; } = "";
    public List<string> ConfirmedFacts { get; set; } = new();
    public List<string> ActiveArtifacts { get; set; } = new();
    public List<string> OpenTasksAndApprovals { get; set; } = new();
    public List<string> ErrorsAndConstraints { get; set; } = new();
    public List<string> NextSteps { get; set; } = new();
}

public sealed class ThreadCompactionRecord
{
    public string ThreadId { get; set; } = "";
    public string CompactedUpToMessageId { get; set; } = "";
    public string SummaryJson { get; set; } = "{}";
    public string SummaryMarkdown { get; set; } = "";
    public int OriginalTokenEstimate { get; set; }
    public int CompactedTokenEstimate { get; set; }
    public int CompactionCount { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class LlmUsageRecord
{
    public long Id { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public string Operation { get; set; } = "chat"; // "chat", "compact", "embed", "rerank", "tool_loop"
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int CachedTokens { get; set; }
    public int LatencyMs { get; set; }
    public double EstimatedCostUsd { get; set; }
}

public sealed record LlmUsageSummary(
    int TotalCalls,
    long TotalPromptTokens,
    long TotalCompletionTokens,
    long TotalCachedTokens,
    double TotalEstimatedCostUsd,
    double AverageLatencyMs);

public sealed record ContextBudgetSnapshot(
    string Provider,
    string Model,
    int EstimatedUsedTokens,
    int EffectiveBudgetTokens,
    int ReserveOutputTokens,
    int MicroCompactedMessages,
    int OffloadedArtifacts,
    bool HasAnchoredCompaction,
    int CompactionCount,
    string CachePrefixHash)
{
    public double UtilizationRatio => EffectiveBudgetTokens <= 0
        ? 0
        : Math.Clamp((double)EstimatedUsedTokens / EffectiveBudgetTokens, 0, 1.5);

    public string DisplayLabel
    {
        get
        {
            var pct = (int)Math.Round(UtilizationRatio * 100);
            var usedK = EstimatedUsedTokens >= 1000 ? $"{EstimatedUsedTokens / 1000.0:F1}k" : $"{EstimatedUsedTokens}";
            var budK = EffectiveBudgetTokens >= 1000 ? $"{EffectiveBudgetTokens / 1000.0:F0}k" : $"{EffectiveBudgetTokens}";
            return HasAnchoredCompaction
                ? $"Context: {usedK}/{budK} ({pct}% · compacted ×{CompactionCount})"
                : $"Context: {usedK}/{budK} ({pct}%)";
        }
    }
}
