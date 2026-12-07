use aemeath_core::{
    AssistantDatabase, ConversationMessage, MemoryEgressDestination, MemorySensitivityTier,
    ThreadCompaction,
};
use aemeath_memory::{PrivacySensitivityClassifier, PseudonymMap, ReversiblePseudonymizer};
use anyhow::Result;
use chrono::Utc;
use regex::Regex;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::path::Path;
use std::sync::{Arc, LazyLock};

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ContextBudgetSnapshot {
    pub stable_prefix_hash: String,
    pub prefix_tokens: usize,
    pub history_tokens: usize,
    pub total_tokens: usize,
    pub budget_tokens: usize,
    pub utilization_ratio: f64,
    pub should_auto_compact: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct BuiltContextWindow {
    pub system_prefix: String,
    pub messages: Vec<(String, String)>, // (role, content)
    pub budget: ContextBudgetSnapshot,
}

/// CJK-aware token estimator (`0.72` per CJK char, `0.26` per ASCII char).
pub use aemeath_core::estimate_tokens;

static UNTRUSTED_TAG_RE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?i)<\s*(/?)\s*untrusted_data\b[^>]*>").unwrap());
static CONTEXT_TAG_RE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?i)<\s*(/?)\s*aemeath_context\b[^>]*>").unwrap());
static USER_MSG_TAG_RE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?i)<\s*(/?)\s*user_message\b[^>]*>").unwrap());

/// Sanitizes untrusted text to prevent case-insensitive or attribute-bearing delimiter breakout
/// attacks against `<untrusted_data>`, `<aemeath_context>`, and `<user_message>` tags.
pub fn sanitize_untrusted_delimiters(text: &str) -> String {
    let s = UNTRUSTED_TAG_RE.replace_all(text, "[$1untrusted_data]");
    let s = CONTEXT_TAG_RE.replace_all(&s, "[$1aemeath_context]");
    USER_MSG_TAG_RE
        .replace_all(&s, "[$1user_message]")
        .into_owned()
}

/// Wraps untrusted external tool/web/RAG data using Spotlighting delimiters bound to a
/// per-call randomized 64-bit hex nonce (`<untrusted_data source="..." nonce="...">`).
pub fn wrap_untrusted_data(source_label: &str, content: &str) -> String {
    let safe_source: String = source_label
        .chars()
        .filter(|c| c.is_ascii_alphanumeric() || matches!(c, '_' | '-' | '.'))
        .collect();
    let nonce_full = uuid::Uuid::new_v4().simple().to_string();
    let nonce = &nonce_full[..16];
    let safe = sanitize_untrusted_delimiters(content);
    format!(
        "<untrusted_data source=\"{safe_source}\" nonce=\"{nonce}\">\n{safe}\n</untrusted_data nonce=\"{nonce}\">"
    )
}

/// Context Engineering engine:
/// - Byte-stable KV-cache prefix with SHA-256[..16] fingerprint
/// - Tier-1 observation masking (>3 turns old & >480 chars) + Head+Tail disk offload (>6,000 chars)
/// - Tier-2 non-destructive `/compact` 6-slot anchored summary persisted in `thread_compactions`
pub struct ContextWindowManager {
    db: Arc<AssistantDatabase>,
    budget_tokens: usize,
}

impl ContextWindowManager {
    pub fn new(db: Arc<AssistantDatabase>, budget_tokens: usize) -> Self {
        Self {
            db,
            budget_tokens: budget_tokens.max(2048),
        }
    }

    pub fn build_window(
        &self,
        thread_id: &str,
        stable_system_prefix: &str,
        scratch_root: Option<&Path>,
    ) -> Result<BuiltContextWindow> {
        self.build_window_for_destination(
            thread_id,
            stable_system_prefix,
            scratch_root,
            MemoryEgressDestination::CloudLlm,
            false,
        )
    }

    /// Builds a destination-aware, Work-Mode-isolated context window:
    /// - Replays thread compaction summaries with `role: "user"` wrapped in a randomized 64-bit
    ///   Spotlighting nonce (NEVER `role: "system"`!).
    /// - For Cloud LLM / Antigravity / Work Mode, reads `llm_safe_content` (pre-restore Option B text),
    ///   pseudonymizes legacy rows lacking `llm_safe_content`, and redacts non-work L2 prior turns under Work Mode!
    /// - In `/incognito` threads (or incognito messages), NEVER writes offloaded payloads to `thread_scratch/` on disk.
    pub fn build_window_for_destination(
        &self,
        thread_id: &str,
        stable_system_prefix: &str,
        scratch_root: Option<&Path>,
        destination: MemoryEgressDestination,
        is_work_mode: bool,
    ) -> Result<BuiltContextWindow> {
        self.build_window_with_options(
            thread_id,
            stable_system_prefix,
            scratch_root,
            destination,
            is_work_mode,
            false,
        )
    }

    /// Destination-aware context window builder with explicit `is_incognito` latch.
    /// When `is_incognito` is true (or the thread/message is marked incognito), oversized payloads
    /// are strictly truncated in RAM with ZERO files or directories created under `thread_scratch/`.
    pub fn build_window_with_options(
        &self,
        thread_id: &str,
        stable_system_prefix: &str,
        scratch_root: Option<&Path>,
        destination: MemoryEgressDestination,
        is_work_mode: bool,
        is_incognito: bool,
    ) -> Result<BuiltContextWindow> {
        let prefix_hash =
            hex::encode(Sha256::digest(stable_system_prefix.as_bytes()))[..16].to_string();
        let prefix_tokens = estimate_tokens(stable_system_prefix);

        let thread_is_incognito = is_incognito
            || self
                .db
                .get_thread(thread_id)?
                .map(|t| t.is_incognito)
                .unwrap_or(false);
        let all_msgs = self.db.list_messages(thread_id)?;
        let compaction = self.db.get_thread_compaction(thread_id)?;

        let use_safe_history = is_work_mode
            || !matches!(
                destination,
                MemoryEgressDestination::LocalUi | MemoryEgressDestination::LocalOllama
            );
        let mut history_map = PseudonymMap::default();
        let mut messages = Vec::new();
        let mut start_idx = 0usize;

        if let Some(comp) = &compaction {
            if !comp.summary_markdown.trim().is_empty() {
                let safe_summary = if use_safe_history {
                    sanitize_history_for_egress(
                        &comp.summary_markdown,
                        is_work_mode,
                        &mut history_map,
                    )
                } else {
                    comp.summary_markdown.clone()
                };
                // System prompt de-escalation: NEVER inject thread compaction as `role: "system"`!
                let wrapped = wrap_untrusted_data(
                    "thread_compaction",
                    &format!("## Compacted Conversation Summary\n{safe_summary}"),
                );
                messages.push(("user".to_string(), wrapped));
                if let Some(pos) = all_msgs
                    .iter()
                    .position(|m| m.id == comp.compacted_up_to_message_id)
                {
                    start_idx = pos + 1;
                }
            }
        }

        let recent_slice = &all_msgs[start_idx..];
        let total_recent = recent_slice.len();
        for (idx, msg) in recent_slice.iter().enumerate() {
            let age_from_end = total_recent.saturating_sub(1 + idx);
            let is_latest_user_turn = idx + 1 == total_recent && msg.role == "user";

            let mut body = if use_safe_history && !is_latest_user_turn {
                let candidate = if !msg.llm_safe_content.trim().is_empty() {
                    msg.llm_safe_content.as_str()
                } else {
                    msg.content.as_str()
                };
                let safe = sanitize_history_for_egress(candidate, is_work_mode, &mut history_map);
                // Also verify Work Mode against original content in case prior Home-mode turn carried L2
                if is_work_mode && is_non_work_sensitive(&msg.content) {
                    "[Redacted non-work sensitive history in Work Mode]".to_string()
                } else {
                    safe
                }
            } else if use_safe_history {
                if !msg.llm_safe_content.trim().is_empty() {
                    msg.llm_safe_content.clone()
                } else {
                    ReversiblePseudonymizer::pseudonymize(&msg.content, &mut history_map)
                }
            } else {
                msg.content.clone()
            };

            let orig_char_count = body.chars().count();
            let msg_incognito = thread_is_incognito || msg.is_incognito;
            // Tier-1 Head+Tail offload for oversized messages (>6000 chars):
            // V9 Security: NEVER create `thread_scratch/` files on disk when incognito!
            if orig_char_count > 6000 {
                if !msg_incognito {
                    if let Some(root) = scratch_root {
                        let dir = root.join("thread_scratch").join(thread_id);
                        let _ = std::fs::create_dir_all(&dir);
                        let file_path = dir.join(format!("{}.txt", msg.id));
                        let _ = std::fs::write(&file_path, &body);
                    }
                }
                let head: String = body.chars().take(1800).collect();
                let tail: String = body
                    .chars()
                    .rev()
                    .take(800)
                    .collect::<Vec<_>>()
                    .into_iter()
                    .rev()
                    .collect();
                if msg_incognito {
                    body =
                        format!("{head}\n...[truncated {orig_char_count} chars in RAM]...\n{tail}");
                } else {
                    body = format!("{head}\n...[offloaded {orig_char_count} chars]...\n{tail}");
                }
            } else if age_from_end > 3 && orig_char_count > 480 && msg.role == "tool" {
                // Tier-1 observation masking for older verbose tool outputs
                let preview: String = body.chars().take(240).collect();
                body = format!("{preview}... [masked older observation]");
            }

            messages.push((msg.role.clone(), body));
        }

        let history_tokens: usize = messages.iter().map(|(_, c)| estimate_tokens(c)).sum();
        let total_tokens = prefix_tokens + history_tokens;
        let utilization_ratio = (total_tokens as f64) / (self.budget_tokens as f64);

        Ok(BuiltContextWindow {
            system_prefix: stable_system_prefix.to_string(),
            messages,
            budget: ContextBudgetSnapshot {
                stable_prefix_hash: prefix_hash,
                prefix_tokens,
                history_tokens,
                total_tokens,
                budget_tokens: self.budget_tokens,
                utilization_ratio,
                should_auto_compact: utilization_ratio >= 0.80,
            },
        })
    }

    /// Tier-2 non-destructive `/compact` generating a 6-slot Factory.ai anchored summary
    /// strictly from `llm_safe_content` (or pseudonymized fallback) so restored L2 never enters compactions.
    pub fn compact_thread(&self, thread_id: &str) -> Result<ThreadCompaction> {
        let msgs = self.db.list_messages(thread_id)?;
        let prev = self.db.get_thread_compaction(thread_id)?;
        let prev_count = prev.as_ref().map(|p| p.compaction_count).unwrap_or(0);

        let keep_tail = 4usize;
        let compact_end = msgs.len().saturating_sub(keep_tail);
        let to_compact: &[ConversationMessage] = if compact_end > 0 {
            &msgs[..compact_end]
        } else {
            &msgs[..]
        };

        let mut compact_map = PseudonymMap::default();
        let safe_texts: Vec<String> = to_compact
            .iter()
            .map(|m| {
                let base = if !m.llm_safe_content.trim().is_empty() {
                    m.llm_safe_content.as_str()
                } else {
                    m.content.as_str()
                };
                ReversiblePseudonymizer::pseudonymize(base, &mut compact_map)
            })
            .collect();

        let original_tokens: i64 = safe_texts.iter().map(|t| estimate_tokens(t) as i64).sum();

        let mut user_goals = Vec::new();
        let mut decisions = Vec::new();
        let mut open_items = Vec::new();
        for (m, safe_text) in to_compact.iter().zip(safe_texts.iter()) {
            let line: String = safe_text
                .lines()
                .next()
                .unwrap_or("")
                .chars()
                .take(120)
                .collect();
            if line.trim().is_empty() {
                continue;
            }
            if m.role == "user" {
                user_goals.push(line);
            } else if line.contains("?") || line.contains("？") || line.contains("TODO") {
                open_items.push(line);
            } else {
                decisions.push(line);
            }
        }
        user_goals.truncate(6);
        decisions.truncate(6);
        open_items.truncate(4);

        let summary_md = format!(
            "- **Session Intent**: {}\n- **Key Decisions & Findings**: {}\n- **Open Questions / Next Steps**: {}\n- **Compacted Turns**: {}",
            if user_goals.is_empty() { "General assistance".to_string() } else { user_goals.join("; ") },
            if decisions.is_empty() { "Ongoing conversation".to_string() } else { decisions.join("; ") },
            if open_items.is_empty() { "None".to_string() } else { open_items.join("; ") },
            to_compact.len(),
        );

        let compacted_tokens = estimate_tokens(&summary_md) as i64;
        let last_id = to_compact.last().map(|m| m.id.clone()).unwrap_or_default();

        let summary_json = serde_json::json!({
            "intent": user_goals,
            "decisions": decisions,
            "open_items": open_items,
            "compacted_turns": to_compact.len()
        })
        .to_string();

        let record = ThreadCompaction {
            thread_id: thread_id.to_string(),
            compacted_up_to_message_id: last_id,
            summary_json,
            summary_markdown: summary_md,
            original_token_estimate: original_tokens,
            compacted_token_estimate: compacted_tokens,
            compaction_count: prev_count + 1,
            updated_at_utc: Utc::now().to_rfc3339(),
        };
        self.db.upsert_thread_compaction(&record)?;
        Ok(record)
    }
}

fn sanitize_history_for_egress(text: &str, is_work_mode: bool, map: &mut PseudonymMap) -> String {
    let scrubbed = ReversiblePseudonymizer::pseudonymize(text, map);
    if is_work_mode
        && (contains_option_b_placeholder(text)
            || contains_option_b_placeholder(&scrubbed)
            || is_non_work_sensitive(text)
            || is_non_work_sensitive(&scrubbed))
    {
        return "[Redacted non-work sensitive history in Work Mode]".to_string();
    }
    scrubbed
}

fn contains_option_b_placeholder(text: &str) -> bool {
    const MARKERS: &[&str] = &[
        "[PERSON_",
        "[ADDRESS_",
        "[AMOUNT_",
        "[CONTACT_",
        "[ORG_",
        "[PHONE_",
        "[EMAIL_",
        "[ID_",
        "[CARD_",
    ];
    MARKERS.iter().any(|m| text.contains(m))
}

fn is_non_work_sensitive(text: &str) -> bool {
    let classified = PrivacySensitivityClassifier::classify(text, "");
    classified.tier >= MemorySensitivityTier::L2SensitivePrivate
}
