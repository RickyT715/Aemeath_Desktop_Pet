using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

// --- 1. Patch Existing Local Note / Allowlisted Document (R1 Reversible) ---

public sealed record PatchNotePayload(string RelativePath, string FindText, string ReplaceText);
public sealed record PatchNoteUndoPayload(string FullPath, string PreviousContent);

public sealed class PatchNoteCapabilityHandler : ICapabilityHandler
{
    public const string Id = "file.patch_note";
    private readonly string _notesRoot;

    public string CapabilityId => Id;
    public RiskClass RiskClass => RiskClass.R1_WriteLocalReversible;
    public bool RequiresNetwork => false;

    public PatchNoteCapabilityHandler(string dataDirectory)
    {
        _notesRoot = Path.GetFullPath(Path.Combine(dataDirectory, "notes"));
        Directory.CreateDirectory(_notesRoot);
    }

    public string BuildPreview(string payloadJson)
    {
        var payload = JsonSerializer.Deserialize<PatchNotePayload>(payloadJson)
            ?? throw new InvalidOperationException("Invalid patch_note payload.");
        var safePath = ResolveSafePath(payload.RelativePath);
        var rel = Path.GetRelativePath(_notesRoot, safePath).Replace('\\', '/');
        return $"Patch local note: notes/{rel}\n--- Find ---\n{payload.FindText}\n+++ Replace +++\n{payload.ReplaceText}";
    }

    public async Task<CapabilityExecutionResult> ExecuteAsync(string payloadJson, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Deserialize<PatchNotePayload>(payloadJson)
            ?? throw new InvalidOperationException("Invalid patch_note payload.");
        if (string.IsNullOrEmpty(payload.FindText))
            throw new InvalidOperationException("FindText cannot be empty.");

        var fullPath = ResolveSafePath(payload.RelativePath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Note file not found: {payload.RelativePath}");

        var previous = await File.ReadAllTextAsync(fullPath, Encoding.UTF8, ct).ConfigureAwait(false);
        var idx = previous.IndexOf(payload.FindText, StringComparison.Ordinal);
        if (idx < 0)
            throw new InvalidOperationException("Target FindText was not found in the note.");

        var updated = previous[..idx] + payload.ReplaceText + previous[(idx + payload.FindText.Length)..];
        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tempPath, updated, Encoding.UTF8, ct).ConfigureAwait(false);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                { File.Delete(tempPath); }
                catch { }
            }
        }

        var undoJson = JsonSerializer.Serialize(new PatchNoteUndoPayload(fullPath, previous));
        var rel = Path.GetRelativePath(_notesRoot, fullPath).Replace('\\', '/');
        return new CapabilityExecutionResult($"Patched notes/{rel}", fullPath, CanUndo: true, undoJson);
    }

    public async Task<string> UndoAsync(string undoPayloadJson, CancellationToken ct = default)
    {
        var undo = JsonSerializer.Deserialize<PatchNoteUndoPayload>(undoPayloadJson)
            ?? throw new InvalidOperationException("Invalid patch_note undo payload.");
        var fullPath = Path.GetFullPath(undo.FullPath);
        EnsureInsideRoot(fullPath, _notesRoot);
        await File.WriteAllTextAsync(fullPath, undo.PreviousContent, Encoding.UTF8, ct).ConfigureAwait(false);
        return $"Restored previous contents of {Path.GetFileName(fullPath)}.";
    }

    private string ResolveSafePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            throw new InvalidOperationException("Patch target must be a relative path inside notes/.");
        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        if (normalized.StartsWith($"notes{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[6..];
        var full = Path.GetFullPath(Path.Combine(_notesRoot, normalized));
        EnsureInsideRoot(full, _notesRoot);
        return full;
    }

    internal static void EnsureInsideRoot(string candidateFullPath, string rootFullPath)
    {
        var prefix = rootFullPath.EndsWith(Path.DirectorySeparatorChar)
            ? rootFullPath
            : rootFullPath + Path.DirectorySeparatorChar;
        if (!candidateFullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refused path traversal outside allowlisted root.");
    }
}

// --- 2. Organize / Rename Files inside Allowlisted Roots (R1 Reversible) ---

public sealed record FileMoveEntry(string SourcePath, string DestinationPath);
public sealed record FileOrganizePayload(List<FileMoveEntry> Moves);

public sealed class FileOrganizeCapabilityHandler : ICapabilityHandler
{
    public const string Id = "file.organize";
    private readonly AssistantDatabase _db;
    private readonly string _notesRoot;

    public string CapabilityId => Id;
    public RiskClass RiskClass => RiskClass.R1_WriteLocalReversible;
    public bool RequiresNetwork => false;

    public FileOrganizeCapabilityHandler(AssistantDatabase db, string dataDirectory)
    {
        _db = db;
        _notesRoot = Path.GetFullPath(Path.Combine(dataDirectory, "notes"));
        Directory.CreateDirectory(_notesRoot);
    }

    public string BuildPreview(string payloadJson)
    {
        var payload = JsonSerializer.Deserialize<FileOrganizePayload>(payloadJson)
            ?? throw new InvalidOperationException("Invalid file.organize payload.");
        if (payload.Moves == null || payload.Moves.Count == 0)
            return "No file moves specified.";

        var allowedRoots = GetAllowedRoots();
        var sb = new StringBuilder();
        sb.AppendLine($"Organize {payload.Moves.Count} file(s) inside allowlisted roots:");
        foreach (var move in payload.Moves)
        {
            var src = ValidatePath(move.SourcePath, allowedRoots);
            var dst = ValidatePath(move.DestinationPath, allowedRoots);
            sb.AppendLine($"  {Path.GetFileName(src)} -> {dst}");
        }
        return sb.ToString().TrimEnd();
    }

    public Task<CapabilityExecutionResult> ExecuteAsync(string payloadJson, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Deserialize<FileOrganizePayload>(payloadJson)
            ?? throw new InvalidOperationException("Invalid file.organize payload.");
        if (payload.Moves == null || payload.Moves.Count == 0)
            throw new InvalidOperationException("At least one move operation is required.");

        var allowedRoots = GetAllowedRoots();
        var completed = new List<FileMoveEntry>();

        try
        {
            foreach (var move in payload.Moves)
            {
                ct.ThrowIfCancellationRequested();
                var src = ValidatePath(move.SourcePath, allowedRoots);
                var dst = ValidatePath(move.DestinationPath, allowedRoots);
                if (!File.Exists(src))
                    throw new FileNotFoundException($"Source file not found: {src}");
                if (new FileInfo(src).Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidOperationException("Refused moving symlink/reparse point.");
                if (File.Exists(dst))
                    throw new IOException($"Destination already exists: {dst}");

                var dstDir = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(dstDir))
                    Directory.CreateDirectory(dstDir);
                File.Move(src, dst);
                completed.Add(new FileMoveEntry(src, dst));
            }
        }
        catch
        {
            // Roll back partial moves atomically on failure
            for (var i = completed.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (File.Exists(completed[i].DestinationPath) && !File.Exists(completed[i].SourcePath))
                        File.Move(completed[i].DestinationPath, completed[i].SourcePath);
                }
                catch { }
            }
            throw;
        }

        var undoJson = JsonSerializer.Serialize(new FileOrganizePayload(completed));
        return Task.FromResult(new CapabilityExecutionResult(
            $"Organized {completed.Count} file(s).",
            completed[0].DestinationPath,
            CanUndo: true,
            undoJson));
    }

    public Task<string> UndoAsync(string undoPayloadJson, CancellationToken ct = default)
    {
        var undo = JsonSerializer.Deserialize<FileOrganizePayload>(undoPayloadJson)
            ?? throw new InvalidOperationException("Invalid file.organize undo payload.");
        var allowedRoots = GetAllowedRoots();
        var restored = 0;

        for (var i = undo.Moves.Count - 1; i >= 0; i--)
        {
            var src = ValidatePath(undo.Moves[i].SourcePath, allowedRoots);
            var dst = ValidatePath(undo.Moves[i].DestinationPath, allowedRoots);
            if (File.Exists(dst))
            {
                var srcDir = Path.GetDirectoryName(src);
                if (!string.IsNullOrEmpty(srcDir))
                    Directory.CreateDirectory(srcDir);
                File.Move(dst, src, overwrite: false);
                restored++;
            }
        }
        return Task.FromResult($"Restored {restored} file(s) to their original locations.");
    }

    private List<string> GetAllowedRoots()
    {
        var roots = new List<string> { _notesRoot };
        foreach (var kbRoot in _db.ListKnowledgeRoots())
        {
            if (!string.IsNullOrWhiteSpace(kbRoot.FolderPath))
                roots.Add(Path.GetFullPath(kbRoot.FolderPath));
        }
        return roots;
    }

    private static string ValidatePath(string path, IReadOnlyList<string> allowedRoots)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("Path cannot be empty.");
        var full = Path.GetFullPath(path);
        foreach (var root in allowedRoots)
        {
            var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return full;
        }
        throw new InvalidOperationException($"Path '{path}' is outside allowlisted folders (notes/ and indexed knowledge roots).");
    }
}

// --- 3. Create Local Reminder + Export RFC 5545 .ics Invite (R1 Reversible) ---

public sealed record CalendarEventExportPayload(
    string Title,
    DateTime StartUtc,
    int DurationMinutes = 30,
    string Location = "",
    string Notes = "");

public sealed record CalendarEventExportUndo(string ReminderId, string IcsPath);

public sealed class CalendarEventExportCapabilityHandler : ICapabilityHandler
{
    public const string Id = "calendar.export_ics";
    private readonly ReminderAndBriefService _reminders;
    private readonly string _exportDir;

    public string CapabilityId => Id;
    public RiskClass RiskClass => RiskClass.R1_WriteLocalReversible;
    public bool RequiresNetwork => false;

    public CalendarEventExportCapabilityHandler(ReminderAndBriefService reminders, string dataDirectory)
    {
        _reminders = reminders;
        _exportDir = Path.GetFullPath(Path.Combine(dataDirectory, "exports", "calendar"));
        Directory.CreateDirectory(_exportDir);
    }

    public string BuildPreview(string payloadJson)
    {
        var p = JsonSerializer.Deserialize<CalendarEventExportPayload>(payloadJson)
            ?? throw new InvalidOperationException("Invalid calendar.export_ics payload.");
        var duration = Math.Clamp(p.DurationMinutes, 5, 480);
        return $"Create reminder & export .ics invite:\nTitle: {p.Title}\nStart: {p.StartUtc.ToLocalTime():yyyy-MM-dd HH:mm} ({duration}m)\nLocation: {(string.IsNullOrWhiteSpace(p.Location) ? "(none)" : p.Location)}";
    }

    public async Task<CapabilityExecutionResult> ExecuteAsync(string payloadJson, CancellationToken ct = default)
    {
        var p = JsonSerializer.Deserialize<CalendarEventExportPayload>(payloadJson)
            ?? throw new InvalidOperationException("Invalid calendar.export_ics payload.");
        var title = (p.Title ?? "").Trim();
        if (string.IsNullOrEmpty(title))
            throw new InvalidOperationException("Calendar event title is required.");

        var duration = Math.Clamp(p.DurationMinutes, 5, 480);
        var startUtc = p.StartUtc.Kind == DateTimeKind.Utc ? p.StartUtc : p.StartUtc.ToUniversalTime();
        var endUtc = startUtc.AddMinutes(duration);

        var reminder = _reminders.CreateReminder(title, startUtc, source: "calendar_export");
        var slug = Regex.Replace(title.ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
        if (string.IsNullOrEmpty(slug))
            slug = "event";
        var fileName = $"{startUtc:yyyyMMdd-HHmm}-{slug}-{reminder.Id}.ics";
        var fullPath = Path.GetFullPath(Path.Combine(_exportDir, fileName));
        PatchNoteCapabilityHandler.EnsureInsideRoot(fullPath, _exportDir);

        var ics = new StringBuilder();
        ics.AppendLine("BEGIN:VCALENDAR");
        ics.AppendLine("VERSION:2.0");
        ics.AppendLine("PRODID:-//Aemeath Personal AI Assistant//EN");
        ics.AppendLine("BEGIN:VEVENT");
        ics.AppendLine($"UID:{reminder.Id}@aemeath.local");
        ics.AppendLine($"DTSTAMP:{DateTime.UtcNow:yyyyMMddTHHmmssZ}");
        ics.AppendLine($"DTSTART:{startUtc:yyyyMMddTHHmmssZ}");
        ics.AppendLine($"DTEND:{endUtc:yyyyMMddTHHmmssZ}");
        ics.AppendLine($"SUMMARY:{EscapeIcs(title)}");
        if (!string.IsNullOrWhiteSpace(p.Location))
            ics.AppendLine($"LOCATION:{EscapeIcs(p.Location)}");
        if (!string.IsNullOrWhiteSpace(p.Notes))
            ics.AppendLine($"DESCRIPTION:{EscapeIcs(p.Notes)}");
        ics.AppendLine("END:VEVENT");
        ics.AppendLine("END:VCALENDAR");

        await File.WriteAllTextAsync(fullPath, ics.ToString(), Encoding.UTF8, ct).ConfigureAwait(false);
        var undoJson = JsonSerializer.Serialize(new CalendarEventExportUndo(reminder.Id, fullPath));
        return new CapabilityExecutionResult(
            $"Scheduled '{title}' and exported {fileName}",
            fullPath,
            CanUndo: true,
            undoJson);
    }

    public Task<string> UndoAsync(string undoPayloadJson, CancellationToken ct = default)
    {
        var undo = JsonSerializer.Deserialize<CalendarEventExportUndo>(undoPayloadJson)
            ?? throw new InvalidOperationException("Invalid calendar undo payload.");
        _reminders.DeleteReminder(undo.ReminderId);
        var full = Path.GetFullPath(undo.IcsPath);
        PatchNoteCapabilityHandler.EnsureInsideRoot(full, _exportDir);
        if (File.Exists(full))
            File.Delete(full);
        return Task.FromResult("Removed exported .ics invite and deleted linked reminder.");
    }

    private static string EscapeIcs(string s) => s.Replace("\\", "\\\\").Replace("\r\n", "\\n").Replace("\n", "\\n").Replace(";", "\\;").Replace(",", "\\,");
}

// --- 4. Create Reversible RFC 5322 .eml Email Draft (R1 Reversible, Never Auto-Sends) ---

public sealed record EmailDraftPayload(string To, string Subject, string Body);
public sealed record EmailDraftUndo(string DraftPath);

public sealed class EmailDraftCapabilityHandler : ICapabilityHandler
{
    public const string Id = "mail.create_draft";
    private readonly string _draftsDir;

    public string CapabilityId => Id;
    public RiskClass RiskClass => RiskClass.R1_WriteLocalReversible;
    public bool RequiresNetwork => false;

    public EmailDraftCapabilityHandler(string dataDirectory)
    {
        _draftsDir = Path.GetFullPath(Path.Combine(dataDirectory, "exports", "drafts"));
        Directory.CreateDirectory(_draftsDir);
    }

    public string BuildPreview(string payloadJson)
    {
        var p = JsonSerializer.Deserialize<EmailDraftPayload>(payloadJson)
            ?? throw new InvalidOperationException("Invalid mail.create_draft payload.");
        var (redactedBody, count) = ContextCaptureService.RedactSensitiveText(p.Body ?? "");
        var warn = count > 0 ? $"\n(Auto-redacted {count} sensitive token(s))" : "";
        return $"Create local .eml draft (never auto-sent):\nTo: {p.To}\nSubject: {p.Subject}{warn}\n---\n{redactedBody}";
    }

    public async Task<CapabilityExecutionResult> ExecuteAsync(string payloadJson, CancellationToken ct = default)
    {
        var p = JsonSerializer.Deserialize<EmailDraftPayload>(payloadJson)
            ?? throw new InvalidOperationException("Invalid mail.create_draft payload.");
        var subject = (p.Subject ?? "").Replace("\r", "").Replace("\n", "").Trim();
        var to = (p.To ?? "").Replace("\r", "").Replace("\n", "").Trim();
        if (string.IsNullOrEmpty(subject))
            throw new InvalidOperationException("Email draft subject is required.");

        var (cleanBody, _) = ContextCaptureService.RedactSensitiveText(p.Body ?? "");
        var slug = Regex.Replace(subject.ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
        if (string.IsNullOrEmpty(slug))
            slug = "draft";
        var fileName = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{slug}-{Guid.NewGuid().ToString("N")[..6]}.eml";
        var fullPath = Path.GetFullPath(Path.Combine(_draftsDir, fileName));
        PatchNoteCapabilityHandler.EnsureInsideRoot(fullPath, _draftsDir);

        var eml = new StringBuilder();
        eml.AppendLine($"To: {to}");
        eml.AppendLine($"Subject: {subject}");
        eml.AppendLine($"Date: {DateTimeOffset.Now:ddd, dd MMM yyyy HH:mm:ss zzz}");
        eml.AppendLine("MIME-Version: 1.0");
        eml.AppendLine("Content-Type: text/plain; charset=utf-8");
        eml.AppendLine("X-Unsent: 1");
        eml.AppendLine();
        eml.AppendLine(cleanBody);

        await File.WriteAllTextAsync(fullPath, eml.ToString(), Encoding.UTF8, ct).ConfigureAwait(false);
        var undoJson = JsonSerializer.Serialize(new EmailDraftUndo(fullPath));
        return new CapabilityExecutionResult($"Saved email draft '{subject}' to exports/drafts/{fileName}", fullPath, CanUndo: true, undoJson);
    }

    public Task<string> UndoAsync(string undoPayloadJson, CancellationToken ct = default)
    {
        var undo = JsonSerializer.Deserialize<EmailDraftUndo>(undoPayloadJson)
            ?? throw new InvalidOperationException("Invalid email draft undo payload.");
        var full = Path.GetFullPath(undo.DraftPath);
        PatchNoteCapabilityHandler.EnsureInsideRoot(full, _draftsDir);
        if (File.Exists(full))
            File.Delete(full);
        return Task.FromResult($"Deleted local email draft {Path.GetFileName(full)}.");
    }
}

// --- 5. Safe Allowlisted URL / Folder / Document Opener (R1, Blocks Executables & Scripts) ---

public sealed record AppLaunchPayload(string Target, string Reason = "");

public sealed class AppLaunchCapabilityHandler : ICapabilityHandler
{
    public const string Id = "system.open_target";

    private static readonly HashSet<string> BlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".ps1", ".vbs", ".js", ".jse", ".wsf", ".msi", ".scr", ".com", ".pif", ".hta", ".reg",
        ".lnk", ".url", ".jar", ".py", ".pyw", ".sh", ".cpl", ".chm", ".docm", ".xlsm", ".iso"
    };

    private readonly AssistantDatabase _db;
    private readonly string _dataDir;
    private readonly Action<string> _launcher;

    public string CapabilityId => Id;
    public RiskClass RiskClass => RiskClass.R1_WriteLocalReversible;
    public bool RequiresNetwork => false;

    public AppLaunchCapabilityHandler(AssistantDatabase db, string dataDirectory, Action<string>? launcher = null)
    {
        _db = db;
        _dataDir = Path.GetFullPath(dataDirectory);
        _launcher = launcher ?? (target => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }));
    }

    public string BuildPreview(string payloadJson)
    {
        var p = JsonSerializer.Deserialize<AppLaunchPayload>(payloadJson)
            ?? throw new InvalidOperationException("Invalid system.open_target payload.");
        ValidateTarget(p.Target);
        return $"Open allowlisted target:\nTarget: {p.Target}" +
               (string.IsNullOrWhiteSpace(p.Reason) ? "" : $"\nReason: {p.Reason}");
    }

    public Task<CapabilityExecutionResult> ExecuteAsync(string payloadJson, CancellationToken ct = default)
    {
        var p = JsonSerializer.Deserialize<AppLaunchPayload>(payloadJson)
            ?? throw new InvalidOperationException("Invalid system.open_target payload.");
        var safeTarget = ValidateTarget(p.Target);
        _launcher(safeTarget);
        return Task.FromResult(new CapabilityExecutionResult($"Opened '{safeTarget}'.", safeTarget, CanUndo: false, ""));
    }

    public Task<string> UndoAsync(string undoPayloadJson, CancellationToken ct = default)
        => Task.FromResult("Opening an external window/URL is non-destructive and does not require file rollback.");

    public string ValidateTarget(string target)
    {
        var trimmed = (target ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new InvalidOperationException("Target cannot be empty.");

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
        {
            if (uri.Scheme == "http" && !OllamaChatService.IsLoopbackUri(uri))
                throw new InvalidOperationException("Only HTTPS URLs or loopback HTTP URLs are permitted.");
            return uri.ToString();
        }

        if (trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("file:// URI scheme is blocked; use explicit allowlisted paths.");

        var full = Path.GetFullPath(trimmed);
        var ext = Path.GetExtension(full);
        if (!string.IsNullOrEmpty(ext) && BlockedExtensions.Contains(ext))
            throw new InvalidOperationException($"Blocked opening executable or script extension '{ext}'.");

        var allowedRoots = new List<string> { _dataDir };
        allowedRoots.AddRange(_db.ListKnowledgeRoots().Select(r => Path.GetFullPath(r.FolderPath)));

        var insideAllowed = allowedRoots.Any(root =>
        {
            var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            return string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
                   || full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        });

        if (!insideAllowed)
            throw new InvalidOperationException($"Local path '{trimmed}' is outside allowlisted folders.");
        if (!File.Exists(full) && !Directory.Exists(full))
            throw new FileNotFoundException($"Target does not exist: {full}");
        if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"Blocked symlink/reparse point target '{trimmed}'.");
        return full;
    }
}

// --- 6. Policy-Gated External MCP Tool Capability Handler (R1/R2 + Anti-Rug-Pull) ---

public sealed record McpToolInvokePayload(
    string ServerId,
    string ToolName,
    Dictionary<string, object?> Arguments);

public sealed class McpToolCapabilityHandler : ICapabilityHandler
{
    public const string Id = "mcp.invoke_tool";
    private readonly McpClientService _mcpClient;
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };
    private readonly AssistantDatabase _db;

    public string CapabilityId => Id;
    public RiskClass RiskClass => RiskClass.R3_MutateExternal;
    public bool RequiresNetwork => true;

    public McpToolCapabilityHandler(McpClientService mcpClient, AssistantDatabase db)
    {
        _mcpClient = mcpClient;
        _db = db;
    }

    public string BuildPreview(string payloadJson)
    {
        var p = JsonSerializer.Deserialize<McpToolInvokePayload>(payloadJson)
            ?? throw new InvalidOperationException("Invalid mcp.invoke_tool payload.");
        var argsJson = JsonSerializer.Serialize(p.Arguments ?? new Dictionary<string, object?>(), IndentedJson);
        var (redactedArgs, _) = ContextCaptureService.RedactSensitiveText(argsJson);
        return $"Invoke external MCP tool:\nServer: {p.ServerId}\nTool: {p.ToolName}\nArguments:\n{redactedArgs}";
    }

    public async Task<CapabilityExecutionResult> ExecuteAsync(string payloadJson, CancellationToken ct = default)
    {
        var p = JsonSerializer.Deserialize<McpToolInvokePayload>(payloadJson)
            ?? throw new InvalidOperationException("Invalid mcp.invoke_tool payload.");

        var pin = _db.GetMcpToolPin(p.ServerId, p.ToolName);
        if (pin != null && string.Equals(pin.PolicyMode, "deny", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"MCP tool '{p.ServerId}/{p.ToolName}' is explicitly denied by policy.");

        var verification = _mcpClient.VerifyToolPin(p.ServerId, p.ToolName, pin);
        if (!verification.IsSafe)
            throw new InvalidOperationException(verification.Reason);

        var rawResult = await _mcpClient.CallToolAsync(
            p.ServerId,
            p.ToolName,
            p.Arguments ?? new Dictionary<string, object?>(),
            ct).ConfigureAwait(false);

        var (safeResult, redacted) = ContextCaptureService.RedactSensitiveText(rawResult);
        var summary = safeResult.Length > 260 ? safeResult[..260] + "..." : safeResult;
        if (redacted > 0)
            summary += $" ({redacted} secret(s) redacted)";

        return new CapabilityExecutionResult(summary, $"{p.ServerId}/{p.ToolName}", CanUndo: false, "");
    }

    public Task<string> UndoAsync(string undoPayloadJson, CancellationToken ct = default)
        => Task.FromResult("External MCP tool invocations cannot be automatically rolled back.");
}

// --- 7. Feishu Assistant Approval-Gated Message / Briefing Sender (R3 Mutate External) ---

public sealed record FeishuSendMessagePayload(
    string Title,
    string Content,
    bool AsInteractiveCard = true);

public sealed class FeishuSendMessageCapabilityHandler : ICapabilityHandler
{
    public const string Id = "feishu.send_message";
    private readonly FeishuAssistantService _feishu;

    public string CapabilityId => Id;
    public RiskClass RiskClass => RiskClass.R3_MutateExternal;
    public bool RequiresNetwork => true;

    public FeishuSendMessageCapabilityHandler(FeishuAssistantService feishu)
    {
        _feishu = feishu;
    }

    public string BuildPreview(string payloadJson)
    {
        var p = JsonSerializer.Deserialize<FeishuSendMessagePayload>(payloadJson)
            ?? throw new InvalidOperationException("Invalid feishu.send_message payload.");
        var (safeTitle, _) = ContextCaptureService.RedactSensitiveText(p.Title ?? "");
        var (safeContent, redCount) = ContextCaptureService.RedactSensitiveText(p.Content ?? "");
        var mode = p.AsInteractiveCard ? "Interactive Markdown Card" : "Plain Text";
        var redNote = redCount > 0 ? $"\n[Security: {redCount} secret(s) automatically redacted]" : "";
        return $"Send Feishu Webhook Message ({mode}):\nTitle: {safeTitle}\n---\n{safeContent}{redNote}";
    }

    public async Task<CapabilityExecutionResult> ExecuteAsync(string payloadJson, CancellationToken ct = default)
    {
        var p = JsonSerializer.Deserialize<FeishuSendMessagePayload>(payloadJson)
            ?? throw new InvalidOperationException("Invalid feishu.send_message payload.");
        var result = await _feishu.SendWebhookMessageAsync(
            p.Title ?? "Aemeath Brief",
            p.Content ?? "",
            p.AsInteractiveCard,
            ct).ConfigureAwait(false);
        if (!result.Succeeded)
            throw new InvalidOperationException(result.Message);

        return new CapabilityExecutionResult(result.Message, "feishu://webhook", CanUndo: false, "");
    }

    public Task<string> UndoAsync(string undoPayloadJson, CancellationToken ct = default)
        => Task.FromResult("Sent Feishu messages cannot be automatically recalled via webhook.");
}
