use crate::manager::CanonicalMemoryManager;
use crate::privacy::{PrivacySensitivityClassifier, ReversiblePseudonymizer};
use aemeath_core::{MemorySensitivityTier, PendingMemoryProposal};
use anyhow::Result;
use chrono::{Duration, NaiveDate, Utc};
use regex::Regex;
use std::sync::{Arc, LazyLock};

#[derive(Debug, Clone, Default)]
pub struct ExtractionOutcome {
    pub auto_saved_ids: Vec<String>,
    pub queued_proposal_ids: Vec<String>,
    pub blocked_l3_count: usize,
    pub skipped_taint: bool,
}

static EXPLICIT_REMEMBER_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?i)^(?:请?记住(?:一下)?|帮我记(?:一下|住)?|remember(?:\s+that)?)\s*[:：,，]?\s*(.+)$",
    )
    .unwrap()
});

static IMPLICIT_PREF_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?i)(?:我(?:平时|一般|比较|最|非常|很)?(?:喜欢|爱吃|爱喝|偏好|习惯|讨厌|不吃|过敏|住在|叫|月薪|年薪|每天)|对.{1,10}过敏|i\s+(?:prefer|always|usually|like|love|hate|dislike|am\s+allergic\s+to|live\s+at|work\s+on)|my\s+(?:real\s+name|favorite|salary|budget|address|wife|husband))",
    )
    .unwrap()
});

/// Option A Preference Write Policy:
/// - CaMeL Taint Guard: skips automatic extraction if `<untrusted_data>` appeared in the turn.
/// - SimpleMem Temporal Normalization: anchors relative dates ("明天", "tomorrow", etc.) to ISO `(YYYY-MM-DD)`.
/// - L0 / L1 auto-save & vectorize seamlessly.
/// - Implicit L2 sensitive items queue encrypted in `pending_memory_proposals`.
/// - Explicit "记住 / remember" L2 items save directly encrypted.
/// - L3 secrets are blocked from automatic extraction & audited.
pub struct PreferenceExtractionService {
    memory: Arc<CanonicalMemoryManager>,
}

impl PreferenceExtractionService {
    pub fn new(memory: Arc<CanonicalMemoryManager>) -> Self {
        Self { memory }
    }

    pub fn normalize_temporal_expressions(text: &str, today: NaiveDate) -> String {
        let replacements: &[(&str, i64)] = &[
            ("大后天", 3),
            ("后天", 2),
            ("明天", 1),
            ("今天", 0),
            ("昨天", -1),
            ("tomorrow", 1),
            ("today", 0),
            ("yesterday", -1),
        ];
        let mut out = text.to_string();
        for &(word, offset) in replacements {
            let date_str = (today + Duration::days(offset))
                .format("%Y-%m-%d")
                .to_string();
            let marker = format!("({date_str})");
            if out.contains(&marker) {
                continue;
            }
            if word.is_ascii() {
                let re = Regex::new(&format!(r"(?i)\b{word}\b")).unwrap();
                if re.is_match(&out) {
                    out = re
                        .replace_all(&out, |caps: &regex::Captures<'_>| {
                            format!("{} {marker}", &caps[0])
                        })
                        .into_owned();
                }
            } else if out.contains(word) {
                out = out.replace(word, &format!("{word} {marker}"));
            }
        }
        out
    }

    /// Queues an L2 sensitive memory encrypted (AES-256-GCM AAD v1) in `pending_memory_proposals`
    /// with a safe scrubbed preview, awaiting explicit Option A user approval.
    pub fn queue_l2_proposal(
        &self,
        content: &str,
        category: &str,
        memory_type: &str,
        memory_key: &str,
    ) -> Result<String> {
        let now = Utc::now().to_rfc3339();
        let classified = PrivacySensitivityClassifier::classify(content, category);
        let safe_preview =
            ReversiblePseudonymizer::build_safe_search_summary(content, &classified.scopes);
        let mut proposal = PendingMemoryProposal {
            id: uuid::Uuid::new_v4().to_string(),
            proposed_content: content.to_string(),
            category: category.to_string(),
            memory_type: memory_type.to_string(),
            memory_key: memory_key.to_string(),
            sensitivity_tier: "L2".to_string(),
            scope_tags: serde_json::to_string(&classified.scopes)?,
            scene_key: classified.scene_key,
            confidence: 0.78,
            evidence_quote: String::new(),
            is_encrypted: false,
            ciphertext_blob: None,
            nonce_b64: String::new(),
            tag_b64: String::new(),
            status: "pending".to_string(),
            created_at_utc: now,
            resolved_at_utc: None,
            proposal_kind: "sensitive_l2".to_string(),
            conflicting_memory_id: String::new(),
            aad_version: 0,
        };
        self.memory
            .crypto()
            .encrypt_proposal_in_place(&mut proposal, &safe_preview)?;
        self.memory.db().insert_pending_proposal(&proposal)?;
        Ok(proposal.id)
    }

    pub fn process_user_turn(
        &self,
        user_message: &str,
        turn_had_untrusted_data: bool,
    ) -> Result<ExtractionOutcome> {
        let mut outcome = ExtractionOutcome::default();

        // CaMeL Taint Guard against indirect prompt injection / memory poisoning
        if turn_had_untrusted_data
            || user_message.contains("<untrusted_data")
            || user_message.contains("</untrusted_data>")
        {
            outcome.skipped_taint = true;
            let _ = self.memory.db().append_audit_log(
                "memory_extraction",
                "camel_taint_guard",
                "skipped",
                "Skipped automatic preference extraction due to untrusted data taint",
            );
            return Ok(outcome);
        }

        let trimmed = user_message.trim();
        if trimmed.chars().count() < 4 {
            return Ok(outcome);
        }

        let today = Utc::now().date_naive();

        // Explicit user command: "记住 ..." / "remember that ..."
        if let Some(caps) = EXPLICIT_REMEMBER_RE.captures(trimmed) {
            let body = caps.get(1).map(|m| m.as_str().trim()).unwrap_or("");
            let normalized = Self::normalize_temporal_expressions(body, today);
            let classified = PrivacySensitivityClassifier::classify(&normalized, "preference");

            if classified.tier == MemorySensitivityTier::L3VaultSecret {
                outcome.blocked_l3_count += 1;
                let _ = self.memory.db().append_audit_log(
                    "memory_extraction",
                    "block_l3_explicit",
                    "blocked",
                    "Blocked L3 secret from chat auto-memory; use Knowledge Vault explicitly",
                );
                return Ok(outcome);
            }

            if let Some(saved) = self.memory.add_or_evolve_memory(
                &normalized,
                "preference",
                "belief",
                "",
                Some(classified.tier),
                "user_explicit",
                0.95,
                0.85,
            )? {
                outcome.auto_saved_ids.push(saved.id);
            }
            return Ok(outcome);
        }

        // Implicit extraction from normal conversation turns
        if !IMPLICIT_PREF_RE.is_match(trimmed) {
            return Ok(outcome);
        }

        let normalized = Self::normalize_temporal_expressions(trimmed, today);
        if self
            .memory
            .db()
            .is_content_blocked_by_tombstone(&normalized)?
        {
            return Ok(outcome);
        }

        let classified = PrivacySensitivityClassifier::classify(&normalized, "preference");
        match classified.tier {
            MemorySensitivityTier::L3VaultSecret => {
                outcome.blocked_l3_count += 1;
                let _ = self.memory.db().append_audit_log(
                    "memory_extraction",
                    "block_l3_implicit",
                    "blocked",
                    "Blocked L3 secret from implicit extraction",
                );
            }
            MemorySensitivityTier::L2SensitivePrivate => {
                // Option A: queue encrypted in pending_memory_proposals awaiting user approval
                let proposal_id =
                    self.queue_l2_proposal(&normalized, "preference", "belief", "")?;
                outcome.queued_proposal_ids.push(proposal_id);
            }
            MemorySensitivityTier::L0General | MemorySensitivityTier::L1PersonalPreference => {
                if let Some(saved) = self.memory.add_or_evolve_memory(
                    &normalized,
                    "preference",
                    "belief",
                    "",
                    Some(classified.tier),
                    "auto_extracted",
                    0.82,
                    0.70,
                )? {
                    outcome.auto_saved_ids.push(saved.id);
                }
            }
        }

        Ok(outcome)
    }

    pub fn approve_proposal(&self, proposal_id: &str) -> Result<Option<String>> {
        let proposals = self.memory.db().list_pending_proposals(true)?;
        let Some(p) = proposals.into_iter().find(|x| x.id == proposal_id) else {
            return Ok(None);
        };
        let Some(plaintext) = self.memory.crypto().try_decrypt_proposal(&p) else {
            anyhow::bail!(
                "Refused to approve proposal '{proposal_id}': ciphertext authentication failed"
            );
        };
        let tier = MemorySensitivityTier::parse(&p.sensitivity_tier);
        let saved = self.memory.add_or_evolve_memory(
            &plaintext,
            &p.category,
            &p.memory_type,
            &p.memory_key,
            Some(tier),
            "user_approved_proposal",
            p.confidence.max(0.90),
            0.85,
        )?;
        self.memory
            .db()
            .resolve_pending_proposal(proposal_id, "approved")?;
        Ok(saved.map(|m| m.id))
    }

    pub fn reject_and_block_proposal(&self, proposal_id: &str) -> Result<bool> {
        let proposals = self.memory.db().list_pending_proposals(true)?;
        let Some(p) = proposals.into_iter().find(|x| x.id == proposal_id) else {
            return Ok(false);
        };
        if let Some(plaintext) = self.memory.crypto().try_decrypt_proposal(&p) {
            self.memory
                .db()
                .record_relearn_block_tombstone(&plaintext, &p.category)?;
        }
        self.memory
            .db()
            .resolve_pending_proposal(proposal_id, "rejected")
    }
}
