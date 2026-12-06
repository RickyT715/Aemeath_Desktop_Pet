using System.Text;
using System.Text.RegularExpressions;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Option B On-Device Reversible Pseudonymizer for L2 Sensitive Private memories.
/// Replaces direct PII (names, phone numbers, emails, street addresses, exact monetary figures,
/// organization/hospital proper nouns) with ephemeral per-turn placeholders ([PERSON_1], [ADDRESS_1],
/// [AMOUNT_1], [CONTACT_1], [ORG_1]) before sending context to Cloud LLMs / Antigravity,
/// while preserving actionable non-identifying constraints (e.g. "对花生严重过敏", "低脂饮食").
/// Placeholders are restored back to original values ONLY inside the local UI after the reply returns.
/// </summary>
public static class ReversiblePseudonymizer
{
    private static readonly Regex EmailRegex = new(
        @"(?<![A-Za-z0-9._%+-])[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}(?![A-Za-z0-9.-])",
        RegexOptions.Compiled);

    private static readonly Regex CnPhoneRegex = new(
        @"(?<!\d)1[3-9]\d{9}(?!\d)",
        RegexOptions.Compiled);

    private static readonly Regex IntlPhoneRegex = new(
        @"(?<!\d)(?:\+\d{1,3}[-\s]?)?\(?\d{3}\)?[-\s]?\d{3,4}[-\s]?\d{4}(?!\d)",
        RegexOptions.Compiled);

    // Chinese name introduced by explicit cue: 我叫林晓明 / 妻子叫王芳 / 朋友李华
    private static readonly Regex CnIntroducedNameRegex = new(
        @"(?<prefix>(?:我叫|真名叫|真名是|本名叫|本名是|名字叫|名字是|妻子叫|老婆叫|丈夫叫|老公叫|伴侣叫|朋友叫|医生叫|联系人(?:是|叫)?))(?<name>[\u4e00-\u9fff]{2,4})",
        RegexOptions.Compiled);

    // English name introduced by explicit cue: My name is Alice Chen / Dr. John Smith
    private static readonly Regex EnIntroducedNameRegex = new(
        @"(?<prefix>(?i:(?:my\s+(?:real\s+)?name\s+is|called|wife\s+is|husband\s+is|doctor\s+is|dr\.?))\s+)(?<name>[A-Z][a-z]+(?:\s+[A-Z][a-z]+)?)",
        RegexOptions.Compiled);

    // Chinese district/street address: 朝阳区建国路88号 / 上海市浦东新区世纪大道100号 / 住在阳光花园3栋
    private static readonly Regex CnAddressRegex = new(
        @"(?:[\u4e00-\u9fff]{2,6}(?:省|市))?[\u4e00-\u9fff]{2,8}(?:区|县|镇|街道)[\u4e00-\u9fff0-9\-]{2,24}(?:路|街|道|巷|小区|花园|大厦|广场|苑|号|栋|单元|室)?|(?<=住在)[\u4e00-\u9fff0-9\-]{3,20}(?:小区|花园|路|街|号|栋|区|市)?",
        RegexOptions.Compiled);

    // English street address: 123 Main Street / 450 Park Ave
    private static readonly Regex EnAddressRegex = new(
        @"\b\d{1,5}\s+[A-Z][A-Za-z0-9.\s]{2,28}\b(?:Street|St|Avenue|Ave|Road|Rd|Boulevard|Blvd|Lane|Ln|Drive|Dr|Way|Court|Ct)\.?\b",
        RegexOptions.Compiled);

    // Unit-less or shorthand monetary amounts (including ranges like "月薪 35000-45000", "salary 35000 to 45000")
    // following all salary/income/budget/finance keywords classified as L2 by PrivacySensitivityClassifier.
    private static readonly Regex KeywordAmountRegex = new(
        @"(?<prefix>(?:月薪|年薪|日薪|时薪|工资|薪资|薪水|薪酬|收入|月预算|预算|奖金|存款|积蓄|房贷|车贷|负债|欠款|信用卡账单|资产|股票持仓|理财|报税|税前|税后|\bnet\s+worth\b|\bsalary\b|\bincome\b|\bbudget\b|\bwages?\b|\bpay\b|\bcompensation\b|\bbonus\b|\bsavings\b|\bmortgage\b|\bdebt\b|\bloans?\b)(?:\s*(?:是|为|约|大约|大概|大概是|约为|左右|：|:|=|≈|~|\b(?:is|of|around|about|at)\b)){0,3}\s*)(?<amount>(?:(?:RMB|USD|CNY|EUR|HKD|\$|¥|￥)\s*)?\d[\d,]*(?:\.\d+)?(?:\s*(?:[kKmMwW]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|RMB|USD|CNY))?(?:\s*(?:[-~～–—至到]|\bto\b)\s*(?:(?:RMB|USD|CNY|EUR|HKD|\$|¥|￥)\s*)?\d[\d,]*(?:\.\d+)?(?:\s*(?:[kKmMwW]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|RMB|USD|CNY))?)?)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Monetary amounts (preserve prefix label like "月预算", replace exact number + currency)
    private static readonly Regex AmountRegex = new(
        @"(?:(?:RMB|USD|CNY|EUR|HKD|\$|¥|￥)\s*\d[\d,]*(?:\.\d+)?|\d[\d,]*(?:\.\d+)?\s*(?:万元|万块|千元|元|块钱|人民币|美元|RMB|USD|CNY))",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Specific hospital / bank / company proper nouns
    private static readonly Regex CnOrgRegex = new(
        @"[\u4e00-\u9fff]{2,10}(?:医院|诊所|银行|有限公司|股份有限公司|集团)",
        RegexOptions.Compiled);

    public static string Pseudonymize(string plaintext, PseudonymMap map)
    {
        if (string.IsNullOrWhiteSpace(plaintext))
            return "";

        var text = plaintext;

        text = EmailRegex.Replace(text, m => map.GetOrCreatePlaceholder("CONTACT", m.Value));
        text = CnPhoneRegex.Replace(text, m => map.GetOrCreatePlaceholder("CONTACT", m.Value));
        text = IntlPhoneRegex.Replace(text, m => map.GetOrCreatePlaceholder("CONTACT", m.Value));

        text = CnIntroducedNameRegex.Replace(text, m =>
            m.Groups["prefix"].Value + map.GetOrCreatePlaceholder("PERSON", m.Groups["name"].Value));
        text = EnIntroducedNameRegex.Replace(text, m =>
            m.Groups["prefix"].Value + map.GetOrCreatePlaceholder("PERSON", m.Groups["name"].Value));

        text = CnAddressRegex.Replace(text, m => map.GetOrCreatePlaceholder("ADDRESS", m.Value));
        text = EnAddressRegex.Replace(text, m => map.GetOrCreatePlaceholder("ADDRESS", m.Value));

        text = KeywordAmountRegex.Replace(text, m =>
            m.Groups["prefix"].Value + map.GetOrCreatePlaceholder("AMOUNT", m.Groups["amount"].Value));
        text = AmountRegex.Replace(text, m => map.GetOrCreatePlaceholder("AMOUNT", m.Value));
        text = CnOrgRegex.Replace(text, m => map.GetOrCreatePlaceholder("ORG", m.Value));

        return text;
    }

    /// <summary>
    /// Generates a non-identifying semantic search summary for encrypted L2 rows
    /// so FTS5 and dense vector indexing can recall relevant L2 constraints on-device
    /// WITHOUT writing raw PII (names, phones, addresses, exact salaries) into plaintext columns.
    /// </summary>
    public static string BuildSafeSearchSummary(string plaintext, IReadOnlyList<string> scopes)
    {
        var tempMap = new PseudonymMap();
        var scrubbed = Pseudonymize(plaintext, tempMap);

        // Strip placeholder brackets so FTS/vector index keeps pure semantic terms without leaking identifiers
        scrubbed = Regex.Replace(scrubbed, @"\[(?:PERSON|ADDRESS|AMOUNT|CONTACT|ORG)_\d+\]", " ", RegexOptions.Compiled);
        scrubbed = Regex.Replace(scrubbed, @"\s{2,}", " ", RegexOptions.Compiled).Trim();

        var scopePrefix = scopes.Count > 0 ? $"[{string.Join(",", scopes)}] " : "";
        var summary = $"{scopePrefix}{scrubbed}".Trim();
        return summary.Length > 260 ? summary[..260] : summary;
    }
}

/// <summary>
/// Nissenbaum Contextual Integrity Egress Policy Gate.
/// Evaluates every recalled memory against (SensitivityTier x ScopeTags x Destination x WorkMode)
/// before any token can enter an LLM prompt, external plugin, or cross-device sync packet.
/// </summary>
public static class ContextualIntegrityGate
{
    public static MemoryEgressDecision Evaluate(
        CanonicalMemoryItem item,
        MemoryEgressDestination destination,
        IReadOnlyCollection<string>? queryScopes = null,
        bool isWorkMode = false)
    {
        var tier = MemorySensitivityHelper.Parse(item.SensitivityTier);
        var itemScopes = PrivacySensitivityClassifier.ParseScopeTags(item.ScopeTagsJson);

        // L3 Vault secrets NEVER leave the local vault automatically
        if (tier == MemorySensitivityTier.L3_VaultSecret)
            return new MemoryEgressDecision(EgressDecisionKind.Block, "L3 Vault secrets never auto-recall or egress.");

        // Work / Feishu / External MCP strict Contextual Integrity isolation
        if (destination is MemoryEgressDestination.WorkFeishu or MemoryEgressDestination.ExternalMcp)
        {
            if (tier != MemorySensitivityTier.L0_General)
                return new MemoryEgressDecision(EgressDecisionKind.Block, $"{tier} blocked for {destination}.");
            if (!itemScopes.Contains("work") && !itemScopes.Contains("general"))
                return new MemoryEgressDecision(EgressDecisionKind.Block, "Non-work scope blocked for external work channel.");
            return new MemoryEgressDecision(EgressDecisionKind.AllowScoped, "L0 work/general allowed.");
        }

        // Cross-device sync rules (V8.1 A2: plain sync exports ONLY L0, NEVER L1/L2)
        if (destination == MemoryEgressDestination.CrossDeviceSyncPlain)
        {
            return tier == MemorySensitivityTier.L0_General
                ? new MemoryEgressDecision(EgressDecisionKind.AllowDirect, "L0 general allowed in unencrypted sync.")
                : new MemoryEgressDecision(EgressDecisionKind.Block, $"{tier} requires AES-256-GCM encrypted sync.");
        }

        if (destination == MemoryEgressDestination.CrossDeviceSyncEncrypted)
        {
            return new MemoryEgressDecision(EgressDecisionKind.AllowDirect, "L0/L1/L2 allowed in E2EE AES-256-GCM sync.");
        }

        // Work PC Mode unconditionally blocks ALL L2/L3 (even if co-tagged with "work")
        // and blocks personal L1 unless explicitly work-scoped.
        if (isWorkMode && (tier >= MemorySensitivityTier.L2_SensitivePrivate ||
            (tier == MemorySensitivityTier.L1_PersonalPreference && !itemScopes.Contains("work"))))
        {
            return new MemoryEgressDecision(EgressDecisionKind.Block, "Work PC Mode blocks L2/L3 and personal L1 memories.");
        }

        // Local Ollama: stays 100% on-device -> L0/L1 allowed directly; L2 decrypted on-device when scope matches
        if (destination == MemoryEgressDestination.LocalOllama)
        {
            if (tier == MemorySensitivityTier.L2_SensitivePrivate && queryScopes is { Count: > 0 })
            {
                var scopeMatches = HasScopeOverlap(itemScopes, queryScopes);
                return scopeMatches
                    ? new MemoryEgressDecision(EgressDecisionKind.AllowScoped, "Local Ollama on-scope L2 allowed.")
                    : new MemoryEgressDecision(EgressDecisionKind.Block, "Off-scope L2 withheld for least privilege.");
            }
            return new MemoryEgressDecision(EgressDecisionKind.AllowDirect, "Local Ollama on-device allowed.");
        }

        // Cloud LLM / Antigravity: Option B!
        // - L0: AllowDirect
        // - L1: AllowScoped
        // - L2: Reversible On-Device Pseudonymization (Option B) when scope overlaps (or when queryScopes is unconstrained)
        if (tier == MemorySensitivityTier.L2_SensitivePrivate)
        {
            if (queryScopes is { Count: > 0 } && !HasScopeOverlap(itemScopes, queryScopes))
                return new MemoryEgressDecision(EgressDecisionKind.Block, "Off-scope L2 withheld from cloud prompt.");

            return new MemoryEgressDecision(
                EgressDecisionKind.Pseudonymize,
                "Option B: on-device reversible pseudonymization before cloud/Antigravity egress.");
        }

        if (tier == MemorySensitivityTier.L1_PersonalPreference)
            return new MemoryEgressDecision(EgressDecisionKind.AllowScoped, "L1 personal preference allowed for personalized cloud response.");

        return new MemoryEgressDecision(EgressDecisionKind.AllowDirect, "L0 general fact allowed.");
    }

    public static PreparedMemoryPromptBlock FormatForDestination(
        IReadOnlyList<CanonicalMemoryItem> items,
        MemoryEgressDestination destination,
        MemoryCryptoService? crypto = null,
        IReadOnlyCollection<string>? queryScopes = null,
        bool isWorkMode = false,
        IReadOnlyList<MemorySceneRecord>? scenes = null,
        MemoryRecallTelemetry? telemetry = null)
    {
        var pseudonymMap = new PseudonymMap();
        var included = new List<CanonicalMemoryItem>();
        var sb = new StringBuilder();
        var pseudonymizedCount = 0;
        var blockedCount = 0;

        // Include safe MemScene summaries (L0/L1 only; L2 scenes are never dumped unpseudonymized)
        if (scenes is { Count: > 0 } && destination is not (MemoryEgressDestination.WorkFeishu or MemoryEgressDestination.ExternalMcp))
        {
            var matchingScenes = scenes
                .Where(s =>
                {
                    var maxTier = MemorySensitivityHelper.Parse(s.MaxSensitivityTier);
                    if (maxTier >= MemorySensitivityTier.L2_SensitivePrivate)
                        return false;
                    if (isWorkMode && maxTier >= MemorySensitivityTier.L1_PersonalPreference && s.ScopeTag != "work")
                        return false;
                    return queryScopes == null || queryScopes.Count == 0
                        || queryScopes.Contains(s.ScopeTag, StringComparer.OrdinalIgnoreCase)
                        || s.ScopeTag == "general";
                })
                .Take(3)
                .ToList();

            if (matchingScenes.Count > 0)
            {
                sb.AppendLine("[User Profile Scenes]:");
                foreach (var scene in matchingScenes)
                {
                    sb.AppendLine($"- ({scene.Title}) {scene.SummaryMarkdown}");
                }
            }
        }

        var lines = new List<string>();
        foreach (var item in items)
        {
            var decision = Evaluate(item, destination, queryScopes, isWorkMode);
            if (decision.Action == EgressDecisionKind.Block)
            {
                blockedCount++;
                continue;
            }

            var plaintext = item.IsEncrypted &&
                            !string.IsNullOrWhiteSpace(item.Content) &&
                            item.Content != MemoryCryptoService.EncryptedDiskPlaceholder
                ? item.Content
                : (crypto != null ? crypto.ResolvePlaintextContent(item) : item.Content);
            if (string.IsNullOrWhiteSpace(plaintext) || plaintext == MemoryCryptoService.EncryptedDiskPlaceholder)
            {
                blockedCount++;
                continue;
            }

            string outgoingText;
            if (decision.Action == EgressDecisionKind.Pseudonymize)
            {
                outgoingText = ReversiblePseudonymizer.Pseudonymize(plaintext, pseudonymMap);
                pseudonymizedCount++;
            }
            else
            {
                outgoingText = plaintext;
            }

            included.Add(item);
            var tierTag = string.IsNullOrWhiteSpace(item.SensitivityTier) ? "L0" : item.SensitivityTier;
            var typeTag = string.IsNullOrWhiteSpace(item.MemoryType) ? "semantic" : item.MemoryType;
            var pseudoNote = decision.Action == EgressDecisionKind.Pseudonymize ? ", pseudonymized" : "";
            lines.Add($"- [{tierTag}/{typeTag}/{item.Category}{pseudoNote}] {outgoingText}");
        }

        if (lines.Count > 0)
        {
            if (sb.Length > 0)
                sb.AppendLine();
            sb.AppendLine("[Recalled Personal Memory]:");
            if (pseudonymizedCount > 0)
                sb.AppendLine("(Note: placeholders like [PERSON_1], [ADDRESS_1], [AMOUNT_1] are privacy tokens — preserve them verbatim if referenced.)");
            foreach (var line in lines)
                sb.AppendLine(line);
        }

        var finalTelemetry = telemetry != null
            ? telemetry with { ReturnedCount = included.Count, PseudonymizedCount = pseudonymizedCount, BlockedCount = blockedCount }
            : null;

        return new PreparedMemoryPromptBlock(
            PromptMarkdown: sb.ToString().TrimEnd(),
            PseudonymMap: pseudonymMap,
            IncludedMemories: included,
            PseudonymizedCount: pseudonymizedCount,
            BlockedCount: blockedCount,
            Telemetry: finalTelemetry);
    }

    /// <summary>
    /// Evaluates a single memory item for a specific destination + Work Mode and returns the safe
    /// outbound text (applying Option B reversible pseudonymization whenever required), or null if blocked.
    /// </summary>
    public static string? ResolveSafeOutgoingText(
        CanonicalMemoryItem item,
        MemoryEgressDestination destination,
        PseudonymMap pseudonymMap,
        MemoryCryptoService? crypto = null,
        IReadOnlyCollection<string>? queryScopes = null,
        bool isWorkMode = false)
    {
        var decision = Evaluate(item, destination, queryScopes, isWorkMode);
        if (decision.Action == EgressDecisionKind.Block)
            return null;

        var plaintext = item.IsEncrypted &&
                        !string.IsNullOrWhiteSpace(item.Content) &&
                        item.Content != MemoryCryptoService.EncryptedDiskPlaceholder
            ? item.Content
            : (crypto != null ? crypto.ResolvePlaintextContent(item) : item.Content);
        if (string.IsNullOrWhiteSpace(plaintext) || plaintext == MemoryCryptoService.EncryptedDiskPlaceholder)
            return null;

        return decision.Action == EgressDecisionKind.Pseudonymize
            ? ReversiblePseudonymizer.Pseudonymize(plaintext, pseudonymMap)
            : plaintext;
    }

    private static bool HasScopeOverlap(IReadOnlyCollection<string> itemScopes, IReadOnlyCollection<string> queryScopes)
    {
        // V8.1 Security: require explicit non-general scope overlap (NEVER allow "general" wildcard to match L2!)
        foreach (var scope in itemScopes)
        {
            if (!string.Equals(scope, "general", StringComparison.OrdinalIgnoreCase) &&
                queryScopes.Contains(scope, StringComparer.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
