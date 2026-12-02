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

#[derive(Debug, Clone)]
pub struct PreparedMemoryPromptBlock {
    pub prompt_text: String,
    pub included_ids: Vec<String>,
    pub pseudonym_map: PseudonymMap,
    pub pseudonymized_count: usize,
    pub blocked_count: usize,
}

// =========================================================================
// PrivacySensitivityClassifier (L0 / L1 / L2 / L3 + Scope & Cross-Scope Coupling)
// =========================================================================

static L3_REGEX: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?i)(?:-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----|\b(?:sk-[a-zA-Z0-9\-_]{16,}|ghp_[a-zA-Z0-9]{20,}|AIza[0-9A-Za-z\-_]{25,}|AKIA[0-9A-Z]{16})\b|(?:密码|口令|password|passcode|pin\s*code|身份证号?|护照号?|银行卡号?|信用卡|cvv|私钥|助记词|secret\s*key|api\s*key)\s*(?:是|为|:|=|：)?\s*[^\s]{4,}|\b\d{17}[\dXx]\b|\b\d{4}[-\s]?\d{4}[-\s]?\d{4}[-\s]?\d{4}\b)",
    )
    .unwrap()
});

static L2_REGEX: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?i)(?:过敏|allergic|allergy|病史|住院|处方|服药|吃药|手术|诊断|血压|血糖|抑郁|焦虑症|医生|医院|诊所|月薪|年薪|工资|收入|存款|负债|房贷|车贷|银行账户|salary|income|net\s*worth|mortgage|debt|住址|家庭住址|住在|门牌号|小区|街道|address|live\s+at|手机号|电话号|微信号|我叫|真名叫|真名是|本名叫|妻子叫|老婆叫|丈夫叫|老公叫|父母|爸爸|妈妈|女儿|儿子|my\s+real\s+name\s+is|\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b|\b1[3-9]\d{9}\b)",
    )
    .unwrap()
});

static L1_REGEX: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?i)(?:喜欢吃|爱吃|不吃|忌口|偏好|喜欢喝|爱喝|咖啡|奶茶|拿铁|美式|辣|清淡|素食|爱好|喜欢玩|作息|早睡|熬夜|午休|健身|跑步|养猫|养狗|旅行|prefer|favorite|like\s+to\s+eat|dislike|coffee|spicy|vegetarian|hobby|sleep\s+at|wake\s+up|workout)",
    )
    .unwrap()
});

pub struct PrivacySensitivityClassifier;

impl PrivacySensitivityClassifier {
    pub fn classify(text: &str, category: &str) -> ClassificationResult {
        let trimmed = text.trim();
        let lower = trimmed.to_lowercase();
        let cat_lower = category.trim().to_lowercase();

        let scopes = Self::infer_scopes(&lower, &cat_lower);
        let scene_key = Self::infer_scene_key(&scopes, &cat_lower);

        if L3_REGEX.is_match(trimmed) || cat_lower == "secret" || cat_lower == "vault" {
            return ClassificationResult {
                tier: MemorySensitivityTier::L3VaultSecret,
                scopes,
                scene_key: "vault_secrets".to_string(),
                reason: "Matched L3 secret/credential/ID pattern".to_string(),
            };
        }

        if L2_REGEX.is_match(trimmed)
            || matches!(
                cat_lower.as_str(),
                "health" | "finance" | "private" | "identity" | "family"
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

        if L1_REGEX.is_match(trimmed)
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

    pub fn infer_scopes(lower_text: &str, cat_lower: &str) -> Vec<String> {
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
            push_unique("health"); // SimpleMem cross-scope safety coupling: dining -> health allergies
        }
        if Self::contains_any(
            lower_text,
            &[
                "过敏", "花生", "海鲜", "健康", "医疗", "医院", "药", "睡眠", "失眠", "健身",
                "allergy", "peanut", "health", "doctor", "sleep", "medical",
            ],
        ) || cat_lower == "health"
        {
            push_unique("health");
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
                "花钱",
                "买",
                "性价比",
                "budget",
                "salary",
                "money",
                "finance",
                "shopping",
                "price",
            ],
        ) || cat_lower == "finance"
        {
            push_unique("finance");
            if Self::contains_any(lower_text, &["买", "购物", "shopping", "buy"]) {
                push_unique("hobby");
            }
        }
        if Self::contains_any(
            lower_text,
            &[
                "家人", "父母", "妻子", "老婆", "丈夫", "老公", "伴侣", "朋友", "女儿", "儿子",
                "family", "wife", "husband", "partner", "friend",
            ],
        ) {
            push_unique("relationship");
        }
        if Self::contains_any(
            lower_text,
            &[
                "日程", "计划", "提醒", "作息", "早起", "熬夜", "周末", "schedule", "plan",
                "reminder", "calendar", "morning",
            ],
        ) {
            push_unique("schedule");
        }
        if Self::contains_any(
            lower_text,
            &[
                "住址", "住在", "小区", "街道", "城市", "通勤", "旅行", "旅游", "出差", "机票",
                "酒店", "address", "live", "travel", "trip", "flight", "hotel",
            ],
        ) {
            push_unique("location");
            if Self::contains_any(lower_text, &["旅行", "旅游", "出差", "travel", "trip"]) {
                push_unique("schedule");
            }
        }
        if Self::contains_any(
            lower_text,
            &[
                "游戏", "鸣潮", "音乐", "电影", "动漫", "看书", "养猫", "宠物", "game", "music",
                "anime", "book", "cat", "hobby",
            ],
        ) {
            push_unique("hobby");
        }

        if set.is_empty() {
            set.push("general".to_string());
        }
        set
    }

    pub fn parse_scope_tags(scope_tags_json: &str) -> Vec<String> {
        serde_json::from_str::<Vec<String>>(scope_tags_json)
            .unwrap_or_else(|_| vec!["general".to_string()])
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
    Regex::new(r"(?P<prefix>(?i:(?:my\s+(?:real\s+)?name\s+is|called|wife\s+is|husband\s+is|doctor\s+is|dr\.?))\s+)(?P<name>[A-Z][a-z]+(?:\s+[A-Z][a-z]+)?)").unwrap()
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
static AMOUNT_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"(?i)(?:(?:RMB|USD|CNY|EUR|HKD|\$|¥|￥)\s*\d[\d,]*(?:\.\d+)?|\d[\d,]*(?:\.\d+)?\s*(?:万元|万块|千元|元|块钱|人民币|美元|RMB|USD|CNY))").unwrap()
});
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
        let mut text = plaintext.to_string();

        if text.contains('@') {
            text = replace_regex(&EMAIL_RE, &text, |m| {
                map.get_or_create_placeholder("CONTACT", m)
            });
        }
        if text.bytes().any(|b| b.is_ascii_digit()) {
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

        if text.bytes().any(|b| b.is_ascii_digit()) {
            text = replace_regex(&AMOUNT_RE, &text, |m| {
                map.get_or_create_placeholder("AMOUNT", m)
            });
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
        let stripped = PLACEHOLDER_STRIP_RE.replace_all(&scrubbed, " ");
        let collapsed = MULTI_SPACE_RE.replace_all(&stripped, " ");
        let trimmed = collapsed.trim();
        let prefix = if scopes.is_empty() {
            String::new()
        } else {
            format!("[{}] ", scopes.join(","))
        };
        let full = format!("{prefix}{trimmed}").trim().to_string();
        full.chars().take(260).collect()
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
            return if tier == MemorySensitivityTier::L2SensitivePrivate {
                MemoryEgressDecision {
                    kind: EgressDecisionKind::Block,
                    reason: "L2 requires AES-256-GCM encrypted sync.".into(),
                }
            } else {
                MemoryEgressDecision {
                    kind: EgressDecisionKind::AllowDirect,
                    reason: "L0/L1 allowed in sync.".into(),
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
            && tier >= MemorySensitivityTier::L1PersonalPreference
            && !item_scopes.iter().any(|s| s == "work")
        {
            return MemoryEgressDecision {
                kind: EgressDecisionKind::Block,
                reason: "Work PC Mode blocks personal L1/L2 memories.".into(),
            };
        }

        if destination == MemoryEgressDestination::LocalOllama
            || destination == MemoryEgressDestination::LocalUi
        {
            if tier == MemorySensitivityTier::L2SensitivePrivate {
                if let Some(qscopes) = query_scopes {
                    if !qscopes.is_empty() && !has_scope_overlap(&item_scopes, qscopes) {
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
                if !qscopes.is_empty() && !has_scope_overlap(&item_scopes, qscopes) {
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
        let mut pseudonym_map = PseudonymMap::default();
        let mut included_ids = Vec::new();
        let mut lines = Vec::new();
        let mut pseudonymized_count = 0usize;
        let mut blocked_count = 0usize;

        for item in items {
            let decision = Self::evaluate(item, destination, query_scopes, is_work_mode);
            match decision.kind {
                EgressDecisionKind::Block => {
                    blocked_count += 1;
                }
                EgressDecisionKind::AllowDirect | EgressDecisionKind::AllowScoped => {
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
                    if !plain.trim().is_empty() {
                        lines.push(format!(
                            "- [{}|{}] {}",
                            item.sensitivity_tier, item.category, plain
                        ));
                        included_ids.push(item.id.clone());
                    }
                }
                EgressDecisionKind::Pseudonymize => {
                    let plain = match crypto {
                        Some(c) => c.resolve_plaintext_content(item),
                        None => item.search_summary.clone(),
                    };
                    let masked = ReversiblePseudonymizer::pseudonymize(&plain, &mut pseudonym_map);
                    if !masked.trim().is_empty() {
                        lines.push(format!("- [L2-Pseudonymized|{}] {}", item.category, masked));
                        included_ids.push(item.id.clone());
                        pseudonymized_count += 1;
                    }
                }
            }
        }

        if !scenes.is_empty()
            && !is_work_mode
            && !matches!(
                destination,
                MemoryEgressDestination::WorkFeishu | MemoryEgressDestination::ExternalMcp
            )
        {
            for sc in scenes.iter().take(2) {
                if !sc.summary_markdown.trim().is_empty() {
                    lines.push(format!("### Scene: {}\n{}", sc.title, sc.summary_markdown));
                }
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

pub fn has_scope_overlap(item_scopes: &[String], query_scopes: &[String]) -> bool {
    let set: HashSet<&str> = item_scopes.iter().map(|s| s.as_str()).collect();
    query_scopes
        .iter()
        .any(|q| set.contains(q.as_str()) || q == "general")
}
