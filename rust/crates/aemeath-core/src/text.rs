//! Shared bilingual tokenization, entity extraction and V10 audit scrubbing helpers.
//!
//! These live in `aemeath-core` so the schema migration (v9 -> v10) can recompute
//! `entities_json` for encrypted rows and scrub legacy audit details without depending
//! on higher-level crates.

use regex::Regex;
use std::collections::HashSet;
use std::sync::OnceLock;

/// Bilingual tokenizer: CJK unigrams + bigrams and ASCII/alphanumeric words (len >= 2).
pub fn tokenize_bilingual(text: &str) -> HashSet<String> {
    let mut set = HashSet::new();
    let lower = text.to_lowercase();
    let chars: Vec<char> = lower.chars().collect();
    let mut ascii = String::new();
    for i in 0..chars.len() {
        let ch = chars[i];
        if ('\u{4E00}'..='\u{9FFF}').contains(&ch) {
            if ascii.len() >= 2 {
                set.insert(std::mem::take(&mut ascii));
            } else {
                ascii.clear();
            }
            set.insert(ch.to_string());
            if i + 1 < chars.len() && ('\u{4E00}'..='\u{9FFF}').contains(&chars[i + 1]) {
                let mut bg = String::with_capacity(8);
                bg.push(ch);
                bg.push(chars[i + 1]);
                set.insert(bg);
            }
        } else if ch.is_alphanumeric() {
            ascii.push(ch);
        } else if ascii.len() >= 2 {
            set.insert(std::mem::take(&mut ascii));
        } else {
            ascii.clear();
        }
    }
    if ascii.len() >= 2 {
        set.insert(ascii);
    }
    set
}

/// Deterministic entity extraction (sorted, at most 12 tokens with >= 2 chars).
pub fn extract_entities(text: &str) -> Vec<String> {
    let mut entities: Vec<String> = tokenize_bilingual(text)
        .into_iter()
        .filter(|t| t.chars().count() >= 2)
        .collect();
    entities.sort();
    entities.truncate(12);
    entities
}

fn audit_id_regex() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(r"(?:\b|^)(?:memory_id|id|oldId|proposal)=([A-Za-z0-9_\-]{1,64})")
            .expect("valid audit id regex")
    })
}

fn audit_tier_regex() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"\btier=(L[0-3])\b").expect("valid audit tier regex"))
}

/// V10 audit scrub contract (byte-for-byte identical with the C# edition):
/// `memory_id=<X>` (first id-like token) and `tier=<T>` (first tier token) joined by a single
/// space, or the literal `[redacted]` when neither is present.
pub fn scrub_memory_audit_details(details: &str) -> String {
    let mut parts: Vec<String> = Vec::with_capacity(2);
    if let Some(id) = audit_id_regex()
        .captures(details)
        .and_then(|c| c.get(1))
        .map(|m| m.as_str())
    {
        parts.push(format!("memory_id={id}"));
    }
    if let Some(tier) = audit_tier_regex()
        .captures(details)
        .and_then(|c| c.get(1))
        .map(|m| m.as_str())
    {
        parts.push(format!("tier={tier}"));
    }
    if parts.is_empty() {
        "[redacted]".to_string()
    } else {
        parts.join(" ")
    }
}

fn summary_email_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b").unwrap())
}

fn summary_cn_phone_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"(?P<pre>^|\D)(?P<val>1[3-9]\d{9})(?P<post>$|\D)").unwrap())
}

fn summary_intl_phone_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?P<pre>^|\D)(?P<val>(?:\+\d{1,3}[-\s]?)?\(?\d{3}\)?[-\s]?\d{3,4}[-\s]?\d{4})(?P<post>$|\D)",
        )
        .unwrap()
    })
}

fn summary_cn_name_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?P<prefix>(?:我叫|真名叫|真名是|本名叫|本名是|名字叫|名字是|妻子叫|老婆叫|丈夫叫|老公叫|伴侣叫|朋友叫|医生叫|联系人(?:是|叫)?))(?P<name>[\u{4e00}-\u{9fff}]{2,4})",
        )
        .unwrap()
    })
}

fn summary_en_name_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?P<prefix>(?i:(?:my\s+(?:real\s+)?name\s+is|called|wife\s+is|husband\s+is|doctor\s+is|dr\.?))\s+)(?P<name>[A-Z][a-z]+(?:\s+[A-Z][a-z]+)?)",
        )
        .unwrap()
    })
}

fn summary_cn_addr_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?:[\u{4e00}-\u{9fff}]{2,6}(?:省|市))?[\u{4e00}-\u{9fff}]{2,8}(?:区|县|镇|街道)[\u{4e00}-\u{9fff}0-9\-]{2,24}(?:路|街|道|巷|小区|花园|大厦|广场|苑|号|栋|单元|室)?",
        )
        .unwrap()
    })
}

fn summary_cn_live_at_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?P<prefix>住在)(?P<addr>[\u{4e00}-\u{9fff}0-9\-]{3,20}(?:小区|花园|路|街|号|栋|区|市)?)",
        )
        .unwrap()
    })
}

fn summary_en_addr_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"\b\d{1,5}\s+[A-Z][A-Za-z0-9.\s]{2,28}\b(?:Street|St|Avenue|Ave|Road|Rd|Boulevard|Blvd|Lane|Ln|Drive|Dr|Way|Court|Ct)\.?\b",
        )
        .unwrap()
    })
}

fn summary_keyword_amount_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?i)(?P<prefix>(?:月薪|年薪|日薪|时薪|工资|薪资|薪水|薪酬|收入|月预算|每月预算|预算|奖金|补贴|年终奖|分红|结余|存款|积蓄|负债|欠款|房贷|车贷|资产|股票持仓|理财|信用卡账单|报税|税前|税后|银行账户|\bsalar(?:y|ies)\b|\bbonus(?:es)?\b|\bincomes?\b|\bbudgets?\b|\bwages?\b|\bearnings?\b|\bpay\b|\bcompensation\b|\bsavings?\b|\bmortgages?\b|\bdebts?\b|\bnet\s*worth\b|\bloans?\b)[ \t]*(?:(?:大约是|大概是|约为|大约|大概|左右|是|为|有|达|约|到|至|[:：=~≈～\-–—]|\b(?:is|are|was|were|of|around|about|approx|approximately|roughly|nearly|at|to)\b\.?)[ \t]*){0,4}(?:\r?\n[ \t]*)?)(?P<val>(?:(?:RMB|USD|CNY|EUR|HKD|GBP|JPY|\$|¥|￥|€|£)[ \t]*\d[\d,]*(?:\.\d+)?(?:[ \t]*(?:[kmw]\b|万|千))?|\d[\d,]*(?:\.\d+)?(?:[ \t]*(?:[kmw]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|港币|英镑|日元|€|£|(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)\b))?)(?:[ \t]*(?:[-~～–—]|到|至|\bto\b)[ \t]*(?:(?:RMB|USD|CNY|EUR|HKD|GBP|JPY|\$|¥|￥|€|£)[ \t]*\d[\d,]*(?:\.\d+)?(?:[ \t]*(?:[kmw]\b|万|千))?|\d[\d,]*(?:\.\d+)?(?:[ \t]*(?:[kmw]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|港币|英镑|日元|€|£|(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)\b))?))?)",
        )
        .unwrap()
    })
}

fn summary_finance_unambiguous_keyword_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?i)(?:月薪|年薪|日薪|时薪|工资|薪资|薪水|薪酬|收入|月预算|每月预算|预算|奖金|补贴|年终奖|分红|结余|存款|积蓄|负债|欠款|房贷|车贷|资产|股票持仓|理财|信用卡账单|报税|税前|税后|银行账户|\bsalar(?:y|ies)\b|\bbonus(?:es)?\b|\bincomes?\b|\bbudgets?\b|\bwages?\b|\bearnings?\b|\bcompensation\b|\bsavings?\b|\bmortgages?\b|\bdebts?\b|\bnet\s*worth\b|\bloans?\b)",
        )
        .unwrap()
    })
}

fn summary_has_finance_keyword_context(raw: &str) -> bool {
    summary_keyword_amount_re().is_match(raw)
        || summary_finance_unambiguous_keyword_re().is_match(raw)
}

fn summary_finance_standalone_num_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?P<pre>^|[^0-9A-Za-z\-/_])(?P<val>\d[\d,]*\d(?:\.\d+)?)(?P<post>$|[^0-9A-Za-z\-/_])",
        )
        .unwrap()
    })
}

fn summary_amount_prefix_code_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?i)(?P<pre>^|[^A-Za-z])(?P<val>(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)\s*\d[\d,]*(?:\.\d+)?(?:\s*(?:[kmw]\b|万|千))?(?:\s*(?:[-~～–—]|到|至|\bto\b)\s*(?:(?:RMB|USD|CNY|EUR|HKD|GBP|JPY|¥|￥|\$|€|£)\s*\d[\d,]*(?:\.\d+)?(?:\s*(?:[kmw]\b|万|千))?|\d[\d,]*(?:\.\d+)?(?:\s*(?:[kmw]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|港币|英镑|日元))?))?)",
        )
        .unwrap()
    })
}

fn summary_amount_prefix_symbol_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?i)(?:¥|￥|\$|€|£)\s*\d[\d,]*(?:\.\d+)?(?:\s*(?:[kmw]\b|万|千))?(?:\s*(?:[-~～–—]|到|至|\bto\b)\s*(?:(?:RMB|USD|CNY|EUR|HKD|GBP|JPY|¥|￥|\$|€|£)\s*\d[\d,]*(?:\.\d+)?(?:\s*(?:[kmw]\b|万|千))?|\d[\d,]*(?:\.\d+)?(?:\s*(?:[kmw]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|港币|英镑|日元))?))?",
        )
        .unwrap()
    })
}

fn summary_amount_postfix_unit_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?i)\d[\d,]*(?:\.\d+)?\s*(?:万元|万块|千元|元|块钱|人民币|美元|欧元|港币|英镑|日元|€|£)(?:\s*(?:[-~～–—]|到|至|\bto\b)\s*(?:(?:RMB|USD|CNY|EUR|HKD|GBP|JPY|¥|￥|\$|€|£)\s*\d[\d,]*(?:\.\d+)?(?:\s*(?:[kmw]\b|万|千))?|\d[\d,]*(?:\.\d+)?(?:\s*(?:[kmw]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|港币|英镑|日元|€|£))?))?",
        )
        .unwrap()
    })
}

fn summary_amount_suffix_code_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?i)(?P<val>\d[\d,]*(?:\.\d+)?\s*(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)(?:\s*(?:[-~～–—]|到|至|\bto\b)\s*(?:(?:RMB|USD|CNY|EUR|HKD|GBP|JPY|¥|￥|\$|€|£)\s*\d[\d,]*(?:\.\d+)?(?:\s*(?:[kmw]\b|万|千))?|\d[\d,]*(?:\.\d+)?(?:\s*(?:[kmw]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|港币|英镑|日元))?))?)(?P<post>$|[^A-Za-z])",
        )
        .unwrap()
    })
}

fn summary_cn_org_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(r"[\u{4e00}-\u{9fff}]{2,10}(?:医院|诊所|银行|有限公司|股份有限公司|集团)")
            .unwrap()
    })
}

fn summary_placeholder_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"\[(?:PERSON|ADDRESS|AMOUNT|CONTACT|ORG)_\d+\]").unwrap())
}

/// Canonical 14-domain scope allowlist (parity with C# `PrivacySensitivityClassifier.CanonicalScopes`).
pub const CANONICAL_SCOPE_TAGS: &[&str] = &[
    "work",
    "dining",
    "health",
    "finance",
    "relationship",
    "schedule",
    "hobby",
    "location",
    "travel",
    "shopping",
    "fitness",
    "general",
    "identity",
    "personal",
];

/// Filters raw scope tags strictly through `CANONICAL_SCOPE_TAGS` (case-insensitive, deduped,
/// defaulting to `["general"]` when empty).
pub fn filter_canonical_scopes(raw: impl IntoIterator<Item = String>) -> Vec<String> {
    let mut out = Vec::new();
    for tag in raw {
        let norm = tag.trim().to_lowercase();
        if CANONICAL_SCOPE_TAGS.contains(&norm.as_str()) && !out.iter().any(|x| x == &norm) {
            out.push(norm);
        }
    }
    if out.is_empty() {
        out.push("general".to_string());
    }
    out
}

/// Filters a serialized JSON scope-tag array strictly through `CANONICAL_SCOPE_TAGS`.
pub fn filter_canonical_scope_tags_json(scope_tags_json: &str) -> String {
    let parsed = serde_json::from_str::<Vec<String>>(scope_tags_json).unwrap_or_default();
    let filtered = filter_canonical_scopes(parsed);
    serde_json::to_string(&filtered).unwrap_or_else(|_| r#"["general"]"#.to_string())
}

fn summary_leading_scope_prefix_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"^\s*\[([^\]\r\n]+)(?:\]|\r?\n|$)\s*").unwrap())
}

fn summary_multi_space_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"\s{2,}").unwrap())
}

/// Re-scrubs legacy encrypted `memory_items.search_summary` during Schema v9 -> v10 migration
/// so previously missed unit-less/range finance amounts, legacy free-text bracketed scope prefixes
/// (e.g. `[finance,orchidmarker]`), and PII are stripped BEFORE recomputing `entities_json` and `memory_fts`.
pub fn scrub_search_summary_for_v10(summary: &str) -> String {
    if summary.trim().is_empty() {
        return String::new();
    }
    let mut text = summary.to_string();

    // P0-09: Re-filter leading bracketed scope prefixes (e.g. "[finance,orchidmarker] ...") strictly
    // against CANONICAL_SCOPE_TAGS so legacy unsanitized free-text scope tags never enter entities/FTS.
    let mut preserved_scopes: Vec<String> = Vec::new();
    while let Some(caps) = summary_leading_scope_prefix_re().captures(&text) {
        let whole_end = caps.get(0).map(|m| m.end()).unwrap_or(0);
        let inner = caps.get(1).map(|m| m.as_str()).unwrap_or("");
        for token in inner.split(',') {
            let norm = token.trim().to_lowercase();
            if CANONICAL_SCOPE_TAGS.contains(&norm.as_str())
                && !preserved_scopes.iter().any(|x| x == &norm)
            {
                preserved_scopes.push(norm);
            }
        }
        text = text[whole_end..].to_string();
    }

    if text.contains('@') {
        text = summary_email_re().replace_all(&text, " ").into_owned();
    }
    if text.bytes().any(|b| b.is_ascii_digit()) {
        text = summary_cn_phone_re()
            .replace_all(&text, |caps: &regex::Captures<'_>| {
                format!("{} {}", &caps["pre"], &caps["post"])
            })
            .into_owned();
        text = summary_intl_phone_re()
            .replace_all(&text, |caps: &regex::Captures<'_>| {
                format!("{} {}", &caps["pre"], &caps["post"])
            })
            .into_owned();
    }
    text = summary_cn_name_re()
        .replace_all(&text, |caps: &regex::Captures<'_>| {
            format!("{} ", &caps["prefix"])
        })
        .into_owned();
    if text.is_ascii() || text.bytes().any(|b| b.is_ascii_alphabetic()) {
        text = summary_en_name_re()
            .replace_all(&text, |caps: &regex::Captures<'_>| {
                format!("{} ", &caps["prefix"])
            })
            .into_owned();
        text = summary_en_addr_re().replace_all(&text, " ").into_owned();
    }
    text = summary_cn_addr_re().replace_all(&text, " ").into_owned();
    if text.contains("住在") {
        text = summary_cn_live_at_re()
            .replace_all(&text, |caps: &regex::Captures<'_>| {
                format!("{} ", &caps["prefix"])
            })
            .into_owned();
    }
    // Evaluate finance-keyword context BEFORE currency-prefixed replacement so "My pay is USD 9500 (previously 8200)"
    // scrubs BOTH USD 9500 AND 8200; also scrub standalone numbers when legacy bracketed scope contained "finance"
    // (e.g. legacy v9 "[finance] My pay is (previously 8200)").
    if text.bytes().any(|b| b.is_ascii_digit()) {
        let has_finance_kw = summary_has_finance_keyword_context(&text);
        for _ in 0..4 {
            let next = summary_amount_prefix_code_re()
                .replace_all(&text, |caps: &regex::Captures<'_>| {
                    format!("{} ", &caps["pre"])
                })
                .into_owned();
            if next == text {
                break;
            }
            text = next;
        }
        text = summary_amount_prefix_symbol_re()
            .replace_all(&text, " ")
            .into_owned();
        text = summary_keyword_amount_re()
            .replace_all(&text, |caps: &regex::Captures<'_>| {
                format!("{} ", &caps["prefix"])
            })
            .into_owned();
        text = summary_amount_postfix_unit_re()
            .replace_all(&text, " ")
            .into_owned();
        text = summary_amount_suffix_code_re()
            .replace_all(&text, |caps: &regex::Captures<'_>| {
                format!(" {}", &caps["post"])
            })
            .into_owned();
        if (has_finance_kw || preserved_scopes.iter().any(|s| s == "finance"))
            && text.bytes().any(|b| b.is_ascii_digit())
        {
            for _ in 0..4 {
                let next = summary_finance_standalone_num_re()
                    .replace_all(&text, |caps: &regex::Captures<'_>| {
                        format!("{} {}", &caps["pre"], &caps["post"])
                    })
                    .into_owned();
                if next == text {
                    break;
                }
                text = next;
            }
        }
    }
    text = summary_cn_org_re().replace_all(&text, " ").into_owned();
    text = summary_placeholder_re()
        .replace_all(&text, " ")
        .into_owned();
    let collapsed = summary_multi_space_re().replace_all(&text, " ");
    let body = collapsed.trim();
    let combined = if preserved_scopes.is_empty() {
        body.to_string()
    } else if body.is_empty() {
        format!("[{}]", preserved_scopes.join(","))
    } else {
        format!("[{}] {body}", preserved_scopes.join(","))
    };
    combined.trim().chars().take(260).collect()
}
