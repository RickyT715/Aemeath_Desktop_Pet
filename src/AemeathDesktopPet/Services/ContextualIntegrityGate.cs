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
    private static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex EmailRegex = new(
        @"(?<![A-Za-z0-9._%+-])[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9-]{1,63}(?:\.[A-Za-z0-9-]{1,63}){0,5}\.[A-Za-z]{2,16}(?![A-Za-z0-9.-])",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    private static readonly Regex CnPhoneRegex = new(
        @"(?<!\d)1[3-9]\d{9}(?!\d)",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    private static readonly Regex IntlPhoneRegex = new(
        @"(?<!\d)(?:\+\d{1,3}[- \t]?)?\(?\d{3}\)?[- \t]?\d{3,4}[- \t]?\d{4}(?!\d)",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    // Chinese name introduced by explicit cue: 我叫林晓明 / 妻子叫王芳 / 朋友李华
    private static readonly Regex CnIntroducedNameRegex = new(
        @"(?<prefix>(?:我叫|真名叫|真名是|本名叫|本名是|名字叫|名字是|妻子叫|老婆叫|丈夫叫|老公叫|伴侣叫|朋友叫|医生叫|联系人(?:是|叫)?))(?<name>[\u4e00-\u9fff]{2,4})",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    // English name introduced by explicit cue: My name is Alice Chen / My name is: Alice Chen / Dr. John Smith
    // Uses horizontal whitespace [ \t] so multi-line blocks never collapse lines across \n.
    private static readonly Regex EnIntroducedNameRegex = new(
        @"(?<prefix>(?i:(?:my[ \t]{1,3}(?:real[ \t]{1,3})?name[ \t]{1,3}is|called|wife[ \t]{1,3}is|husband[ \t]{1,3}is|doctor[ \t]{1,3}is|dr\.?))[:：]?[ \t]{1,3})(?<name>[A-Z][a-z]{1,32}(?:[ \t][A-Z][a-z]{1,32})?)",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    // Chinese district/street address: 朝阳区建国路88号 / 上海市浦东新区世纪大道100号 / 住在阳光花园3栋
    private static readonly Regex CnAddressRegex = new(
        @"(?:[\u4e00-\u9fff]{2,6}(?:省|市))?[\u4e00-\u9fff]{2,8}(?:区|县|镇|街道)[\u4e00-\u9fff0-9\-]{2,24}(?:路|街|道|巷|小区|花园|大厦|广场|苑|号|栋|单元|室)?|(?<=住在)[\u4e00-\u9fff0-9\-]{3,20}(?:小区|花园|路|街|号|栋|区|市)?",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    // English street address: 123 Main Street / 450 Park Ave
    private static readonly Regex EnAddressRegex = new(
        @"\b\d{1,5}[ \t]{1,3}[A-Z][A-Za-z0-9. \t]{2,28}\b(?:Street|St|Avenue|Ave|Road|Rd|Boulevard|Blvd|Lane|Ln|Drive|Dr|Way|Court|Ct)\.?\b",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    private const string AmountCurrencyPrefixOpt = @"(?:(?:(?<![A-Za-z])(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)(?![A-Za-z])|\$|¥|￥|€|£)[ \t]{0,3})?";
    private const string AmountNumberCore = @"(?<![\d,，])\d(?:[,，]?\d){0,15}(?:[.．]\d{1,4})?";
    private const string AmountPostfixSymbolOrIso = @"(?:(?:\$|¥|￥|€|£|(?:(?<![A-Za-z])(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)(?![A-Za-z])))(?![ \t]{0,3}\d))";
    private const string AmountUnitSuffixOpt = @"(?:[ \t]{0,2}(?:[kKmMwW](?![A-Za-z])|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|英镑|日元|港币|" + AmountPostfixSymbolOrIso + @"))?";
    private const string AmountRangeTailOpt =
        @"(?:[ \t]{0,2}(?:[-~～–—至到]|\bto\b)[ \t]{0,2}"
        + AmountCurrencyPrefixOpt + AmountNumberCore + AmountUnitSuffixOpt + @")?";

    // Unit-less or shorthand monetary amounts (including ranges like "月薪 35000-45000", "salary 35000 to 45000",
    // filler verbs like "salary was 35000", and legacy v9 range remnants like "月薪 到 45000" / "salary to 45000")
    // following all salary/income/budget/finance keywords classified as L2 by PrivacySensitivityClassifier.
    private static readonly Regex KeywordAmountRegex = new(
        @"(?<prefix>(?:月薪|年薪|日薪|时薪|工资|薪资|薪水|薪酬|收入|月预算|预算|奖金|补贴|年终奖|分红|结余|存款|积蓄|房贷|车贷|负债|欠款|信用卡账单|资产|股票持仓|理财|报税|税前|税后|银行账户|"
        + @"\bnet[ \t]{1,3}worth\b|\bsalar(?:y|ies)\b|\bincomes?\b|\bbudgets?\b|\bwages?\b|\bearnings?\b|\bpay\b|\bcompensation\b|\bbonus(?:es)?\b|\bsavings?\b|\bmortgages?\b|\bdebts?\b|\bloans?\b)"
        + @"(?:[ \t]{0,3}(?:大约是|大概是|约为|大约|大概|左右|是|为|约|有|达|：|:|=|≈|~|[-–—~～至到]|\b(?:is|are|was|were|of|around|about|approx|approximately|roughly|nearly|at|to)\b\.?)){0,4}[ \t]{0,3}(?:(?:\r?\n|\r)[ \t]{0,3})?)"
        + @"(?<amount>"
        + AmountCurrencyPrefixOpt + AmountNumberCore + AmountUnitSuffixOpt
        + AmountRangeTailOpt
        + @")",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        RegexMatchTimeout);

    // Pass 1: Currency-prefixed monetary amounts (and optional range tails), e.g. "USD 42000", "$42000", "EUR 500 to 700", "£250", "¥3000～5000".
    // Splitting prefix-currency replacement strictly before postfix-currency prevents left-to-right token stealing on "In 2026 USD 42000" / "Room 500 £250".
    private static readonly Regex PrefixAmountRegex = new(
        @"(?:(?<![A-Za-z])(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)(?![A-Za-z])|\$|¥|￥|€|£)[ \t]{0,3}"
        + AmountNumberCore
        + @"(?:[ \t]{0,2}(?:万元|万块|千元|块钱|万|千|元|块|[kKmMwW](?![A-Za-z])))?"
        + AmountRangeTailOpt,
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        RegexMatchTimeout);

    // Pass 2: Currency-postfixed monetary amounts (and optional range tails), e.g. "500€ to 700€", "35000元 到 45000", "3000 USD".
    // Negative lookahead (?![ \t]{0,3}\d) after ambiguous symbols/ISO codes provides defense-in-depth against stealing a following prefix currency.
    private static readonly Regex PostfixAmountRegex = new(
        AmountNumberCore
        + @"[ \t]{0,3}(?:万元|万块|千元|元|块钱|人民币|美元|欧元|英镑|日元|港币|"
        + AmountPostfixSymbolOrIso
        + @")"
        + AmountRangeTailOpt,
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        RegexMatchTimeout);

    // V8.1.1 Round 8/13 P0-01/P0-05: Matches finance-keyword statements (excluding currency-only mentions
    // like "In 2026 USD 42000" / "Room 500 £250") using the exact 3-way CN/EN filler parity set
    // (including "My pay: (previously 8200)" and "预算：（之前 8200）") so secondary standalone amounts
    // are classified, scoped, and masked identically per paragraph across C#, Python, and Rust.
    private static readonly Regex FinanceKeywordContextRegex = new(
        @"(?i)(?:月薪|年薪|日薪|时薪|工资|薪资|薪水|薪酬|收入|月预算|奖金|补贴|年终奖|分红|结余|存款|积蓄|房贷|车贷|负债|欠款|信用卡账单|资产|股票持仓|理财|报税|税前|税后|银行账户|"
        + @"预算(?:[ \t]{0,3}(?:[:：=~≈～\-–—]|大约是|大概是|约为|大约|大概|左右|高达|超过|低于|是|为|约|有|达|到|至)){1,3}|"
        + @"预算(?:[ \t]{0,3}(?:大约是|大概是|约为|大约|大概|左右|高达|超过|低于|是|为|约|有|达|到|至|[:：=~≈～\-–—])){0,3}[ \t]{0,3}(?:(?:\r?\n|\r)[ \t]{0,3})?(?:(?<![A-Za-z])(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)|¥|￥|\$|€|£)?[ \t]{0,3}(?:\d|\[REDACTED_(?:PHONE|SSN)\])|"
        + @"\b(?:net[ \t]{1,3}worth|monthly[ \t]{1,3}budgets?|salar(?:y|ies)|incomes?|wages?|earnings?|compensation|bonus(?:es)?|savings?|mortgages?|debts?|loans?)\b|"
        + @"\b(?:budgets?|pay)\b(?:[ \t]{0,3}(?:[:：=~≈～\-–—]|\b(?:is|are|was|were|around|about|approx\.?|approximately|roughly|near|nearly|up[ \t]{1,3}to|at[ \t]{1,3}least|at[ \t]{1,3}most|from|to|of)\b)){1,3}|"
        + @"\b(?:budgets?|pay)\b(?:[ \t]{0,3}(?:\b(?:is|are|was|were|of|around|about|approx|approximately|roughly|nearly|at|to)\b\.?|[:：=~≈～\-–—])){0,3}[ \t]{0,3}(?:(?:\r?\n|\r)[ \t]{0,3})?(?:(?<![A-Za-z])(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)|¥|￥|\$|€|£)?[ \t]{0,3}(?:\d|\[REDACTED_(?:PHONE|SSN)\]))",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    private static readonly Regex StandaloneFinanceAmountRegex = new(
        @"(?<![\dA-Za-z_.,，．/\-])(?:(?:\d(?:[,，]?\d){1,15}(?:[.．]\d{1,4})?|\d[.．]\d{1,4})(?:[ \t]{0,2}(?:[kKmMwW](?![A-Za-z])|万|千))?|\d[ \t]{0,2}(?:[kKmMwW](?![A-Za-z])|万|千))(?![\dA-Za-z_/\-])",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    private static readonly Regex StandaloneYearPrefixRegex = new(
        @"(?i)(?:\b(?:in|year|since|until|during|circa)\b[ \t]{1,3})$",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    private static readonly Regex StandaloneNonFinanceLabelPrefixRegex = new(
        @"(?i)(?:\b(?:room|rm\.?|floor|suite|apt\.?|unit|building|bldg\.?|port|line|step|chapter|section|version|ver\.?|issue|pr)\b[ \t]{1,3})$",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    private static readonly Regex FourDigitYearRegex = new(
        @"^(?:19|20)\d{2}$",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    private static readonly Regex FinanceShorthandUnitTailRegex = new(
        @"(?:[kKmMwW]|万|千)$",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    internal static bool IsNonFinanceStandaloneMatch(string norm, Match m)
    {
        var prefixStart = Math.Max(0, m.Index - 24);
        var prefix = norm[prefixStart..m.Index];
        var suffixStart = m.Index + m.Length;
        var suffixLen = Math.Min(4, norm.Length - suffixStart);
        var suffix = suffixLen > 0 ? norm.Substring(suffixStart, suffixLen) : "";

        if (FourDigitYearRegex.IsMatch(m.Value)
            && (StandaloneYearPrefixRegex.IsMatch(prefix) || suffix.StartsWith('年')))
        {
            return true;
        }

        if (!FinanceShorthandUnitTailRegex.IsMatch(m.Value)
            && StandaloneNonFinanceLabelPrefixRegex.IsMatch(prefix))
        {
            return true;
        }

        return false;
    }

    internal static bool HasFinanceKeywordContext(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        return FinanceKeywordContextRegex.IsMatch(PrivacySensitivityClassifier.CollapseHorizontalWhitespace(text));
    }

    internal static bool HasStandaloneFinanceAmount(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var norm = PrivacySensitivityClassifier.CollapseHorizontalWhitespace(text);
        foreach (Match m in StandaloneFinanceAmountRegex.Matches(norm))
        {
            if (!IsNonFinanceStandaloneMatch(norm, m))
                return true;
        }
        return false;
    }

    internal static bool HasFinanceAmount(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var norm = PrivacySensitivityClassifier.CollapseHorizontalWhitespace(text);
        return PrefixAmountRegex.IsMatch(norm)
            || PostfixAmountRegex.IsMatch(norm)
            || HasStandaloneFinanceAmount(norm);
    }

    internal static bool HasFinanceContinuationAmount(string? text)
        => HasFinanceAmount(text);

    // Specific hospital / bank / company proper nouns
    private static readonly Regex CnOrgRegex = new(
        @"[\u4e00-\u9fff]{2,10}(?:医院|诊所|银行|有限公司|股份有限公司|集团)",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    private static readonly Regex PlaceholderStripRegex = new(
        @"\[(?:PERSON|ADDRESS|AMOUNT|CONTACT|ORG)_\d{1,6}\]",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    private static readonly Regex MultiSpaceCollapseRegex = new(
        @"\s{2,}",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    /// <summary>
    /// V8.1.1 Round 13: Atomic O(N) paragraph splitter treating \r\n as ONE line break (never splitting
    /// single CRLF into a blank-line paragraph break) and preserving exact original separators.
    /// </summary>
    internal static List<(string Text, bool IsSeparator)> SplitParagraphsWithSeparators(string text)
    {
        var lines = new List<(string Content, string LineBreak)>();
        var pos = 0;
        while (pos < text.Length)
        {
            var start = pos;
            while (pos < text.Length && text[pos] != '\r' && text[pos] != '\n')
                pos++;
            var content = text[start..pos];
            var lb = "";
            if (pos < text.Length)
            {
                if (text[pos] == '\r' && pos + 1 < text.Length && text[pos + 1] == '\n')
                {
                    lb = "\r\n";
                    pos += 2;
                }
                else
                {
                    lb = text[pos].ToString();
                    pos += 1;
                }
            }
            lines.Add((content, lb));
        }

        var parts = new List<(string Text, bool IsSeparator)>();
        var cur = new StringBuilder();
        var curIsSep = false;
        var hasCur = false;

        for (var i = 0; i < lines.Count; i++)
        {
            var isBlank = string.IsNullOrWhiteSpace(lines[i].Content);
            if (!isBlank)
            {
                if (hasCur && curIsSep)
                {
                    parts.Add((cur.ToString(), true));
                    cur.Clear();
                }
                curIsSep = false;
                hasCur = true;
                cur.Append(lines[i].Content);
                if (i + 1 < lines.Count && !string.IsNullOrWhiteSpace(lines[i + 1].Content))
                {
                    cur.Append(lines[i].LineBreak);
                }
                else if (!string.IsNullOrEmpty(lines[i].LineBreak))
                {
                    parts.Add((cur.ToString(), false));
                    cur.Clear();
                    curIsSep = true;
                    cur.Append(lines[i].LineBreak);
                }
            }
            else
            {
                if (hasCur && !curIsSep)
                {
                    parts.Add((cur.ToString(), false));
                    cur.Clear();
                }
                curIsSep = true;
                hasCur = true;
                cur.Append(lines[i].Content);
                cur.Append(lines[i].LineBreak);
            }
        }

        if (hasCur && cur.Length > 0)
            parts.Add((cur.ToString(), curIsSep));

        return parts;
    }

    private static string PseudonymizeParagraph(string normalizedParagraph, PseudonymMap map, bool forceFinanceContext)
    {
        var text = normalizedParagraph;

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
        for (var pass = 0; pass < 4; pass++)
        {
            var updated = PrefixAmountRegex.Replace(text, m => map.GetOrCreatePlaceholder("AMOUNT", m.Value));
            if (string.Equals(updated, text, StringComparison.Ordinal))
                break;
            text = updated;
        }
        text = PostfixAmountRegex.Replace(text, m => map.GetOrCreatePlaceholder("AMOUNT", m.Value));
        if (forceFinanceContext || FinanceKeywordContextRegex.IsMatch(normalizedParagraph))
        {
            var currentText = text;
            text = StandaloneFinanceAmountRegex.Replace(currentText, m =>
                IsNonFinanceStandaloneMatch(currentText, m)
                    ? m.Value
                    : map.GetOrCreatePlaceholder("AMOUNT", m.Value));
        }
        text = CnOrgRegex.Replace(text, m => map.GetOrCreatePlaceholder("ORG", m.Value));

        return text;
    }

    public static string Pseudonymize(string plaintext, PseudonymMap map, bool forceFinanceContext = false)
    {
        if (string.IsNullOrWhiteSpace(plaintext))
            return "";

        var normalizedPlaintext = PrivacySensitivityClassifier.CollapseHorizontalWhitespace(plaintext);
        var parts = SplitParagraphsWithSeparators(normalizedPlaintext);
        if (parts.Count == 1 && !parts[0].IsSeparator)
            return PseudonymizeParagraph(parts[0].Text, map, forceFinanceContext);

        var sb = new StringBuilder(normalizedPlaintext.Length);
        foreach (var (partText, isSep) in parts)
        {
            sb.Append(isSep ? partText : PseudonymizeParagraph(partText, map, forceFinanceContext));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Generates a non-identifying semantic search summary for encrypted L2 rows
    /// so FTS5 and dense vector indexing can recall relevant L2 constraints on-device
    /// WITHOUT writing raw PII (names, phones, addresses, exact salaries) into plaintext columns.
    /// </summary>
    public static string BuildSafeSearchSummary(string plaintext, IReadOnlyList<string> scopes, bool forceFinanceContext = false)
    {
        var tempMap = new PseudonymMap();
        var scrubbed = Pseudonymize(plaintext, tempMap, forceFinanceContext: forceFinanceContext);

        // Strip placeholder brackets so FTS/vector index keeps pure semantic terms without leaking identifiers
        scrubbed = PlaceholderStripRegex.Replace(scrubbed, " ");
        scrubbed = MultiSpaceCollapseRegex.Replace(scrubbed, " ").Trim();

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

    public const int DefaultMaxEvidenceTokens = 600;
    public const int TightMaxEvidenceTokens = 384;
    public const int DefaultMaxEvidenceRefs = 6;

    public static PreparedMemoryPromptBlock FormatForDestination(
        IReadOnlyList<CanonicalMemoryItem> items,
        MemoryEgressDestination destination,
        MemoryCryptoService? crypto = null,
        IReadOnlyCollection<string>? queryScopes = null,
        bool isWorkMode = false,
        IReadOnlyList<MemorySceneRecord>? scenes = null,
        MemoryRecallTelemetry? telemetry = null,
        int maxTokenBudget = DefaultMaxEvidenceTokens,
        int maxRefs = DefaultMaxEvidenceRefs,
        int preBlockedCount = 0)
    {
        var effectiveTokenBudget = Math.Max(64, maxTokenBudget);
        var effectiveMaxRefs = Math.Clamp(maxRefs, 1, DefaultMaxEvidenceRefs);
        var blockedCount = Math.Max(0, preBlockedCount);

        var specificQueryScopes = queryScopes?
            .Where(s => !string.IsNullOrWhiteSpace(s) && !string.Equals(s.Trim(), "general", StringComparison.OrdinalIgnoreCase))
            .Select(s => s.Trim())
            .ToList();

        // V9 Package 2: Drop unsolicited `s.ScopeTag == "general"` wildcard dump!
        // Include direct-caller scenes ONLY when non-L2, Work-Mode safe, and either:
        // (a) unconstrained queryScopes (null/empty), OR (b) exact match on a non-"general" query scope.
        var eligibleScenes = new List<MemorySceneRecord>();
        if (scenes is { Count: > 0 } && destination is not (MemoryEgressDestination.WorkFeishu or MemoryEgressDestination.ExternalMcp))
        {
            var unconstrained = queryScopes == null || queryScopes.Count == 0;
            eligibleScenes = scenes
                .Where(s =>
                {
                    if (string.IsNullOrWhiteSpace(s.SummaryMarkdown))
                        return false;
                    var maxTier = MemorySensitivityHelper.Parse(s.MaxSensitivityTier);
                    if (maxTier >= MemorySensitivityTier.L2_SensitivePrivate)
                        return false;
                    if (isWorkMode && maxTier >= MemorySensitivityTier.L1_PersonalPreference &&
                        !string.Equals(s.ScopeTag, "work", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                    if (unconstrained)
                        return true;
                    if (specificQueryScopes is not { Count: > 0 })
                        return false;
                    return !string.Equals(s.ScopeTag, "general", StringComparison.OrdinalIgnoreCase)
                        && specificQueryScopes.Contains(s.ScopeTag, StringComparer.OrdinalIgnoreCase);
                })
                .Take(Math.Min(2, effectiveMaxRefs))
                .ToList();
        }

        // First resolve eligible items (decrypting ONLY items that pass ContextualIntegrityGate)
        var resolvedEligible = new List<(CanonicalMemoryItem Item, EgressDecisionKind Action, string Plaintext)>();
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

            resolvedEligible.Add((item, decision.Action, plaintext));
        }

        // V9 Package 2: Enforce ONE measured serialized post-pseudonymization token budget
        // (<=600 normal / <=384 tight, <=6 total memory + scene refs).
        var fittedScenes = new List<MemorySceneRecord>();
        var fittedItems = new List<(CanonicalMemoryItem Item, EgressDecisionKind Action, string Plaintext)>();

        string RenderCandidate(
            IReadOnlyList<MemorySceneRecord> candidateScenes,
            IReadOnlyList<(CanonicalMemoryItem Item, EgressDecisionKind Action, string Plaintext)> candidateItems,
            out PseudonymMap outMap,
            out int outPseudoCount)
        {
            outMap = new PseudonymMap();
            outPseudoCount = 0;
            var renderSb = new StringBuilder();

            if (candidateScenes.Count > 0)
            {
                renderSb.AppendLine("[User Profile Scenes]:");
                foreach (var scene in candidateScenes)
                    renderSb.AppendLine($"- ({scene.Title}) {scene.SummaryMarkdown}");
            }

            if (candidateItems.Count > 0)
            {
                var renderedLines = new List<string>(candidateItems.Count);
                foreach (var (item, action, plaintext) in candidateItems)
                {
                    string outgoingText;
                    if (action == EgressDecisionKind.Pseudonymize)
                    {
                        outgoingText = ReversiblePseudonymizer.Pseudonymize(plaintext, outMap);
                        outPseudoCount++;
                    }
                    else
                    {
                        outgoingText = plaintext;
                    }

                    var tierTag = string.IsNullOrWhiteSpace(item.SensitivityTier) ? "L0" : item.SensitivityTier;
                    var typeTag = string.IsNullOrWhiteSpace(item.MemoryType) ? "semantic" : item.MemoryType;
                    var pseudoNote = action == EgressDecisionKind.Pseudonymize ? ", pseudonymized" : "";
                    renderedLines.Add($"- [{tierTag}/{typeTag}/{item.Category}{pseudoNote}] {outgoingText}");
                }

                if (renderSb.Length > 0)
                    renderSb.AppendLine();
                renderSb.AppendLine("[Recalled Personal Memory]:");
                if (outPseudoCount > 0)
                    renderSb.AppendLine("(Note: placeholders like [PERSON_1], [ADDRESS_1], [AMOUNT_1] are privacy tokens — preserve them verbatim if referenced.)");
                foreach (var line in renderedLines)
                    renderSb.AppendLine(line);
            }

            return renderSb.ToString().TrimEnd();
        }

        // Pack direct memory items first (highest evidence value), then any direct-caller scenes within remaining budget
        foreach (var candidate in resolvedEligible)
        {
            if (fittedItems.Count >= effectiveMaxRefs)
                break;

            var trial = new List<(CanonicalMemoryItem Item, EgressDecisionKind Action, string Plaintext)>(fittedItems)
            {
                candidate
            };
            var rendered = RenderCandidate(fittedScenes, trial, out _, out _);
            if (ContextWindowManager.EstimateTokens(rendered) <= effectiveTokenBudget)
            {
                fittedItems.Add(candidate);
            }
            else if (fittedItems.Count == 0)
            {
                // Keep the top-1 eligible evidence item bounded to the token budget rather than returning empty
                var trimmedPlain = TrimTextToFitTokenBudget(candidate.Plaintext, Math.Max(48, effectiveTokenBudget - 40));
                fittedItems.Add((candidate.Item, candidate.Action, trimmedPlain));
                break;
            }
        }

        foreach (var scene in eligibleScenes)
        {
            if (fittedItems.Count + fittedScenes.Count >= effectiveMaxRefs)
                break;
            var trialScenes = new List<MemorySceneRecord>(fittedScenes) { scene };
            var rendered = RenderCandidate(trialScenes, fittedItems, out _, out _);
            if (ContextWindowManager.EstimateTokens(rendered) <= effectiveTokenBudget)
                fittedScenes.Add(scene);
        }

        var finalMarkdown = RenderCandidate(fittedScenes, fittedItems, out var pseudonymMap, out var pseudonymizedCount);
        var included = fittedItems.Select(x => x.Item).ToList();

        var finalTelemetry = telemetry != null
            ? telemetry with { ReturnedCount = included.Count, PseudonymizedCount = pseudonymizedCount, BlockedCount = blockedCount }
            : null;

        return new PreparedMemoryPromptBlock(
            PromptMarkdown: finalMarkdown,
            PseudonymMap: pseudonymMap,
            IncludedMemories: included,
            PseudonymizedCount: pseudonymizedCount,
            BlockedCount: blockedCount,
            Telemetry: finalTelemetry);
    }

    private static string TrimTextToFitTokenBudget(string text, int maxTokens)
    {
        if (string.IsNullOrEmpty(text) || ContextWindowManager.EstimateTokens(text) <= maxTokens)
            return text;

        var lo = 16;
        var hi = text.Length;
        var best = Math.Min(text.Length, 64);
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) / 2);
            var candidate = text[..mid] + "...";
            if (ContextWindowManager.EstimateTokens(candidate) <= maxTokens)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return best >= text.Length ? text : text[..best] + "...";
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
