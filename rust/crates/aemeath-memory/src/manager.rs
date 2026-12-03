use crate::crypto::MemoryCryptoService;
use crate::privacy::{
    ContextualIntegrityGate, PreparedMemoryPromptBlock, PrivacySensitivityClassifier,
    ReversiblePseudonymizer,
};
use crate::vector::{detect_text_polarity, MemoryVectorIndexService};
use aemeath_core::{
    compute_normalized_content_hash, AssistantDatabase, CanonicalMemoryItem,
    MemoryEgressDestination, MemoryLink, MemorySensitivityTier,
};
use anyhow::Result;
use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use std::collections::{HashMap, HashSet};
use std::sync::{Arc, Mutex};

/// Canonicalizes high-value single-fact memory slots (`diet.allergy`, `finance.monthly_budget`,
/// `finance.salary`, `location.home`, `identity.name`, `preference.coffee`, `schedule.sleep`)
/// so value updates supersede prior facts cleanly — including encrypted L2 memories.
pub struct SlotKeyResolver;

impl SlotKeyResolver {
    pub fn resolve(content: &str, _category: &str, explicit_key: &str) -> String {
        let trimmed_key = explicit_key.trim();
        if !trimmed_key.is_empty() {
            return trimmed_key.to_lowercase();
        }
        let lower = content.trim().to_lowercase();
        if lower.contains("月预算")
            || lower.contains("每月预算")
            || lower.contains("monthly budget")
        {
            return "finance.monthly_budget".to_string();
        }
        if lower.contains("月薪")
            || lower.contains("年薪")
            || lower.contains("monthly salary")
            || lower.contains("annual salary")
        {
            return "finance.salary".to_string();
        }
        if lower.contains("过敏") || lower.contains("allergic") || lower.contains("allergy") {
            return "diet.allergy".to_string();
        }
        if lower.contains("家庭住址") || lower.contains("住址") || lower.contains("home address")
        {
            return "location.home".to_string();
        }
        if lower.contains("真名叫")
            || lower.contains("真名是")
            || lower.contains("my real name is")
            || lower.contains("my name is")
        {
            return "identity.name".to_string();
        }
        if lower.contains("咖啡")
            || lower.contains("拿铁")
            || lower.contains("美式")
            || lower.contains("coffee")
            || lower.contains("latte")
        {
            return "preference.coffee".to_string();
        }
        if lower.contains("早睡")
            || lower.contains("熬夜")
            || lower.contains("sleep at")
            || lower.contains("wake up")
        {
            return "schedule.sleep".to_string();
        }
        String::new()
    }
}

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

/// V8 Unified Single-Track Memory Manager:
/// - Bi-temporal add/evolve with `SlotKeyResolver`, encrypted-L2 supersession, polarity separation, & anti-echo
/// - Automatic L0-L3 classification, AES-256-GCM AAD v1 L2 encryption, L3 Vault routing
/// - 4-Way RRF hybrid recall with Memory Recall CRAG Abstention Gate
/// - Inverse-degree hub-damped 1-hop Zettelkasten entity graph expansion excluding `supersedes`/`contradicts`
pub struct CanonicalMemoryManager {
    db: Arc<AssistantDatabase>,
    crypto: Arc<MemoryCryptoService>,
    vectors: Arc<MemoryVectorIndexService>,
    active_cache: Mutex<Option<(i64, Arc<Vec<CanonicalMemoryItem>>)>>,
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
            active_cache: Mutex::new(None),
        }
    }

    fn load_active_memories_cached(&self) -> Result<Arc<Vec<CanonicalMemoryItem>>> {
        let dv = self.db.data_version().unwrap_or(0);
        {
            let guard = self.active_cache.lock().unwrap();
            if let Some((cached_dv, items)) = guard.as_ref() {
                if *cached_dv == dv {
                    return Ok(Arc::clone(items));
                }
            }
        }
        let fresh = Arc::new(self.db.list_memories(true)?);
        let mut guard = self.active_cache.lock().unwrap();
        *guard = Some((dv, Arc::clone(&fresh)));
        Ok(fresh)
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

    /// Adds a new memory, reinforces duplicates, bi-temporally supersedes matching keys/slots
    /// (including encrypted L2 updates where `content_hash != old_hash`), encrypts L2 at rest with AAD v1,
    /// redirects L3 to isolated `knowledge_vault`, and updates FTS5 + SQ8 vectors.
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
        let speaker_source = if provenance.to_lowercase().starts_with("assistant") {
            "assistant"
        } else {
            "user"
        };
        self.add_or_evolve_memory_v8(
            content,
            category,
            memory_type,
            memory_key,
            explicit_tier,
            provenance,
            confidence,
            importance,
            speaker_source,
            false,
        )
    }

    /// Full V8 memory insertion/evolution entrypoint with explicit `speaker_source` anti-echo and `is_pinned`.
    #[allow(clippy::too_many_arguments)]
    pub fn add_or_evolve_memory_v8(
        &self,
        content: &str,
        category: &str,
        memory_type: &str,
        memory_key: &str,
        explicit_tier: Option<MemorySensitivityTier>,
        provenance: &str,
        confidence: f64,
        importance: f64,
        speaker_source: &str,
        is_pinned: bool,
    ) -> Result<Option<CanonicalMemoryItem>> {
        let trimmed = content.trim();
        if trimmed.is_empty() {
            return Ok(None);
        }

        // Anti-echo guard: assistant-generated replies must NEVER self-promote into user preferences/beliefs
        if speaker_source.eq_ignore_ascii_case("assistant")
            && matches!(
                (
                    category.to_lowercase().as_str(),
                    memory_type.to_lowercase().as_str()
                ),
                ("preference" | "profile", _) | (_, "belief")
            )
        {
            let _ = self.db.append_audit_log(
                "memory",
                "anti_echo_blocked",
                "blocked",
                "Blocked assistant-authored reply from self-promoting into user preference/belief memory",
            );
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
        let polarity = detect_text_polarity(trimmed);
        let resolved_key = SlotKeyResolver::resolve(trimmed, category, memory_key);
        let safe_summary = if tier == MemorySensitivityTier::L2SensitivePrivate {
            ReversiblePseudonymizer::build_safe_search_summary(trimmed, &classified.scopes)
        } else {
            String::new()
        };

        let active_items = self.db.list_memories(true)?;

        // 1. Exact hash or same-polarity high-Jaccard duplicate reinforcement
        //    (Encrypted L2 rows are NEVER deduplicated by search_summary — only by exact content_hash!)
        for existing in &active_items {
            let same_hash = !content_hash.is_empty() && existing.content_hash == content_hash;
            let same_jaccard = !existing.is_encrypted
                && tier != MemorySensitivityTier::L2SensitivePrivate
                && existing.polarity == polarity
                && token_jaccard(trimmed, &existing.content) >= 0.88;
            if same_hash || same_jaccard {
                let mut updated = existing.clone();
                updated.revision += 1;
                updated.access_count += 1;
                updated.confidence = updated.confidence.max(confidence).min(1.0);
                updated.importance = updated.importance.max(importance).min(1.0);
                if is_pinned {
                    updated.is_pinned = true;
                }
                updated.updated_at_utc = Utc::now().to_rfc3339();
                self.db.upsert_memory_item(&updated)?;
                return Ok(Some(updated));
            }
        }

        let now = Utc::now().to_rfc3339();
        let new_id = uuid::Uuid::new_v4().to_string();
        let scopes_json = serde_json::to_string(&classified.scopes)?;

        // 2. Bi-temporal supersession:
        //    - Matching canonical slot/memory_key with different content_hash, OR
        //    - Encrypted L2 rows sharing identical scrubbed search_summary where content_hash != old_hash!
        let mut superseded_old_ids: Vec<String> = Vec::new();
        for existing in &active_items {
            let same_key =
                !resolved_key.is_empty() && existing.memory_key.eq_ignore_ascii_case(&resolved_key);
            let same_l2_summary = tier == MemorySensitivityTier::L2SensitivePrivate
                && existing.is_encrypted
                && !safe_summary.is_empty()
                && existing.search_summary == safe_summary
                && (existing.memory_key.is_empty()
                    || resolved_key.is_empty()
                    || existing.memory_key.eq_ignore_ascii_case(&resolved_key));
            if (same_key || same_l2_summary) && existing.content_hash != content_hash {
                let mut old = existing.clone();
                old.status = "superseded".to_string();
                old.valid_until_utc = Some(now.clone());
                old.invalidated_at_utc = Some(now.clone());
                old.superseded_by_id = new_id.clone();
                old.updated_at_utc = now.clone();
                self.db.upsert_memory_item(&old)?;
                let _ = self.db.delete_memory_vectors(&old.id);
                superseded_old_ids.push(old.id);
            }
        }

        let entities = extract_entities(trimmed);
        let mut item = CanonicalMemoryItem {
            id: new_id.clone(),
            category: category.to_string(),
            memory_key: resolved_key,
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
            aad_version: 0,
            stability_days: 14.0,
            cited_used_count: 0,
            is_pinned,
            polarity,
            speaker_source: speaker_source.to_string(),
            invalidated_at_utc: None,
        };

        if tier == MemorySensitivityTier::L2SensitivePrivate {
            item = self
                .crypto
                .prepare_for_encrypted_storage(&item, &safe_summary)?;
        }

        self.db.upsert_memory_item(&item)?;
        self.vectors.index_memory_sync(&item)?;

        for old_id in superseded_old_ids {
            let _ = self.db.upsert_memory_link(&MemoryLink {
                id: uuid::Uuid::new_v4().to_string(),
                source_memory_id: new_id.clone(),
                target_memory_id: old_id,
                relation_type: "supersedes".to_string(),
                weight: 0.9,
                created_at_utc: now.clone(),
            });
        }

        Ok(Some(item))
    }

    /// 4-Way RRF Hybrid Recall with Memory Recall CRAG Abstention Gate + Inverse-Degree Hub-Damped
    /// 1-hop entity graph expansion (excluding `supersedes`/`contradicts`).
    pub fn recall_sync(&self, query: &str, top_k: usize) -> Result<RecallResult> {
        let start = std::time::Instant::now();
        let active = self.load_active_memories_cached()?;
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

        let trimmed_query = query.trim();
        let query_lower = trimmed_query.to_lowercase();
        let query_scopes = PrivacySensitivityClassifier::infer_scopes(&query_lower, "");
        let quoted_non_general_scopes: Vec<String> = query_scopes
            .iter()
            .filter(|s| s.as_str() != "general")
            .map(|s| format!("\"{s}\""))
            .collect();
        let query_tokens = if trimmed_query.is_empty() {
            HashSet::new()
        } else {
            tokenize_bilingual(&query_lower)
        };

        // Channel 1: Dense Vector DB (SQ8 SIMD) - weight 0.42
        let vec_hits = self.vectors.search_sync(trimmed_query, 20, 0.15)?;
        // Channel 2: SQLite FTS5 BM25 - weight 0.28
        let fts_hits = self.db.search_memory_fts(trimmed_query, 20)?;

        // Memory Recall CRAG Abstention Gate:
        // When a non-empty query is provided, require at least ONE query-grounded signal
        // (vector hit >= 0.15, FTS5 BM25 hit, lexical relevance >= 0.10, or explicit non-general scope overlap)
        // before cognitive/stability scores can promote a memory!
        let mut grounded_ids: HashSet<&str> = HashSet::new();
        let mut scope_matched_ids: HashSet<&str> = HashSet::new();
        let mut relevance_cache: HashMap<&str, f64> = HashMap::new();

        if !trimmed_query.is_empty() {
            for (id, _) in &vec_hits {
                if let Some(&item) = by_id.get(id.as_str()) {
                    grounded_ids.insert(item.id.as_str());
                }
            }
            for (id, _) in &fts_hits {
                if let Some(&item) = by_id.get(id.as_str()) {
                    grounded_ids.insert(item.id.as_str());
                }
            }
            for (&id, &item) in &by_id {
                let scope_hit = !quoted_non_general_scopes.is_empty()
                    && quoted_non_general_scopes
                        .iter()
                        .any(|qs| item.scope_tags.contains(qs.as_str()));
                if scope_hit {
                    scope_matched_ids.insert(id);
                    grounded_ids.insert(id);
                }
                if grounded_ids.contains(id) {
                    continue;
                }
                let haystack = if item.is_encrypted {
                    &item.search_summary
                } else {
                    &item.content
                };
                let rel = fast_jaccard_with_query_tokens(&query_tokens, haystack);
                if rel >= 0.10 {
                    relevance_cache.insert(id, rel);
                    grounded_ids.insert(id);
                }
            }

            // Abstain cleanly when ZERO memories have any grounded relevance signal
            if grounded_ids.is_empty() {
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
        }

        // Channel 3: FSRS-Aware Stanford Tripartite Cognitive Score - weight 0.22 (grounded candidates only!)
        let now = Utc::now();
        let mut tri_scored: Vec<(&str, f64)> = by_id
            .values()
            .filter(|m| trimmed_query.is_empty() || grounded_ids.contains(m.id.as_str()))
            .map(|m| {
                let score = if trimmed_query.is_empty() {
                    stanford_tripartite_score_with_rel(m, None, now)
                } else {
                    let rel = *relevance_cache.entry(m.id.as_str()).or_insert_with(|| {
                        let haystack = if m.is_encrypted {
                            &m.search_summary
                        } else {
                            &m.content
                        };
                        fast_jaccard_with_query_tokens(&query_tokens, haystack)
                    });
                    stanford_tripartite_score_with_rel(m, Some(rel), now)
                };
                (m.id.as_str(), score)
            })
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

        // Channel 4: Strict Non-General Scope Alignment bonus (+0.08 / (60 + 5))
        for &id in &scope_matched_ids {
            *rrf_scores.entry(id).or_insert(0.0) += 0.08 / (K + 5.0);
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

        // 1-hop entity graph expansion with inverse-degree hub damping (excl. supersedes/contradicts)
        let mut graph_expansions = 0usize;
        if !selected_ids.is_empty() && selected_ids.len() < top_k {
            let seeds: Vec<String> = selected_ids.iter().take(3).cloned().collect();
            let mut damped_candidates: HashMap<String, f64> = HashMap::new();
            for seed in seeds {
                if let Ok(links) = self.db.list_semantic_links_with_degree(&seed) {
                    for (other_id, weight, degree) in links {
                        if by_id.contains_key(other_id.as_str()) && !seen.contains(&other_id) {
                            let damped = weight / (degree.max(1) as f64).sqrt();
                            damped_candidates
                                .entry(other_id)
                                .and_modify(|s| *s = s.max(damped))
                                .or_insert(damped);
                        }
                    }
                }
            }
            let mut sorted_neighbors: Vec<(String, f64)> = damped_candidates.into_iter().collect();
            sorted_neighbors.sort_by(|a, b| b.1.total_cmp(&a.1));
            for (other_id, _) in sorted_neighbors.into_iter().take(2) {
                if selected_ids.len() >= top_k {
                    break;
                }
                if seen.insert(other_id.clone()) {
                    selected_ids.push(other_id);
                    graph_expansions += 1;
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

        // Debounce passive access touches within 30s to avoid unnecessary WAL write lock & cache churn
        let to_touch: Vec<String> = selected_ids
            .iter()
            .filter(|id| {
                by_id
                    .get(id.as_str())
                    .map(|m| {
                        m.access_count == 0
                            || m.last_accessed_utc
                                .as_deref()
                                .and_then(|ts| DateTime::parse_from_rfc3339(ts).ok())
                                .map(|dt| (now - dt.with_timezone(&Utc)).num_seconds() >= 30)
                                .unwrap_or(true)
                    })
                    .unwrap_or(false)
            })
            .cloned()
            .collect();
        let _ = self.db.touch_memory_access(&to_touch);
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
        let mut out = String::from("# Aemeath V8 Unified Memory Export\n\n");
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
    let rel = if query.trim().is_empty() {
        None
    } else {
        let haystack = if item.is_encrypted {
            &item.search_summary
        } else {
            &item.content
        };
        Some(token_jaccard(query, haystack))
    };
    stanford_tripartite_score_with_rel(item, rel, now)
}

fn stanford_tripartite_score_with_rel(
    item: &CanonicalMemoryItem,
    relevance: Option<f64>,
    now: DateTime<Utc>,
) -> f64 {
    let type_floor = match item.memory_type.as_str() {
        "procedural" => 180.0,
        "belief" => 90.0,
        "episodic" => 14.0,
        _ => 30.0,
    };
    let stability_days = item.stability_days.max(type_floor).max(1.0);
    let updated = DateTime::parse_from_rfc3339(&item.updated_at_utc)
        .map(|dt| dt.with_timezone(&Utc))
        .unwrap_or(now);
    let age_days = ((now - updated).num_seconds().max(0) as f64) / 86_400.0;
    let raw_recency = (-std::f64::consts::LN_2 * age_days / stability_days).exp();
    let recency = if item.is_pinned {
        raw_recency.max(0.85)
    } else {
        raw_recency
    };
    let citation_boost = (0.15f64).min(((1.0 + item.cited_used_count.max(0) as f64).ln()) * 0.06);

    match relevance {
        None => 0.45 * recency + 0.40 * item.importance + citation_boost,
        Some(rel) => 0.20 * recency + 0.25 * item.importance + 0.55 * rel + citation_boost,
    }
}

fn fast_jaccard_with_query_tokens(query_tokens: &HashSet<String>, haystack: &str) -> f64 {
    if query_tokens.is_empty() || haystack.trim().is_empty() {
        return 0.0;
    }
    let hay_lower = haystack.to_lowercase();
    if !query_tokens
        .iter()
        .any(|qt| hay_lower.contains(qt.as_str()))
    {
        return 0.0;
    }
    let tb = tokenize_bilingual(&hay_lower);
    if tb.is_empty() {
        return 0.0;
    }
    let inter = query_tokens.intersection(&tb).count() as f64;
    let union = (query_tokens.len() + tb.len()) as f64 - inter;
    if union <= 0.0 {
        0.0
    } else {
        inter / union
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
