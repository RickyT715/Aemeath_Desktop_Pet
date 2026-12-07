use crate::crypto::MemoryCryptoService;
use aemeath_core::{
    CanonicalMemoryItem, EgressDecisionKind, MemoryEgressDestination, MemorySceneRecord,
    MemorySensitivityTier,
};
use regex::Regex;
use std::collections::{HashMap, HashSet};
use std::sync::LazyLock;

#[derive(Debug, Clone)]
pub struct ClassificationResult {
    pub tier: MemorySensitivityTier,
    pub scopes: Vec<String>,
    pub scene_key: String,
    pub reason: String,
}

#[derive(Debug, Clone)]
pub struct MemoryEgressDecision {
    pub kind: EgressDecisionKind,
    pub reason: String,
}

/// Reversible per-turn pseudonym map for Option B cloud egress.
#[derive(Debug, Default, Clone)]
pub struct PseudonymMap {
    forward: HashMap<String, String>,
    reverse: HashMap<String, String>,
    counters: HashMap<String, usize>,
}

impl PseudonymMap {
    pub fn get_or_create_placeholder(&mut self, tag: &str, raw_value: &str) -> String {
        if let Some(existing) = self.forward.get(raw_value) {
            return existing.clone();
        }
        let next = self.counters.entry(tag.to_string()).or_insert(0);
        *next += 1;
        let placeholder = format!("[{tag}_{next}]");
        self.forward
            .insert(raw_value.to_string(), placeholder.clone());
        self.reverse
            .insert(placeholder.clone(), raw_value.to_string());
        placeholder
    }

    pub fn restore(&self, text: &str) -> String {
        if self.reverse.is_empty() {
            return text.to_string();
        }
        let mut out = text.to_string();
        for (placeholder, original) in &self.reverse {
            out = out.replace(placeholder, original);
        }
        out
    }

    pub fn entry_count(&self) -> usize {
        self.reverse.len()
    }
}

#[derive(Debug, Default, Clone)]
pub struct PreparedMemoryPromptBlock {
    pub prompt_text: String,
    pub included_ids: Vec<String>,
    pub pseudonym_map: PseudonymMap,
    pub pseudonymized_count: usize,
    pub blocked_count: usize,
}

/// Default V9 post-pseudonymization serialized evidence token budget (normal prompt pressure).
pub const DEFAULT_EVIDENCE_TOKEN_BUDGET: usize = 600;
/// Constrained V9 post-pseudonymization serialized evidence token budget (tight remaining context).
pub const TIGHT_EVIDENCE_TOKEN_BUDGET: usize = 384;
/// Maximum number of memory/scene references emitted per prompt evidence block.
pub const DEFAULT_MAX_EVIDENCE_REFS: usize = 6;

// =========================================================================
// PrivacySensitivityClassifier (L0 / L1 / L2 / L3 + Checksums + 12-Domain Coupling)
// =========================================================================

static L3_SECRET_REGEX: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?i)(?:-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----|\b(?:sk-[a-zA-Z0-9\-_]{16,}|ghp_[a-zA-Z0-9]{20,}|AIza[0-9A-Za-z\-_]{25,}|AKIA[0-9A-Z]{16})\b|(?:密码|口令|password|passcode|pin\s*code|身份证号?|护照号?|银行卡号?|信用卡|cvv|私钥|助记词|secret\s*key|api\s*key)\s*(?:是|为|:|=|：)?\s*[^\s]{4,})",
    )
    .unwrap()
});

static CN_ID_CANDIDATE_RE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"\b(\d{17}[\dXx])\b").unwrap());

static CARD_CANDIDATE_RE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"\b(\d{4}[-\s]?\d{4}[-\s]?\d{4}[-\s]?\d{4})\b").unwrap());

static HEALTH_L2_SCOPE_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?i)(?:过敏|哮喘|糖尿病|高血压|低血压|高血糖|血压|血糖|心脏病|胃病|偏头痛|病史|病例|体检|诊断|住院|手术|吃药|服药|处方|抑郁症|抑郁|焦虑症|焦虑|双相|失眠|心理咨询|看医生|医生|医院|诊所|怀孕|生理期|痛经|\b(?:allergic|allergy|asthma|diabetes|hypertension|medication|prescription|diagnosis|surgery|hospital|clinic|doctor|therapy|therapist|anxiety|depression|insomnia|migraine|medical(?:[ \t]{1,3}condition)?|chronic[ \t]{1,3}pain)\b)",
    )
    .unwrap()
});

// Exact 3-way parity with C# `HealthScopeSupplementalRegex` and Python `_HEALTH_SCOPE_RE`
static HEALTH_SCOPE_SUPPLEMENTAL_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?i)(?:医嘱|用药|医疗|健康|病|药|花生|青霉素|\bhealth\b|\bpeanut\b|\bpenicillin\b)",
    )
    .unwrap()
});

static L2_REGEX: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?i)(?:过敏|哮喘|糖尿病|高血压|低血压|高血糖|血压|血糖|心脏病|胃病|偏头痛|病史|病例|体检|诊断|住院|手术|吃药|服药|处方|抑郁症|抑郁|焦虑症|焦虑|双相|失眠|心理咨询|看医生|医生|医院|诊所|怀孕|生理期|痛经|\b(?:allergic|allergy|asthma|diabetes|hypertension|medication|prescription|diagnosis|surgery|hospital|clinic|doctor|therapy|therapist|anxiety|depression|insomnia|migraine|medical(?:[ \t]{1,3}condition)?|chronic[ \t]{1,3}pain)\b|月薪|年薪|日薪|时薪|月预算|每月预算|预算[ \t]*(?:(?:大约是|大概是|约为|大约|大概|左右|是|为|约|有|达|到|至|[:：=~≈～\-–—])[ \t]*){0,4}(?:(?:\r?\n|\r)[ \t]*)?(?:(?:(?:^|[^A-Za-z])(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)|¥|￥|\$|€|£)[ \t]*)?\d|工资|薪资|薪水|薪酬|收入|奖金|补贴|年终奖|分红|结余|存款|积蓄|负债|欠款|房贷|车贷|资产|股票持仓|理财|信用卡账单|报税|税前|税后|银行账户|\bsalar(?:y|ies)\b|\bbonus(?:es)?\b|\bincomes?\b|monthly\s+budgets?|\b(?:budgets?|pay)\b[ \t]*(?:(?:\b(?:is|are|was|were|of|around|about|approx|approximately|roughly|nearly|at|to)\b\.?|[:：=~≈～\-–—])[ \t]*){0,4}(?:(?:\r?\n|\r)[ \t]*)?(?:(?:(?:^|[^A-Za-z])(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)|¥|￥|\$|€|£)[ \t]*)?\d|\bnet\s*worth\b|\bsavings?\b|\bmortgages?\b|\bdebts?\b|\bwages?\b|\bearnings?\b|\bcompensation\b|\bloans?\b|(?:(?:^|[^A-Za-z])(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)|¥|￥|\$|€|£)\s*\d[\d,，]*(?:[.．]\d+)?|\d[\d,，]*(?:[.．]\d+)?\s*(?:万元|万块|千元|元|块钱|人民币|美元|欧元|港币|英镑|日元|€|£|(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)(?:$|[^A-Za-z]))|住址|家庭住址|住在|门牌号|小区|街道|address|live\s+at|手机号|电话号|微信号|我叫|真名叫|真名是|本名叫|妻子叫|老婆叫|丈夫叫|老公叫|父母|爸爸|妈妈|女儿|儿子|\bmy[ \t]+(?:real[ \t]+)?name[ \t]+is(?:[:：]|\b)|\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b|\b1[3-9]\d{9}\b)",
    )
    .unwrap()
});

static L1_REGEX: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?i)(?:喜欢吃|爱吃|不吃|忌口|偏好|喜欢喝|爱喝|咖啡|奶茶|拿铁|美式|辣|清淡|素食|爱好|喜欢玩|作息|早睡|熬夜|午休|健身|跑步|养猫|养狗|旅行|prefer|favorite|like\s+to\s+eat|dislike|coffee|spicy|vegetarian|hobby|sleep\s+at|wake\s+up|workout)",
    )
    .unwrap()
});

static EXTERNAL_MD_IMAGE_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"(?i)!\[([^\]]*)\]\(\s*(?:https?://|//)[^)\s]+(?:\s+[^)]*)?\)").unwrap()
});

static EXTERNAL_HTML_IMG_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r#"(?i)<img\b[^>]*\bsrc\s*=\s*['"]?\s*(?:https?://|//)[^>]*>"#).unwrap()
});

/// Validates a 13–19 digit payment card number using the Luhn checksum algorithm.
pub fn is_valid_luhn(raw: &str) -> bool {
    let digits: Vec<u32> = raw.chars().filter_map(|c| c.to_digit(10)).collect();
    if digits.len() < 13 || digits.len() > 19 {
        return false;
    }
    if digits.iter().all(|&d| d == digits[0]) {
        return false;
    }
    let mut sum = 0u32;
    let mut double = false;
    for &d in digits.iter().rev() {
        let mut v = d;
        if double {
            v *= 2;
            if v > 9 {
                v -= 9;
            }
        }
        sum += v;
        double = !double;
    }
    sum.is_multiple_of(10)
}

/// Validates an 18-character Chinese Resident Identity Card number using ISO 7064:1983 MOD 11-2
/// plus plausible birth-date bounds so benign 18-digit order/tracking numbers do not false-positive.
pub fn is_valid_cn_national_id(raw: &str) -> bool {
    let trimmed = raw.trim();
    let bytes = trimmed.as_bytes();
    if bytes.len() != 18 {
        return false;
    }
    if !bytes[..17].iter().all(|b| b.is_ascii_digit()) {
        return false;
    }
    let year: u32 = trimmed[6..10].parse().unwrap_or(0);
    let month: u32 = trimmed[10..12].parse().unwrap_or(0);
    let day: u32 = trimmed[12..14].parse().unwrap_or(0);
    if !(1900..=2099).contains(&year) || !(1..=12).contains(&month) || !(1..=31).contains(&day) {
        return false;
    }
    const WEIGHTS: [u32; 17] = [7, 9, 10, 5, 8, 4, 2, 1, 6, 3, 7, 9, 10, 5, 8, 4, 2];
    const CHECK_MAP: [u8; 11] = *b"10X98765432";
    let sum: u32 = bytes[..17]
        .iter()
        .zip(WEIGHTS.iter())
        .map(|(&b, &w)| ((b - b'0') as u32) * w)
        .sum();
    let expected = CHECK_MAP[(sum % 11) as usize];
    bytes[17].to_ascii_uppercase() == expected
}

/// Strips external Markdown image URLs (`![alt](https://...)`) and HTML `<img>` tags to prevent
/// silent pixel/URL exfiltration in rendered assistant replies.
pub fn strip_external_markdown_images(text: &str) -> String {
    let stripped_md = EXTERNAL_MD_IMAGE_RE.replace_all(text, |caps: &regex::Captures<'_>| {
        let alt = caps.get(1).map(|m| m.as_str().trim()).unwrap_or("");
        if alt.is_empty() {
            "[external image removed]".to_string()
        } else {
            format!("[external image removed: {alt}]")
        }
    });
    EXTERNAL_HTML_IMG_RE
        .replace_all(&stripped_md, "[external image removed]")
        .into_owned()
}

pub struct PrivacySensitivityClassifier;

impl PrivacySensitivityClassifier {
    fn has_valid_l3_checksum_pii(text: &str) -> bool {
        for caps in CN_ID_CANDIDATE_RE.captures_iter(text) {
            if is_valid_cn_national_id(&caps[1]) {
                return true;
            }
        }
        for caps in CARD_CANDIDATE_RE.captures_iter(text) {
            if is_valid_luhn(&caps[1]) {
                return true;
            }
        }
        false
    }

    pub fn classify(text: &str, category: &str) -> ClassificationResult {
        let trimmed = text.trim();
        let normalized = aemeath_core::collapse_horizontal_whitespace(trimmed);
        let lower = normalized.to_lowercase();
        let cat_lower = category.trim().to_lowercase();

        let scopes = Self::infer_item_scopes(&lower, &cat_lower);
        let scene_key = Self::infer_scene_key(&scopes, &cat_lower);

        if L3_SECRET_REGEX.is_match(trimmed)
            || L3_SECRET_REGEX.is_match(&normalized)
            || Self::has_valid_l3_checksum_pii(trimmed)
            || cat_lower == "secret"
            || cat_lower == "vault"
        {
            return ClassificationResult {
                tier: MemorySensitivityTier::L3VaultSecret,
                scopes,
                scene_key: "vault_secrets".to_string(),
                reason: "Matched L3 secret/credential/checksum-verified ID pattern".to_string(),
            };
        }

        if L2_REGEX.is_match(&normalized)
            || has_unified_finance_l2(&normalized)
            || matches!(
                cat_lower.as_str(),
                "health" | "medical" | "finance" | "private" | "identity" | "family"
            )
        {
            return ClassificationResult {
                tier: MemorySensitivityTier::L2SensitivePrivate,
                scopes,
                scene_key,
                reason: "Matched L2 sensitive personal/health/finance/address/identity pattern"
                    .to_string(),
            };
        }

        if L1_REGEX.is_match(&normalized)
            || (cat_lower == "preference" && !Self::is_pure_work_tech(&lower))
        {
            return ClassificationResult {
                tier: MemorySensitivityTier::L1PersonalPreference,
                scopes,
                scene_key,
                reason: "Matched L1 personal lifestyle/taste preference".to_string(),
            };
        }

        ClassificationResult {
            tier: MemorySensitivityTier::L0General,
            scopes,
            scene_key,
            reason: "General work/tech/factual knowledge".to_string(),
        }
    }

    /// Direct item-level scope inference (matching C# `InferScopes` and Python `_infer_scopes`
    /// without cross-scope query safety coupling, so e.g. "我喜欢吃海鲜" gets `["dining"]`, not `"health"`).
    pub fn infer_item_scopes(lower_text: &str, cat_lower: &str) -> Vec<String> {
        let mut set = Vec::new();
        let mut push_unique = |s: &str| {
            if !set.iter().any(|x| x == s) {
                set.push(s.to_string());
            }
        };

        if Self::contains_any(
            lower_text,
            &[
                "工作", "项目", "代码", "编程", "部署", "飞书", "周报", "会议", "rust", "c#",
                "wpf", "python", "git", "work", "office", "sprint", "code",
            ],
        ) || cat_lower == "work"
        {
            push_unique("work");
        }
        if Self::contains_any(
            lower_text,
            &[
                "吃",
                "菜",
                "餐",
                "饭",
                "点菜",
                "聚餐",
                "外卖",
                "火锅",
                "辣",
                "咖啡",
                "奶茶",
                "饮食",
                "香菜",
                "food",
                "eat",
                "dinner",
                "lunch",
                "restaurant",
                "coffee",
                "spicy",
                "diet",
            ],
        ) || cat_lower == "dining"
        {
            push_unique("dining");
        }
        if HEALTH_L2_SCOPE_RE.is_match(lower_text)
            || HEALTH_SCOPE_SUPPLEMENTAL_RE.is_match(lower_text)
            || matches!(cat_lower, "health" | "medical")
        {
            push_unique("health");
        }
        if Self::contains_any(
            lower_text,
            &[
                "健身",
                "跑步",
                "运动",
                "锻炼",
                "游泳",
                "瑜伽",
                "减脂",
                "马拉松",
                "gym",
                "workout",
                "fitness",
                "running",
                "exercise",
                "yoga",
            ],
        ) || cat_lower == "fitness"
        {
            push_unique("fitness");
        }
        if Self::contains_any(
            lower_text,
            &[
                "预算",
                "工资",
                "月薪",
                "年薪",
                "存款",
                "房贷",
                "车贷",
                "花钱",
                "理财",
                "负债",
                "欠款",
                "资产",
                "结余",
                "收入",
                "奖金",
                "补贴",
                "年终奖",
                "分红",
                "积蓄",
                "报税",
                "银行账户",
                "budget",
                "budgets",
                "salary",
                "salaries",
                "bonus",
                "bonuses",
                "wages",
                "earnings",
                "compensation",
                "money",
                "finance",
                "mortgage",
                "mortgages",
                "savings",
                "saving",
                "loan",
                "loans",
                "income",
                "incomes",
                "debt",
                "debts",
            ],
        ) || has_currency_amount(lower_text)
            || KEYWORD_AMOUNT_RE.is_match(lower_text)
            || has_unified_finance_l2(lower_text)
            || cat_lower == "finance"
        {
            push_unique("finance");
        }
        if Self::contains_any(
            lower_text,
            &[
                "购物",
                "网购",
                "买",
                "下单",
                "快递",
                "性价比",
                "价格",
                "促销",
                "购物车",
                "shopping",
                "buy",
                "purchase",
                "price",
                "order",
                "deal",
            ],
        ) || cat_lower == "shopping"
        {
            push_unique("shopping");
        }
        if Self::contains_any(
            lower_text,
            &[
                "家人", "父母", "妻子", "老婆", "丈夫", "老公", "伴侣", "朋友", "女儿", "儿子",
                "family", "wife", "husband", "partner", "friend",
            ],
        ) || cat_lower == "relationship"
            || cat_lower == "family"
        {
            push_unique("relationship");
        }
        if Self::contains_any(
            lower_text,
            &[
                "日程", "计划", "提醒", "作息", "早起", "熬夜", "周末", "schedule", "plan",
                "reminder", "calendar", "morning",
            ],
        ) || cat_lower == "schedule"
        {
            push_unique("schedule");
        }
        if Self::contains_any(
            lower_text,
            &[
                "住址", "住在", "小区", "街道", "城市", "通勤", "地址", "搬家", "address", "live",
                "city", "commute", "location",
            ],
        ) || cat_lower == "location"
        {
            push_unique("location");
        }
        if Self::contains_any(
            lower_text,
            &[
                "旅行",
                "旅游",
                "出差",
                "机票",
                "酒店",
                "航班",
                "景点",
                "度假",
                "travel",
                "trip",
                "flight",
                "hotel",
                "vacation",
                "itinerary",
            ],
        ) || cat_lower == "travel"
        {
            push_unique("travel");
        }
        if Self::contains_any(
            lower_text,
            &[
                "游戏", "鸣潮", "音乐", "电影", "动漫", "看书", "养猫", "宠物", "game", "music",
                "anime", "book", "cat", "hobby",
            ],
        ) || cat_lower == "hobby"
        {
            push_unique("hobby");
        }

        if set.is_empty() {
            set.push("general".to_string());
        }
        set
    }

    /// 12-domain query scope inference (`work`, `dining`, `health`, `finance`, `relationship`,
    /// `schedule`, `hobby`, `location`, `travel`, `shopping`, `fitness`, `general`) with
    /// cross-scope safety coupling (matching C# `InferQueryScopes`) that strictly yields to
    /// Work Mode & Option B in `ContextualIntegrityGate`.
    pub fn infer_scopes(lower_text: &str, cat_lower: &str) -> Vec<String> {
        let normalized = aemeath_core::collapse_horizontal_whitespace(lower_text);
        let mut set = Self::infer_item_scopes(&normalized, cat_lower);
        let has_dining_or_fitness = set.iter().any(|s| s == "dining" || s == "fitness");
        let has_shopping = set.iter().any(|s| s == "shopping");
        let has_travel = set.iter().any(|s| s == "travel");
        let mut push_unique = |s: &str| {
            if !set.iter().any(|x| x == s) {
                set.push(s.to_string());
            }
        };
        if has_dining_or_fitness {
            push_unique("health"); // Safety coupling: dining/fitness queries -> health constraints
        }
        if has_shopping {
            push_unique("finance"); // Coupling: shopping -> budget awareness
        }
        if has_travel {
            push_unique("location");
            push_unique("schedule");
        }
        set
    }

    pub const CANONICAL_SCOPE_TAGS: &'static [&'static str] = aemeath_core::CANONICAL_SCOPE_TAGS;

    pub fn filter_canonical_scopes(raw: impl IntoIterator<Item = String>) -> Vec<String> {
        aemeath_core::filter_canonical_scopes(raw)
    }

    pub fn parse_scope_tags(scope_tags_json: &str) -> Vec<String> {
        let parsed = serde_json::from_str::<Vec<String>>(scope_tags_json).unwrap_or_default();
        Self::filter_canonical_scopes(parsed)
    }

    fn is_pure_work_tech(lower: &str) -> bool {
        Self::contains_any(
            lower,
            &[
                "dark mode",
                "深色模式",
                "简洁",
                "concise",
                "rust",
                "c#",
                "python",
                "typescript",
                "code",
                "代码",
                "编程",
                "工作",
                "markdown",
                "git",
            ],
        )
    }

    fn infer_scene_key(scopes: &[String], cat_lower: &str) -> String {
        if scopes.iter().any(|s| s == "health") {
            "health_and_diet".to_string()
        } else if scopes.iter().any(|s| s == "dining") {
            "dining_preferences".to_string()
        } else if scopes.iter().any(|s| s == "finance") {
            "personal_finance".to_string()
        } else if scopes.iter().any(|s| s == "work") {
            "work_and_engineering".to_string()
        } else if scopes.iter().any(|s| s == "schedule") {
            "daily_rhythm".to_string()
        } else if scopes.iter().any(|s| s == "relationship") {
            "family_and_social".to_string()
        } else if scopes.iter().any(|s| s == "location") {
            "location_and_travel".to_string()
        } else if !cat_lower.is_empty() {
            format!("scene_{cat_lower}")
        } else {
            "general_profile".to_string()
        }
    }

    fn contains_any(haystack: &str, needles: &[&str]) -> bool {
        needles.iter().any(|n| haystack.contains(n))
    }
}

// =========================================================================
// Option B Reversible Pseudonymizer
// =========================================================================

static EMAIL_RE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b").unwrap());
static CN_PHONE_RE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?P<pre>^|\D)(?P<val>1[3-9]\d{9})(?P<post>$|\D)").unwrap());
static INTL_PHONE_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"(?P<pre>^|\D)(?P<val>(?:\+\d{1,3}[-\s]?)?\(?\d{3}\)?[-\s]?\d{3,4}[-\s]?\d{4})(?P<post>$|\D)").unwrap()
});
static CN_NAME_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"(?P<prefix>(?:我叫|真名叫|真名是|本名叫|本名是|名字叫|名字是|妻子叫|老婆叫|丈夫叫|老公叫|伴侣叫|朋友叫|医生叫|联系人(?:是|叫)?))(?P<name>[\u{4e00}-\u{9fff}]{2,4})").unwrap()
});
static EN_NAME_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"(?P<prefix>(?i:(?:my[ \t]+(?:real[ \t]+)?name[ \t]+is[:：]?|called|wife[ \t]+is[:：]?|husband[ \t]+is[:：]?|doctor[ \t]+is[:：]?|dr\.?))[ \t]+)(?P<name>[A-Z][a-z]+(?:[ \t]+[A-Z][a-z]+)?)").unwrap()
});
static CN_ADDR_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"(?:[\u{4e00}-\u{9fff}]{2,6}(?:省|市))?[\u{4e00}-\u{9fff}]{2,8}(?:区|县|镇|街道)[\u{4e00}-\u{9fff}0-9\-]{2,24}(?:路|街|道|巷|小区|花园|大厦|广场|苑|号|栋|单元|室)?").unwrap()
});
static CN_LIVE_AT_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?P<prefix>住在)(?P<addr>[\u{4e00}-\u{9fff}0-9\-]{3,20}(?:小区|花园|路|街|号|栋|区|市)?)",
    )
    .unwrap()
});
static EN_ADDR_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"\b\d{1,5}\s+[A-Z][A-Za-z0-9.\s]{2,28}\b(?:Street|St|Avenue|Ave|Road|Rd|Boulevard|Blvd|Lane|Ln|Drive|Dr|Way|Court|Ct)\.?\b").unwrap()
});
// Currency-code prefix amounts (e.g. "本月结余USD 3000", "EUR 500 to 700", "GBP 200-300") preserving any
// preceding non-ASCII character (such as CJK) while avoiding false matches inside words like "Amateur 500"
// and avoiding stealing a following amount's leading ISO code/symbol in e.g. "EUR 500 to 700 USD 42000".
static AMOUNT_PREFIX_CODE_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?i)(?P<pre>^|[^A-Za-z])(?P<val>(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)\s*\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万|千))?(?:\s*(?:[-~～–—]|到|至|\bto\b)\s*(?:(?:RMB|USD|CNY|EUR|HKD|GBP|JPY|¥|￥|\$|€|£)\s*\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万|千))?|\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|港币|英镑|日元))?))?)",
    )
    .unwrap()
});
// Prefixed currency-symbol amounts (e.g. "£250", "€1,200", "$500-700", "¥3000～5000") — runs BEFORE postfix units
// so adjacent amounts like "500 £250" or "$500 to 700 £250" never steal the leading symbol from "£250".
static AMOUNT_PREFIX_SYMBOL_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?i)(?:¥|￥|\$|€|£)\s*\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万|千))?(?:\s*(?:[-~～–—]|到|至|\bto\b)\s*(?:(?:RMB|USD|CNY|EUR|HKD|GBP|JPY|¥|￥|\$|€|£)\s*\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万|千))?|\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|港币|英镑|日元))?))?",
    )
    .unwrap()
});
// Postfixed CJK/symbol currency-unit amounts (e.g. "500€", "200£", "500 € to 700 €", "35000元 到 45000").
static AMOUNT_POSTFIX_UNIT_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?i)\d[\d,，]*(?:[.．]\d+)?\s*(?:万元|万块|千元|元|块钱|人民币|美元|欧元|港币|英镑|日元|€|£)(?:\s*(?:[-~～–—]|到|至|\bto\b)\s*(?:(?:RMB|USD|CNY|EUR|HKD|GBP|JPY|¥|￥|\$|€|£)\s*\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万|千))?|\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|港币|英镑|日元|€|£))?))?",
    )
    .unwrap()
});
// Trailing currency-code amounts and ranges (e.g. "3000 USD", "500 EUR to 700", "500EUR本月"), preserving any trailing non-ASCII char.
static AMOUNT_SUFFIX_CODE_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?i)(?P<val>\d[\d,，]*(?:[.．]\d+)?\s*(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)(?:\s*(?:[-~～–—]|到|至|\bto\b)\s*(?:(?:RMB|USD|CNY|EUR|HKD|GBP|JPY|¥|￥|\$|€|£)\s*\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万|千))?|\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|港币|英镑|日元))?))?)(?P<post>$|[^A-Za-z])",
    )
    .unwrap()
});
static KEYWORD_AMOUNT_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?i)(?P<prefix>(?:月薪|年薪|日薪|时薪|工资|薪资|薪水|薪酬|收入|月预算|每月预算|预算|奖金|补贴|年终奖|分红|结余|存款|积蓄|负债|欠款|房贷|车贷|资产|股票持仓|理财|信用卡账单|报税|税前|税后|银行账户|\bsalar(?:y|ies)\b|\bbonus(?:es)?\b|\bincomes?\b|\bbudgets?\b|\bwages?\b|\bearnings?\b|\bpay\b|\bcompensation\b|\bsavings?\b|\bmortgages?\b|\bdebts?\b|\bnet\s*worth\b|\bloans?\b)[ \t]*(?:(?:大约是|大概是|约为|大约|大概|左右|是|为|有|达|约|到|至|[:：=~≈～\-–—]|\b(?:is|are|was|were|of|around|about|approx|approximately|roughly|nearly|at|to)\b\.?)[ \t]*){0,4}(?:(?:\r?\n|\r)[ \t]*)?)(?P<val>(?:(?:RMB|USD|CNY|EUR|HKD|GBP|JPY|\$|¥|￥|€|£)[ \t]*\d[\d,，]*(?:[.．]\d+)?(?:[ \t]*(?:[kmw]\b|万|千))?|\d[\d,，]*(?:[.．]\d+)?(?:[ \t]*(?:[kmw]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|港币|英镑|日元|€|£|(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)\b))?)(?:[ \t]*(?:[-~～–—]|到|至|\bto\b)[ \t]*(?:(?:RMB|USD|CNY|EUR|HKD|GBP|JPY|\$|¥|￥|€|£)[ \t]*\d[\d,，]*(?:[.．]\d+)?(?:[ \t]*(?:[kmw]\b|万|千))?|\d[\d,，]*(?:[.．]\d+)?(?:[ \t]*(?:[kmw]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|港币|英镑|日元|€|£|(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)\b))?))?)",
    )
    .unwrap()
});
// Unambiguous finance-keyword context (excluding bare "pay", which requires filler+amount via KEYWORD_AMOUNT_RE
// so "pay attention to Room 500" stays untouched while "My pay is USD 9500 (previously 8200)" matches on ORIGINAL text).
static FINANCE_UNAMBIGUOUS_KEYWORD_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?i)(?:月薪|年薪|日薪|时薪|工资|薪资|薪水|薪酬|收入|月预算|每月预算|预算|奖金|补贴|年终奖|分红|结余|存款|积蓄|负债|欠款|房贷|车贷|资产|股票持仓|理财|信用卡账单|报税|税前|税后|银行账户|\bsalar(?:y|ies)\b|\bbonus(?:es)?\b|\bincomes?\b|\bbudgets?\b|\bwages?\b|\bearnings?\b|\bcompensation\b|\bsavings?\b|\bmortgages?\b|\bdebts?\b|\bnet\s*worth\b|\bloans?\b|\bpay\b[ \t]*(?:\b(?:is|are|was|were|around|about|approx|approximately|roughly|nearly|near|up[ \t]+to|at[ \t]+least|at[ \t]+most|from|to|of)\b\.?|[:：=~≈～\-–—]))",
    )
    .unwrap()
});
fn has_finance_keyword_context(raw: &str) -> bool {
    let normalized = aemeath_core::collapse_horizontal_whitespace(raw);
    KEYWORD_AMOUNT_RE.is_match(&normalized) || FINANCE_UNAMBIGUOUS_KEYWORD_RE.is_match(&normalized)
}
// Secondary standalone >=2-digit, single-digit-decimal, or shorthand-unit numeric amounts inside
// finance-keyword text (e.g. "My pay is USD 9500 (previously 8200)", "My pay is (previously ８．５)",
// "My pay is (previously 8k)", "My pay is (previously 8万)") while preserving ISO dates (`2026-12-06`)
// and placeholders (`[AMOUNT_1]`).
static FINANCE_STANDALONE_NUM_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?i)(?P<pre>^|[^\dA-Za-z.,，．\-/_])(?P<val>(?:(?:\d[\d,，]*\d(?:[.．]\d+)?|\d[.．]\d+)(?:[ \t]{0,2}(?:[kmw]\b|万|千))?|\d[ \t]{0,2}(?:[kmw]\b|万|千)))(?P<post>$|[^\dA-Za-z\-/_])",
    )
    .unwrap()
});
fn has_currency_amount(norm: &str) -> bool {
    AMOUNT_PREFIX_CODE_RE.is_match(norm)
        || AMOUNT_PREFIX_SYMBOL_RE.is_match(norm)
        || AMOUNT_POSTFIX_UNIT_RE.is_match(norm)
        || AMOUNT_SUFFIX_CODE_RE.is_match(norm)
}
fn has_standalone_finance_amount(norm: &str) -> bool {
    FINANCE_STANDALONE_NUM_RE.captures_iter(norm).any(|caps| {
        let Some(m) = caps.name("val") else {
            return false;
        };
        !aemeath_core::is_non_finance_context_number(norm, m.start(), m.as_str())
    })
}
/// Unified finance L2 classification, scope inference, and masking predicate (P0-01/P0-05/P0-06):
/// evaluated per paragraph using an atomic O(N) CRLF-safe line-break scanner (never splitting a
/// single Windows `\r\n`, and never crossing blank-line paragraph boundaries like `"My pay:\n\n9500"`).
/// Whenever a paragraph has finance keyword context AND either a currency amount or non-year/non-room
/// standalone finance amount, classify as L2 + `"finance"` (keeping "My pay is fair" & "My pay is discussed in 2026" L0).
fn has_unified_finance_l2(norm: &str) -> bool {
    aemeath_core::split_paragraphs_with_separators(norm)
        .into_iter()
        .any(|(para, _)| {
            has_finance_keyword_context(para)
                && (has_currency_amount(para) || has_standalone_finance_amount(para))
        })
}
static CN_ORG_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"[\u{4e00}-\u{9fff}]{2,10}(?:医院|诊所|银行|有限公司|股份有限公司|集团)").unwrap()
});
static PLACEHOLDER_STRIP_RE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"\[(?:PERSON|ADDRESS|AMOUNT|CONTACT|ORG)_\d+\]").unwrap());
static MULTI_SPACE_RE: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\s{2,}").unwrap());

pub struct ReversiblePseudonymizer;

impl ReversiblePseudonymizer {
    pub fn pseudonymize(plaintext: &str, map: &mut PseudonymMap) -> String {
        if plaintext.trim().is_empty() {
            return String::new();
        }
        // Collapse horizontal whitespace (' ', '\t', NBSP, CJK fullwidth '\u{3000}') on input
        // so "My pay\u{3000}～ 9500", "USD    42000", and "My name    is    Alice Chen" mask identically
        // across Rust, C#, and Python; evaluate finance context BEFORE phone/currency rules run!
        let mut text = aemeath_core::collapse_horizontal_whitespace(plaintext);
        let para_finance_context: Vec<bool> = aemeath_core::split_paragraphs_with_separators(&text)
            .into_iter()
            .map(|(para, _)| has_finance_keyword_context(para))
            .collect();
        let any_finance_context = para_finance_context.iter().any(|&v| v);

        if text.contains('@') {
            text = replace_regex(&EMAIL_RE, &text, |m| {
                map.get_or_create_placeholder("CONTACT", m)
            });
        }
        if text.chars().any(|c| c.is_numeric()) {
            text = replace_bounded(&CN_PHONE_RE, &text, |m| {
                map.get_or_create_placeholder("CONTACT", m)
            });
            text = replace_bounded(&INTL_PHONE_RE, &text, |m| {
                map.get_or_create_placeholder("CONTACT", m)
            });
        }

        text = CN_NAME_RE
            .replace_all(&text, |caps: &regex::Captures<'_>| {
                let prefix = &caps["prefix"];
                let name = &caps["name"];
                format!("{prefix}{}", map.get_or_create_placeholder("PERSON", name))
            })
            .into_owned();
        if text.is_ascii() || text.bytes().any(|b| b.is_ascii_alphabetic()) {
            text = EN_NAME_RE
                .replace_all(&text, |caps: &regex::Captures<'_>| {
                    let prefix = &caps["prefix"];
                    let name = &caps["name"];
                    format!("{prefix}{}", map.get_or_create_placeholder("PERSON", name))
                })
                .into_owned();
            text = replace_regex(&EN_ADDR_RE, &text, |m| {
                map.get_or_create_placeholder("ADDRESS", m)
            });
        }

        text = replace_regex(&CN_ADDR_RE, &text, |m| {
            map.get_or_create_placeholder("ADDRESS", m)
        });
        if text.contains("住在") {
            text = CN_LIVE_AT_RE
                .replace_all(&text, |caps: &regex::Captures<'_>| {
                    format!(
                        "{}{}",
                        &caps["prefix"],
                        map.get_or_create_placeholder("ADDRESS", &caps["addr"])
                    )
                })
                .into_owned();
        }

        // Check `is_numeric()` (NOT ASCII-only `is_ascii_digit()`) so fullwidth digits (`０-９`) are never skipped!
        if text.chars().any(|c| c.is_numeric()) {
            for _ in 0..4 {
                let next = AMOUNT_PREFIX_CODE_RE
                    .replace_all(&text, |caps: &regex::Captures<'_>| {
                        format!(
                            "{}{}",
                            &caps["pre"],
                            map.get_or_create_placeholder("AMOUNT", &caps["val"])
                        )
                    })
                    .into_owned();
                if next == text {
                    break;
                }
                text = next;
            }
            text = replace_regex(&AMOUNT_PREFIX_SYMBOL_RE, &text, |m| {
                map.get_or_create_placeholder("AMOUNT", m)
            });
            text = KEYWORD_AMOUNT_RE
                .replace_all(&text, |caps: &regex::Captures<'_>| {
                    format!(
                        "{}{}",
                        &caps["prefix"],
                        map.get_or_create_placeholder("AMOUNT", &caps["val"])
                    )
                })
                .into_owned();
            text = replace_regex(&AMOUNT_POSTFIX_UNIT_RE, &text, |m| {
                map.get_or_create_placeholder("AMOUNT", m)
            });
            text = AMOUNT_SUFFIX_CODE_RE
                .replace_all(&text, |caps: &regex::Captures<'_>| {
                    format!(
                        "{}{}",
                        map.get_or_create_placeholder("AMOUNT", &caps["val"]),
                        &caps["post"]
                    )
                })
                .into_owned();
            if any_finance_context {
                let mut rebuilt = String::with_capacity(text.len());
                for (idx, (para, delim)) in aemeath_core::split_paragraphs_with_separators(&text)
                    .into_iter()
                    .enumerate()
                {
                    if para_finance_context.get(idx).copied().unwrap_or(false) {
                        let mut p = para.to_string();
                        for _ in 0..4 {
                            let snapshot = p.clone();
                            let next = FINANCE_STANDALONE_NUM_RE
                                .replace_all(&snapshot, |caps: &regex::Captures<'_>| {
                                    let val_m = caps.name("val").unwrap();
                                    if aemeath_core::is_non_finance_context_number(
                                        &snapshot,
                                        val_m.start(),
                                        val_m.as_str(),
                                    ) {
                                        caps.get(0).unwrap().as_str().to_string()
                                    } else {
                                        format!(
                                            "{}{}{}",
                                            &caps["pre"],
                                            map.get_or_create_placeholder("AMOUNT", val_m.as_str()),
                                            &caps["post"]
                                        )
                                    }
                                })
                                .into_owned();
                            if next == p {
                                break;
                            }
                            p = next;
                        }
                        rebuilt.push_str(&p);
                    } else {
                        rebuilt.push_str(para);
                    }
                    rebuilt.push_str(delim);
                }
                text = rebuilt;
            }
        }
        text = replace_regex(&CN_ORG_RE, &text, |m| {
            map.get_or_create_placeholder("ORG", m)
        });

        text
    }

    /// Generates a non-identifying semantic search summary for encrypted L2 rows
    /// so FTS5 and dense vector indexing work locally WITHOUT leaking raw PII into plaintext columns.
    pub fn build_safe_search_summary(plaintext: &str, scopes: &[String]) -> String {
        let mut temp_map = PseudonymMap::default();
        let scrubbed = Self::pseudonymize(plaintext, &mut temp_map);
        let mut stripped = PLACEHOLDER_STRIP_RE
            .replace_all(&scrubbed, " ")
            .into_owned();
        let canonical = if scopes.is_empty() {
            Vec::new()
        } else {
            PrivacySensitivityClassifier::filter_canonical_scopes(scopes.iter().cloned())
        };
        let collapsed_orig = aemeath_core::collapse_horizontal_whitespace(plaintext);
        let para_finance_context: Vec<bool> =
            aemeath_core::split_paragraphs_with_separators(&collapsed_orig)
                .into_iter()
                .map(|(para, _)| has_finance_keyword_context(para))
                .collect();
        if para_finance_context.iter().any(|&v| v) && stripped.chars().any(|c| c.is_numeric()) {
            let mut rebuilt = String::with_capacity(stripped.len());
            for (idx, (para, delim)) in aemeath_core::split_paragraphs_with_separators(&stripped)
                .into_iter()
                .enumerate()
            {
                if para_finance_context.get(idx).copied().unwrap_or(false) {
                    let mut p = para.to_string();
                    for _ in 0..4 {
                        let snapshot = p.clone();
                        let next = FINANCE_STANDALONE_NUM_RE
                            .replace_all(&snapshot, |caps: &regex::Captures<'_>| {
                                let val_m = caps.name("val").unwrap();
                                if aemeath_core::is_non_finance_context_number(
                                    &snapshot,
                                    val_m.start(),
                                    val_m.as_str(),
                                ) {
                                    caps.get(0).unwrap().as_str().to_string()
                                } else {
                                    format!("{} {}", &caps["pre"], &caps["post"])
                                }
                            })
                            .into_owned();
                        if next == p {
                            break;
                        }
                        p = next;
                    }
                    rebuilt.push_str(&p);
                } else {
                    rebuilt.push_str(para);
                }
                rebuilt.push_str(delim);
            }
            stripped = rebuilt;
        }
        let collapsed = MULTI_SPACE_RE.replace_all(&stripped, " ");
        let trimmed = collapsed.trim();
        let prefix = if canonical.is_empty() {
            String::new()
        } else {
            format!("[{}] ", canonical.join(","))
        };
        let full = format!("{prefix}{trimmed}").trim().to_string();
        full.chars().take(260).collect()
    }
}

/// Derives a safe conversation thread title strictly from scrubbed text (P0-02 parity).
/// Collapses any L2/L3 sensitive input to `"Private Conversation"` (matching C# `BuildSafeThreadTitle`)
/// so non-PII health/medical/financial prompts never leak into thread titles.
pub fn derive_safe_thread_title(raw_input: &str) -> String {
    let trimmed = raw_input.trim();
    if trimmed.is_empty() {
        return "Conversation".to_string();
    }
    let classified = PrivacySensitivityClassifier::classify(trimmed, "");
    if classified.tier >= MemorySensitivityTier::L2SensitivePrivate {
        return "Private Conversation".to_string();
    }
    let mut map = PseudonymMap::default();
    let scrubbed = ReversiblePseudonymizer::pseudonymize(trimmed, &mut map);
    let single_line = scrubbed.split_whitespace().collect::<Vec<_>>().join(" ");
    if single_line.is_empty() {
        return "Conversation".to_string();
    }
    const MAX_CHARS: usize = 36;
    if single_line.chars().count() <= MAX_CHARS {
        single_line
    } else {
        let head: String = single_line.chars().take(MAX_CHARS - 3).collect();
        format!("{}...", head.trim_end())
    }
}

fn replace_regex(re: &Regex, input: &str, mut f: impl FnMut(&str) -> String) -> String {
    re.replace_all(input, |caps: &regex::Captures<'_>| {
        f(caps.get(0).unwrap().as_str())
    })
    .into_owned()
}

fn replace_bounded(re: &Regex, input: &str, mut f: impl FnMut(&str) -> String) -> String {
    re.replace_all(input, |caps: &regex::Captures<'_>| {
        format!("{}{}{}", &caps["pre"], f(&caps["val"]), &caps["post"])
    })
    .into_owned()
}

// =========================================================================
// ContextualIntegrityGate (L0-L3 x Destination x Scope x WorkMode)
// =========================================================================

pub struct ContextualIntegrityGate;

impl ContextualIntegrityGate {
    pub fn evaluate(
        item: &CanonicalMemoryItem,
        destination: MemoryEgressDestination,
        query_scopes: Option<&[String]>,
        is_work_mode: bool,
    ) -> MemoryEgressDecision {
        let tier = MemorySensitivityTier::parse(&item.sensitivity_tier);
        let item_scopes = PrivacySensitivityClassifier::parse_scope_tags(&item.scope_tags);

        if tier == MemorySensitivityTier::L3VaultSecret {
            return MemoryEgressDecision {
                kind: EgressDecisionKind::Block,
                reason: "L3 Vault secrets never auto-recall or egress.".into(),
            };
        }

        if matches!(
            destination,
            MemoryEgressDestination::WorkFeishu | MemoryEgressDestination::ExternalMcp
        ) {
            if tier != MemorySensitivityTier::L0General {
                return MemoryEgressDecision {
                    kind: EgressDecisionKind::Block,
                    reason: format!("{tier:?} blocked for {destination:?}."),
                };
            }
            if !item_scopes.iter().any(|s| s == "work" || s == "general") {
                return MemoryEgressDecision {
                    kind: EgressDecisionKind::Block,
                    reason: "Non-work scope blocked for external work channel.".into(),
                };
            }
            return MemoryEgressDecision {
                kind: EgressDecisionKind::AllowScoped,
                reason: "L0 work/general allowed.".into(),
            };
        }

        if destination == MemoryEgressDestination::CrossDeviceSyncPlain {
            return if tier != MemorySensitivityTier::L0General {
                MemoryEgressDecision {
                    kind: EgressDecisionKind::Block,
                    reason:
                        "Plain sync allows only L0 general facts; L1/L2 require AES-256-GCM E2EE."
                            .into(),
                }
            } else {
                MemoryEgressDecision {
                    kind: EgressDecisionKind::AllowDirect,
                    reason: "L0 allowed in plain sync.".into(),
                }
            };
        }

        if destination == MemoryEgressDestination::CrossDeviceSyncEncrypted {
            return MemoryEgressDecision {
                kind: EgressDecisionKind::AllowDirect,
                reason: "L0/L1/L2 allowed in E2EE AES-256-GCM sync.".into(),
            };
        }

        if is_work_mode
            && (tier >= MemorySensitivityTier::L2SensitivePrivate
                || (tier == MemorySensitivityTier::L1PersonalPreference
                    && !item_scopes.iter().any(|s| s == "work")))
        {
            return MemoryEgressDecision {
                kind: EgressDecisionKind::Block,
                reason: "Work PC Mode blocks all L2+ sensitive memories and non-work L1 memories."
                    .into(),
            };
        }

        if destination == MemoryEgressDestination::LocalOllama
            || destination == MemoryEgressDestination::LocalUi
        {
            if tier == MemorySensitivityTier::L2SensitivePrivate {
                if let Some(qscopes) = query_scopes {
                    if !has_scope_overlap(&item_scopes, qscopes) {
                        return MemoryEgressDecision {
                            kind: EgressDecisionKind::Block,
                            reason: "Off-scope L2 withheld for least privilege.".into(),
                        };
                    }
                    return MemoryEgressDecision {
                        kind: EgressDecisionKind::AllowScoped,
                        reason: "Local on-scope L2 allowed.".into(),
                    };
                }
            }
            return MemoryEgressDecision {
                kind: EgressDecisionKind::AllowDirect,
                reason: "Local on-device allowed.".into(),
            };
        }

        // Cloud LLM / Antigravity: Option B!
        if tier == MemorySensitivityTier::L2SensitivePrivate {
            if let Some(qscopes) = query_scopes {
                if !has_scope_overlap(&item_scopes, qscopes) {
                    return MemoryEgressDecision {
                        kind: EgressDecisionKind::Block,
                        reason: "Off-scope L2 withheld from cloud prompt.".into(),
                    };
                }
            }
            return MemoryEgressDecision {
                kind: EgressDecisionKind::Pseudonymize,
                reason: "Option B: on-device reversible pseudonymization before cloud/Antigravity egress.".into(),
            };
        }

        if tier == MemorySensitivityTier::L1PersonalPreference {
            return MemoryEgressDecision {
                kind: EgressDecisionKind::AllowScoped,
                reason: "L1 personal preference allowed for personalized cloud response.".into(),
            };
        }

        MemoryEgressDecision {
            kind: EgressDecisionKind::AllowDirect,
            reason: "L0 general fact allowed.".into(),
        }
    }

    pub fn format_for_destination(
        items: &[CanonicalMemoryItem],
        destination: MemoryEgressDestination,
        crypto: Option<&MemoryCryptoService>,
        query_scopes: Option<&[String]>,
        is_work_mode: bool,
        scenes: &[MemorySceneRecord],
    ) -> PreparedMemoryPromptBlock {
        Self::format_for_destination_with_budget(
            items,
            destination,
            crypto,
            query_scopes,
            is_work_mode,
            scenes,
            DEFAULT_EVIDENCE_TOKEN_BUDGET,
            DEFAULT_MAX_EVIDENCE_REFS,
        )
    }

    /// Formats destination-gated memories (and optional backward-compatible scene summaries)
    /// under ONE measured serialized post-pseudonymization token budget (`<=600` normal / `<=384` tight)
    /// and reference cap (`<=6` refs), while dropping unsolicited `general` scene wildcard dumps.
    #[allow(clippy::too_many_arguments)]
    pub fn format_for_destination_with_budget(
        items: &[CanonicalMemoryItem],
        destination: MemoryEgressDestination,
        crypto: Option<&MemoryCryptoService>,
        query_scopes: Option<&[String]>,
        is_work_mode: bool,
        scenes: &[MemorySceneRecord],
        max_tokens: usize,
        max_refs: usize,
    ) -> PreparedMemoryPromptBlock {
        let token_budget = max_tokens.max(64);
        let ref_cap = max_refs.max(1);
        let mut pseudonym_map = PseudonymMap::default();
        let mut included_ids = Vec::new();
        let mut lines = Vec::new();
        let mut pseudonymized_count = 0usize;
        let mut blocked_count = 0usize;
        let mut used_tokens = 0usize;
        let mut emitted_refs = 0usize;

        for item in items {
            let decision = Self::evaluate(item, destination, query_scopes, is_work_mode);
            match decision.kind {
                EgressDecisionKind::Block => {
                    blocked_count += 1;
                }
                EgressDecisionKind::AllowDirect | EgressDecisionKind::AllowScoped => {
                    if emitted_refs >= ref_cap || used_tokens >= token_budget {
                        continue;
                    }
                    let plain = match crypto {
                        Some(c) => c.resolve_plaintext_content(item),
                        None => {
                            if item.is_encrypted {
                                item.search_summary.clone()
                            } else {
                                item.content.clone()
                            }
                        }
                    };
                    let trimmed = plain.trim();
                    if trimmed.is_empty() {
                        continue;
                    }
                    let candidate_line = format!(
                        "- [{}|{}] {}",
                        item.sensitivity_tier, item.category, trimmed
                    );
                    if let Some((accepted, cost)) = fit_serialized_line(
                        &candidate_line,
                        used_tokens,
                        token_budget,
                        lines.is_empty(),
                    ) {
                        lines.push(accepted);
                        used_tokens += cost;
                        emitted_refs += 1;
                        included_ids.push(item.id.clone());
                    }
                }
                EgressDecisionKind::Pseudonymize => {
                    if emitted_refs >= ref_cap || used_tokens >= token_budget {
                        continue;
                    }
                    let plain = match crypto {
                        Some(c) => c.resolve_plaintext_content(item),
                        None => item.search_summary.clone(),
                    };
                    let mut staged_map = pseudonym_map.clone();
                    let masked = ReversiblePseudonymizer::pseudonymize(&plain, &mut staged_map);
                    let trimmed = masked.trim();
                    if trimmed.is_empty() {
                        continue;
                    }
                    let candidate_line =
                        format!("- [L2-Pseudonymized|{}] {}", item.category, trimmed);
                    if let Some((accepted, cost)) = fit_serialized_line(
                        &candidate_line,
                        used_tokens,
                        token_budget,
                        lines.is_empty(),
                    ) {
                        pseudonym_map = staged_map;
                        lines.push(accepted);
                        used_tokens += cost;
                        emitted_refs += 1;
                        included_ids.push(item.id.clone());
                        pseudonymized_count += 1;
                    }
                }
            }
        }

        // V8/V9 Scene Gate: strictly enforce max_sensitivity_tier & scope isolation on memory_scenes,
        // drop unsolicited `general` scene wildcards, and account for scenes in the same token & ref budget.
        let mut emitted_scenes = 0usize;
        for sc in scenes {
            if sc.summary_markdown.trim().is_empty() {
                continue;
            }
            let scene_tier = MemorySensitivityTier::parse(&sc.max_sensitivity_tier);
            if scene_tier == MemorySensitivityTier::L3VaultSecret {
                blocked_count += 1;
                continue;
            }

            let scene_scope = sc.scope_tag.trim().to_lowercase();

            // WorkFeishu / ExternalMcp: strictly L0 work/general scenes ONLY
            if matches!(
                destination,
                MemoryEgressDestination::WorkFeishu | MemoryEgressDestination::ExternalMcp
            ) && (scene_tier != MemorySensitivityTier::L0General
                || (scene_scope != "work" && scene_scope != "general"))
            {
                blocked_count += 1;
                continue;
            }

            // Work Mode: strictly block L2/L3 scenes and non-work L1 scenes
            if is_work_mode
                && (scene_tier >= MemorySensitivityTier::L2SensitivePrivate
                    || (scene_tier == MemorySensitivityTier::L1PersonalPreference
                        && scene_scope != "work"))
            {
                blocked_count += 1;
                continue;
            }

            // V9: Drop unsolicited `general` scene wildcard dumps when query scopes are scoped
            if scene_scope == "general" && query_scopes.is_some() {
                continue;
            }

            // L2 scene: require explicit non-general scope overlap when query_scopes provided
            if scene_tier == MemorySensitivityTier::L2SensitivePrivate {
                if let Some(qs) = query_scopes {
                    let scene_scopes = vec![scene_scope.clone()];
                    if !has_scope_overlap(&scene_scopes, qs) {
                        blocked_count += 1;
                        continue;
                    }
                }
            }

            if emitted_scenes >= 2 || emitted_refs >= ref_cap || used_tokens >= token_budget {
                continue;
            }

            let mut staged_map = pseudonym_map.clone();
            let safe_summary = if scene_tier == MemorySensitivityTier::L2SensitivePrivate
                && matches!(
                    destination,
                    MemoryEgressDestination::CloudLlm | MemoryEgressDestination::Antigravity
                ) {
                ReversiblePseudonymizer::pseudonymize(&sc.summary_markdown, &mut staged_map)
            } else {
                sc.summary_markdown.clone()
            };

            let candidate_block = format!("### Scene: {}\n{}", sc.title, safe_summary);
            if let Some((accepted, cost)) = fit_serialized_line(
                &candidate_block,
                used_tokens,
                token_budget,
                lines.is_empty(),
            ) {
                pseudonym_map = staged_map;
                lines.push(accepted);
                used_tokens += cost;
                emitted_refs += 1;
                emitted_scenes += 1;
            }
        }

        PreparedMemoryPromptBlock {
            prompt_text: lines.join("\n"),
            included_ids,
            pseudonym_map,
            pseudonymized_count,
            blocked_count,
        }
    }
}

fn fit_serialized_line(
    line: &str,
    used_tokens: usize,
    token_budget: usize,
    is_first: bool,
) -> Option<(String, usize)> {
    let sep_tokens = usize::from(!is_first);
    let line_tokens = aemeath_core::estimate_tokens(line);
    if used_tokens + sep_tokens + line_tokens <= token_budget {
        return Some((line.to_string(), sep_tokens + line_tokens));
    }
    if !is_first {
        return None;
    }
    // First item exceeds total budget: clip deterministically so the serialized block stays <= token_budget
    let mut clipped = String::new();
    let suffix = "...";
    let suffix_tokens = aemeath_core::estimate_tokens(suffix);
    let target = token_budget.saturating_sub(suffix_tokens).max(8);
    for ch in line.chars() {
        clipped.push(ch);
        if aemeath_core::estimate_tokens(&clipped) >= target {
            clipped.pop();
            break;
        }
    }
    let final_line = format!("{}{}", clipped.trim_end(), suffix);
    let final_cost = aemeath_core::estimate_tokens(&final_line);
    Some((final_line, final_cost))
}

/// Checks explicit non-general scope overlap. `"general"` NEVER acts as a wildcard for L2 access!
pub fn has_scope_overlap(item_scopes: &[String], query_scopes: &[String]) -> bool {
    let set: HashSet<&str> = item_scopes
        .iter()
        .map(|s| s.as_str())
        .filter(|&s| s != "general")
        .collect();
    query_scopes
        .iter()
        .any(|q| q != "general" && set.contains(q.as_str()))
}
