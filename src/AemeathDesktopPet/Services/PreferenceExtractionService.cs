using System.Text.RegularExpressions;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public sealed record ExtractedMemoryCandidate(
    string NormalizedContent,
    string Category,
    string MemoryType,
    MemorySensitivityTier Tier,
    List<string> Scopes,
    string SceneKey,
    double Confidence,
    bool IsExplicitUserCommand);

public sealed record PreferenceIngestionResult(
    List<CanonicalMemoryItem> AutoSaved,
    List<PendingMemoryProposal> QueuedForConfirmation,
    int VaultRedirectedCount,
    bool SkippedDueToTaint);

/// <summary>
/// Option A Preference Write Policy + SimpleMem Lossless Normalization + CaMeL Untrusted-Data Write Guard:
/// - L0 General &amp; L1 Personal Preferences: auto-saved directly into canonical assistant.db + vector index.
/// - L2 Sensitive Private (health, finance, address, family):
///     * Implicit chat extraction -> queued encrypted in pending_memory_proposals awaiting 1-click user confirmation.
///     * Explicit user command ("记住..." / "remember that...") -> encrypted &amp; saved directly.
/// - L3 Vault Secrets (passwords, API keys, ID numbers): NEVER auto-stored in memory_items; audited for Vault UI.
/// - CaMeL Taint Guard: blocks automatic extraction from tainted untrusted-data payloads to prevent Memory Poisoning.
/// </summary>
public sealed class PreferenceExtractionService
{
    private static readonly Regex ExplicitCommandPrefixRegex = new(
        @"^(?:(?:请)?(?:帮我)?(?:记住|记一下|记下来|记录一下|别忘了)[：:，,\s]*|(?:please\s+)?remember(?:\s+that)?[\s:,]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ImplicitFirstPersonCueRegex = new(
        @"(?i)(?:我(?:非常|特别|比较|平时|一般|通常|每天|总是|一直|很|挺|不太|不){0,2}(?:喜欢|爱吃|不吃|讨厌|偏好|习惯|戒|对.{1,10}过敏|住在|叫|姓|是|患有|有.{0,6}(?:过敏|哮喘|失眠|胃病|焦虑|糖尿病)|的(?:月预算|预算|工资|月薪|年薪|住址|地址|目标|职业|爱好|作息))|\b(?:i\s+(?:prefer|love|like|hate|dislike|don't\s+eat|do\s+not\s+eat|never\s+eat|am\s+allergic\s+to|live\s+in|live\s+at|usually|always|work\s+as|am\s+a\s+vegetarian|am\s+vegan)|my\s+(?:name|real\s+name|favorite|favourite|budget|monthly\s+budget|salary|address|allergy|hobby|routine|schedule)\s+is)\b)",
        RegexOptions.Compiled);

    private static readonly Regex QuestionOrCommandNoiseRegex = new(
        @"(?:[？?]$|^(?:请问|帮我查|帮我找|帮我看看|今天吃什么|推荐|怎么|为什么|能不能|可以吗|what|how|why|can\s+you|could\s+you|recommend|suggest)\b)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ClauseSplitRegex = new(
        @"[。！!；;\r\n]+",
        RegexOptions.Compiled);

    private readonly CanonicalMemoryManager _memory;
    private readonly AssistantDatabase _db;

    public PreferenceExtractionService(CanonicalMemoryManager memory, AssistantDatabase db)
    {
        _memory = memory;
        _db = db;
    }

    /// <summary>
    /// SimpleMem Lossless Temporal Normalization: resolves relative temporal references
    /// ("今天/明天/后天/昨天/tomorrow/yesterday/today") into absolute ISO dates.
    /// </summary>
    public static string NormalizeTemporalExpressions(string text, DateTime nowLocal)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";

        var result = text.Trim();
        var today = nowLocal.ToString("yyyy-MM-dd");
        var tomorrow = nowLocal.AddDays(1).ToString("yyyy-MM-dd");
        var dayAfter = nowLocal.AddDays(2).ToString("yyyy-MM-dd");
        var yesterday = nowLocal.AddDays(-1).ToString("yyyy-MM-dd");

        result = Regex.Replace(result, @"(?<!\d)大后天(?!\s*\(\d{4}-)", $"大后天 ({nowLocal.AddDays(3):yyyy-MM-dd})");
        result = Regex.Replace(result, @"(?<!\d)后天(?!\s*\(\d{4}-)", $"后天 ({dayAfter})");
        result = Regex.Replace(result, @"(?<!\d)明天(?!\s*\(\d{4}-)", $"明天 ({tomorrow})");
        result = Regex.Replace(result, @"(?<!\d)今天(?!\s*\(\d{4}-)", $"今天 ({today})");
        result = Regex.Replace(result, @"(?<!\d)昨天(?!\s*\(\d{4}-)", $"昨天 ({yesterday})");

        result = Regex.Replace(result, @"\btomorrow\b(?!\s*\(\d{4}-)", $"tomorrow ({tomorrow})", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\btoday\b(?!\s*\(\d{4}-)", $"today ({today})", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\byesterday\b(?!\s*\(\d{4}-)", $"yesterday ({yesterday})", RegexOptions.IgnoreCase);

        return result;
    }

    public static List<ExtractedMemoryCandidate> ExtractCandidates(
        string userMessage,
        string? assistantReply = null,
        bool turnHadUntrustedData = false,
        DateTime? nowLocal = null)
    {
        var results = new List<ExtractedMemoryCandidate>();
        if (string.IsNullOrWhiteSpace(userMessage))
            return results;

        // CaMeL Taint Guard: never extract memories from untrusted scraped/RAG/web payloads!
        if (turnHadUntrustedData || userMessage.Contains("<untrusted_data", StringComparison.OrdinalIgnoreCase))
            return results;

        var localNow = nowLocal ?? DateTime.Now;
        var trimmed = userMessage.Trim();
        var isExplicitAll = ExplicitCommandPrefixRegex.IsMatch(trimmed);
        var stripped = isExplicitAll ? ExplicitCommandPrefixRegex.Replace(trimmed, "", 1).Trim() : trimmed;

        var clauses = ClauseSplitRegex.Split(stripped)
            .Select(c => c.Trim())
            .Where(c => c.Length >= 4 && c.Length <= 220)
            .Take(6)
            .ToList();

        foreach (var clause in clauses)
        {
            var isExplicitClause = isExplicitAll || ExplicitCommandPrefixRegex.IsMatch(clause);
            var cleanClause = isExplicitClause ? ExplicitCommandPrefixRegex.Replace(clause, "", 1).Trim() : clause;
            if (cleanClause.Length < 4)
                continue;

            if (!isExplicitClause)
            {
                if (QuestionOrCommandNoiseRegex.IsMatch(cleanClause))
                    continue;
                if (!ImplicitFirstPersonCueRegex.IsMatch(cleanClause))
                    continue;
            }

            var normalized = NormalizeTemporalExpressions(cleanClause, localNow);
            var classification = PrivacySensitivityClassifier.Classify(normalized);
            var category = DetermineCategory(classification);
            var confidence = isExplicitClause ? 0.94 : 0.74;

            results.Add(new ExtractedMemoryCandidate(
                NormalizedContent: normalized,
                Category: category,
                MemoryType: classification.SuggestedMemoryType,
                Tier: classification.Tier,
                Scopes: classification.Scopes,
                SceneKey: classification.SceneKey,
                Confidence: confidence,
                IsExplicitUserCommand: isExplicitClause));
        }

        // Suppress unused parameter warning while keeping signature extensible for LLM-assisted extractors
        _ = assistantReply;

        return results;
    }

    public async Task<PreferenceIngestionResult> IngestTurnAsync(
        string userMessage,
        string? assistantReply = null,
        bool turnHadUntrustedData = false,
        DateTime? nowLocal = null,
        CancellationToken ct = default,
        bool isIncognito = false)
    {
        var autoSaved = new List<CanonicalMemoryItem>();
        var queued = new List<PendingMemoryProposal>();
        var vaultRedirected = 0;

        if (isIncognito)
        {
            _db.AppendAudit("privacy", "incognito_extract_suppressed", "skipped", "Incognito thread active; automatic memory extraction suppressed.");
            return new PreferenceIngestionResult(autoSaved, queued, 0, SkippedDueToTaint: false);
        }

        if (turnHadUntrustedData || (userMessage?.Contains("<untrusted_data", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            _db.AppendAudit("memory_extract", "camel_taint_guard", "skipped", "Untrusted data present in turn; automatic memory write blocked.");
            return new PreferenceIngestionResult(autoSaved, queued, 0, SkippedDueToTaint: true);
        }

        var candidates = ExtractCandidates(userMessage ?? "", assistantReply, turnHadUntrustedData: false, nowLocal);
        foreach (var c in candidates)
        {
            if (c.Tier == MemorySensitivityTier.L3_VaultSecret)
            {
                vaultRedirected++;
                _db.AppendAudit("memory_extract", "l3_vault_required", "blocked", "Detected L3 secret in chat; use Memory Center L3 Vault explicitly.");
                continue;
            }

            if (c.Tier == MemorySensitivityTier.L2_SensitivePrivate && !c.IsExplicitUserCommand)
            {
                // Option A: automatically extracted L2 sensitive info goes to encrypted pending confirmation queue!
                var proposal = _memory.QueuePendingProposal(
                    proposedContent: c.NormalizedContent,
                    category: c.Category,
                    memoryType: c.MemoryType,
                    sensitivityTier: "L2",
                    scopes: c.Scopes,
                    sceneKey: c.SceneKey,
                    confidence: c.Confidence);
                if (proposal != null)
                    queued.Add(proposal);
                continue;
            }

            // Option A: L0/L1 auto-save directly (and explicit user "记住..." L2 saves directly encrypted)
            var (saved, outcome) = await _memory.AddOrEvolveMemoryAsync(
                content: c.NormalizedContent,
                category: c.Category,
                provenance: c.IsExplicitUserCommand ? "user_explicit_chat" : "auto_preference_extract",
                memoryType: c.MemoryType,
                importance: c.Confidence,
                sensitivityTier: MemorySensitivityHelper.ToCode(c.Tier),
                ct: ct).ConfigureAwait(false);
            if (saved != null && outcome is "added" or "superseded" or "reinforced")
                autoSaved.Add(saved);
        }

        return new PreferenceIngestionResult(autoSaved, queued, vaultRedirected, SkippedDueToTaint: false);
    }

    private static string DetermineCategory(PrivacyClassificationResult classification)
    {
        if (classification.Scopes.Contains("health"))
            return "health";
        if (classification.Scopes.Contains("finance"))
            return "finance";
        if (classification.SuggestedMemoryType == "belief")
            return "preference";
        if (classification.SuggestedMemoryType == "procedural")
            return "procedure";
        if (classification.Scopes.Contains("schedule"))
            return "event";
        return "fact";
    }
}
