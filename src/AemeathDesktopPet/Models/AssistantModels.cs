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
    public string MemoryKey { get; set; } = "";
    public string Content { get; set; } = "";
    public double Confidence { get; set; } = 0.85;
    public string Provenance { get; set; } = "user"; // "user", "conversation", "proposal"
    public long Revision { get; set; } = 1;
    public string Status { get; set; } = "active"; // "active", "pending_review", "archived", "forgotten"
    public bool PreventRelearn { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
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
