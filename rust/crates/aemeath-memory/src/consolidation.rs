use crate::manager::{extract_entities, token_jaccard, CanonicalMemoryManager};
use crate::privacy::PrivacySensitivityClassifier;
use aemeath_core::{MemoryLink, MemorySceneRecord, MemorySensitivityTier};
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

/// AutoDream background memory consolidation & EverMemOS `memory_scenes` clustering.
pub struct MemoryConsolidationService {
    memory: Arc<CanonicalMemoryManager>,
}

impl MemoryConsolidationService {
    pub fn new(memory: Arc<CanonicalMemoryManager>) -> Self {
        Self { memory }
    }

    pub fn run_consolidation(&self) -> Result<ConsolidationReport> {
        let mut report = ConsolidationReport::default();
        let now = Utc::now();
        let now_iso = now.to_rfc3339();
        let db = self.memory.db();
        let mut active = db.list_active_memories_including_expired()?;

        // 0. Expire TTL / expires_at_utc (pinned memories are immune to automatic expiry)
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
            let expired_ttl = item
                .ttl_days
                .and_then(|days| {
                    DateTime::parse_from_rfc3339(&item.created_at_utc)
                        .ok()
                        .map(|c| c.with_timezone(&Utc) + Duration::days(days as i64) <= now)
                })
                .unwrap_or(false);

            if expired_explicit || expired_ttl {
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

        // 1. Privacy-safe & polarity-safe deduplication (content_hash for encrypted, same-polarity Jaccard >= 0.86 for plaintext)
        let mut merged_ids = HashSet::new();
        for i in 0..active.len() {
            if merged_ids.contains(&active[i].id) {
                continue;
            }
            for j in (i + 1)..active.len() {
                if merged_ids.contains(&active[j].id) {
                    continue;
                }
                if active[i].polarity * active[j].polarity < 0 {
                    continue; // Never merge opposing preferences
                }
                let dup_hash = !active[i].content_hash.is_empty()
                    && active[i].content_hash == active[j].content_hash;
                let dup_text = !active[i].is_encrypted
                    && !active[j].is_encrypted
                    && token_jaccard(&active[i].content, &active[j].content) >= 0.86;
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
                    } else if active[j].is_pinned {
                        continue; // Keep both pinned memories intact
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
                && item.importance <= 0.45
                && item.cited_used_count == 0
                && item.access_count == 0
            {
                if let Ok(created) = DateTime::parse_from_rfc3339(&item.created_at_utc) {
                    let age_days = ((now - created.with_timezone(&Utc)).num_seconds().max(0)
                        as f64)
                        / 86_400.0;
                    let retrievability = 1.0 / (1.0 + age_days / item.stability_days.max(1.0));
                    if created.with_timezone(&Utc) < cutoff && retrievability < 0.25 {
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

        // 3. Entity graph linking (1-hop Zettelkasten links)
        let mut entity_index: HashMap<String, Vec<String>> = HashMap::new();
        for item in &active {
            if MemorySensitivityTier::parse(&item.sensitivity_tier)
                == MemorySensitivityTier::L3VaultSecret
            {
                continue;
            }
            let text = if item.is_encrypted {
                &item.search_summary
            } else {
                &item.content
            };
            let entities = extract_entities(text);
            for ent in entities {
                entity_index.entry(ent).or_default().push(item.id.clone());
            }
        }
        for ids in entity_index.values() {
            if ids.len() >= 2 && ids.len() <= 12 {
                for i in 0..ids.len() {
                    for j in (i + 1)..ids.len() {
                        let _ = db.upsert_memory_link(&MemoryLink {
                            id: uuid::Uuid::new_v4().to_string(),
                            source_memory_id: ids[i].clone(),
                            target_memory_id: ids[j].clone(),
                            relation_type: "related_entity".to_string(),
                            weight: 0.6,
                            created_at_utc: now_iso.clone(),
                        });
                        report.links_created += 1;
                    }
                }
            }
        }

        // 4. Rebuild EverMemOS `memory_scenes` (top 6 per scene, scrubbed search_summary for L2, excl. L3)
        let mut by_scene: HashMap<String, Vec<&aemeath_core::CanonicalMemoryItem>> = HashMap::new();
        for item in &active {
            if MemorySensitivityTier::parse(&item.sensitivity_tier)
                == MemorySensitivityTier::L3VaultSecret
            {
                continue;
            }
            let key = if item.scene_key.trim().is_empty() {
                "general_profile".to_string()
            } else {
                item.scene_key.clone()
            };
            by_scene.entry(key).or_default().push(item);
        }

        for (scene_key, mut members) in by_scene {
            members.sort_by(|a, b| b.importance.total_cmp(&a.importance));
            let top: Vec<_> = members.into_iter().take(6).collect();
            let mut max_tier = MemorySensitivityTier::L0General;
            let mut bullets = Vec::new();
            let mut ids = Vec::new();
            let mut primary_scope = "general".to_string();

            for m in &top {
                let tier = MemorySensitivityTier::parse(&m.sensitivity_tier);
                if tier > max_tier {
                    max_tier = tier;
                }
                let scopes = PrivacySensitivityClassifier::parse_scope_tags(&m.scope_tags);
                if let Some(first) = scopes.first() {
                    primary_scope = first.clone();
                }
                let safe_text = if m.is_encrypted {
                    m.search_summary.clone()
                } else {
                    m.content.clone()
                };
                if !safe_text.trim().is_empty() {
                    bullets.push(format!("- {safe_text}"));
                }
                ids.push(m.id.clone());
            }

            let scene = MemorySceneRecord {
                scene_key: scene_key.clone(),
                title: scene_key.replace('_', " "),
                scope_tag: primary_scope,
                max_sensitivity_tier: max_tier.code().to_string(),
                summary_markdown: bullets.join("\n"),
                source_memory_ids_json: serde_json::to_string(&ids)?,
                updated_at_utc: now_iso.clone(),
            };
            db.upsert_memory_scene(&scene)?;
            report.scenes_rebuilt += 1;
        }

        // 5. Prune audit_log keeping latest 10,000 rows
        report.audit_rows_pruned = db.prune_audit_logs(10_000)?;
        Ok(report)
    }
}
