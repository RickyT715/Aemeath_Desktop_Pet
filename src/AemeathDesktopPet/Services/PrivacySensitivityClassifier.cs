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
    private static readonly Regex L3SecretRegex = new(
        @"(?i)(?:密码|口令|银行卡号|信用卡号|身份证号|护照号|社保号|助记词|私钥|秘钥|验证码|支付密码|pin\s*code|password|passcode|api[\s_-]?key|access[\s_-]?token|secret[\s_-]?key|credit[\s_-]?card|debit[\s_-]?card|ssn|social\s+security|passport\s*(?:no|number)|seed\s+phrase|private\s+key|\b\d{17}[\dXx]\b|\b\d{4}[-\s]?\d{4}[-\s]?\d{4}[-\s]?\d{4}\b)",
        RegexOptions.Compiled);

    private static readonly Regex L2HealthRegex = new(
        @"(?i)(?:过敏|哮喘|糖尿病|高血压|心脏病|胃病|抑郁|焦虑|失眠|体检|病例|诊断|住院|手术|吃药|服药|处方|抑郁症|双相|心理咨询|看医生|医院|诊所|怀孕|生理期|痛经|allergic|allergy|asthma|diabetes|hypertension|medication|prescription|diagnosis|surgery|hospital|therapy|therapist|anxiety|depression|insomnia|medical\s+condition|chronic\s+pain)",
        RegexOptions.Compiled);

    private static readonly Regex L2FinanceRegex = new(
        @"(?i)(?:工资|月薪|年薪|薪资|收入|存款|积蓄|负债|欠款|房贷|车贷|信用卡账单|月预算|预算\s*(?:是|为|约)?\s*\d|资产|股票持仓|理财|报税|税前|税后|salary|income|net\s+worth|savings|debt|mortgage|loan|monthly\s+budget|budget\s+is\s+\$?\d|(?:RMB|USD|CNY|¥|￥|\$)\s*\d[\d,]*|\d+(?:\.\d+)?\s*(?:万元|万块|千元|美元))",
        RegexOptions.Compiled);

    private static readonly Regex L2AddressContactRegex = new(
        @"(?i)(?:家庭住址|住址|地址是|住在|现居|搬家到|小区|街道|门牌号|手机号|电话号码|联系电话|微信号|身份证|home\s+address|my\s+address|live\s+at\s+\d|live\s+in\s+[\w\s]+(?:street|ave|road|district)|phone\s+number|\b1[3-9]\d{9}\b|\b[\w.+-]+@[\w-]+\.[\w.-]+\b)",
        RegexOptions.Compiled);

    private static readonly Regex L2RelationshipIdentityRegex = new(
        @"(?i)(?:我叫[\u4e00-\u9fffA-Za-z]{2,8}|我姓[\u4e00-\u9fff]|真名(?:叫|是)|本名(?:叫|是)|妻子|丈夫|老婆|老公|伴侣|女朋友|男朋友|前任|父亲|母亲|爸爸|妈妈|女儿|儿子|家人|离婚|吵架|分手|抑郁|难过|压力很大|my\s+(?:real\s+)?name\s+is|my\s+(?:wife|husband|partner|girlfriend|boyfriend|daughter|son|mom|dad|mother|father)|family\s+issue|breakup|divorce)",
        RegexOptions.Compiled);

    private static readonly Regex L1PreferenceRegex = new(
        @"(?i)(?:喜欢|不喜欢|讨厌|偏好|习惯|爱吃|不吃|忌口|吃素|清淡|不辣|微辣|重辣|戒糖|无糖|少糖|咖啡|美式|拿铁|奶茶|茶|作息|早起|早睡|熬夜|夜猫子|运动|健身|跑步|游戏|动漫|电影|音乐|看书|猫咪|狗狗|宠物|旅行|旅游|prefer|preference|favorite|favourite|love\s+(?:eating|drinking|playing|listening|watching)|hate\s+|dislike\s+|don't\s+eat|vegetarian|vegan|spicy|coffee|tea|night\s+owl|early\s+bird|hobby|hobbies|music|anime|gaming|workout|sleep\s+around)",
        RegexOptions.Compiled);

    private static readonly Regex WorkScopeRegex = new(
        @"(?i)(?:工作|项目|代码|编程|开发|架构|会议|周报|飞书|同事|老板|客户|需求|上线|发布|测试|调试|仓库|分支|commit|pr|ci/cd|c#|dotnet|wpf|python|typescript|react|sql|work|project|coding|meeting|deadline|sprint|deploy|office|colleague|feishu|lark)",
        RegexOptions.Compiled);

    private static readonly Regex DiningScopeRegex = new(
        @"(?i)(?:吃|菜|餐|饭|点菜|聚餐|外卖|火锅|烧烤|日料|奶茶|咖啡|甜品|辣|忌口|过敏|素食|饮食|早餐|午餐|晚餐|夜宵|food|eat|dinner|lunch|breakfast|restaurant|meal|diet|spicy|coffee|tea|drink|allergy|allergic|peanut|seafood|menu)",
        RegexOptions.Compiled);

    private static readonly Regex ScheduleScopeRegex = new(
        @"(?i)(?:日程|安排|计划|规划|提醒|闹钟|作息|早起|早睡|熬夜|时间表|待办|会议|明天|今天|下周|周末|schedule|plan|planner|routine|morning|evening|sleep|wake|calendar|reminder|todo|agenda|daily)",
        RegexOptions.Compiled);

    private static readonly Regex HobbyScopeRegex = new(
        @"(?i)(?:游戏|音乐|歌曲|电影|动漫|番剧|小说|阅读|摄影|旅行|旅游|健身|跑步|宠物|猫|狗|二次元|鸣潮|爱弥斯|game|gaming|music|movie|anime|book|travel|gym|run|hobby|pet|cat|dog)",
        RegexOptions.Compiled);

    public static PrivacyClassificationResult Classify(
        string content,
        string? category = null,
        string? explicitTier = null)
    {
        var text = (content ?? "").Trim();
        var cat = (category ?? "").Trim().ToLowerInvariant();
        var scopes = InferScopes(text, cat);

        MemorySensitivityTier tier;
        if (!string.IsNullOrWhiteSpace(explicitTier)
            && !string.Equals(explicitTier, "auto", StringComparison.OrdinalIgnoreCase))
        {
            tier = MemorySensitivityHelper.Parse(explicitTier);
        }
        else if (L3SecretRegex.IsMatch(text) || cat is "secret" or "credential" or "vault")
        {
            tier = MemorySensitivityTier.L3_VaultSecret;
        }
        else if (L2HealthRegex.IsMatch(text)
                 || L2FinanceRegex.IsMatch(text)
                 || L2AddressContactRegex.IsMatch(text)
                 || L2RelationshipIdentityRegex.IsMatch(text)
                 || cat is "health" or "finance" or "private" or "medical")
        {
            tier = MemorySensitivityTier.L2_SensitivePrivate;
        }
        else if (L1PreferenceRegex.IsMatch(text)
                 || cat is "preference" or "profile" or "lifestyle" or "hobby")
        {
            // Keep purely technical/work preferences at L0 so Work PC Mode can still benefit from coding preferences
            var isPureWorkTech = WorkScopeRegex.IsMatch(text)
                                 && !DiningScopeRegex.IsMatch(text)
                                 && !HobbyScopeRegex.IsMatch(text)
                                 && !L2HealthRegex.IsMatch(text)
                                 && !L2RelationshipIdentityRegex.IsMatch(text);
            tier = isPureWorkTech
                ? MemorySensitivityTier.L0_General
                : MemorySensitivityTier.L1_PersonalPreference;
        }
        else
        {
            tier = MemorySensitivityTier.L0_General;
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

    public static List<string> InferScopes(string text, string? category = null)
    {
        var scopes = new List<string>();
        void Add(string s)
        {
            if (!scopes.Contains(s, StringComparer.OrdinalIgnoreCase))
                scopes.Add(s);
        }

        var cat = (category ?? "").Trim().ToLowerInvariant();
        if (WorkScopeRegex.IsMatch(text) || cat is "work" or "project")
            Add("work");
        if (DiningScopeRegex.IsMatch(text) || cat is "dining" or "food")
            Add("dining");
        if (L2HealthRegex.IsMatch(text) || cat is "health" or "medical")
            Add("health");
        if (L2FinanceRegex.IsMatch(text) || cat is "finance")
            Add("finance");
        if (L2RelationshipIdentityRegex.IsMatch(text) || cat is "relationship")
            Add("relationship");
        if (ScheduleScopeRegex.IsMatch(text) || cat is "schedule" or "routine" or "event")
            Add("schedule");
        if (HobbyScopeRegex.IsMatch(text) || cat is "hobby")
            Add("hobby");
        if (L2AddressContactRegex.IsMatch(text))
            Add("location");

        if (scopes.Count == 0)
            Add("general");

        return scopes;
    }

    /// <summary>
    /// SimpleMem Intent-Aware Query Scope Planner: infers which Contextual Integrity scopes
    /// are relevant to the user's current query (e.g. dining queries also pull health/allergy constraints).
    /// </summary>
    public static List<string> InferQueryScopes(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new List<string> { "general" };

        var scopes = InferScopes(query);

        // Cross-scope safety coupling: dining/food queries MUST include health constraints (allergies/dietary limits)
        if (scopes.Contains("dining") && !scopes.Contains("health"))
            scopes.Add("health");

        // Travel/commute queries may need location or schedule context
        if (Regex.IsMatch(query, @"(?i)(?:出门|通勤|打车|地铁|天气|旅游|旅行|去哪|地址|commute|weather|travel|trip)"))
        {
            if (!scopes.Contains("location"))
                scopes.Add("location");
            if (!scopes.Contains("schedule"))
                scopes.Add("schedule");
        }

        // Shopping / gift / restaurant planning may benefit from budget/finance & hobby
        if (Regex.IsMatch(query, @"(?i)(?:买什么|推荐|礼物|花钱|便宜|贵|性价比|buy|gift|recommend|shop)"))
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
            if (parsed is { Count: > 0 })
                return parsed.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim().ToLowerInvariant()).Distinct().ToList();
        }
        catch
        {
            // Fallback to general
        }

        return new List<string> { "general" };
    }

    public static string SerializeScopeTags(IEnumerable<string> scopes)
    {
        var clean = scopes
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToLowerInvariant())
            .Distinct()
            .ToList();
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
