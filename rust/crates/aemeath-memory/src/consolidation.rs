use crate::manager::{extract_entities, token_jaccard, CanonicalMemoryManager};
use crate::privacy::PrivacySensitivityClassifier;
use aemeath_core::{MemoryLink, MemorySensitivityTier};
use anyhow::Result;
use chrono::{DateTime, Duration, Utc};
use serde::{Deserialize, Serialize};
use std::collections::{HashMap, HashSet};
use std::sync::Arc;

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct ConsolidationReport {
    pub expired_archived: usize,
    pub duplicates_merged: usize,
    pub decayed_archived: usize,
    pub links_created: usize,
    pub scenes_rebuilt: usize,
    pub audit_rows_pruned: usize,
}

/// AutoDream background memory consolidation & unified transactional V9 `memory_scenes` hygiene.
pub struct MemoryConsolidationService {
    memory: Arc<CanonicalMemoryManager>,
}

impl MemoryConsolidationService {
    pub fn new(memory: Arc<CanonicalMemoryManager>) -> Self {
        Self { memory }
    }

    pub fn run_consolidation(&self) -> Result<ConsolidationReport> {
        self.run_consolidation_at(Utc::now())
    }

    /// Deterministic clock-injectable consolidation pass (100% fixed-clock idempotent).
    pub fn run_consolidation_at(&self, now: DateTime<Utc>) -> Result<ConsolidationReport> {
        let mut report = ConsolidationReport::default();
        let now_iso = now.to_rfc3339();
        let db = self.memory.db();
        let mut active = db.list_active_memories_including_expired()?;

        // 0. Expire TTL / expires_at_utc / valid_until_utc (pinned memories are immune to automatic expiry)
        let mut archived_ids = HashSet::new();
        for item in &active {
            if item.is_pinned {
                continue;
            }
            let expired_explicit = item
                .expires_at_utc
                .as_deref()
                .and_then(|s| DateTime::parse_from_rfc3339(s).ok())
                .map(|dt| dt.with_timezone(&Utc) <= now)
                .unwrap_or(false);
            let expired_valid_until = item
                .valid_until_utc
                .as_deref()
                .and_then(|s| DateTime::parse_from_rfc3339(s).ok())
                .map(|dt| dt.with_timezone(&Utc) <= now)
                .unwrap_or(false);
            let expired_ttl = item
                .ttl_days
                .and_then(|days| {
                    DateTime::parse_from_rfc3339(&item.created_at_utc)
                        .ok()
                        .map(|c| c.with_timezone(&Utc) + Duration::days(days as i64) <= now)
                })
                .unwrap_or(false);

            if expired_explicit || expired_valid_until || expired_ttl {
                let mut updated = item.clone();
                updated.status = "archived".to_string();
                updated.updated_at_utc = now_iso.clone();
                db.upsert_memory_item(&updated)?;
                let _ = db.delete_memory_vectors(&updated.id);
                archived_ids.insert(item.id.clone());
                report.expired_archived += 1;
            }
        }
        active.retain(|m| !archived_ids.contains(&m.id));

        // 1. V9 Strict archival merge guards:
        //    NEVER merge across mismatched sensitivity_tier, scope_tags, polarity, distinct non-empty
        //    memory_key, or double-pinned rows (content_hash for encrypted, Jaccard >= 0.86 for plaintext).
        let mut merged_ids = HashSet::new();
        for i in 0..active.len() {
            if merged_ids.contains(&active[i].id) {
                continue;
            }
            let tier_i = MemorySensitivityTier::parse(&active[i].sensitivity_tier);
            let mut scopes_i =
                PrivacySensitivityClassifier::parse_scope_tags(&active[i].scope_tags);
            scopes_i.sort();
            let key_i = active[i].memory_key.trim();

            for j in (i + 1)..active.len() {
                if merged_ids.contains(&active[j].id) {
                    continue;
                }
                if active[i].is_pinned && active[j].is_pinned {
                    continue; // Never merge two pinned memories
                }
                if active[i].polarity != active[j].polarity {
                    continue; // Never merge differing/opposing polarity
                }
                let tier_j = MemorySensitivityTier::parse(&active[j].sensitivity_tier);
                if tier_i != tier_j {
                    continue; // Never merge across sensitivity tiers (e.g. L0 vs L1/L2)
                }
                let mut scopes_j =
                    PrivacySensitivityClassifier::parse_scope_tags(&active[j].scope_tags);
                scopes_j.sort();
                if scopes_i != scopes_j {
                    continue; // Never merge across mismatched scope_tags
                }
                let key_j = active[j].memory_key.trim();
                if !key_i.is_empty() && !key_j.is_empty() && !key_i.eq_ignore_ascii_case(key_j) {
                    continue; // Never merge distinct explicit slot keys
                }

                let dup_hash = !active[i].content_hash.is_empty()
                    && active[i].content_hash == active[j].content_hash;
                let dup_text = !active[i].is_encrypted
                    && !active[j].is_encrypted
                    && token_jaccard(&active[i].content, &active[j].content) >= 0.86_f64;
                if dup_hash || dup_text {
                    if active[j].is_pinned && !active[i].is_pinned {
                        let mut loser = active[i].clone();
                        loser.status = "archived".to_string();
                        loser.superseded_by_id = active[j].id.clone();
                        loser.updated_at_utc = now_iso.clone();
                        db.upsert_memory_item(&loser)?;
                        let _ = db.delete_memory_vectors(&loser.id);
                        merged_ids.insert(loser.id);
                        report.duplicates_merged += 1;
                        break;
                    }
                    let mut loser = active[j].clone();
                    loser.status = "archived".to_string();
                    loser.superseded_by_id = active[i].id.clone();
                    loser.updated_at_utc = now_iso.clone();
                    db.upsert_memory_item(&loser)?;
                    let _ = db.delete_memory_vectors(&loser.id);
                    merged_ids.insert(loser.id);
                    report.duplicates_merged += 1;
                }
            }
        }
        active.retain(|m| !merged_ids.contains(&m.id));

        // 2. Archive stale low-importance uncited episodic memories (>30d & low FSRS retrievability)
        //    Pinned memories (`is_pinned = 1`) are strictly immune to AutoDream archival!
        let cutoff = now - Duration::days(30);
        let mut decayed_ids = HashSet::new();
        for item in &active {
            if item.is_pinned {
                continue;
            }
            if item.memory_type == "episodic"
                && item.importance <= 0.45_f64
                && item.cited_used_count == 0
                && item.access_count == 0
            {
                if let Ok(created) = DateTime::parse_from_rfc3339(&item.created_at_utc) {
                    let age_days = ((now - created.with_timezone(&Utc)).num_seconds().max(0)
                        as f64)
                        / 86_400.0_f64;
                    let retrievability =
                        1.0_f64 / (1.0_f64 + age_days / item.stability_days.max(1.0_f64));
                    if created.with_timezone(&Utc) < cutoff && retrievability < 0.25_f64 {
                        let mut decayed = item.clone();
                        decayed.status = "archived".to_string();
                        decayed.updated_at_utc = now_iso.clone();
                        db.upsert_memory_item(&decayed)?;
                        let _ = db.delete_memory_vectors(&decayed.id);
                        decayed_ids.insert(item.id.clone());
                        report.decayed_archived += 1;
                    }
                }
            }
        }
        active.retain(|m| !decayed_ids.contains(&m.id));

        // 3. Hardened 1-hop entity graph linking (L0/L1 ONLY — never link L2 or L3 nodes!)
        let mut entity_index: HashMap<String, Vec<String>> = HashMap::new();
        for item in &active {
            let tier = MemorySensitivityTier::parse(&item.sensitivity_tier);
            if tier >= MemorySensitivityTier::L2SensitivePrivate || item.is_encrypted {
                continue;
            }
            let entities = extract_entities(&item.content);
            for ent in entities {
                entity_index.entry(ent).or_default().push(item.id.clone());
            }
        }
        for ids in entity_index.values() {
            if ids.len() >= 2 && ids.len() <= 12 {
                for i in 0..ids.len() {
                    for j in (i + 1)..ids.len() {
                        if let Ok(true) = db.insert_memory_link_if_new(&MemoryLink {
                            id: uuid::Uuid::new_v4().to_string(),
                            source_memory_id: ids[i].clone(),
                            target_memory_id: ids[j].clone(),
                            relation_type: "related_entity".to_string(),
                            weight: 0.6_f64,
                            created_at_utc: now_iso.clone(),
                        }) {
                            report.links_created += 1;
                        }
                    }
                }
            }
        }

        // 4. Unified transactional `memory_scenes` rebuild (shared with `forget_memory_item`):
        //    Re-validates live rows in-tx, caps at <=4 deduplicated members & <=90-char scrubbed bullets,
        //    deletes empty/zombie scenes, and skips identical writes (fixed-clock idempotent!).
        let scene_rep = db.rebuild_all_memory_scenes_transactional(now)?;
        report.scenes_rebuilt = scene_rep.scenes_updated + scene_rep.scenes_deleted;

        // 5. Prune audit_log keeping latest 10,000 rows
        report.audit_rows_pruned = db.prune_audit_logs(10_000)?;
        Ok(report)
    }
}
