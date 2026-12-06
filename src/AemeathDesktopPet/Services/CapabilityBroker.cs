using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public interface ICapabilityHandler
{
    string CapabilityId { get; }
    RiskClass RiskClass { get; }
    bool RequiresNetwork { get; }
    string BuildPreview(string payloadJson);
    Task<CapabilityExecutionResult> ExecuteAsync(string payloadJson, CancellationToken ct = default);
    Task<string> UndoAsync(string undoPayloadJson, CancellationToken ct = default);
}

public sealed record CapabilityExecutionResult(
    string Summary,
    string AffectedResource,
    bool CanUndo,
    string UndoPayloadJson);

public sealed record BrokerSubmitResult(
    AssistantTaskRecord Task,
    ExecutionReceiptRecord? Receipt,
    PolicyEvaluation Policy);

/// <summary>
/// Host-authoritative capability broker managing durable approval queues,
/// idempotent execution, receipts, audit trails, and reversible Undo.
/// </summary>
public sealed class CapabilityBroker
{
    private readonly AssistantDatabase _db;
    private readonly PolicyEngine _policy;
    private readonly Func<ExecutionProfile> _getProfile;
    private readonly Dictionary<string, ICapabilityHandler> _handlers = new(StringComparer.OrdinalIgnoreCase);

    public event Action? StateChanged;
    public event Action<AssistantTaskRecord>? TaskCompleted;

    public CapabilityBroker(
        AssistantDatabase db,
        PolicyEngine policy,
        Func<ExecutionProfile> getProfile)
    {
        _db = db;
        _policy = policy;
        _getProfile = getProfile;
    }

    public void Register(ICapabilityHandler handler)
    {
        _handlers[handler.CapabilityId] = handler;
    }

    public bool HasHandler(string capabilityId)
        => !string.IsNullOrWhiteSpace(capabilityId) && _handlers.ContainsKey(capabilityId);

    public IReadOnlyCollection<string> RegisteredCapabilities => _handlers.Keys;

    public async Task<BrokerSubmitResult> SubmitAsync(
        string capabilityId,
        string title,
        string payloadJson,
        string? idempotencyKey = null,
        CancellationToken ct = default)
    {
        var key = string.IsNullOrWhiteSpace(idempotencyKey) ? Guid.NewGuid().ToString("N") : idempotencyKey;
        var existing = _db.FindTaskByIdempotencyKey(key);
        if (existing != null)
        {
            var existingReceipt = _db.GetReceiptForTask(existing.Id);
            return new BrokerSubmitResult(
                existing,
                existingReceipt,
                new PolicyEvaluation(PolicyDecisionKind.Allow, "Idempotent replay returned existing record."));
        }

        if (!_handlers.TryGetValue(capabilityId, out var handler))
        {
            var denied = new PolicyEvaluation(PolicyDecisionKind.Deny, $"Unknown capability '{capabilityId}'.");
            _db.AppendAudit("capability", capabilityId, "denied", denied.Reason);
            var unknownTask = new AssistantTaskRecord
            {
                Title = title,
                CapabilityId = capabilityId,
                State = AssistantTaskState.Cancelled,
                IdempotencyKey = key,
                PayloadJson = payloadJson,
                ErrorMessage = denied.Reason
            };
            _db.UpsertTask(unknownTask);
            return new BrokerSubmitResult(unknownTask, null, denied);
        }

        var preview = handler.BuildPreview(payloadJson);
        var req = new CapabilityRequest(
            capabilityId,
            title,
            handler.RiskClass,
            handler.RequiresNetwork,
            payloadJson,
            preview,
            key);

        var profile = _getProfile();
        var evaluation = _policy.Evaluate(req, profile);

        var task = new AssistantTaskRecord
        {
            Title = title,
            CapabilityId = capabilityId,
            RiskClass = handler.RiskClass,
            IdempotencyKey = key,
            PreviewText = preview,
            PayloadJson = payloadJson,
            State = evaluation.Decision switch
            {
                PolicyDecisionKind.Allow => AssistantTaskState.Planned,
                PolicyDecisionKind.RequireApproval => AssistantTaskState.WaitingApproval,
                _ => AssistantTaskState.Cancelled
            },
            ErrorMessage = evaluation.Decision == PolicyDecisionKind.Deny ? evaluation.Reason : ""
        };
        _db.UpsertTask(task);
        _db.AppendAudit("capability", capabilityId, evaluation.Decision.ToString().ToLowerInvariant(), evaluation.Reason);

        if (evaluation.Decision == PolicyDecisionKind.Allow)
        {
            var receipt = await ExecuteHandlerAsync(task, handler, ct);
            StateChanged?.Invoke();
            return new BrokerSubmitResult(task, receipt, evaluation);
        }

        StateChanged?.Invoke();
        return new BrokerSubmitResult(task, null, evaluation);
    }

    public async Task<ExecutionReceiptRecord?> ApproveAndExecuteAsync(
        string taskId,
        string? editedPayloadJson = null,
        CancellationToken ct = default)
    {
        var task = _db.GetTask(taskId);
        if (task == null)
            return null;

        // Idempotent guard: already completed tasks return their original receipt
        if (task.State == AssistantTaskState.Completed)
            return _db.GetReceiptForTask(task.Id);

        if (task.State != AssistantTaskState.WaitingApproval)
            return null;

        if (!_handlers.TryGetValue(task.CapabilityId, out var handler))
            return null;

        var edited = !string.IsNullOrWhiteSpace(editedPayloadJson);
        if (edited)
        {
            task.PayloadJson = editedPayloadJson!;
            task.PreviewText = handler.BuildPreview(task.PayloadJson);
        }

        _db.InsertApprovalDecision(new ApprovalDecisionRecord
        {
            TaskId = task.Id,
            Decision = edited ? "edited_approved" : "approved",
            EditedPayloadJson = edited ? editedPayloadJson : null
        });
        _db.AppendAudit("approval", task.CapabilityId, edited ? "edited_approved" : "approved", task.Title);

        var receipt = await ExecuteHandlerAsync(task, handler, ct);
        StateChanged?.Invoke();
        return receipt;
    }

    public bool Reject(string taskId, string reason = "Rejected by user")
    {
        var task = _db.GetTask(taskId);
        if (task == null || task.State != AssistantTaskState.WaitingApproval)
            return false;

        task.State = AssistantTaskState.Cancelled;
        task.ErrorMessage = reason;
        _db.UpsertTask(task);
        _db.InsertApprovalDecision(new ApprovalDecisionRecord
        {
            TaskId = task.Id,
            Decision = "rejected"
        });
        _db.AppendAudit("approval", task.CapabilityId, "rejected", task.Title);
        StateChanged?.Invoke();
        return true;
    }

    public async Task<bool> UndoReceiptAsync(string receiptId, CancellationToken ct = default)
    {
        var receipt = _db.GetReceipt(receiptId);
        if (receipt == null || !receipt.IsUndoAvailable)
            return false;

        if (!_handlers.TryGetValue(receipt.CapabilityId, out var handler))
            return false;

        var undoSummary = await handler.UndoAsync(receipt.UndoPayloadJson, ct);
        receipt.UndoneAtUtc = DateTime.UtcNow;
        receipt.Summary = $"{receipt.Summary} (Undone: {undoSummary})";
        _db.UpsertReceipt(receipt);

        var task = _db.GetTask(receipt.TaskId);
        if (task != null)
        {
            task.State = AssistantTaskState.Undone;
            task.ResultSummary = undoSummary;
            _db.UpsertTask(task);
        }

        _db.AppendAudit("undo", receipt.CapabilityId, "undone", undoSummary);
        StateChanged?.Invoke();
        return true;
    }

    private async Task<ExecutionReceiptRecord?> ExecuteHandlerAsync(
        AssistantTaskRecord task,
        ICapabilityHandler handler,
        CancellationToken ct)
    {
        task.State = AssistantTaskState.Executing;
        _db.UpsertTask(task);

        try
        {
            var result = await handler.ExecuteAsync(task.PayloadJson, ct);
            task.State = AssistantTaskState.Completed;
            task.ResultSummary = result.Summary;
            _db.UpsertTask(task);

            var receipt = new ExecutionReceiptRecord
            {
                TaskId = task.Id,
                CapabilityId = task.CapabilityId,
                Summary = result.Summary,
                AffectedResource = result.AffectedResource,
                UndoPayloadJson = result.UndoPayloadJson,
                CanUndo = result.CanUndo
            };
            _db.UpsertReceipt(receipt);
            TaskCompleted?.Invoke(task);
            _db.AppendAudit("execution", task.CapabilityId, "completed", result.Summary);
            return receipt;
        }
        catch (Exception ex)
        {
            task.State = AssistantTaskState.Failed;
            task.ErrorMessage = ex.Message;
            _db.UpsertTask(task);
            _db.AppendAudit("execution", task.CapabilityId, "failed", ex.Message);
            return null;
        }
    }
}

public sealed record ScratchNotePayload(string Title, string Content);

/// <summary>
/// Loop 3 reversible local capability: writes or updates a versioned Markdown scratch note
/// strictly inside {DataRoot}\notes\ with preview diff and exact version rollback on Undo.
/// </summary>
public sealed partial class ScratchNoteCapabilityHandler : ICapabilityHandler
{
    public const string Id = "scratch_note.upsert";

    private readonly AssistantDatabase _db;
    private readonly string _notesRoot;

    public string CapabilityId => Id;
    public RiskClass RiskClass => RiskClass.R1_WriteLocalReversible;
    public bool RequiresNetwork => false;

    public ScratchNoteCapabilityHandler(AssistantDatabase db, string? dataDirectory = null)
    {
        _db = db;
        var root = AppDataRoot.ResolveDataDirectory(dataDirectory);
        _notesRoot = Path.Combine(root, "notes");
        Directory.CreateDirectory(_notesRoot);
    }

    public string BuildPreview(string payloadJson)
    {
        var payload = ParsePayload(payloadJson);
        var slug = SanitizeSlug(payload.Title);
        var fullPath = ResolveSafeNotePath(slug);
        var existed = File.Exists(fullPath);
        var existing = existed ? File.ReadAllText(fullPath, Encoding.UTF8) : "";

        var sb = new StringBuilder();
        sb.AppendLine(existed ? $"Update scratch note: notes/{slug}.md" : $"Create scratch note: notes/{slug}.md");
        sb.AppendLine($"Title: {payload.Title}");
        if (existed)
        {
            sb.AppendLine("--- Previous ---");
            sb.AppendLine(Truncate(existing, 200));
        }
        sb.AppendLine("+++ Proposed +++");
        sb.AppendLine(Truncate(payload.Content, 300));
        return sb.ToString().TrimEnd();
    }

    public Task<CapabilityExecutionResult> ExecuteAsync(string payloadJson, CancellationToken ct = default)
    {
        var payload = ParsePayload(payloadJson);
        var slug = SanitizeSlug(payload.Title);
        var fullPath = ResolveSafeNotePath(slug);
        var relativePath = Path.Combine("notes", $"{slug}.md");

        var existed = File.Exists(fullPath);
        var previousContent = existed ? File.ReadAllText(fullPath, Encoding.UTF8) : null;

        var note = _db.GetScratchNoteBySlug(slug) ?? new ScratchNoteRecord
        {
            Slug = slug,
            Title = payload.Title,
            RelativePath = relativePath,
            CurrentVersion = 0
        };

        var markdown = $"# {payload.Title}\r\n\r\n{payload.Content.Trim()}\r\n";
        AppDataRoot.WriteAllTextAtomic(fullPath, markdown);

        note.Title = payload.Title;
        note.CurrentVersion += 1;
        _db.SaveScratchNoteVersion(note, markdown);

        var undoPayload = JsonSerializer.Serialize(new ScratchNoteUndoState(
            fullPath,
            existed,
            previousContent,
            note.Slug,
            note.Title,
            note.CurrentVersion));

        return Task.FromResult(new CapabilityExecutionResult(
            Summary: existed
                ? $"Updated scratch note '{payload.Title}' (v{note.CurrentVersion})"
                : $"Created scratch note '{payload.Title}' (v{note.CurrentVersion})",
            AffectedResource: fullPath,
            CanUndo: true,
            UndoPayloadJson: undoPayload));
    }

    public Task<string> UndoAsync(string undoPayloadJson, CancellationToken ct = default)
    {
        var state = JsonSerializer.Deserialize<ScratchNoteUndoState>(undoPayloadJson)
            ?? throw new InvalidOperationException("Invalid undo payload.");

        var normalizedFull = Path.GetFullPath(state.FullPath);
        var normalizedRoot = Path.GetFullPath(_notesRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!normalizedFull.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Undo path outside notes root.");

        if (state.ExistedBefore && state.PreviousContent != null)
        {
            AppDataRoot.WriteAllTextAtomic(normalizedFull, state.PreviousContent);
            return Task.FromResult($"Restored previous content of '{state.Title}'");
        }

        if (File.Exists(normalizedFull))
            File.Delete(normalizedFull);

        return Task.FromResult($"Removed newly created note '{state.Title}'");
    }

    private string ResolveSafeNotePath(string slug)
    {
        var fileName = $"{slug}.md";
        var combined = Path.GetFullPath(Path.Combine(_notesRoot, fileName));
        var normalizedRoot = Path.GetFullPath(_notesRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Invalid note path.");
        return combined;
    }

    public static string SanitizeSlug(string title)
    {
        var lower = (title ?? "").Trim().ToLowerInvariant();
        var cleaned = SlugSanitizerRegex().Replace(lower, "-").Trim('-');
        if (string.IsNullOrEmpty(cleaned))
            cleaned = "note";
        return cleaned.Length > 48 ? cleaned[..48] : cleaned;
    }

    private static readonly JsonSerializerOptions CaseInsensitiveJson = new() { PropertyNameCaseInsensitive = true };

    private static ScratchNotePayload ParsePayload(string payloadJson)
    {
        var payload = JsonSerializer.Deserialize<ScratchNotePayload>(
            payloadJson,
            CaseInsensitiveJson);
        if (payload == null || string.IsNullOrWhiteSpace(payload.Title))
            throw new InvalidOperationException("Scratch note payload requires a non-empty Title.");
        return payload;
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "...";

    [GeneratedRegex(@"[^a-z0-9\u4e00-\u9fff]+", RegexOptions.Compiled)]
    private static partial Regex SlugSanitizerRegex();

    private sealed record ScratchNoteUndoState(
        string FullPath,
        bool ExistedBefore,
        string? PreviousContent,
        string Slug,
        string Title,
        int VersionWritten);
}
