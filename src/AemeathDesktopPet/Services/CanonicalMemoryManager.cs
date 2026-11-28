using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Loop 3 service: host-authoritative canonical Memory Center backed by SQLite assistant.db.
/// Supports inspect, search, add/edit, confirm proposals, expire, forget with prevent-relearn,
/// and revision-gated synchronization/invalidation against the optional Python ChromaDB cache.
/// </summary>
public sealed class CanonicalMemoryManager
{
    private readonly AssistantDatabase _db;
    private readonly BackendProcessManager? _backend;
    private readonly HttpMessageHandler? _httpHandler;

    public event Action? MemoriesChanged;

    public long CurrentRevision => _db.GetLatestMemoryRevision();

    public CanonicalMemoryManager(
        AssistantDatabase db,
        BackendProcessManager? backend = null,
        HttpMessageHandler? httpHandler = null)
    {
        _db = db;
        _backend = backend;
        _httpHandler = httpHandler;
    }

    public List<CanonicalMemoryItem> Search(string? query = null, string? statusFilter = "active")
    {
        var now = DateTime.UtcNow;
        return _db.ListMemoryItems(statusFilter, query)
            .Where(m => !m.ExpiresAtUtc.HasValue || m.ExpiresAtUtc.Value > now)
            .ToList();
    }

    public CanonicalMemoryItem? AddMemory(
        string content,
        string category = "fact",
        string memoryKey = "",
        string provenance = "user",
        string status = "active",
        DateTime? expiresAtUtc = null)
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;

        var (safeContent, _) = ContextCaptureService.RedactSensitiveText(content.Trim());
        var item = new CanonicalMemoryItem
        {
            Category = category,
            MemoryKey = memoryKey,
            Content = safeContent,
            Provenance = provenance,
            Status = status,
            ExpiresAtUtc = expiresAtUtc
        };

        var rev = _db.UpsertMemoryItem(item);
        if (rev < 0)
        {
            _db.AppendAudit("memory", "relearn_blocked", "blocked", safeContent);
            return null;
        }

        _db.AppendAudit("memory", "upsert", "completed", $"rev={rev} [{category}] {safeContent}");
        MemoriesChanged?.Invoke();
        return item;
    }

    public bool UpdateMemory(string id, string newContent, string? newCategory = null)
    {
        var existing = _db.ListMemoryItems(statusFilter: null).FirstOrDefault(m => m.Id == id);
        if (existing == null || string.IsNullOrWhiteSpace(newContent))
            return false;

        var (safeContent, _) = ContextCaptureService.RedactSensitiveText(newContent.Trim());
        existing.Content = safeContent;
        if (!string.IsNullOrWhiteSpace(newCategory))
            existing.Category = newCategory;
        existing.Status = "active";

        _db.UpsertMemoryItem(existing);
        _db.AppendAudit("memory", "edit", "completed", $"id={id}");
        MemoriesChanged?.Invoke();
        return true;
    }

    public bool ConfirmProposal(string id)
    {
        var existing = _db.ListMemoryItems(statusFilter: "pending_review").FirstOrDefault(m => m.Id == id);
        if (existing == null)
            return false;

        existing.Status = "active";
        _db.UpsertMemoryItem(existing);
        _db.AppendAudit("memory", "confirm_proposal", "completed", existing.Content);
        MemoriesChanged?.Invoke();
        return true;
    }

    public async Task<bool> ForgetMemoryAsync(string id, bool preventRelearn = true, CancellationToken ct = default)
    {
        var existing = _db.ListMemoryItems(statusFilter: null).FirstOrDefault(m => m.Id == id);
        if (existing == null)
            return false;

        var rev = _db.ForgetMemoryItem(id, preventRelearn);
        _db.AppendAudit("memory", "forget", "completed", $"id={id}, preventRelearn={preventRelearn}, rev={rev}");

        // Propagate deletion to derived Python ChromaDB cache if sidecar is live
        if (_backend is { IsReady: true })
        {
            try
            {
                using var http = _httpHandler != null
                    ? new HttpClient(_httpHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(5) }
                    : new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

                using var req = new HttpRequestMessage(
                    HttpMethod.Delete,
                    $"http://127.0.0.1:{_backend.Port}/memory/forget")
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new { query = existing.Content }),
                        Encoding.UTF8,
                        "application/json")
                };
                if (!string.IsNullOrEmpty(_backend.AuthToken))
                {
                    req.Headers.Authorization =
                        new AuthenticationHeaderValue("Bearer", _backend.AuthToken);
                }

                await http.SendAsync(req, ct);
            }
            catch
            {
                // Sidecar cache invalidation is best-effort; host SQLite remains canonical
            }
        }

        MemoriesChanged?.Invoke();
        return true;
    }

    public string FormatForPrompt(int maxItems = 12)
    {
        var active = Search(statusFilter: "active").Take(maxItems).ToList();
        if (active.Count == 0)
            return "";

        var sb = new StringBuilder();
        sb.AppendLine("## Canonical User Memory (Host Verified)");
        foreach (var item in active)
        {
            sb.AppendLine($"- [{item.Category}] {item.Content}");
        }
        return sb.ToString().TrimEnd();
    }
}
