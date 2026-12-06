using System.Text.Json;
using System.Text.RegularExpressions;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public sealed record PrivacyClassificationResult(
    MemorySensitivityTier Tier,
    List<string> Scopes,
    string SceneKey,
    string SuggestedMemoryType,
    double DefaultImportance);

/// <summary>
/// Deterministic bilingual (ZH/EN) privacy sensitivity &amp; Contextual Integrity scope classifier.
/// Assigns L0/L1/L2/L3 sensitivity tiers, Contextual Integrity scope tags, EverMemOS MemScene keys,
/// and Hindsight memory network types ("semantic", "episodic", "procedural", "belief").
/// </summary>
public static class PrivacySensitivityClassifier
{
    private static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex L3SecretRegex = new(
        @"(?i)(?:密码|口令|银行卡号|信用卡号|身份证号|护照号|社保号|助记词|私钥|秘钥|验证码|支付密码|pin\s*code|password|passcode|api[\s_-]?key|access[\s_-]?token|secret[\s_-]?key|credit[\s_-]?card|debit[\s_-]?card|ssn|social\s+security|passport\s*(?:no|number)|seed\s+phrase|private\s+key|sk-(?:ant-|proj-)?[a-zA-Z0-9_\-]{12,}|AIza[0-9A-Za-z\-_]{20,}|(?:AKIA|ASIA)[0-9A-Z]{16}|github_pat_[A-Za-z0-9_]{22,}|ghp_[A-Za-z0-9]{20,})",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    private static readonly Regex CandidateCardNumberRegex = new(
        @"(?<!\d)\d{4}[-\s]?\d{4}[-\s]?\d{4}[-\s]?\d{4}(?!\d)",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    private static readonly Regex CandidateCnIdRegex = new(
        @"(?<!\d)\d{17}[\dXx](?!\d)",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    private static readonly int[] CnIdWeights = { 7, 9, 10, 5, 8, 4, 2, 1, 6, 3, 7, 9, 10, 5, 8, 4, 2 };
    private const string CnIdCheckChars = "10X98765432";

    private static readonly Regex L2HealthRegex = new(
        @"(?i)(?:过敏|哮喘|糖尿病|高血压|低血压|高血糖|血压|血糖|心脏病|胃病|偏头痛|病史|病例|体检|诊断|住院|手术|吃药|服药|处方|抑郁症|抑郁|焦虑症|焦虑|双相|失眠|心理咨询|看医生|医生|医院|诊所|怀孕|生理期|痛经|\b(?:allergic|allergy|asthma|diabetes|hypertension|medication|prescription|diagnosis|surgery|hospital|clinic|doctor|therapy|therapist|anxiety|depression|insomnia|migraine|medical(?:[ \t]{1,3}condition)?|chronic[ \t]{1,3}pain)\b)",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    // Non-L2 health scope terms (matching Python save_memory._HEALTH_SCOPE_RE and Rust privacy.rs)
    private static readonly Regex HealthScopeSupplementalRegex = new(
        @"(?i)(?:医嘱|用药|医疗|健康|病|药|花生|青霉素|\bhealth\b|\bpeanut\b|\bpenicillin\b)",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    // Finance paragraph continuation cues for multi-line outbound skill scrubbing (P0-02)
    private static readonly Regex FinanceContinuationCueRegex = new(
        @"(?i)(?:工资|薪资|薪水|薪酬|月薪|年薪|日薪|时薪|收入|预算|奖金|补贴|年终奖|分红|结余|存款|积蓄|负债|欠款|房贷|车贷|房租|贷款|透支|余额|报销|学费|银行卡|信用卡|\b(?:salar(?:y|ies)|pay|incomes?|budgets?|bonus(?:es)?|wages?|earnings?|compensation|savings?|debts?|mortgages?|loans?|net[ \t]{1,3}worth)\b)",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    /// <summary>
    /// O(N) non-regex horizontal whitespace normalizer: replaces tabs/NBSP/fullwidth spaces with ASCII space
    /// and collapses consecutive horizontal spaces to a single space while strictly preserving newlines.
    /// </summary>
    public static string CollapseHorizontalWhitespace(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";

        var sb = new System.Text.StringBuilder(text.Length);
        var prevSpace = false;
        foreach (var ch in text)
        {
            if (ch == '\r' || ch == '\n')
            {
                sb.Append(ch);
                prevSpace = false;
                continue;
            }
            if (ch == ' ' || ch == '\t' || ch == '\u00A0' || ch == '\u3000')
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }
            sb.Append(ch);
            prevSpace = false;
        }
        return sb.ToString();
    }

    internal static bool HasFinanceContinuationCue(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var norm = CollapseHorizontalWhitespace(text);
        return L2FinanceRegex.IsMatch(norm) || FinanceContinuationCueRegex.IsMatch(norm);
    }

    private static readonly Regex L2FinanceRegex = new(
        @"(?i)(?:工资|月薪|年薪|日薪|时薪|薪资|薪水|薪酬|收入|奖金|补贴|年终奖|分红|结余|存款|积蓄|负债|欠款|房贷|车贷|信用卡账单|月预算|"
        + @"预算(?:[ \t]{0,3}(?:大约是|大概是|约为|大约|大概|左右|是|为|约|有|达|到|至|[:：=~≈～\-–—])){0,3}[ \t]{0,3}(?:(?:\r?\n|\r)[ \t]{0,3})?(?:(?<![A-Za-z])(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)|¥|￥|\$|€|£)?[ \t]{0,3}(?:\d|\[REDACTED_(?:PHONE|SSN)\])|"
        + @"资产|股票持仓|理财|报税|税前|税后|银行账户|"
        + @"\b(?:salar(?:y|ies)|incomes?|wages?|earnings?|compensation|bonus(?:es)?|net[ \t]{1,3}worth|savings?|debts?|mortgages?|loans?|monthly[ \t]{1,3}budgets?)\b|"
        + @"\b(?:budgets?|pay)\b(?:[ \t]{0,3}(?:\b(?:is|are|was|were|of|around|about|approx|approximately|roughly|nearly|at|to)\b\.?|[:：=~≈～\-–—])){0,3}[ \t]{0,3}(?:(?:\r?\n|\r)[ \t]{0,3})?(?:(?<![A-Za-z])(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)|¥|￥|\$|€|£)?[ \t]{0,3}(?:\d|\[REDACTED_(?:PHONE|SSN)\])|"
        + @"(?:(?<![A-Za-z])(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)|¥|￥|\$|€|£)[ \t]{0,3}(?:\d(?:[,，]?\d){0,15}|\[REDACTED_(?:PHONE|SSN)\])|"
        + @"(?<![\d,，])\d(?:[,，]?\d){0,15}(?:[.．]\d{1,4})?[ \t]{0,3}(?:万元|万块|千元|元|块钱|美元|欧元|英镑|日元|港币|人民币|\$|¥|￥|€|£|(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)(?![A-Za-z])))",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    private static readonly Regex L2AddressContactRegex = new(
        @"(?i)(?:家庭住址|住址|地址是|住在|现居|搬家到|小区|街道|门牌号|手机号|电话号码|联系电话|微信号|身份证|home\s+address|my\s+address|live\s+at\s+\d|live\s+in\s+[\w\s]{1,40}(?:street|ave|road|district)|phone\s+number|\b1[3-9]\d{9}\b|\b[\w.+-]{1,64}@[\w-]{1,63}(?:\.[\w-]{1,63}){0,5}\.[A-Za-z]{2,16}\b)",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    private static readonly Regex L2RelationshipIdentityRegex = new(
        @"(?i)(?:我叫[\u4e00-\u9fffA-Za-z]{2,8}|我姓[\u4e00-\u9fff]|真名(?:叫|是)|本名(?:叫|是)|妻子|丈夫|老婆|老公|伴侣|女朋友|男朋友|前任|父亲|母亲|爸爸|妈妈|女儿|儿子|家人|离婚|吵架|分手|抑郁|难过|压力很大|my\s+(?:real\s+)?name\s+is|my\s+(?:wife|husband|partner|girlfriend|boyfriend|daughter|son|mom|dad|mother|father)|family\s+issue|breakup|divorce)",
        RegexOptions.Compiled,
        RegexMatchTimeout);

    private static readonly Regex L1PreferenceRegex = new(
        @"(?i)(?:喜欢|不喜欢|讨厌|偏好|习惯|爱吃|不吃|忌口|吃素|清淡|不辣|微辣|重辣|戒糖|无糖|少糖|咖啡|美式|拿铁|奶茶|茶|作息|早起|早睡|熬夜|夜猫子|运动|健身|跑步|游戏|动漫|电影|音乐|看书|猫咪|狗狗|宠物|旅行|旅游|\bprefer\b|\bpreference\b|\bfavorite\b|\bfavourite\b|\blove\s+(?:eating|drinking|playing|listening|watching)\b|\bhate\b|\bdislike\b|\bdon't\s+eat\b|\bvegetarian\b|\bvegan\b|\bspicy\b|\bcoffee\b|\btea\b|\bnight\s+owl\b|\bearly\s+bird\b|\bhobby\b|\bhobbies\b|\bmusic\b|\banime\b|\bgaming\b|\bworkout\b|\bsleep\s+around\b)",
        RegexOptions.Compiled);

    private static readonly Regex WorkScopeRegex = new(
        @"(?i)(?:工作|项目|代码|编程|开发|架构|会议|周报|飞书|同事|老板|客户|需求|上线|发布|测试|调试|仓库|分支|\bcommit\b|\bpr\b|ci/cd|c#|\bdotnet\b|\bwpf\b|\bpython\b|\brust\b|\btypescript\b|\breact\b|\bsql\b|\bwork\b|\bproject\b|\bcoding\b|\bmeeting\b|\bdeadline\b|\bsprint\b|\bdeploy\b|\boffice\b|\bcolleague\b|\bfeishu\b|\blark\b)",
        RegexOptions.Compiled);

    private static readonly Regex DiningScopeRegex = new(
        @"(?i)(?:吃|菜|餐|饭|点菜|聚餐|外卖|火锅|烧烤|日料|奶茶|咖啡|甜品|辣|忌口|过敏|素食|饮食|早餐|午餐|晚餐|夜宵|\bfood\b|\beat\b|\bdinner\b|\blunch\b|\bbreakfast\b|\brestaurant\b|\bmeal\b|\bdiet\b|\bspicy\b|\bcoffee\b|\btea\b|\bdrink\b|\ballergy\b|\ballergic\b|\bpeanut\b|\bseafood\b|\bmenu\b)",
        RegexOptions.Compiled);

    private static readonly Regex ScheduleScopeRegex = new(
        @"(?i)(?:日程|安排|计划|规划|提醒|闹钟|作息|早起|早睡|熬夜|时间表|待办|会议|明天|今天|下周|周末|schedule|plan|planner|routine|morning|evening|sleep|wake|calendar|reminder|todo|agenda|daily)",
        RegexOptions.Compiled);

    private static readonly Regex HobbyScopeRegex = new(
        @"(?i)(?:游戏|音乐|歌曲|电影|动漫|番剧|小说|阅读|摄影|宠物|猫|狗|二次元|鸣潮|爱弥斯|game|gaming|music|movie|anime|book|hobby|pet|cat|dog)",
        RegexOptions.Compiled);

    private static readonly Regex TravelScopeRegex = new(
        @"(?i)(?:旅行|旅游|出差|机票|酒店|航班|火车|高铁|景点|行程|签证|出行|出门|打车|地铁|通勤|机场|去哪|travel|trip|flight|hotel|vacation|tour|commute|airport|train|itinerary)",
        RegexOptions.Compiled);

    private static readonly Regex ShoppingScopeRegex = new(
        @"(?i)(?:购物|买东西|网购|下单|快递|包裹|商品|礼物|折扣|优惠券|性价比|淘宝|京东|亚马逊|买什么|花钱|便宜|贵|shopping|shop|buy|purchase|gift|delivery|package|discount)",
        RegexOptions.Compiled);

    private static readonly Regex FitnessScopeRegex = new(
        @"(?i)(?:健身|运动|跑步|游泳|瑜伽|锻炼|力量训练|有氧|减脂|增肌|马拉松|步数|体脂|workout|gym|fitness|exercise|running|jogging|yoga|cardio|marathon)",
        RegexOptions.Compiled);

    /// <summary>
    /// Standard Luhn (mod 10) checksum validator for 16-digit payment card numbers.
    /// Rejects trivial all-same-digit sequences and non-card order/tracking numbers.
    /// </summary>
    public static bool IsValidLuhn(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        Span<int> digits = stackalloc int[19];
        var len = 0;
        foreach (var ch in raw)
        {
            if (ch is '-' or ' ')
                continue;
            if (ch < '0' || ch > '9')
                return false;
            if (len >= digits.Length)
                return false;
            digits[len++] = ch - '0';
        }

        if (len != 16)
            return false;

        var allSame = true;
        for (var i = 1; i < len; i++)
        {
            if (digits[i] != digits[0])
            {
                allSame = false;
                break;
            }
        }
        if (allSame)
            return false;

        var sum = 0;
        for (var i = len - 1; i >= 0; i--)
        {
            var d = digits[i];
            if (((len - 1 - i) & 1) == 1)
            {
                d *= 2;
                if (d > 9)
                    d -= 9;
            }
            sum += d;
        }
        return sum % 10 == 0;
    }

    /// <summary>
    /// ISO 7064:1983 MOD 11-2 checksum validator for 18-character Chinese Resident Identity numbers.
    /// Rejects benign 18-digit order/tracking IDs that fail the weighted mod-11 check digit.
    /// </summary>
    public static bool IsValidChineseResidentId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        var s = raw.Trim();
        if (s.Length != 18)
            return false;

        var sum = 0;
        var allZero = true;
        for (var i = 0; i < 17; i++)
        {
            var ch = s[i];
            if (ch < '0' || ch > '9')
                return false;
            var d = ch - '0';
            if (d != 0)
                allZero = false;
            sum += d * CnIdWeights[i];
        }
        if (allZero)
            return false;

        var expected = CnIdCheckChars[sum % 11];
        var actual = char.ToUpperInvariant(s[17]);
        return actual == expected;
    }

    public static bool ContainsValidatedL3Identifier(string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        foreach (Match m in CandidateCnIdRegex.Matches(text))
        {
            if (IsValidChineseResidentId(m.Value))
                return true;
        }

        foreach (Match m in CandidateCardNumberRegex.Matches(text))
        {
            if (IsValidLuhn(m.Value))
                return true;
        }

        return false;
    }

    internal static bool HasUnifiedFinanceSignal(string normalized)
    {
        if (string.IsNullOrEmpty(normalized))
            return false;
        if (L2FinanceRegex.IsMatch(normalized))
            return true;

        var unifiedLines = normalized.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var paragraph = new System.Text.StringBuilder();
        foreach (var line in unifiedLines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                if (paragraph.Length > 0)
                {
                    var p = paragraph.ToString();
                    if (ReversiblePseudonymizer.HasFinanceKeywordContext(p)
                        && ReversiblePseudonymizer.HasFinanceAmount(p))
                        return true;
                    paragraph.Clear();
                }
                continue;
            }
            if (paragraph.Length > 0)
                paragraph.Append('\n');
            paragraph.Append(line);
        }
        if (paragraph.Length > 0)
        {
            var p = paragraph.ToString();
            if (ReversiblePseudonymizer.HasFinanceKeywordContext(p)
                && ReversiblePseudonymizer.HasFinanceAmount(p))
                return true;
        }
        return false;
    }

    public static PrivacyClassificationResult Classify(
        string content,
        string? category = null,
        string? explicitTier = null)
    {
        var text = CollapseHorizontalWhitespace((content ?? "").Trim());
        var cat = (category ?? "").Trim().ToLowerInvariant();
        var scopes = InferScopes(text, cat);

        MemorySensitivityTier autoTier;
        if (L3SecretRegex.IsMatch(text)
            || ContainsValidatedL3Identifier(text)
            || cat is "secret" or "credential" or "vault")
        {
            autoTier = MemorySensitivityTier.L3_VaultSecret;
        }
        else if (L2HealthRegex.IsMatch(text)
                 || HasUnifiedFinanceSignal(text)
                 || L2AddressContactRegex.IsMatch(text)
                 || L2RelationshipIdentityRegex.IsMatch(text)
                 || cat is "health" or "finance" or "private" or "medical")
        {
            autoTier = MemorySensitivityTier.L2_SensitivePrivate;
        }
        else if (L1PreferenceRegex.IsMatch(text)
                 || cat is "preference" or "profile" or "lifestyle" or "hobby")
        {
            // Keep purely technical/work preferences at L0 so Work PC Mode can still benefit from coding preferences
            var isPureWorkTech = WorkScopeRegex.IsMatch(text)
                                 && !DiningScopeRegex.IsMatch(text)
                                 && !HobbyScopeRegex.IsMatch(text)
                                 && !TravelScopeRegex.IsMatch(text)
                                 && !ShoppingScopeRegex.IsMatch(text)
                                 && !FitnessScopeRegex.IsMatch(text)
                                 && !L2HealthRegex.IsMatch(text)
                                 && !L2RelationshipIdentityRegex.IsMatch(text);
            autoTier = isPureWorkTech
                ? MemorySensitivityTier.L0_General
                : MemorySensitivityTier.L1_PersonalPreference;
        }
        else
        {
            autoTier = MemorySensitivityTier.L0_General;
        }

        // Enforce monotonic sensitivity floor: explicitTier can raise sensitivity, never silently downgrade L2/L3 to L0/L1.
        MemorySensitivityTier tier = autoTier;
        if (!string.IsNullOrWhiteSpace(explicitTier)
            && !string.Equals(explicitTier, "auto", StringComparison.OrdinalIgnoreCase))
        {
            var requested = MemorySensitivityHelper.Parse(explicitTier);
            tier = (MemorySensitivityTier)Math.Max((int)autoTier, (int)requested);
        }

        var sceneKey = DetermineSceneKey(tier, scopes, cat);
        var memType = DetermineMemoryType(cat, text);
        var defaultImp = tier switch
        {
            MemorySensitivityTier.L3_VaultSecret => 0.95,
            MemorySensitivityTier.L2_SensitivePrivate => L2HealthRegex.IsMatch(text) ? 0.95 : 0.85,
            MemorySensitivityTier.L1_PersonalPreference => 0.78,
            _ => cat is "profile" or "procedure" ? 0.80 : 0.65
        };

        return new PrivacyClassificationResult(tier, scopes, sceneKey, memType, defaultImp);
    }

    /// <summary>
    /// V8.1.1 Round 11 ROOT FIX: Classifies BOTH the raw input (BEFORE ContextCaptureService.RedactSensitiveText
    /// replaces 10-digit currency amounts with [REDACTED_PHONE]) AND the redacted output, taking
    /// max(rawTier, safeTier) and union(rawScopes, safeScopes) so finance/health/PII classification
    /// and scope inference can never be downgraded by pre-classification phone redaction.
    /// </summary>
    public static PrivacyClassificationResult ClassifyRawAndRedacted(
        string rawContent,
        string redactedContent,
        string? category = null,
        string? explicitTier = null)
    {
        var rawCls = Classify(rawContent, category, explicitTier);
        var safeCls = Classify(redactedContent, category, explicitTier);
        var mergedTier = (MemorySensitivityTier)Math.Max((int)rawCls.Tier, (int)safeCls.Tier);

        var mergedScopes = UnionCanonicalScopes(rawCls.Scopes, safeCls.Scopes);

        var cat = (category ?? "").Trim().ToLowerInvariant();
        var sceneKey = DetermineSceneKey(mergedTier, mergedScopes, cat);
        var memType = !string.Equals(rawCls.SuggestedMemoryType, "semantic", StringComparison.OrdinalIgnoreCase)
            ? rawCls.SuggestedMemoryType
            : safeCls.SuggestedMemoryType;
        var defaultImp = Math.Max(rawCls.DefaultImportance, safeCls.DefaultImportance);
        return new PrivacyClassificationResult(mergedTier, mergedScopes, sceneKey, memType, defaultImp);
    }

    private static readonly HashSet<string> CanonicalScopeAllowlist = new(StringComparer.OrdinalIgnoreCase)
    {
        "work", "dining", "health", "finance", "relationship", "schedule",
        "hobby", "location", "travel", "shopping", "fitness", "identity",
        "personal", "general"
    };

    private static readonly HashSet<string> CanonicalCategoryAllowlist = new(StringComparer.OrdinalIgnoreCase)
    {
        "fact", "preference", "episode", "profile", "constraint",
        "goal", "skill", "event", "general"
    };

    /// <summary>
    /// V8.1.1 Round 3: Restricts persisted proposal/memory category to the fixed canonical allowlist
    /// so free-text categories from LLM extractors or Sidecar proposals can NEVER leak PII into
    /// plaintext `pending_memory_proposals.category` or `memory_items.category` columns.
    /// </summary>
    public static string NormalizeCanonicalCategory(string? rawCategory)
    {
        var normalized = (rawCategory ?? "").Trim().ToLowerInvariant();
        var mapped = normalized switch
        {
            "facts" => "fact",
            "preferences" => "preference",
            "episodes" => "episode",
            "profiles" => "profile",
            "constraints" => "constraint",
            "goals" => "goal",
            "skills" => "skill",
            "events" => "event",
            _ => normalized
        };
        return CanonicalCategoryAllowlist.Contains(mapped) ? mapped : "fact";
    }

    /// <summary>
    /// V8.1.1 B6: Restricts scope tags to the canonical domain allowlist so free-text tags
    /// (e.g. from Sidecar proposals) can NEVER leak PII into plaintext `scope_tags` or `search_summary`.
    /// </summary>
    public static List<string> FilterCanonicalScopes(IEnumerable<string>? rawScopes)
    {
        var result = new List<string>();
        if (rawScopes == null)
            return result;

        foreach (var raw in rawScopes)
        {
            var normalized = (raw ?? "").Trim().ToLowerInvariant();
            if (CanonicalScopeAllowlist.Contains(normalized) && !result.Contains(normalized, StringComparer.Ordinal))
                result.Add(normalized);
        }
        return result;
    }

    /// <summary>
    /// V8.1.1 Round 12: Unions two canonical scope lists, dropping "general" whenever any specific
    /// canonical scope is present (so caller ["general"] can never erase inferred ["finance"]/["health"]).
    /// </summary>
    public static List<string> UnionCanonicalScopes(
        IEnumerable<string>? first,
        IEnumerable<string>? second)
    {
        var merged = new List<string>();
        foreach (var s in FilterCanonicalScopes(first))
        {
            if (!merged.Contains(s, StringComparer.OrdinalIgnoreCase))
                merged.Add(s);
        }
        foreach (var s in FilterCanonicalScopes(second))
        {
            if (!merged.Contains(s, StringComparer.OrdinalIgnoreCase))
                merged.Add(s);
        }
        if (merged.Count > 1)
            merged.RemoveAll(s => string.Equals(s, "general", StringComparison.OrdinalIgnoreCase));
        if (merged.Count == 0)
            merged.Add("general");
        return merged;
    }

    public static List<string> InferScopes(string text, string? category = null)
    {
        var normalized = CollapseHorizontalWhitespace(text ?? "");
        var scopes = new List<string>();
        void Add(string s)
        {
            if (!scopes.Contains(s, StringComparer.OrdinalIgnoreCase))
                scopes.Add(s);
        }

        var cat = (category ?? "").Trim().ToLowerInvariant();
        if (WorkScopeRegex.IsMatch(normalized) || cat is "work" or "project")
            Add("work");
        if (DiningScopeRegex.IsMatch(normalized) || cat is "dining" or "food")
            Add("dining");
        if (L2HealthRegex.IsMatch(normalized) || HealthScopeSupplementalRegex.IsMatch(normalized) || cat is "health" or "medical")
            Add("health");
        if (HasUnifiedFinanceSignal(normalized) || cat is "finance")
            Add("finance");
        if (L2RelationshipIdentityRegex.IsMatch(normalized) || cat is "relationship")
            Add("relationship");
        if (ScheduleScopeRegex.IsMatch(normalized) || cat is "schedule" or "routine" or "event")
            Add("schedule");
        if (HobbyScopeRegex.IsMatch(normalized) || cat is "hobby")
            Add("hobby");
        if (L2AddressContactRegex.IsMatch(normalized) || cat is "location")
            Add("location");
        if (TravelScopeRegex.IsMatch(normalized) || cat is "travel")
            Add("travel");
        if (ShoppingScopeRegex.IsMatch(normalized) || cat is "shopping")
            Add("shopping");
        if (FitnessScopeRegex.IsMatch(normalized) || cat is "fitness")
            Add("fitness");

        if (scopes.Count == 0)
            Add("general");

        return scopes;
    }

    /// <summary>
    /// SimpleMem Intent-Aware 12-Domain Query Scope Planner with safety coupling
    /// (e.g. dining/fitness queries couple health constraints; travel couples location/schedule/health;
    /// shopping couples finance/hobby). Downstream ContextualIntegrityGate still enforces Work Mode &amp; Option B!
    /// </summary>
    public static List<string> InferQueryScopes(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new List<string> { "general" };

        var scopes = InferScopes(query);

        // Cross-scope safety coupling: dining & fitness queries MUST include health constraints (allergies/medical limits)
        if ((scopes.Contains("dining") || scopes.Contains("fitness")) && !scopes.Contains("health"))
            scopes.Add("health");

        // Travel/commute queries couple location, schedule, and health context
        if (scopes.Contains("travel"))
        {
            if (!scopes.Contains("location"))
                scopes.Add("location");
            if (!scopes.Contains("schedule"))
                scopes.Add("schedule");
            if (!scopes.Contains("health"))
                scopes.Add("health");
        }

        // Shopping / gift / recommendation queries couple budget/finance & hobby
        if (scopes.Contains("shopping") || Regex.IsMatch(query, @"(?i)(?:推荐|recommend|suggest)"))
        {
            if (!scopes.Contains("finance"))
                scopes.Add("finance");
            if (!scopes.Contains("hobby"))
                scopes.Add("hobby");
        }

        if (!scopes.Contains("general"))
            scopes.Add("general");

        return scopes;
    }

    public static List<string> ParseScopeTags(string? scopeTagsJson)
    {
        if (string.IsNullOrWhiteSpace(scopeTagsJson))
            return new List<string> { "general" };

        try
        {
            var parsed = JsonSerializer.Deserialize<List<string>>(scopeTagsJson);
            // V8.1.1 Round 5 P0-09: Filter parsed scope tags strictly through the canonical domain allowlist
            // so unsanitized free-text peer scopes can NEVER leak into search_summary or plaintext memory_fts!
            var filtered = FilterCanonicalScopes(parsed);
            if (filtered.Count > 0)
                return filtered;
        }
        catch
        {
            // Fallback to general
        }

        return new List<string> { "general" };
    }

    public static string SerializeScopeTags(IEnumerable<string> scopes)
    {
        var clean = FilterCanonicalScopes(scopes);
        if (clean.Count == 0)
            clean.Add("general");
        return JsonSerializer.Serialize(clean);
    }

    private static string DetermineSceneKey(MemorySensitivityTier tier, List<string> scopes, string cat)
    {
        if (tier == MemorySensitivityTier.L3_VaultSecret)
            return "vault_secret";
        if (scopes.Contains("health"))
            return "health_and_diet";
        if (scopes.Contains("dining"))
            return "dining_preferences";
        if (scopes.Contains("finance"))
            return "personal_finance";
        if (scopes.Contains("work"))
            return "work_and_engineering";
        if (scopes.Contains("schedule"))
            return "daily_rhythm";
        if (scopes.Contains("relationship"))
            return "family_and_relationships";
        if (scopes.Contains("location"))
            return "home_and_location";
        if (scopes.Contains("travel"))
            return "travel_and_commute";
        if (scopes.Contains("shopping"))
            return "shopping_and_wishlist";
        if (scopes.Contains("fitness"))
            return "fitness_and_wellness";
        if (scopes.Contains("hobby"))
            return "hobbies_and_interests";
        if (cat == "profile")
            return "user_profile";
        return "general_knowledge";
    }

    private static string DetermineMemoryType(string cat, string text)
    {
        if (cat is "procedure" or "routine")
            return "procedural";
        if (cat is "episode" or "event")
            return "episodic";
        if (cat is "preference" or "belief" || L1PreferenceRegex.IsMatch(text))
            return "belief";
        if (Regex.IsMatch(text, @"(?i)(?:每次|总是|习惯先|步骤|流程|whenever|workflow|always\s+first)"))
            return "procedural";
        return "semantic";
    }
}
