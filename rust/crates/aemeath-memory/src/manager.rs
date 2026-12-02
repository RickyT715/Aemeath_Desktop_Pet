use crate::crypto::MemoryCryptoService;
use crate::privacy::{
    has_scope_overlap, ContextualIntegrityGate, PreparedMemoryPromptBlock,
    PrivacySensitivityClassifier, ReversiblePseudonymizer,
};
use crate::vector::MemoryVectorIndexService;
use aemeath_core::{
    compute_normalized_content_hash, AssistantDatabase, CanonicalMemoryItem,
    MemoryEgressDestination, MemoryLink, MemorySensitivityTier,
};
use anyhow::Result;
use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use std::collections::{HashMap, HashSet};
use std::sync::Arc;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct MemoryRecallTelemetry {
    pub vector_hits: usize,
    pub fts_hits: usize,
    pub tripartite_hits: usize,
    pub graph_expansions: usize,
    pub embedding_model: String,
    pub latency_us: u64,
}

#[derive(Debug, Clone)]
pub struct RecallResult {
    pub items: Vec<CanonicalMemoryItem>,
    pub telemetry: MemoryRecallTelemetry,
}

/// V7 Unified Single-Track Memory Manager:
/// - Bi-temporal add/evolve with deduplication & supersession
/// - Automatic L0-L3 classification, AES-256-GCM L2 encryption, L3 Vault routing
/// - 4-Way RRF hybrid recall (0.42 Vector DB + 0.28 FTS5 + 0.22 Stanford Tripartite + 0.08 Scope Alignment)
/// - 1-hop Zettelkasten entity graph expansion
pub struct CanonicalMemoryManager {
    db: Arc<AssistantDatabase>,
    crypto: Arc<MemoryCryptoService>,
    vectors: Arc<MemoryVectorIndexService>,
}

impl CanonicalMemoryManager {
    pub fn new(
        db: Arc<AssistantDatabase>,
        crypto: Arc<MemoryCryptoService>,
        vectors: Arc<MemoryVectorIndexService>,
    ) -> Self {
        Self {
            db,
            crypto,
            vectors,
        }
    }

    pub fn db(&self) -> &Arc<AssistantDatabase> {
        &self.db
    }

    pub fn crypto(&self) -> &Arc<MemoryCryptoService> {
        &self.crypto
    }

    pub fn vectors(&self) -> &Arc<MemoryVectorIndexService> {
        &self.vectors
    }

    /// Adds a new memory, reinforces duplicates, bi-temporally supersedes matching keys,
    /// encrypts L2 at rest, redirects L3 to isolated `knowledge_vault`, and updates FTS5 + SQ8 vectors.
    #[allow(clippy::too_many_arguments)]
    pub fn add_or_evolve_memory(
        &self,
        content: &str,
        category: &str,
        memory_type: &str,
        memory_key: &str,
        explicit_tier: Option<MemorySensitivityTier>,
        provenance: &str,
        confidence: f64,
        importance: f64,
    ) -> Result<Option<CanonicalMemoryItem>> {
        let trimmed = content.trim();
        if trimmed.is_empty() {
            return Ok(None);
        }

        // Tombstone guard (cryptographic hash + normalized text)
        if self.db.is_content_blocked_by_tombstone(trimmed)? {
            let _ = self.db.append_audit_log(
                "memory",
                "add_blocked_tombstone",
                "blocked",
                "Blocked re-learning forgotten memory via tombstone",
            );
            return Ok(None);
        }

        let classified = PrivacySensitivityClassifier::classify(trimmed, category);
        let tier = explicit_tier.unwrap_or(classified.tier);

        // L3 Vault secrets NEVER enter memory_items, FTS5, or memory_vectors
        if tier == MemorySensitivityTier::L3VaultSecret {
            let title = if !memory_key.trim().is_empty() {
                memory_key.to_string()
            } else {
                format!("Vault Secret ({category})")
            };
            let entry = self.crypto.create_vault_entry(&title, category, trimmed)?;
            self.db.upsert_vault_entry(&entry)?;
            let _ = self.db.append_audit_log(
                "memory",
                "redirect_l3_vault",
                "isolated",
                &format!("Stored secret in isolated knowledge_vault id={}", entry.id),
            );
            return Ok(None);
        }

        let content_hash = compute_normalized_content_hash(trimmed);
        let active_items = self.db.list_memories(true)?;

        // 1. Exact hash or high-Jaccard duplicate reinforcement
        for existing in &active_items {
            let same_hash = !content_hash.is_empty() && existing.content_hash == content_hash;
            let same_jaccard =
                !existing.is_encrypted && token_jaccard(trimmed, &existing.content) >= 0.88;
            if same_hash || same_jaccard {
                let mut updated = existing.clone();
                updated.revision += 1;
                updated.access_count += 1;
                updated.confidence = updated.confidence.max(confidence).min(1.0);
                updated.importance = updated.importance.max(importance).min(1.0);
                updated.updated_at_utc = Utc::now().to_rfc3339();
                self.db.upsert_memory_item(&updated)?;
                return Ok(Some(updated));
            }
        }

        let now = Utc::now().to_rfc3339();
        let new_id = uuid::Uuid::new_v4().to_string();
        let scopes_json = serde_json::to_string(&classified.scopes)?;

        // 2. Bi-temporal supersession for same non-empty memory_key
        let mut superseded_old_id: Option<String> = None;
        if !memory_key.trim().is_empty() {
            for existing in &active_items {
                if existing.memory_key.eq_ignore_ascii_case(memory_key.trim()) {
                    let mut old = existing.clone();
                    old.status = "superseded".to_string();
                    old.valid_until_utc = Some(now.clone());
                    old.superseded_by_id = new_id.clone();
                    old.updated_at_utc = now.clone();
                    self.db.upsert_memory_item(&old)?;
                    let _ = self.db.delete_memory_vectors(&old.id);
                    superseded_old_id = Some(old.id);
                }
            }
        }

        let entities = extract_entities(trimmed);
        let mut item = CanonicalMemoryItem {
            id: new_id.clone(),
            category: category.to_string(),
            memory_key: memory_key.trim().to_string(),
            content: trimmed.to_string(),
            confidence: confidence.clamp(0.1, 1.0),
            provenance: provenance.to_string(),
            revision: 1,
            status: "active".to_string(),
            prevent_relearn: false,
            expires_at_utc: None,
            created_at_utc: now.clone(),
            updated_at_utc: now.clone(),
            valid_from_utc: now.clone(),
            valid_until_utc: None,
            superseded_by_id: String::new(),
            memory_type: memory_type.to_string(),
            importance: importance.clamp(0.1, 1.0),
            access_count: 0,
            last_accessed_utc: None,
            entities_json: serde_json::to_string(&entities)?,
            sensitivity_tier: tier.code().to_string(),
            scope_tags: scopes_json,
            scene_key: classified.scene_key,
            is_encrypted: false,
            ciphertext_blob: None,
            nonce_b64: String::new(),
            tag_b64: String::new(),
            search_summary: String::new(),
            evidence_quote: String::new(),
            content_hash,
            ttl_days: None,
        };

        if tier == MemorySensitivityTier::L2SensitivePrivate {
            let safe_summary =
                ReversiblePseudonymizer::build_safe_search_summary(trimmed, &classified.scopes);
            item = self
                .crypto
                .prepare_for_encrypted_storage(&item, &safe_summary)?;
        }

        self.db.upsert_memory_item(&item)?;
        self.vectors.index_memory_sync(&item)?;

        if let Some(old_id) = superseded_old_id {
            let _ = self.db.upsert_memory_link(&MemoryLink {
                id: uuid::Uuid::new_v4().to_string(),
                source_memory_id: new_id,
                target_memory_id: old_id,
                relation_type: "supersedes".to_string(),
                weight: 0.9,
                created_at_utc: now,
            });
        }

        Ok(Some(item))
    }

    /// 4-Way RRF Hybrid Recall (sync fast path using local SQ8 SIMD + FTS5 + Stanford Tripartite + Scope Alignment + 1-hop links).
    pub fn recall_sync(&self, query: &str, top_k: usize) -> Result<RecallResult> {
        let start = std::time::Instant::now();
        let active = self.db.list_memories(true)?;
        if active.is_empty() {
            return Ok(RecallResult {
                items: Vec::new(),
                telemetry: MemoryRecallTelemetry {
                    vector_hits: 0,
                    fts_hits: 0,
                    tripartite_hits: 0,
                    graph_expansions: 0,
                    embedding_model: self.vectors.active_model_id().to_string(),
                    latency_us: start.elapsed().as_micros() as u64,
                },
            });
        }

        let by_id: HashMap<&str, &CanonicalMemoryItem> = active
            .iter()
            .filter(|m| {
                MemorySensitivityTier::parse(&m.sensitivity_tier)
                    != MemorySensitivityTier::L3VaultSecret
            })
            .map(|m| (m.id.as_str(), m))
            .collect();

        let query_scopes = PrivacySensitivityClassifier::infer_scopes(&query.to_lowercase(), "");

        // Channel 1: Dense Vector DB (SQ8 SIMD) - weight 0.42
        let vec_hits = self.vectors.search_sync(query, 20, 0.08)?;
        // Channel 2: SQLite FTS5 BM25 - weight 0.28
        let fts_hits = self.db.search_memory_fts(query, 20)?;
        // Channel 3: Stanford Tripartite Cognitive Score - weight 0.22
        let now = Utc::now();
        let mut tri_scored: Vec<(&str, f64)> = by_id
            .values()
            .map(|m| (m.id.as_str(), stanford_tripartite_score(m, query, now)))
            .collect();
        tri_scored.sort_by(|a, b| b.1.total_cmp(&a.1));
        tri_scored.truncate(20);

        const K: f64 = 60.0;
        let mut rrf_scores: HashMap<&str, f64> = HashMap::new();

        for (rank, (id, _)) in vec_hits.iter().enumerate() {
            if let Some(&item) = by_id.get(id.as_str()) {
                *rrf_scores.entry(item.id.as_str()).or_insert(0.0) +=
                    0.42 / (K + (rank + 1) as f64);
            }
        }
        for (rank, (id, _)) in fts_hits.iter().enumerate() {
            if let Some(&item) = by_id.get(id.as_str()) {
                *rrf_scores.entry(item.id.as_str()).or_insert(0.0) +=
                    0.28 / (K + (rank + 1) as f64);
            }
        }
        for (rank, (id, _)) in tri_scored.iter().enumerate() {
            *rrf_scores.entry(id).or_insert(0.0) += 0.22 / (K + (rank + 1) as f64);
        }

        // Channel 4: SimpleMem Scope Alignment bonus (+0.08 / (60 + 5))
        if !query_scopes.is_empty() {
            for (&id, &item) in &by_id {
                let item_scopes = PrivacySensitivityClassifier::parse_scope_tags(&item.scope_tags);
                if has_scope_overlap(&item_scopes, &query_scopes) {
                    *rrf_scores.entry(id).or_insert(0.0) += 0.08 / (K + 5.0);
                }
            }
        }

        let mut ranked: Vec<(&str, f64)> = rrf_scores.into_iter().collect();
        ranked.sort_by(|a, b| b.1.total_cmp(&a.1));

        let primary_limit = if top_k > 3 { top_k - 2 } else { top_k };
        let mut selected_ids: Vec<String> = Vec::with_capacity(top_k);
        let mut seen: HashSet<String> = HashSet::new();

        for (id, _) in ranked.iter().take(primary_limit) {
            if seen.insert((*id).to_string()) {
                selected_ids.push((*id).to_string());
            }
        }

        // 1-hop entity graph expansion (up to 2 slots)
        let mut graph_expansions = 0usize;
        if selected_ids.len() < top_k {
            let seeds: Vec<String> = selected_ids.iter().take(3).cloned().collect();
            for seed in seeds {
                if selected_ids.len() >= top_k {
                    break;
                }
                if let Ok(links) = self.db.list_linked_memory_ids(&seed) {
                    for (other_id, _) in links {
                        if selected_ids.len() >= top_k {
                            break;
                        }
                        if by_id.contains_key(other_id.as_str()) && seen.insert(other_id.clone()) {
                            selected_ids.push(other_id);
                            graph_expansions += 1;
                        }
                    }
                }
            }
        }

        // Fill remaining slots from ranked list
        for (id, _) in ranked {
            if selected_ids.len() >= top_k {
                break;
            }
            if seen.insert(id.to_string()) {
                selected_ids.push(id.to_string());
            }
        }

        let _ = self.db.touch_memory_access(&selected_ids);
        let items: Vec<CanonicalMemoryItem> = selected_ids
            .iter()
            .filter_map(|id| by_id.get(id.as_str()).map(|m| (*m).clone()))
            .collect();

        Ok(RecallResult {
            items,
            telemetry: MemoryRecallTelemetry {
                vector_hits: vec_hits.len(),
                fts_hits: fts_hits.len(),
                tripartite_hits: tri_scored.len(),
                graph_expansions,
                embedding_model: self.vectors.active_model_id().to_string(),
                latency_us: start.elapsed().as_micros() as u64,
            },
        })
    }

    /// Recalls and runs Nissenbaum Contextual Integrity Gate + Option B Pseudonymizer for a target destination.
    pub fn recall_for_destination(
        &self,
        query: &str,
        top_k: usize,
        destination: MemoryEgressDestination,
        is_work_mode: bool,
    ) -> Result<(PreparedMemoryPromptBlock, MemoryRecallTelemetry)> {
        let recall = self.recall_sync(query, top_k)?;
        let query_scopes = PrivacySensitivityClassifier::infer_scopes(&query.to_lowercase(), "");
        let scenes = self.db.list_memory_scenes().unwrap_or_default();
        let block = ContextualIntegrityGate::format_for_destination(
            &recall.items,
            destination,
            Some(&self.crypto),
            Some(&query_scopes),
            is_work_mode,
            &scenes,
        );
        Ok((block, recall.telemetry))
    }

    /// Exports active memories to portable `MEMORY.md` (with masked L2 summaries unless explicitly revealed).
    pub fn export_memory_markdown(&self, reveal_l2: bool) -> Result<String> {
        let items = self.db.list_memories(true)?;
        let mut out = String::from("# Aemeath V7 Unified Memory Export\n\n");
        for item in &items {
            let text = if item.is_encrypted {
                if reveal_l2 {
                    self.crypto.resolve_plaintext_content(item)
                } else {
                    format!("[L2 Encrypted] {}", item.search_summary)
                }
            } else {
                item.content.clone()
            };
            out.push_str(&format!(
                "- **[{} | {} | {}]** {}\n",
                item.sensitivity_tier, item.category, item.memory_type, text
            ));
        }
        Ok(out)
    }
}

pub fn stanford_tripartite_score(
    item: &CanonicalMemoryItem,
    query: &str,
    now: DateTime<Utc>,
) -> f64 {
    let half_life_days = match item.memory_type.as_str() {
        "procedural" => 180.0,
        "belief" => 120.0,
        "episodic" => 14.0,
        _ => 90.0,
    };
    let updated = DateTime::parse_from_rfc3339(&item.updated_at_utc)
        .map(|dt| dt.with_timezone(&Utc))
        .unwrap_or(now);
    let age_days = ((now - updated).num_seconds().max(0) as f64) / 86_400.0;
    let recency = (-std::f64::consts::LN_2 * age_days / half_life_days).exp();
    let access_boost = (0.15f64).min(((1.0 + item.access_count.max(0) as f64).ln()) * 0.05);

    if query.trim().is_empty() {
        0.45 * recency + 0.40 * item.importance + access_boost
    } else {
        let haystack = if item.is_encrypted {
            &item.search_summary
        } else {
            &item.content
        };
        let relevance = token_jaccard(query, haystack);
        0.20 * recency + 0.25 * item.importance + 0.55 * relevance + access_boost
    }
}

pub fn token_jaccard(a: &str, b: &str) -> f64 {
    let ta = tokenize_bilingual(a);
    let tb = tokenize_bilingual(b);
    if ta.is_empty() || tb.is_empty() {
        return 0.0;
    }
    let inter = ta.intersection(&tb).count() as f64;
    let union = ta.union(&tb).count() as f64;
    if union == 0.0 {
        0.0
    } else {
        inter / union
    }
}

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

pub fn extract_entities(text: &str) -> Vec<String> {
    let mut entities: Vec<String> = tokenize_bilingual(text)
        .into_iter()
        .filter(|t| t.chars().count() >= 2)
        .take(12)
        .collect();
    entities.sort();
    entities
}
