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
