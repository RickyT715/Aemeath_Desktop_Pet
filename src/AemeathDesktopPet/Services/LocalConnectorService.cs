using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public sealed record ConnectorSyncReport(
    bool Succeeded,
    int SourcesSynced,
    int ItemsIngested,
    int RedactedSecrets,
    string Message);

/// <summary>
/// Strictly R0 Read-Only local connectors for:
/// 1. Local .ics calendar files or folders (RFC 5545 VEVENT parsing with UID deduplication).
/// 2. Local mail archives (.eml folder or standard .mbox file, RFC 5322 read-only triage).
/// All extracted bodies are secret-redacted; reply actions ONLY propose R1 reversible scratch notes
/// via CapabilityBroker and NEVER transmit external email.
/// </summary>
public sealed partial class LocalConnectorService
{
    private const long MaxMailFileBytes = 5 * 1024 * 1024; // 5 MB

    private readonly AssistantDatabase _db;
    private readonly ReminderAndBriefService _reminders;
    private readonly CapabilityBroker _broker;

    public event Action? ConnectorsChanged;

    public LocalConnectorService(
        AssistantDatabase db,
        ReminderAndBriefService reminders,
        CapabilityBroker broker)
    {
        _db = db;
        _reminders = reminders;
        _broker = broker;
    }

    public List<ConnectorSourceRecord> ListSources() => _db.ListConnectorSources();

    public List<ConnectorItemRecord> ListCalendarEvents(int limit = 25) =>
        _db.ListConnectorItems("calendar_event", limit: limit);

    public List<ConnectorItemRecord> ListMailMessages(string? query = null, int limit = 25) =>
        _db.ListConnectorItems("mail_message", query: query, limit: limit);

    public ConnectorSyncReport AddCalendarSource(string fileOrFolderPath, string? displayName = null)
    {
        var safePath = ValidateLocalSourcePath(fileOrFolderPath, expectCalendar: true);
        if (safePath == null)
        {
            _db.AppendAudit("connector", "add_calendar", "blocked", $"Rejected unsafe/missing calendar path: {fileOrFolderPath}");
            return new ConnectorSyncReport(false, 0, 0, 0, "Calendar path does not exist or is unsafe (UNC/traversal blocked).");
        }

        var existing = _db.ListConnectorSources()
            .FirstOrDefault(s => string.Equals(s.SourcePath, safePath, StringComparison.OrdinalIgnoreCase));

        var source = existing ?? new ConnectorSourceRecord
        {
            Kind = "ics_calendar",
            SourcePath = safePath,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(safePath) : displayName.Trim(),
            Enabled = true
        };
        _db.UpsertConnectorSource(source);
        return SyncSource(source);
    }

    public ConnectorSyncReport AddMailSource(string folderOrMboxPath, string? displayName = null)
    {
        var safePath = ValidateLocalSourcePath(folderOrMboxPath, expectCalendar: false);
        if (safePath == null)
        {
            _db.AppendAudit("connector", "add_mail", "blocked", $"Rejected unsafe/missing mail path: {folderOrMboxPath}");
            return new ConnectorSyncReport(false, 0, 0, 0, "Mail path does not exist or is unsafe (UNC/traversal blocked).");
        }

        var existing = _db.ListConnectorSources()
            .FirstOrDefault(s => string.Equals(s.SourcePath, safePath, StringComparison.OrdinalIgnoreCase));

        var source = existing ?? new ConnectorSourceRecord
        {
            Kind = "local_mail",
            SourcePath = safePath,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(safePath) : displayName.Trim(),
            Enabled = true
        };
        _db.UpsertConnectorSource(source);
        return SyncSource(source);
    }

    public bool RemoveSource(string sourceId)
    {
        var ok = _db.RemoveConnectorSource(sourceId);
        if (ok)
        {
            _db.AppendAudit("connector", "remove_source", "completed", sourceId);
            ConnectorsChanged?.Invoke();
        }
        return ok;
    }

    public ConnectorSyncReport SyncAllSources()
    {
        var sources = _db.ListConnectorSources().Where(s => s.Enabled).ToList();
        var items = 0;
        var redacted = 0;
        foreach (var src in sources)
        {
            var r = SyncSource(src);
            items += r.ItemsIngested;
            redacted += r.RedactedSecrets;
        }
        return new ConnectorSyncReport(
            true,
            sources.Count,
            items,
            redacted,
            $"Synced {sources.Count} read-only connector(s): {items} item(s).");
    }

    /// <summary>
    /// Converts a read-only mail message into a local offline follow-up reminder.
    /// </summary>
    public ReminderItem? CreateFollowUpReminderFromMail(string mailItemId, TimeSpan? dueIn = null)
    {
        var item = _db.GetConnectorItem(mailItemId);
        if (item == null || !item.IsMail)
            return null;

        var dueUtc = DateTime.UtcNow.Add(dueIn ?? TimeSpan.FromHours(2));
        var title = $"Follow up mail: {item.Title}";
        var notes = $"From: {item.Sender} | Received: {item.TimestampDisplayLocal}";
        return _reminders.CreateReminder(title, dueUtc, notes: notes, source: "mail_connector");
    }

    /// <summary>
    /// Proposes a reversible R1 local reply draft in Tasks & Approvals (NEVER sends external mail).
    /// </summary>
    public async Task<BrokerSubmitResult?> ProposeReplyDraftFromMailAsync(
        string mailItemId,
        string guidance = "",
        CancellationToken ct = default)
    {
        var item = _db.GetConnectorItem(mailItemId);
        if (item == null || !item.IsMail)
            return null;

        var body = new StringBuilder();
        body.AppendLine($"To: {item.Sender}");
        body.AppendLine($"Subject: Re: {item.Title}");
        body.AppendLine($"Reference Date: {item.TimestampDisplayLocal}");
        body.AppendLine();
        body.AppendLine("--- Draft Reply (Local-Only — Review Before Sending) ---");
        body.AppendLine(string.IsNullOrWhiteSpace(guidance)
            ? $"Hi,\n\nThanks for your email regarding \"{item.Title}\". I will follow up shortly.\n\nBest,"
            : guidance.Trim());

        if (_broker.HasHandler(EmailDraftCapabilityHandler.Id))
        {
            var emlBody = string.IsNullOrWhiteSpace(guidance)
                ? $"Hi,\n\nThanks for your email regarding \"{item.Title}\" ({item.TimestampDisplayLocal}). I will follow up shortly.\n\nBest,"
                : guidance.Trim();
            var emlPayload = JsonSerializer.Serialize(new EmailDraftPayload(
                item.Sender,
                item.Title.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? item.Title : $"Re: {item.Title}",
                emlBody));
            return await _broker.SubmitAsync(
                EmailDraftCapabilityHandler.Id,
                $"Email reply draft (.eml): {item.Title}",
                emlPayload,
                ct: ct).ConfigureAwait(false);
        }

        var payload = JsonSerializer.Serialize(new ScratchNotePayload($"Reply Draft - {item.Title}", body.ToString()));
        return await _broker.SubmitAsync(
            ScratchNoteCapabilityHandler.Id,
            $"Draft reply note: {item.Title}",
            payload,
            ct: ct).ConfigureAwait(false);
    }

    private ConnectorSyncReport SyncSource(ConnectorSourceRecord source)
    {
        var collected = new List<ConnectorItemRecord>();
        var redacted = 0;

        if (source.Kind == "ics_calendar")
        {
            var files = Directory.Exists(source.SourcePath)
                ? Directory.EnumerateFiles(source.SourcePath, "*.ics", SearchOption.TopDirectoryOnly).ToList()
                : File.Exists(source.SourcePath)
                    ? new List<string> { source.SourcePath }
                    : new List<string>();

            foreach (var file in files)
            {
                var events = ParseIcsEvents(file, source.Id, out var redCount);
                redacted += redCount;
                collected.AddRange(events);
            }
        }
        else if (source.Kind == "local_mail")
        {
            if (Directory.Exists(source.SourcePath))
            {
                foreach (var eml in Directory.EnumerateFiles(source.SourcePath, "*.eml", SearchOption.TopDirectoryOnly))
                {
                    var fi = new FileInfo(eml);
                    if (fi.Length > MaxMailFileBytes)
                        continue;
                    var raw = File.ReadAllText(eml, Encoding.UTF8);
                    var msg = ParseRfc5322Message(raw, source.Id, Path.GetFileName(eml), out var redCount);
                    if (msg != null)
                    {
                        redacted += redCount;
                        collected.Add(msg);
                    }
                }
            }
            else if (File.Exists(source.SourcePath))
            {
                var fi = new FileInfo(source.SourcePath);
                if (fi.Length <= MaxMailFileBytes)
                {
                    var raw = File.ReadAllText(source.SourcePath, Encoding.UTF8);
                    if (source.SourcePath.EndsWith(".eml", StringComparison.OrdinalIgnoreCase))
                    {
                        var msg = ParseRfc5322Message(raw, source.Id, Path.GetFileName(source.SourcePath), out var redCount);
                        if (msg != null)
                        {
                            redacted += redCount;
                            collected.Add(msg);
                        }
                    }
                    else
                    {
                        var chunks = MboxSplitRegex().Split(raw);
                        var idx = 0;
                        foreach (var chunk in chunks)
                        {
                            var trimmed = chunk.Trim();
                            if (trimmed.Length < 10)
                                continue;
                            if (trimmed.StartsWith("From ", StringComparison.Ordinal))
                            {
                                var nl = trimmed.IndexOf('\n');
                                if (nl > 0)
                                    trimmed = trimmed[(nl + 1)..];
                            }
                            var msg = ParseRfc5322Message(trimmed, source.Id, $"mbox-{idx++}", out var redCount);
                            if (msg != null)
                            {
                                redacted += redCount;
                                collected.Add(msg);
                            }
                        }
                    }
                }
            }
        }

        if (collected.Count > 0)
            _db.UpsertConnectorItemsBatch(collected);

        var retainedUids = collected.Select(c => c.ExternalUid).ToHashSet(StringComparer.Ordinal);
        _db.PruneStaleConnectorItems(source.Id, retainedUids);

        var count = collected.Count;
        source.ItemCount = count;
        source.LastSyncedUtc = DateTime.UtcNow;
        _db.UpsertConnectorSource(source);

        var summary = $"Synced {source.KindBadge} '{source.DisplayName}': {count} item(s)" +
                      (redacted > 0 ? $" ({redacted} secret(s) redacted)." : ".");
        _db.AppendAudit("connector", $"sync_{source.Kind}", "completed", summary);
        ConnectorsChanged?.Invoke();
        return new ConnectorSyncReport(true, 1, count, redacted, summary);
    }

    internal static List<ConnectorItemRecord> ParseIcsEvents(string filePath, string sourceId, out int totalRedacted)
    {
        totalRedacted = 0;
        var results = new List<ConnectorItemRecord>();
        if (!File.Exists(filePath))
            return results;

        // RFC 5545 line unfolding (CRLF + space/tab)
        var raw = File.ReadAllText(filePath, Encoding.UTF8)
            .Replace("\r\n ", "", StringComparison.Ordinal)
            .Replace("\r\n\t", "", StringComparison.Ordinal)
            .Replace("\n ", "", StringComparison.Ordinal)
            .Replace("\n\t", "", StringComparison.Ordinal);

        var lines = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var inEvent = false;
        string? uid = null;
        string? summary = null;
        string? location = null;
        string? description = null;
        DateTime? startUtc = null;
        var seq = 0;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                inEvent = true;
                uid = null;
                summary = null;
                location = null;
                description = null;
                startUtc = null;
            }
            else if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (inEvent && !string.IsNullOrWhiteSpace(summary) && startUtc.HasValue)
                {
                    var (cleanDesc, redCount) = ContextCaptureService.RedactSensitiveText(description ?? "");
                    totalRedacted += redCount;
                    results.Add(new ConnectorItemRecord
                    {
                        SourceId = sourceId,
                        ExternalUid = string.IsNullOrWhiteSpace(uid) ? $"{Path.GetFileName(filePath)}:{seq++}:{summary}" : uid,
                        Kind = "calendar_event",
                        Title = UnescapeIcsText(summary),
                        Location = UnescapeIcsText(location ?? ""),
                        TimestampUtc = startUtc.Value,
                        PreviewText = UnescapeIcsText(cleanDesc),
                        RedactedCount = redCount
                    });
                }
                inEvent = false;
            }
            else if (inEvent)
            {
                var colon = line.IndexOf(':');
                if (colon <= 0)
                    continue;
                var propPart = line[..colon];
                var semi = propPart.IndexOf(';');
                var propName = (semi >= 0 ? propPart[..semi] : propPart).Trim();
                var propValue = line[(colon + 1)..].Trim();

                if (propName.Equals("UID", StringComparison.OrdinalIgnoreCase))
                    uid = propValue;
                else if (propName.Equals("SUMMARY", StringComparison.OrdinalIgnoreCase))
                    summary = propValue;
                else if (propName.Equals("LOCATION", StringComparison.OrdinalIgnoreCase))
                    location = propValue;
                else if (propName.Equals("DESCRIPTION", StringComparison.OrdinalIgnoreCase))
                    description = propValue;
                else if (propName.Equals("DTSTART", StringComparison.OrdinalIgnoreCase))
                    startUtc = ParseIcsTimestamp(propValue);
            }
        }

        return results;
    }

    internal static ConnectorItemRecord? ParseRfc5322Message(
        string rawMessage,
        string sourceId,
        string fallbackUid,
        out int redactedCount)
    {
        redactedCount = 0;
        var normalized = rawMessage.Replace("\r\n", "\n", StringComparison.Ordinal);
        var sepIdx = normalized.IndexOf("\n\n", StringComparison.Ordinal);
        var headerPart = sepIdx >= 0 ? normalized[..sepIdx] : normalized;
        var bodyPart = sepIdx >= 0 ? normalized[(sepIdx + 2)..] : "";

        // Unfold RFC 5322 headers
        var unfolded = HeaderFoldRegex().Replace(headerPart, " ");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in unfolded.Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (!headers.ContainsKey(name))
                headers[name] = value;
        }

        var subject = DecodeRfc2047(headers.GetValueOrDefault("Subject", "(No Subject)"));
        var from = DecodeRfc2047(headers.GetValueOrDefault("From", "Unknown sender"));
        var messageId = headers.GetValueOrDefault("Message-ID", fallbackUid);
        var dateUtc = DateTime.UtcNow;
        if (headers.TryGetValue("Date", out var rawDate) &&
            DateTimeOffset.TryParse(rawDate, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var dto))
        {
            dateUtc = dto.UtcDateTime;
        }

        // Decode transfer encoding if simple single-part text
        var encoding = headers.GetValueOrDefault("Content-Transfer-Encoding", "").Trim().ToLowerInvariant();
        if (encoding == "base64")
        {
            try
            {
                bodyPart = Encoding.UTF8.GetString(Convert.FromBase64String(bodyPart.Replace("\n", "", StringComparison.Ordinal).Trim()));
            }
            catch
            {
                // Keep raw body on invalid base64
            }
        }
        else if (encoding == "quoted-printable")
        {
            bodyPart = DecodeQuotedPrintable(bodyPart);
        }

        // Strip basic HTML tags if message is HTML
        if (bodyPart.Contains("<html", StringComparison.OrdinalIgnoreCase) ||
            bodyPart.Contains("<body", StringComparison.OrdinalIgnoreCase))
        {
            bodyPart = HtmlTagRegex().Replace(bodyPart, " ");
        }

        var compactBody = MultiWhitespaceRegex().Replace(bodyPart, " ").Trim();
        if (compactBody.Length > 600)
            compactBody = compactBody[..600] + "...";

        var (cleanSubject, redSub) = ContextCaptureService.RedactSensitiveText(subject);
        var (cleanBody, redBody) = ContextCaptureService.RedactSensitiveText(compactBody);
        redactedCount = redSub + redBody;

        if (string.IsNullOrWhiteSpace(cleanSubject) && string.IsNullOrWhiteSpace(cleanBody))
            return null;

        return new ConnectorItemRecord
        {
            SourceId = sourceId,
            ExternalUid = messageId,
            Kind = "mail_message",
            Title = cleanSubject,
            Sender = from,
            TimestampUtc = dateUtc,
            PreviewText = cleanBody,
            RedactedCount = redactedCount
        };
    }

    private static string? ValidateLocalSourcePath(string path, bool expectCalendar)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            return null;

        try
        {
            var full = Path.GetFullPath(path);
            if (Directory.Exists(full))
            {
                var di = new DirectoryInfo(full);
                return di.Attributes.HasFlag(FileAttributes.ReparsePoint) ? null : full;
            }
            if (File.Exists(full))
            {
                var fi = new FileInfo(full);
                if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return null;
                var ext = Path.GetExtension(full).ToLowerInvariant();
                if (expectCalendar && ext != ".ics")
                    return null;
                if (!expectCalendar && ext is not (".eml" or ".mbox" or ".mbx"))
                    return null;
                return full;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static DateTime? ParseIcsTimestamp(string raw)
    {
        var formats = new[] { "yyyyMMdd'T'HHmmss'Z'", "yyyyMMdd'T'HHmmss", "yyyyMMdd" };
        foreach (var fmt in formats)
        {
            if (DateTime.TryParseExact(raw, fmt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                return dt.ToUniversalTime();
        }
        return null;
    }

    private static string UnescapeIcsText(string text) => text
        .Replace(@"\n", " ", StringComparison.Ordinal)
        .Replace(@"\,", ",", StringComparison.Ordinal)
        .Replace(@"\;", ";", StringComparison.Ordinal)
        .Replace(@"\\", @"\", StringComparison.Ordinal)
        .Trim();

    private static string DecodeRfc2047(string header)
    {
        if (string.IsNullOrWhiteSpace(header) || !header.Contains("=?", StringComparison.Ordinal))
            return header;

        return Rfc2047Regex().Replace(header, match =>
        {
            var enc = match.Groups["enc"].Value.ToUpperInvariant();
            var payload = match.Groups["data"].Value;
            try
            {
                if (enc == "B")
                    return Encoding.UTF8.GetString(Convert.FromBase64String(payload));
                if (enc == "Q")
                    return DecodeQuotedPrintable(payload.Replace('_', ' '));
            }
            catch
            {
                // Ignore malformed encoded-word
            }
            return match.Value;
        });
    }

    private static string DecodeQuotedPrintable(string input)
    {
        // Decode raw byte stream using UTF-8 so multi-byte characters (e.g. Chinese) never mojibake
        var cleaned = input.Replace("=\r\n", "", StringComparison.Ordinal)
                           .Replace("=\n", "", StringComparison.Ordinal);
        var bytes = new List<byte>(cleaned.Length);
        for (var i = 0; i < cleaned.Length; i++)
        {
            if (cleaned[i] == '=' && i + 2 < cleaned.Length &&
                byte.TryParse(cleaned.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            {
                bytes.Add(b);
                i += 2;
            }
            else
            {
                var ch = cleaned[i];
                if (ch < 128)
                    bytes.Add((byte)ch);
                else
                    bytes.AddRange(Encoding.UTF8.GetBytes(new[] { ch }));
            }
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    [GeneratedRegex(@"(?m)^(?=From )", RegexOptions.Compiled)]
    private static partial Regex MboxSplitRegex();

    [GeneratedRegex(@"\n[ \t]+", RegexOptions.Compiled)]
    private static partial Regex HeaderFoldRegex();

    [GeneratedRegex(@"=\?(?<charset>[^?]+)\?(?<enc>[bBqQ])\?(?<data>[^?]*)\?=", RegexOptions.Compiled)]
    private static partial Regex Rfc2047Regex();

    [GeneratedRegex(@"=([0-9A-Fa-f]{2})", RegexOptions.Compiled)]
    private static partial Regex QuotedPrintableHexRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Compiled)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex MultiWhitespaceRegex();
}
