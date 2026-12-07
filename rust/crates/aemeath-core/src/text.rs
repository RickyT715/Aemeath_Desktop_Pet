//! Shared bilingual tokenization, entity extraction and V10 audit scrubbing helpers.
//!
//! These live in `aemeath-core` so the schema migration (v9 -> v10) can recompute
//! `entities_json` for encrypted rows and scrub legacy audit details without depending
//! on higher-level crates.

use regex::Regex;
use std::collections::HashSet;
use std::sync::OnceLock;

/// CJK-aware token estimator (`0.72` per CJK char/punct, `0.26` per other char).
pub fn estimate_tokens(text: &str) -> usize {
    let mut score = 0.0_f64;
    for ch in text.chars() {
        if ('\u{4E00}'..='\u{9FFF}').contains(&ch) || ('\u{3000}'..='\u{30FF}').contains(&ch) {
            score += 0.72_f64;
        } else {
            score += 0.26_f64;
        }
    }
    score.ceil() as usize
}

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
            r"(?P<prefix>(?i:(?:my[ \t]+(?:real[ \t]+)?name[ \t]+is[:：]?|called|wife[ \t]+is[:：]?|husband[ \t]+is[:：]?|doctor[ \t]+is[:：]?|dr\.?))[ \t]+)(?P<name>[A-Z][a-z]+(?:[ \t]+[A-Z][a-z]+)?)",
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
            r"(?i)(?P<prefix>(?:月薪|年薪|日薪|时薪|工资|薪资|薪水|薪酬|收入|月预算|每月预算|预算|奖金|补贴|年终奖|分红|结余|存款|积蓄|负债|欠款|房贷|车贷|资产|股票持仓|理财|信用卡账单|报税|税前|税后|银行账户|\bsalar(?:y|ies)\b|\bbonus(?:es)?\b|\bincomes?\b|\bbudgets?\b|\bwages?\b|\bearnings?\b|\bpay\b|\bcompensation\b|\bsavings?\b|\bmortgages?\b|\bdebts?\b|\bnet\s*worth\b|\bloans?\b)[ \t]*(?:(?:大约是|大概是|约为|大约|大概|左右|是|为|有|达|约|到|至|[:：=~≈～\-–—]|\b(?:is|are|was|were|of|around|about|approx|approximately|roughly|nearly|at|to)\b\.?)[ \t]*){0,4}(?:(?:\r?\n|\r)[ \t]*)?)(?P<val>(?:(?:RMB|USD|CNY|EUR|HKD|GBP|JPY|\$|¥|￥|€|£)[ \t]*\d[\d,，]*(?:[.．]\d+)?(?:[ \t]*(?:[kmw]\b|万|千))?|\d[\d,，]*(?:[.．]\d+)?(?:[ \t]*(?:[kmw]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|港币|英镑|日元|€|£|(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)\b))?)(?:[ \t]*(?:[-~～–—]|到|至|\bto\b)[ \t]*(?:(?:RMB|USD|CNY|EUR|HKD|GBP|JPY|\$|¥|￥|€|£)[ \t]*\d[\d,，]*(?:[.．]\d+)?(?:[ \t]*(?:[kmw]\b|万|千))?|\d[\d,，]*(?:[.．]\d+)?(?:[ \t]*(?:[kmw]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|港币|英镑|日元|€|£|(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)\b))?))?)",
        )
        .unwrap()
    })
}

fn summary_finance_unambiguous_keyword_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?i)(?:月薪|年薪|日薪|时薪|工资|薪资|薪水|薪酬|收入|月预算|每月预算|预算|奖金|补贴|年终奖|分红|结余|存款|积蓄|负债|欠款|房贷|车贷|资产|股票持仓|理财|信用卡账单|报税|税前|税后|银行账户|\bsalar(?:y|ies)\b|\bbonus(?:es)?\b|\bincomes?\b|\bbudgets?\b|\bwages?\b|\bearnings?\b|\bcompensation\b|\bsavings?\b|\bmortgages?\b|\bdebts?\b|\bnet\s*worth\b|\bloans?\b|\bpay\b[ \t]*(?:\b(?:is|are|was|were|around|about|approx|approximately|roughly|nearly|near|up[ \t]+to|at[ \t]+least|at[ \t]+most|from|to|of)\b\.?|[:：=~≈～\-–—]))",
        )
        .unwrap()
    })
}

fn summary_strict_finance_keyword_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?i)(?:月薪|年薪|日薪|时薪|工资|薪资|薪水|薪酬|收入|月预算|每月预算|奖金|补贴|年终奖|分红|结余|存款|积蓄|负债|欠款|房贷|车贷|资产|股票持仓|理财|信用卡账单|报税|税前|税后|银行账户|\bsalar(?:y|ies)\b|\bbonus(?:es)?\b|\bincomes?\b|\bwages?\b|\bearnings?\b|\bcompensation\b|\bsavings?\b|\bmortgages?\b|\bdebts?\b|\bnet\s*worth\b|\bloans?\b)",
        )
        .unwrap()
    })
}

fn consume_one_line_break(bytes: &[u8], pos: usize) -> Option<usize> {
    if pos >= bytes.len() {
        return None;
    }
    match bytes[pos] {
        b'\r' => {
            if pos + 1 < bytes.len() && bytes[pos + 1] == b'\n' {
                Some(pos + 2)
            } else {
                Some(pos + 1)
            }
        }
        b'\n' => Some(pos + 1),
        _ => None,
    }
}

fn skip_horizontal_ws(text: &str, mut pos: usize) -> usize {
    for ch in text[pos..].chars() {
        if matches!(ch, ' ' | '\t' | '\u{00A0}' | '\u{3000}') {
            pos += ch.len_utf8();
        } else {
            break;
        }
    }
    pos
}

/// Atomic O(N) paragraph splitter that consumes `\r\n` as ONE line break (never backtracking a single
/// CRLF into `\r` + `\n`) and splits paragraphs ONLY on blank lines (2+ consecutive line breaks with
/// optional horizontal whitespace between them), returning `(paragraph, separator)` slices whose
/// concatenation reproduces `text` verbatim.
pub fn split_paragraphs_with_separators(text: &str) -> Vec<(&str, &str)> {
    let bytes = text.as_bytes();
    let mut out = Vec::new();
    let mut para_start = 0usize;
    let mut i = 0usize;

    while i < bytes.len() {
        if let Some(after_first_lb) = consume_one_line_break(bytes, i) {
            let scan = skip_horizontal_ws(text, after_first_lb);
            if let Some(after_second_lb) = consume_one_line_break(bytes, scan) {
                let mut sep_end = after_second_lb;
                loop {
                    let after_ws = skip_horizontal_ws(text, sep_end);
                    if let Some(next_lb) = consume_one_line_break(bytes, after_ws) {
                        sep_end = next_lb;
                    } else {
                        break;
                    }
                }
                out.push((&text[para_start..i], &text[i..sep_end]));
                para_start = sep_end;
                i = sep_end;
                continue;
            }
            i = after_first_lb;
        } else {
            i += 1;
        }
    }
    out.push((&text[para_start..], ""));
    out
}

/// O(N) non-regex horizontal whitespace normalizer (parity with C# & Python):
/// replaces horizontal whitespace (`' '`, `'\t'`, NBSP `'\u{00A0}'`, CJK fullwidth space `'\u{3000}'`)
/// and collapses consecutive runs to a single ASCII `' '` per line, while preserving `\r` / `\n`.
pub fn collapse_horizontal_whitespace(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    let mut prev_space = false;
    for ch in input.chars() {
        if matches!(ch, ' ' | '\t' | '\u{00A0}' | '\u{3000}') {
            if !prev_space {
                out.push(' ');
                prev_space = true;
            }
        } else {
            out.push(ch);
            prev_space = false;
        }
    }
    out
}

fn summary_has_finance_keyword_context(raw: &str) -> bool {
    let normalized = collapse_horizontal_whitespace(raw);
    summary_keyword_amount_re().is_match(&normalized)
        || summary_finance_unambiguous_keyword_re().is_match(&normalized)
}

fn summary_finance_standalone_num_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?i)(?P<pre>^|[^\dA-Za-z.,，．\-/_])(?P<val>(?:(?:\d[\d,，]*\d(?:[.．]\d+)?|\d[.．]\d+)(?:[ \t]{0,2}(?:[kmw]\b|万|千))?|\d[ \t]{0,2}(?:[kmw]\b|万|千)))(?P<post>$|[^\dA-Za-z\-/_])",
        )
        .unwrap()
    })
}

fn summary_amount_prefix_code_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?i)(?P<pre>^|[^A-Za-z])(?P<val>(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)\s*\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万|千))?(?:\s*(?:[-~～–—]|到|至|\bto\b)\s*(?:(?:RMB|USD|CNY|EUR|HKD|GBP|JPY|¥|￥|\$|€|£)\s*\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万|千))?|\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|港币|英镑|日元))?))?)",
        )
        .unwrap()
    })
}

fn summary_amount_prefix_symbol_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?i)(?:¥|￥|\$|€|£)\s*\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万|千))?(?:\s*(?:[-~～–—]|到|至|\bto\b)\s*(?:(?:RMB|USD|CNY|EUR|HKD|GBP|JPY|¥|￥|\$|€|£)\s*\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万|千))?|\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|港币|英镑|日元))?))?",
        )
        .unwrap()
    })
}

fn summary_amount_postfix_unit_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?i)\d[\d,，]*(?:[.．]\d+)?\s*(?:万元|万块|千元|元|块钱|人民币|美元|欧元|港币|英镑|日元|€|£)(?:\s*(?:[-~～–—]|到|至|\bto\b)\s*(?:(?:RMB|USD|CNY|EUR|HKD|GBP|JPY|¥|￥|\$|€|£)\s*\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万|千))?|\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|港币|英镑|日元|€|£))?))?",
        )
        .unwrap()
    })
}

fn summary_amount_suffix_code_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"(?i)(?P<val>\d[\d,，]*(?:[.．]\d+)?\s*(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)(?:\s*(?:[-~～–—]|到|至|\bto\b)\s*(?:(?:RMB|USD|CNY|EUR|HKD|GBP|JPY|¥|￥|\$|€|£)\s*\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万|千))?|\d[\d,，]*(?:[.．]\d+)?(?:\s*(?:[kmw]\b|万元|万块|万|千元|千|元|块钱|块|人民币|美元|欧元|港币|英镑|日元))?))?)(?P<post>$|[^A-Za-z])",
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

/// Parses and filters a serialized JSON scope-tag array strictly through `CANONICAL_SCOPE_TAGS`.
pub fn parse_canonical_scope_tags(scope_tags_json: &str) -> Vec<String> {
    let parsed = serde_json::from_str::<Vec<String>>(scope_tags_json).unwrap_or_default();
    filter_canonical_scopes(parsed)
}

/// Unions two canonical scope lists through `CANONICAL_SCOPE_TAGS`, dropping `"general"`
/// whenever at least one specific canonical scope is present.
pub fn merge_canonical_scopes(existing: &[String], inferred: &[String]) -> Vec<String> {
    let merged = filter_canonical_scopes(existing.iter().chain(inferred.iter()).cloned());
    let specific: Vec<String> = merged
        .iter()
        .filter(|s| s.as_str() != "general")
        .cloned()
        .collect();
    if specific.is_empty() {
        merged
    } else {
        specific
    }
}

fn summary_has_currency_amount(norm: &str) -> bool {
    summary_amount_prefix_code_re().is_match(norm)
        || summary_amount_prefix_symbol_re().is_match(norm)
        || summary_amount_postfix_unit_re().is_match(norm)
        || summary_amount_suffix_code_re().is_match(norm)
}

fn summary_has_standalone_finance_amount(norm: &str) -> bool {
    summary_finance_standalone_num_re()
        .captures_iter(norm)
        .any(|caps| {
            let Some(m) = caps.name("val") else {
                return false;
            };
            !is_non_finance_context_number(norm, m.start(), m.as_str())
        })
}

/// Returns true when a legacy `search_summary` (either its leading `[...]` scope prefix or its body)
/// carries finance scope cues (`[finance]` prefix, strict non-`pay`/`budget` finance keyword,
/// currency amount, or a paragraph with finance keyword context + non-year/non-room finance amount),
/// so v10 migration & sync import upgrade `["general"]` finance rows to `["finance"]` without
/// falsely tagging `"My pay is fair"` or `"My pay is discussed in 2026"`.
pub fn summary_infers_finance_scope(raw_summary: &str) -> bool {
    if raw_summary.trim().is_empty() {
        return false;
    }
    let mut text = raw_summary.to_string();
    while let Some(caps) = summary_leading_scope_prefix_re().captures(&text) {
        let whole_end = caps.get(0).map(|m| m.end()).unwrap_or(0);
        let inner = caps.get(1).map(|m| m.as_str()).unwrap_or("");
        for token in inner.split(',') {
            if token.trim().eq_ignore_ascii_case("finance") {
                return true;
            }
        }
        text = text[whole_end..].to_string();
    }
    let body = collapse_horizontal_whitespace(&text);
    if summary_strict_finance_keyword_re().is_match(&body) || summary_has_currency_amount(&body) {
        return true;
    }
    split_paragraphs_with_separators(&body)
        .into_iter()
        .any(|(para, _)| {
            summary_has_finance_keyword_context(para)
                && (summary_has_currency_amount(para)
                    || summary_has_standalone_finance_amount(para))
        })
}

fn parse_plain_year(val: &str) -> Option<u32> {
    let mut ascii = String::with_capacity(4);
    for ch in val.chars() {
        if ch.is_ascii_digit() {
            ascii.push(ch);
        } else if ('\u{FF10}'..='\u{FF19}').contains(&ch) {
            ascii.push((b'0' + (ch as u32 - 0xFF10) as u8) as char);
        } else {
            return None;
        }
    }
    if ascii.len() != 4 {
        return None;
    }
    ascii
        .parse::<u32>()
        .ok()
        .filter(|y| (1900..=2099).contains(y))
}

/// Returns true when a standalone numeric token is preceded by an unambiguous calendar-year
/// preposition (`in 2026`, `since 2024`, `year 2026`, `during 2026`, `until 2026`, `circa 2026`),
/// followed by a Chinese calendar-year suffix (`2026年`, excluding `年薪`/`年终`), or preceded by a
/// non-finance entity label (`Room 500`, `Rm. 500`, `Apt 12`, `Floor 12`, `Port 8080`, `Issue #42`,
/// `PR #99`, etc.), so it is preserved instead of being misclassified or scrubbed as a finance amount.
pub fn is_non_finance_context_number(text: &str, val_start: usize, val: &str) -> bool {
    let prefix =
        text[..val_start].trim_end_matches([' ', '\t', '\u{00A0}', '\u{3000}', '.', ':', '#']);
    let prev_word = prefix
        .rsplit(|c: char| !c.is_ascii_alphanumeric())
        .next()
        .unwrap_or("")
        .to_ascii_lowercase();
    if parse_plain_year(val).is_some() {
        if matches!(
            prev_word.as_str(),
            "in" | "since" | "year" | "during" | "until" | "circa"
        ) {
            return true;
        }
        let val_end = val_start + val.len();
        if val_end <= text.len() {
            let suffix = text[val_end..].trim_start_matches([' ', '\t', '\u{00A0}', '\u{3000}']);
            if suffix.starts_with('年')
                && !suffix.starts_with("年薪")
                && !suffix.starts_with("年终")
            {
                return true;
            }
        }
    }
    matches!(
        prev_word.as_str(),
        "room"
            | "rm"
            | "apt"
            | "floor"
            | "suite"
            | "unit"
            | "building"
            | "bldg"
            | "chapter"
            | "section"
            | "line"
            | "port"
            | "step"
            | "tier"
            | "version"
            | "ver"
            | "issue"
            | "pr"
    )
}

/// Filters a serialized JSON scope-tag array strictly through `CANONICAL_SCOPE_TAGS`.
pub fn filter_canonical_scope_tags_json(scope_tags_json: &str) -> String {
    let filtered = parse_canonical_scope_tags(scope_tags_json);
    serde_json::to_string(&filtered).unwrap_or_else(|_| r#"["general"]"#.to_string())
}

fn summary_leading_scope_prefix_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"^\s*\[([^\]\r\n]+)(?:\]|\r?\n|\r|$)\s*").unwrap())
}

fn summary_multi_space_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"\s{2,}").unwrap())
}

/// Re-scrubs legacy encrypted `memory_items.search_summary` during Schema v9 -> v10 migration
/// (without row-level scopes). Prefer `scrub_search_summary_for_v10_with_scopes` when row `scope_tags`
/// are available so finance-scoped summaries without a `[finance]` bracket prefix also scrub secondary amounts.
pub fn scrub_search_summary_for_v10(summary: &str) -> String {
    scrub_search_summary_for_v10_with_scopes(summary, &[])
}

/// Re-scrubs legacy encrypted `memory_items.search_summary` during Schema v9 -> v10 migration
/// (and encrypted sync imports) so previously missed unit-less/range/fullwidth/secondary finance amounts,
/// legacy free-text bracketed scope prefixes (e.g. `[finance,orchidmarker]`), and PII are stripped
/// BEFORE recomputing `entities_json` and `memory_fts`.
pub fn scrub_search_summary_for_v10_with_scopes(summary: &str, row_scopes: &[String]) -> String {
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

    // Collapse horizontal whitespace (' ', '\t', NBSP, fullwidth '\u{3000}') before body scrubbing
    // so "My pay\u{3000}～ 9500", "USD    42000", and "My name    is    Alice Chen" scrub identically!
    text = collapse_horizontal_whitespace(&text);

    // Evaluate finance context per paragraph on the collapsed post-prefix body BEFORE phone/currency
    // rules run (so 10-digit amounts like "USD 1000000000" cannot mask out keyword context before
    // secondary scrubbing, while multi-paragraph notes do not bleed finance context across blank lines
    // unless row/prefix scope explicitly forces finance context).
    let force_row_finance = preserved_scopes.iter().any(|s| s == "finance")
        || row_scopes
            .iter()
            .any(|s| s.trim().eq_ignore_ascii_case("finance"));
    let para_finance_context: Vec<bool> = split_paragraphs_with_separators(&text)
        .into_iter()
        .map(|(para, _)| force_row_finance || summary_has_finance_keyword_context(para))
        .collect();
    let any_finance_context = para_finance_context.iter().any(|&v| v);

    if text.contains('@') {
        text = summary_email_re().replace_all(&text, " ").into_owned();
    }
    if text.chars().any(|c| c.is_numeric()) {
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
    // Check `is_numeric()` (NOT ASCII-only `is_ascii_digit()`) so fullwidth digits (`０-９`) are never skipped!
    if text.chars().any(|c| c.is_numeric()) {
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
        if any_finance_context && text.chars().any(|c| c.is_numeric()) {
            let mut rebuilt = String::with_capacity(text.len());
            for (idx, (para, delim)) in split_paragraphs_with_separators(&text)
                .into_iter()
                .enumerate()
            {
                if para_finance_context.get(idx).copied().unwrap_or(false) {
                    let mut p = para.to_string();
                    for _ in 0..4 {
                        let snapshot = p.clone();
                        let next = summary_finance_standalone_num_re()
                            .replace_all(&snapshot, |caps: &regex::Captures<'_>| {
                                let val_m = caps.name("val").unwrap();
                                if is_non_finance_context_number(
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
            text = rebuilt;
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
