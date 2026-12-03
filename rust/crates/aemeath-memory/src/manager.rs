use crate::crypto::MemoryCryptoService;
use crate::privacy::{
    ContextualIntegrityGate, PreparedMemoryPromptBlock, PrivacySensitivityClassifier,
    ReversiblePseudonymizer,
};
use crate::vector::{detect_text_polarity, MemoryVectorIndexService};
use aemeath_core::{
    compute_normalized_content_hash, AssistantDatabase, CanonicalMemoryItem,
    MemoryEgressDestination, MemorySensitivityTier, PendingMemoryProposal,
};
use anyhow::Result;
use chrono::{DateTime, Utc};
use regex::Regex;
use serde::{Deserialize, Serialize};
use std::collections::{HashMap, HashSet};
use std::sync::{Arc, LazyLock, Mutex};

static ZH_ALLERGY_TARGET_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"对([^，,。；;！!？?\s]{1,16}?)(?:严重|非常|轻微|有点|高度)?过敏").unwrap()
});
static ZH_ALLERGY_PREFIX_RE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"([^，,。；;！!？?\s]{1,12}?)过敏").unwrap());
static EN_ALLERGIC_TO_RE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?i)\ballergic\s+to\s+([a-z0-9][a-z0-9\-]{1,24})\b").unwrap());
static EN_ALLERGY_MOD_RE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?i)\b([a-z0-9][a-z0-9\-]{1,24})\s+allergy\b").unwrap());

/// Canonicalizes high-value memory slots (`diet.allergy.<item_slug>`, `finance.monthly_budget`,
/// `finance.salary`, `location.home`, `identity.name`, `preference.coffee`, `schedule.sleep`)
/// so single-value updates supersede cleanly while distinct allergens coexist!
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
            if let Some(slug) = extract_allergy_slug(content.trim()) {
                return format!("diet.allergy.{slug}");
            }
            return String::new();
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

    /// Returns `true` when content mentions an allergy/过敏 but no specific allergen item could be extracted.
    pub fn is_generic_allergy_mention(content: &str) -> bool {
        let lower = content.trim().to_lowercase();
        (lower.contains("过敏") || lower.contains("allergic") || lower.contains("allergy"))
            && extract_allergy_slug(content.trim()).is_none()
    }
}

fn extract_allergy_slug(text: &str) -> Option<String> {
    if let Some(caps) = ZH_ALLERGY_TARGET_RE.captures(text) {
        if let Some(m) = caps.get(1) {
            if let Some(slug) = clean_allergen_slug(m.as_str()) {
                return Some(slug);
            }
        }
    }
    if let Some(caps) = EN_ALLERGIC_TO_RE.captures(text) {
        if let Some(m) = caps.get(1) {
            if let Some(slug) = clean_allergen_slug(m.as_str()) {
                return Some(slug);
            }
        }
    }
    if let Some(caps) = EN_ALLERGY_MOD_RE.captures(text) {
        if let Some(m) = caps.get(1) {
            if let Some(slug) = clean_allergen_slug(m.as_str()) {
                return Some(slug);
            }
        }
    }
    if let Some(caps) = ZH_ALLERGY_PREFIX_RE.captures(text) {
        if let Some(m) = caps.get(1) {
            if let Some(slug) = clean_allergen_slug(m.as_str()) {
                return Some(slug);
            }
        }
    }
    None
}

fn clean_allergen_slug(raw: &str) -> Option<String> {
    let mut s = raw.trim().to_lowercase();
    for prefix in [
        "我平时对",
        "我一直对",
        "我有点对",
        "我对",
        "我有",
        "我是",
        "我很",
        "我会",
        "平时对",
        "一直对",
        "容易",
        "严重",
        "非常",
        "特别",
        "高度",
        "轻微",
        "有点",
        "我",
        "对",
        "有",
        "的",
    ] {
        if let Some(rest) = s.strip_prefix(prefix) {
            s = rest.trim().to_string();
        }
    }
    for suffix in ["严重", "非常", "轻微", "高度", "有点", "的", "症状", "反应"] {
        if let Some(rest) = s.strip_suffix(suffix) {
            s = rest.trim().to_string();
        }
    }
    if matches!(
        s.as_str(),
        "" | "食物"
            | "药物"
            | "季节性"
            | "皮肤"
            | "慢性"
            | "急性"
            | "严重"
            | "轻微"
            | "food"
            | "drug"
            | "severe"
            | "mild"
            | "seasonal"
            | "skin"
            | "chronic"
            | "my"
            | "an"
            | "a"
            | "the"
            | "some"
            | "any"
    ) {
        return None;
    }
    let slug: String = s
        .chars()
        .filter(|c| c.is_alphanumeric() || ('\u{4E00}'..='\u{9FFF}').contains(c) || *c == '-')
        .take(24)
        .collect();
    if slug.is_empty() {
        None
    } else {
        Some(slug)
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
        let prov_lower = provenance.to_lowercase();
        let speaker_source = if prov_lower.starts_with("assistant")
            || prov_lower == "rust_agent_tool"
            || prov_lower == "agent_tool"
        {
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
        let tier = explicit_tier
            .map(|t| t.max(classified.tier))
            .unwrap_or(classified.tier);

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

        // 2. Conflict-review guard:
        //    - Generic allergy without specific allergen when an active `diet.allergy*` memory exists -> queue conflict_review!
        //    - Unkeyed L2 summary collision across distinct values -> queue conflict_review instead of blind overwrite!
        //    - Bypass re-queuing when committing an explicitly user-approved proposal so approval actually commits!
        let bypass_conflict_review = provenance == "user_approved_proposal";
        let conflict_target = if resolved_key.is_empty() && !bypass_conflict_review {
            if SlotKeyResolver::is_generic_allergy_mention(trimmed) {
                active_items
                    .iter()
                    .find(|m| m.memory_key.starts_with("diet.allergy"))
            } else if tier == MemorySensitivityTier::L2SensitivePrivate && !safe_summary.is_empty()
            {
                active_items.iter().find(|m| {
                    m.is_encrypted
                        && m.memory_key.is_empty()
                        && m.search_summary == safe_summary
                        && m.content_hash != content_hash
                })
            } else {
                None
            }
        } else {
            None
        };

        if let Some(conflicting) = conflict_target {
            let mut proposal = PendingMemoryProposal {
                id: uuid::Uuid::new_v4().to_string(),
                proposed_content: trimmed.to_string(),
                category: category.to_string(),
                memory_type: memory_type.to_string(),
                memory_key: resolved_key.clone(),
                sensitivity_tier: tier.code().to_string(),
                scope_tags: scopes_json,
                scene_key: classified.scene_key,
                confidence: confidence.clamp(0.1, 1.0),
                evidence_quote: String::new(),
                is_encrypted: false,
                ciphertext_blob: None,
                nonce_b64: String::new(),
                tag_b64: String::new(),
                status: "pending".to_string(),
                created_at_utc: now,
                resolved_at_utc: None,
                proposal_kind: "conflict_review".to_string(),
                conflicting_memory_id: conflicting.id.clone(),
                aad_version: 0,
            };
            if tier == MemorySensitivityTier::L2SensitivePrivate {
                let preview = if safe_summary.is_empty() {
                    ReversiblePseudonymizer::build_safe_search_summary(trimmed, &classified.scopes)
                } else {
                    safe_summary
                };
                self.crypto
                    .encrypt_proposal_in_place(&mut proposal, &preview)?;
            }
            self.db.insert_pending_proposal(&proposal)?;
            return Ok(None);
        }

        // 3. Bi-temporal single-transaction atomic supersession:
        //    Only supersede active rows with the EXACT same canonical slot/memory_key and different content_hash!
        let superseded_old_ids: Vec<String> = if !resolved_key.is_empty() {
            active_items
                .iter()
                .filter(|existing| {
                    existing.memory_key.eq_ignore_ascii_case(&resolved_key)
                        && existing.content_hash != content_hash
                })
                .map(|existing| existing.id.clone())
                .collect()
        } else {
            Vec::new()
        };

        // P0-09 Fix: For encrypted L2 memories, extract `entities_json` strictly from redacted `safe_summary`!
        let entities = if tier == MemorySensitivityTier::L2SensitivePrivate {
            extract_entities(&safe_summary)
        } else {
            extract_entities(trimmed)
        };
        let mut item = CanonicalMemoryItem {
            id: new_id,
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
            valid_from_utc: now,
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
            last_cited_utc: String::new(),
        };

        if tier == MemorySensitivityTier::L2SensitivePrivate {
            item = self
                .crypto
                .prepare_for_encrypted_storage(&item, &safe_summary)?;
        }

        // Single SQLite transaction: check -> retire old (invalidated_at_utc) -> insert new -> link -> enqueue vector!
        self.db.supersede_and_insert_memory_atomic(
            &superseded_old_ids,
            &item,
            self.vectors.has_ollama(),
        )?;
        self.vectors.index_memory_sync(&item)?;

        Ok(Some(item))
    }

    /// 4-Way RRF Hybrid Recall with Memory Recall CRAG Abstention Gate + Inverse-Degree Hub-Damped
    /// 1-hop entity graph expansion (excluding `supersedes`/`contradicts`).
    pub fn recall_sync(&self, query: &str, top_k: usize) -> Result<RecallResult> {
        let start = std::time::Instant::now();
        let trimmed_query = query.trim();
        let vec_hits = self.vectors.search_sync(trimmed_query, 20, 0.15)?;
        self.finish_recall_with_vec_hits(
            trimmed_query,
            top_k,
            vec_hits,
            self.vectors.active_model_id().to_string(),
            start,
        )
    }

    /// Coverage-gated async recall using neural vectors (>=90% coverage) or score-space union fallback.
    pub async fn recall_with_coverage_gate(
        &self,
        query: &str,
        top_k: usize,
    ) -> Result<RecallResult> {
        let start = std::time::Instant::now();
        let trimmed_query = query.trim();
        let (vec_hits, model_label) = self.vectors.search_async(trimmed_query, 20).await?;
        self.finish_recall_with_vec_hits(trimmed_query, top_k, vec_hits, model_label, start)
    }

    fn finish_recall_with_vec_hits(
        &self,
        trimmed_query: &str,
        top_k: usize,
        vec_hits: Vec<(String, f32)>,
        embedding_model: String,
        start: std::time::Instant,
    ) -> Result<RecallResult> {
        let active = self.load_active_memories_cached()?;
        if active.is_empty() {
            return Ok(RecallResult {
                items: Vec::new(),
                telemetry: MemoryRecallTelemetry {
                    vector_hits: 0,
                    fts_hits: 0,
                    tripartite_hits: 0,
                    graph_expansions: 0,
                    embedding_model,
                    latency_us: start.elapsed().as_micros() as u64,
                },
            });
        }

        let now = Utc::now();
        let by_id: HashMap<&str, &CanonicalMemoryItem> = active
            .iter()
            .filter(|m| {
                MemorySensitivityTier::parse(&m.sensitivity_tier)
                    != MemorySensitivityTier::L3VaultSecret
                    && !aemeath_core::is_memory_expired(m, now)
            })
            .map(|m| (m.id.as_str(), m))
            .collect();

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

        // Channel 2: SQLite FTS5 BM25 - weight 0.28
        let fts_hits = self.db.search_memory_fts(trimmed_query, 20)?;

        // Memory Recall CRAG Abstention Gate (V8.1 hardened):
        // Require a CONTENT-GROUNDED signal (vector hit, FTS5 BM25 hit, or lexical relevance >= 0.10).
        // Scope overlap alone NEVER bypasses CRAG — it only boosts already-grounded candidates!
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

            // Abstain cleanly when ZERO memories have any content-grounded relevance signal
            if grounded_ids.is_empty() {
                return Ok(RecallResult {
                    items: Vec::new(),
                    telemetry: MemoryRecallTelemetry {
                        vector_hits: 0,
                        fts_hits: 0,
                        tripartite_hits: 0,
                        graph_expansions: 0,
                        embedding_model,
                        latency_us: start.elapsed().as_micros() as u64,
                    },
                });
            }
        }

        // Channel 3: FSRS-Aware Stanford Tripartite Cognitive Score - weight 0.22 (grounded candidates only!)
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

        // Channel 4: Strict Non-General Scope Alignment bonus (+0.08 / (60 + 5)) for GROUNDED items ONLY
        for &id in &scope_matched_ids {
            if trimmed_query.is_empty() || grounded_ids.contains(id) {
                *rrf_scores.entry(id).or_insert(0.0) += 0.08 / (K + 5.0);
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
                embedding_model,
                latency_us: start.elapsed().as_micros() as u64,
            },
        })
    }

    /// High-precision forget target resolver (P0-10):
    /// Disables graph expansion, scope-only fallback, and low-threshold vector fuzzing.
    /// Returns exact ID match, exact key match, exact content match, or high-precision lexical matches.
    pub fn find_forget_candidates(&self, target: &str) -> Result<Vec<CanonicalMemoryItem>> {
        let trimmed = target.trim();
        if trimmed.is_empty() {
            return Ok(Vec::new());
        }

        // 1. Exact ID match
        if let Some(exact) = self.db.get_memory_by_id(trimmed)? {
            if exact.status == "active" {
                return Ok(vec![exact]);
            }
        }

        let active = self.db.list_memories(true)?;
        let q_lower = trimmed.to_lowercase();

        // 2. Exact memory_key match
        let key_matches: Vec<CanonicalMemoryItem> = active
            .iter()
            .filter(|m| !m.memory_key.is_empty() && m.memory_key.eq_ignore_ascii_case(trimmed))
            .cloned()
            .collect();
        if !key_matches.is_empty() {
            return Ok(key_matches);
        }

        // 3. Exact normalized content match (takes precedence over broader substring matches)
        let mut exact_text_matches = Vec::new();
        let mut high_prec_matches: Vec<(f64, CanonicalMemoryItem)> = Vec::new();
        let q_tokens = tokenize_bilingual(&q_lower);

        for item in &active {
            if MemorySensitivityTier::parse(&item.sensitivity_tier)
                == MemorySensitivityTier::L3VaultSecret
            {
                continue;
            }
            let plaintext = self.crypto.resolve_plaintext_content(item);
            let plain_lower = plaintext.trim().to_lowercase();
            let summary_lower = item.search_summary.trim().to_lowercase();

            if plain_lower == q_lower || (!summary_lower.is_empty() && summary_lower == q_lower) {
                exact_text_matches.push(item.clone());
                continue;
            }

            let substr_hit = q_lower.chars().count() >= 2
                && (plain_lower.contains(&q_lower)
                    || (!summary_lower.is_empty() && summary_lower.contains(&q_lower)));
            let jaccard = fast_jaccard_with_query_tokens(&q_tokens, &plain_lower)
                .max(fast_jaccard_with_query_tokens(&q_tokens, &summary_lower));

            if substr_hit || jaccard >= 0.55 {
                let score = if substr_hit { 1.0 + jaccard } else { jaccard };
                high_prec_matches.push((score, item.clone()));
            }
        }

        if !exact_text_matches.is_empty() {
            return Ok(exact_text_matches);
        }

        high_prec_matches.sort_by(|a, b| b.0.total_cmp(&a.0));
        Ok(high_prec_matches
            .into_iter()
            .take(10)
            .map(|(_, m)| m)
            .collect())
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
        let scenes = if !query.trim().is_empty() && recall.items.is_empty() {
            Vec::new()
        } else {
            self.db.list_memory_scenes().unwrap_or_default()
        };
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

    /// Async coverage-gated recall + Contextual Integrity Gate + Option B Pseudonymizer.
    pub async fn recall_for_destination_async(
        &self,
        query: &str,
        top_k: usize,
        destination: MemoryEgressDestination,
        is_work_mode: bool,
    ) -> Result<(PreparedMemoryPromptBlock, MemoryRecallTelemetry)> {
        let recall = self.recall_with_coverage_gate(query, top_k).await?;
        let query_scopes = PrivacySensitivityClassifier::infer_scopes(&query.to_lowercase(), "");
        let scenes = if !query.trim().is_empty() && recall.items.is_empty() {
            Vec::new()
        } else {
            self.db.list_memory_scenes().unwrap_or_default()
        };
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
    let raw_recency = 1.0 / (1.0 + age_days / stability_days);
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
