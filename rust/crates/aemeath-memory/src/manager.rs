use crate::crypto::MemoryCryptoService;
use crate::privacy::{
    ContextualIntegrityGate, PreparedMemoryPromptBlock, PrivacySensitivityClassifier,
    ReversiblePseudonymizer, DEFAULT_EVIDENCE_TOKEN_BUDGET, DEFAULT_MAX_EVIDENCE_REFS,
};
use crate::vector::{detect_text_polarity, MemoryVectorIndexService};
use aemeath_core::{
    compute_normalized_content_hash, is_memory_currently_valid, AssistantDatabase,
    CanonicalMemoryItem, EgressDecisionKind, MemoryEgressDestination, MemorySensitivityTier,
    PendingMemoryProposal,
};
use anyhow::Result;
use chrono::{DateTime, Utc};
use regex::Regex;
use serde::{Deserialize, Serialize};
use std::collections::{HashMap, HashSet};
use std::sync::{Arc, LazyLock, Mutex};

/// Default V9 lexical MMR trade-off parameter for memory recall (`λ = 0.72`).
pub const MEMORY_MMR_LAMBDA: f64 = 0.72_f64;
/// Maximum directly grounded eligible candidate pool fed into lexical MMR (`<= 16`).
pub const MEMORY_MMR_POOL_LIMIT: usize = 16;
/// Maximum live scene member additions resolved from `source_memory_ids_json` on recap/matched scope.
pub const MAX_LIVE_SCENE_EXTRA_MEMBERS: usize = 2;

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
                &format!("memory_id={} tier=L3", entry.id),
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
                if let Some(updated) = self.db.touch_memory_reinforce(
                    &existing.id,
                    confidence,
                    importance,
                    is_pinned,
                )? {
                    return Ok(Some(updated));
                }
                // Predecessor was concurrently retired/forgotten; do not resurrect or clobber.
                return Ok(None);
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
        //    Active same-slot predecessors are selected & retired INSIDE the IMMEDIATE SQLite
        //    write transaction (never stale outside-tx selection!) so concurrent updates on the
        //    same slot never leave two active rows.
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

        // Single IMMEDIATE SQLite transaction: select active same-slot rows -> retire (abort on 0 rows) -> insert new -> link -> enqueue vector!
        self.db
            .supersede_and_insert_memory_atomic(&[], &item, self.vectors.has_ollama())?;
        self.vectors.index_memory_sync(&item)?;

        Ok(Some(item))
    }

    /// 4-Way RRF Hybrid Recall with standalone greeting bypass, Memory Recall CRAG Abstention Gate,
    /// hardened 1-hop associative expansion (`related_entity`, non-L2), and privacy-safe lexical MMR (`λ=0.72`).
    /// Strictly read-only (does NOT touch `access_count` before `ContextualIntegrityGate`).
    pub fn recall_sync(&self, query: &str, top_k: usize) -> Result<RecallResult> {
        let start = std::time::Instant::now();
        let trimmed_query = query.trim();
        if is_standalone_trivial_turn(trimmed_query) {
            return Ok(empty_recall_result(
                self.vectors.active_model_id().to_string(),
                start,
            ));
        }
        let vec_hits = self.vectors.search_sync(trimmed_query, 20, 0.15_f32)?;
        let (res, _) = self.finish_recall_with_vec_hits(
            trimmed_query,
            top_k,
            vec_hits,
            self.vectors.active_model_id().to_string(),
            None,
            start,
        )?;
        Ok(res)
    }

    /// Coverage-gated async recall using neural vectors (>=90% coverage) or score-space union fallback.
    /// Strictly read-only (does NOT touch `access_count` before `ContextualIntegrityGate`).
    pub async fn recall_with_coverage_gate(
        &self,
        query: &str,
        top_k: usize,
    ) -> Result<RecallResult> {
        let start = std::time::Instant::now();
        let trimmed_query = query.trim();
        if is_standalone_trivial_turn(trimmed_query) {
            return Ok(empty_recall_result(
                self.vectors.active_model_id().to_string(),
                start,
            ));
        }
        let (vec_hits, model_label) = self.vectors.search_async(trimmed_query, 20).await?;
        let (res, _) = self.finish_recall_with_vec_hits(
            trimmed_query,
            top_k,
            vec_hits,
            model_label,
            None,
            start,
        )?;
        Ok(res)
    }

    #[allow(clippy::type_complexity)]
    fn finish_recall_with_vec_hits(
        &self,
        trimmed_query: &str,
        top_k: usize,
        vec_hits: Vec<(String, f32)>,
        embedding_model: String,
        dest_filter: Option<(MemoryEgressDestination, Option<&[String]>, bool)>,
        start: std::time::Instant,
    ) -> Result<(RecallResult, usize)> {
        if is_standalone_trivial_turn(trimmed_query) || top_k == 0 {
            return Ok((empty_recall_result(embedding_model, start), 0));
        }

        let active = self.load_active_memories_cached()?;
        if active.is_empty() {
            return Ok((empty_recall_result(embedding_model, start), 0));
        }

        let now = Utc::now();
        let by_id: HashMap<&str, &CanonicalMemoryItem> = active
            .iter()
            .filter(|m| {
                MemorySensitivityTier::parse(&m.sensitivity_tier)
                    != MemorySensitivityTier::L3VaultSecret
                    && is_memory_currently_valid(m, now)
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
                if rel >= 0.10_f64 {
                    relevance_cache.insert(id, rel);
                    grounded_ids.insert(id);
                }
            }

            // Abstain cleanly when ZERO memories have any content-grounded relevance signal
            if grounded_ids.is_empty() {
                return Ok((empty_recall_result(embedding_model, start), 0));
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

        const K: f64 = 60.0_f64;
        let mut rrf_scores: HashMap<&str, f64> = HashMap::new();

        for (rank, (id, _)) in vec_hits.iter().enumerate() {
            if let Some(&item) = by_id.get(id.as_str()) {
                *rrf_scores.entry(item.id.as_str()).or_insert(0.0_f64) +=
                    0.42_f64 / (K + (rank + 1) as f64);
            }
        }
        for (rank, (id, _)) in fts_hits.iter().enumerate() {
            if let Some(&item) = by_id.get(id.as_str()) {
                *rrf_scores.entry(item.id.as_str()).or_insert(0.0_f64) +=
                    0.28_f64 / (K + (rank + 1) as f64);
            }
        }
        for (rank, (id, _)) in tri_scored.iter().enumerate() {
            *rrf_scores.entry(id).or_insert(0.0_f64) += 0.22_f64 / (K + (rank + 1) as f64);
        }

        // Channel 4: Strict Non-General Scope Alignment bonus (+0.08 / (60 + 5)) for GROUNDED items ONLY
        for &id in &scope_matched_ids {
            if trimmed_query.is_empty() || grounded_ids.contains(id) {
                *rrf_scores.entry(id).or_insert(0.0_f64) += 0.08_f64 / (K + 5.0_f64);
            }
        }

        let mut ranked: Vec<(&str, f64)> = rrf_scores.into_iter().collect();
        ranked.sort_by(|a, b| b.1.total_cmp(&a.1).then_with(|| a.0.cmp(b.0)));

        // Destination pre-filter before lexical MMR (zero bulk L2 decryption; tracks blocked count!)
        let mut pre_gate_blocked = 0usize;
        let mut eligible_pool: Vec<(&CanonicalMemoryItem, f64)> =
            Vec::with_capacity(MEMORY_MMR_POOL_LIMIT);
        let mut pool_seen: HashSet<&str> = HashSet::new();

        for (id, score) in ranked {
            let Some(&item) = by_id.get(id) else {
                continue;
            };
            if let Some((dest, qscopes, work_mode)) = dest_filter {
                let decision = ContextualIntegrityGate::evaluate(item, dest, qscopes, work_mode);
                if decision.kind == EgressDecisionKind::Block {
                    pre_gate_blocked += 1;
                    continue;
                }
            }
            if eligible_pool.len() < MEMORY_MMR_POOL_LIMIT && pool_seen.insert(item.id.as_str()) {
                eligible_pool.push((item, score));
            }
        }

        // Hardened 1-hop associative expansion: explicit `related_entity` + live active L0/L1 endpoints only
        // (NEVER traverse from or to L2/L3 nodes!).
        let mut graph_expansions = 0usize;
        if !eligible_pool.is_empty() && eligible_pool.len() < MEMORY_MMR_POOL_LIMIT {
            let seeds: Vec<&CanonicalMemoryItem> = eligible_pool
                .iter()
                .take(3)
                .map(|(m, _)| *m)
                .filter(|m| {
                    !m.is_encrypted
                        && MemorySensitivityTier::parse(&m.sensitivity_tier)
                            < MemorySensitivityTier::L2SensitivePrivate
                })
                .collect();
            let base_floor = eligible_pool
                .last()
                .map(|(_, s)| *s)
                .unwrap_or(0.01_f64)
                .max(0.001_f64);
            let mut damped_candidates: HashMap<&str, f64> = HashMap::new();
            for seed in seeds {
                if let Ok(links) = self.db.list_semantic_links_with_degree(&seed.id) {
                    for (other_id, weight, degree) in links {
                        let Some(&neighbor) = by_id.get(other_id.as_str()) else {
                            continue;
                        };
                        if neighbor.is_encrypted
                            || MemorySensitivityTier::parse(&neighbor.sensitivity_tier)
                                >= MemorySensitivityTier::L2SensitivePrivate
                            || pool_seen.contains(neighbor.id.as_str())
                        {
                            continue;
                        }
                        if let Some((dest, qscopes, work_mode)) = dest_filter {
                            let dec = ContextualIntegrityGate::evaluate(
                                neighbor, dest, qscopes, work_mode,
                            );
                            if dec.kind == EgressDecisionKind::Block {
                                continue;
                            }
                        }
                        let damped = weight / (degree.max(1) as f64).sqrt();
                        damped_candidates
                            .entry(neighbor.id.as_str())
                            .and_modify(|s| *s = s.max(damped))
                            .or_insert(damped);
                    }
                }
            }
            let mut sorted_neighbors: Vec<(&str, f64)> = damped_candidates.into_iter().collect();
            sorted_neighbors.sort_by(|a, b| b.1.total_cmp(&a.1).then_with(|| a.0.cmp(b.0)));
            for (other_id, damped) in sorted_neighbors.into_iter().take(2) {
                if eligible_pool.len() >= MEMORY_MMR_POOL_LIMIT {
                    break;
                }
                if let Some(&neighbor) = by_id.get(other_id) {
                    if pool_seen.insert(neighbor.id.as_str()) {
                        let neighbor_score =
                            base_floor * (0.75_f64 + 0.20_f64 * damped.min(1.0_f64));
                        eligible_pool.push((neighbor, neighbor_score));
                        graph_expansions += 1;
                    }
                }
            }
        }

        // Privacy-safe lexical MMR (`λ = 0.72`) over `<= 16` eligible candidates (zero bulk L2 decryption!)
        let mmr_selected = select_memories_mmr(&eligible_pool, top_k, MEMORY_MMR_LAMBDA);
        let items: Vec<CanonicalMemoryItem> = mmr_selected.into_iter().cloned().collect();

        Ok((
            RecallResult {
                items,
                telemetry: MemoryRecallTelemetry {
                    vector_hits: vec_hits.len(),
                    fts_hits: fts_hits.len(),
                    tripartite_hits: tri_scored.len(),
                    graph_expansions,
                    embedding_model,
                    latency_us: start.elapsed().as_micros() as u64,
                },
            },
            pre_gate_blocked,
        ))
    }

    /// Debounced (30s) passive `access_count` touch executed strictly AFTER `ContextualIntegrityGate`
    /// filtering (and skipped completely on incognito or tainted turns).
    pub fn touch_recalled_memory_ids(&self, ids: &[String]) {
        if ids.is_empty() {
            return;
        }
        let now = Utc::now();
        let Ok(active) = self.load_active_memories_cached() else {
            return;
        };
        let by_id: HashMap<&str, &CanonicalMemoryItem> =
            active.iter().map(|m| (m.id.as_str(), m)).collect();
        let to_touch: Vec<String> = ids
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
    }

    /// P0-10 Safe Forget target resolver:
    /// - Returns `ExactMatch` ONLY for an exact active `memory_id` or a unique exact normalized
    ///   plaintext content match (never from a substring-only, lexical, or key-only hit!).
    /// - Any substring/lexical/key/ambiguous match returns `NeedsConfirmation(candidates)` so the
    ///   caller MUST ask the user to confirm by explicit `forget <id>` without tombstoning.
    pub fn resolve_forget_target(&self, target: &str) -> Result<ForgetTargetResolution> {
        let trimmed = target.trim();
        if trimmed.is_empty() {
            return Ok(ForgetTargetResolution::NotFound);
        }

        // 1. Exact ID match
        if let Some(exact) = self.db.get_memory_by_id(trimmed)? {
            if exact.status == "active"
                && MemorySensitivityTier::parse(&exact.sensitivity_tier)
                    != MemorySensitivityTier::L3VaultSecret
            {
                return Ok(ForgetTargetResolution::ExactMatch(Box::new(exact)));
            }
        }

        let active = self.db.list_memories(true)?;
        let q_norm = normalize_exact_content(trimmed);
        let q_lower = trimmed.to_lowercase();
        let q_tokens = tokenize_bilingual(&q_lower);

        // 2. Exact normalized plaintext content match ONLY
        let mut exact_text_matches = Vec::new();
        let mut candidate_matches: Vec<(f64, CanonicalMemoryItem)> = Vec::new();

        for item in &active {
            if MemorySensitivityTier::parse(&item.sensitivity_tier)
                == MemorySensitivityTier::L3VaultSecret
            {
                continue;
            }
            let plaintext = self.crypto.resolve_plaintext_content(item);
            let plain_norm = normalize_exact_content(&plaintext);
            if !plain_norm.is_empty() && plain_norm == q_norm {
                exact_text_matches.push(item.clone());
                continue;
            }

            let key_hit =
                !item.memory_key.is_empty() && item.memory_key.eq_ignore_ascii_case(trimmed);
            let plain_lower = plaintext.trim().to_lowercase();
            let summary_lower = item.search_summary.trim().to_lowercase();
            let substr_hit = q_lower.chars().count() >= 2
                && (plain_lower.contains(&q_lower)
                    || (!summary_lower.is_empty() && summary_lower.contains(&q_lower)));
            let jaccard = fast_jaccard_with_query_tokens(&q_tokens, &plain_lower)
                .max(fast_jaccard_with_query_tokens(&q_tokens, &summary_lower));

            if key_hit || substr_hit || jaccard >= 0.55 {
                let score = if key_hit {
                    2.0 + jaccard
                } else if substr_hit {
                    1.0 + jaccard
                } else {
                    jaccard
                };
                candidate_matches.push((score, item.clone()));
            }
        }

        if exact_text_matches.len() == 1 {
            return Ok(ForgetTargetResolution::ExactMatch(Box::new(
                exact_text_matches.into_iter().next().unwrap(),
            )));
        }
        if exact_text_matches.len() > 1 {
            return Ok(ForgetTargetResolution::NeedsConfirmation(
                exact_text_matches,
            ));
        }

        if candidate_matches.is_empty() {
            return Ok(ForgetTargetResolution::NotFound);
        }

        candidate_matches.sort_by(|a, b| b.0.total_cmp(&a.0));
        Ok(ForgetTargetResolution::NeedsConfirmation(
            candidate_matches
                .into_iter()
                .take(10)
                .map(|(_, m)| m)
                .collect(),
        ))
    }

    /// High-precision forget candidate list (compatibility wrapper over `resolve_forget_target`).
    pub fn find_forget_candidates(&self, target: &str) -> Result<Vec<CanonicalMemoryItem>> {
        match self.resolve_forget_target(target)? {
            ForgetTargetResolution::NotFound => Ok(Vec::new()),
            ForgetTargetResolution::ExactMatch(item) => Ok(vec![*item]),
            ForgetTargetResolution::NeedsConfirmation(items) => Ok(items),
        }
    }

    /// Recalls and runs Nissenbaum Contextual Integrity Gate + Option B Pseudonymizer + live revocable
    /// scene member resolution under a single measured post-pseudonymization evidence budget.
    /// Passive `access_count` touches occur strictly AFTER `ContextualIntegrityGate`.
    pub fn recall_for_destination(
        &self,
        query: &str,
        top_k: usize,
        destination: MemoryEgressDestination,
        is_work_mode: bool,
    ) -> Result<(PreparedMemoryPromptBlock, MemoryRecallTelemetry)> {
        self.recall_for_destination_with_options(
            query,
            top_k,
            destination,
            is_work_mode,
            DEFAULT_EVIDENCE_TOKEN_BUDGET,
            DEFAULT_MAX_EVIDENCE_REFS,
            false,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn recall_for_destination_with_options(
        &self,
        query: &str,
        top_k: usize,
        destination: MemoryEgressDestination,
        is_work_mode: bool,
        max_tokens: usize,
        max_refs: usize,
        suppress_touch: bool,
    ) -> Result<(PreparedMemoryPromptBlock, MemoryRecallTelemetry)> {
        let start = std::time::Instant::now();
        let trimmed = query.trim();
        if is_standalone_trivial_turn(trimmed) {
            return Ok((
                PreparedMemoryPromptBlock::default(),
                empty_recall_result(self.vectors.active_model_id().to_string(), start).telemetry,
            ));
        }
        let query_scopes = PrivacySensitivityClassifier::infer_scopes(&trimmed.to_lowercase(), "");
        let vec_hits = self.vectors.search_sync(trimmed, 20, 0.15_f32)?;
        let (recall, pre_blocked) = self.finish_recall_with_vec_hits(
            trimmed,
            top_k,
            vec_hits,
            self.vectors.active_model_id().to_string(),
            Some((destination, Some(&query_scopes), is_work_mode)),
            start,
        )?;
        self.finalize_destination_prompt(
            trimmed,
            recall,
            pre_blocked,
            &query_scopes,
            destination,
            is_work_mode,
            max_tokens,
            max_refs,
            suppress_touch,
        )
    }

    /// Async coverage-gated recall + Contextual Integrity Gate + Option B Pseudonymizer + live revocable
    /// scene resolution under a single measured post-pseudonymization evidence budget.
    pub async fn recall_for_destination_async(
        &self,
        query: &str,
        top_k: usize,
        destination: MemoryEgressDestination,
        is_work_mode: bool,
    ) -> Result<(PreparedMemoryPromptBlock, MemoryRecallTelemetry)> {
        self.recall_for_destination_async_with_options(
            query,
            top_k,
            destination,
            is_work_mode,
            DEFAULT_EVIDENCE_TOKEN_BUDGET,
            DEFAULT_MAX_EVIDENCE_REFS,
            false,
        )
        .await
    }

    #[allow(clippy::too_many_arguments)]
    pub async fn recall_for_destination_async_with_options(
        &self,
        query: &str,
        top_k: usize,
        destination: MemoryEgressDestination,
        is_work_mode: bool,
        max_tokens: usize,
        max_refs: usize,
        suppress_touch: bool,
    ) -> Result<(PreparedMemoryPromptBlock, MemoryRecallTelemetry)> {
        let start = std::time::Instant::now();
        let trimmed = query.trim();
        if is_standalone_trivial_turn(trimmed) {
            return Ok((
                PreparedMemoryPromptBlock::default(),
                empty_recall_result(self.vectors.active_model_id().to_string(), start).telemetry,
            ));
        }
        let query_scopes = PrivacySensitivityClassifier::infer_scopes(&trimmed.to_lowercase(), "");
        let (vec_hits, model_label) = self.vectors.search_async(trimmed, 20).await?;
        let (recall, pre_blocked) = self.finish_recall_with_vec_hits(
            trimmed,
            top_k,
            vec_hits,
            model_label,
            Some((destination, Some(&query_scopes), is_work_mode)),
            start,
        )?;
        self.finalize_destination_prompt(
            trimmed,
            recall,
            pre_blocked,
            &query_scopes,
            destination,
            is_work_mode,
            max_tokens,
            max_refs,
            suppress_touch,
        )
    }

    #[allow(clippy::too_many_arguments)]
    fn finalize_destination_prompt(
        &self,
        trimmed_query: &str,
        recall: RecallResult,
        pre_blocked: usize,
        query_scopes: &[String],
        destination: MemoryEgressDestination,
        is_work_mode: bool,
        max_tokens: usize,
        max_refs: usize,
        suppress_touch: bool,
    ) -> Result<(PreparedMemoryPromptBlock, MemoryRecallTelemetry)> {
        let mut combined = recall.items;
        let existing_ids: HashSet<String> = combined.iter().map(|m| m.id.clone()).collect();

        // V9 Live Revocable Scene Resolution: ignore stale cached `summary_markdown` prose!
        // Resolve `source_memory_ids_json` LIVE from active `memory_items` through ContextualIntegrityGate
        // ONLY on explicit recap intent or exact matched non-general scope (`<= 2` extra members).
        let explicit_recap = is_explicit_recap_query(trimmed_query);
        let specific_scopes: Vec<&str> = query_scopes
            .iter()
            .map(String::as_str)
            .filter(|&s| s != "general")
            .collect();
        let should_resolve_scenes = (explicit_recap || !specific_scopes.is_empty())
            && (!combined.is_empty() || explicit_recap || trimmed_query.is_empty());

        let mut scene_blocked = 0usize;
        if should_resolve_scenes {
            let (extra_members, blocked) = self.resolve_live_scene_members(
                &existing_ids,
                &specific_scopes,
                query_scopes,
                explicit_recap,
                destination,
                is_work_mode,
            )?;
            scene_blocked = blocked;
            combined.extend(extra_members);
        }

        // Production prompts NEVER dump stale cached scene prose (`scenes = &[]`)!
        let mut block = ContextualIntegrityGate::format_for_destination_with_budget(
            &combined,
            destination,
            Some(&self.crypto),
            Some(query_scopes),
            is_work_mode,
            &[],
            max_tokens,
            max_refs,
        );
        block.blocked_count += pre_blocked + scene_blocked;

        // V9 Post-Gate Passive Access Touch: strictly AFTER ContextualIntegrityGate and never when suppressed!
        if !suppress_touch && !block.included_ids.is_empty() {
            self.touch_recalled_memory_ids(&block.included_ids);
        }

        Ok((block, recall.telemetry))
    }

    fn resolve_live_scene_members(
        &self,
        already_selected: &HashSet<String>,
        specific_scopes: &[&str],
        query_scopes: &[String],
        explicit_recap: bool,
        destination: MemoryEgressDestination,
        is_work_mode: bool,
    ) -> Result<(Vec<CanonicalMemoryItem>, usize)> {
        let scenes = self.db.list_memory_scenes().unwrap_or_default();
        if scenes.is_empty() {
            return Ok((Vec::new(), 0));
        }
        let now = Utc::now();
        let active = self.load_active_memories_cached()?;
        let live_by_id: HashMap<&str, &CanonicalMemoryItem> = active
            .iter()
            .filter(|m| {
                MemorySensitivityTier::parse(&m.sensitivity_tier)
                    != MemorySensitivityTier::L3VaultSecret
                    && is_memory_currently_valid(m, now)
            })
            .map(|m| (m.id.as_str(), m))
            .collect();

        let mut extras = Vec::with_capacity(MAX_LIVE_SCENE_EXTRA_MEMBERS);
        let mut seen = already_selected.clone();
        let mut blocked_count = 0usize;

        for sc in &scenes {
            if extras.len() >= MAX_LIVE_SCENE_EXTRA_MEMBERS {
                break;
            }
            let scene_scope = sc.scope_tag.trim().to_lowercase();
            // Never dump unsolicited `general` scene wildcards
            let scope_matches = if explicit_recap {
                scene_scope != "general" || !is_work_mode
            } else {
                scene_scope != "general" && specific_scopes.contains(&scene_scope.as_str())
            };
            if !scope_matches {
                continue;
            }
            let Ok(member_ids) = serde_json::from_str::<Vec<String>>(&sc.source_memory_ids_json)
            else {
                continue;
            };
            for mid in member_ids {
                if extras.len() >= MAX_LIVE_SCENE_EXTRA_MEMBERS {
                    break;
                }
                if seen.contains(&mid) {
                    continue;
                }
                let Some(&live_item) = live_by_id.get(mid.as_str()) else {
                    continue; // Forgotten, superseded, expired, or L3 -> immediately revoked!
                };
                let decision = ContextualIntegrityGate::evaluate(
                    live_item,
                    destination,
                    Some(query_scopes),
                    is_work_mode,
                );
                if decision.kind == EgressDecisionKind::Block {
                    blocked_count += 1;
                    continue;
                }
                if seen.insert(live_item.id.clone()) {
                    extras.push(live_item.clone());
                }
            }
        }

        Ok((extras, blocked_count))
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

pub use aemeath_core::{extract_entities, tokenize_bilingual};

#[derive(Debug, Clone)]
pub enum ForgetTargetResolution {
    NotFound,
    ExactMatch(Box<CanonicalMemoryItem>),
    NeedsConfirmation(Vec<CanonicalMemoryItem>),
}

fn normalize_exact_content(text: &str) -> String {
    text.split_whitespace()
        .collect::<Vec<_>>()
        .join(" ")
        .to_lowercase()
}

fn empty_recall_result(embedding_model: String, start: std::time::Instant) -> RecallResult {
    RecallResult {
        items: Vec::new(),
        telemetry: MemoryRecallTelemetry {
            vector_hits: 0,
            fts_hits: 0,
            tripartite_hits: 0,
            graph_expansions: 0,
            embedding_model,
            latency_us: start.elapsed().as_micros() as u64,
        },
    }
}

/// Returns `true` for short (`<= 16` chars) standalone greetings/acknowledgments without slash commands,
/// question marks, or recall cues so SQL/FTS5/vector/KB retrieval can be bypassed with zero DB/vector work.
pub fn is_standalone_trivial_turn(message: &str) -> bool {
    let trimmed = message.trim();
    if trimmed.is_empty()
        || trimmed.starts_with('/')
        || trimmed.chars().count() > 16
        || trimmed.contains('?')
        || trimmed.contains('？')
    {
        return false;
    }
    let normalized = trimmed
        .split_whitespace()
        .collect::<Vec<_>>()
        .join(" ")
        .to_lowercase();
    let cleaned = normalized
        .trim_end_matches(['!', '！', '.', '。', '~', '～', ',', '，', '、'])
        .trim();
    if cleaned.is_empty() {
        return false;
    }
    matches!(
        cleaned,
        "hi" | "hello"
            | "hey"
            | "yo"
            | "thanks"
            | "thank you"
            | "thx"
            | "ty"
            | "ok"
            | "okay"
            | "k"
            | "kk"
            | "bye"
            | "goodbye"
            | "gm"
            | "gn"
            | "good morning"
            | "good night"
            | "got it"
            | "sure"
            | "nice"
            | "cool"
            | "great"
            | "yep"
            | "yes"
            | "nope"
            | "no"
            | "你好"
            | "您好"
            | "嗨"
            | "哈喽"
            | "哈咯"
            | "谢谢"
            | "感谢"
            | "多谢"
            | "好的"
            | "好"
            | "好呀"
            | "好哒"
            | "行"
            | "可以"
            | "收到"
            | "嗯"
            | "嗯嗯"
            | "哦"
            | "哦哦"
            | "晚安"
            | "早安"
            | "早上好"
            | "下午好"
            | "晚上好"
            | "拜拜"
            | "再见"
            | "没问题"
            | "知道了"
            | "明白"
    )
}

/// Returns `true` when the user explicitly requests a profile/memory recap or summary.
pub fn is_explicit_recap_query(query: &str) -> bool {
    let lower = query.trim().to_lowercase();
    if lower.is_empty() {
        return false;
    }
    const CUES: &[&str] = &[
        "总结",
        "回顾",
        "汇总",
        "概括",
        "整理一下",
        "关于我",
        "你记得我",
        "我有哪些",
        "我的偏好",
        "recap",
        "summary",
        "summarize",
        "overview",
        "what do you know about me",
        "remember about me",
        "my profile",
        "my preferences",
    ];
    CUES.iter().any(|c| lower.contains(c))
}

fn extract_distinctive_numeric_markers(text: &str) -> HashSet<String> {
    let mut out = HashSet::new();
    let mut cur = String::new();
    let mut has_digit = false;
    for ch in text.chars() {
        let is_digit = ch.is_ascii_digit() || ('\u{FF10}'..='\u{FF19}').contains(&ch);
        if is_digit {
            let norm = if ('\u{FF10}'..='\u{FF19}').contains(&ch) {
                (b'0' + (ch as u32 - 0xFF10) as u8) as char
            } else {
                ch
            };
            cur.push(norm);
            has_digit = true;
        } else if has_digit && matches!(ch, '-' | ':' | '.' | '/' | '%') {
            cur.push(ch);
        } else {
            if has_digit {
                let cleaned = cur.trim_end_matches(['-', ':', '.', '/']);
                if !cleaned.is_empty() {
                    out.insert(cleaned.to_string());
                }
            }
            cur.clear();
            has_digit = false;
        }
    }
    if has_digit {
        let cleaned = cur.trim_end_matches(['-', ':', '.', '/']);
        if !cleaned.is_empty() {
            out.insert(cleaned.to_string());
        }
    }
    out
}

/// Privacy-safe lexical Maximal Marginal Relevance (`λ = 0.72` default) over `<= 16` directly grounded
/// eligible memory candidates:
/// - Uses scrubbed `search_summary` for encrypted/L2 items (ZERO bulk L2 decryption!)
/// - Preserves opposite-polarity constraints (`polarity_i * polarity_j < 0 -> sim = 0.0`)
/// - Protects distinct dates/numbers/quantities from redundant paraphrase suppression (`sim *= 0.35`)
pub fn select_memories_mmr<'a>(
    candidates: &[(&'a CanonicalMemoryItem, f64)],
    top_k: usize,
    lambda: f64,
) -> Vec<&'a CanonicalMemoryItem> {
    let n = candidates.len().min(MEMORY_MMR_POOL_LIMIT);
    if n == 0 || top_k == 0 {
        return Vec::new();
    }
    let k = top_k.min(n);
    if k == 1 {
        return vec![candidates[0].0];
    }

    let lambda = lambda.clamp(0.0_f64, 1.0_f64);
    let max_rel = candidates[..n]
        .iter()
        .map(|(_, s)| *s)
        .fold(0.0_f64, f64::max)
        .max(1e-9_f64);

    let lexical_texts: Vec<&str> = candidates[..n]
        .iter()
        .map(|(m, _)| {
            if m.is_encrypted
                || MemorySensitivityTier::parse(&m.sensitivity_tier)
                    >= MemorySensitivityTier::L2SensitivePrivate
            {
                m.search_summary.as_str()
            } else {
                m.content.as_str()
            }
        })
        .collect();
    let token_sets: Vec<HashSet<String>> = lexical_texts
        .iter()
        .map(|t| tokenize_bilingual(t))
        .collect();
    let numeric_sets: Vec<HashSet<String>> = lexical_texts
        .iter()
        .map(|t| extract_distinctive_numeric_markers(t))
        .collect();
    let norm_rels: Vec<f64> = candidates[..n]
        .iter()
        .map(|(_, s)| (*s / max_rel).clamp(0.0_f64, 1.0_f64))
        .collect();

    let pair_sim = |i: usize, j: usize| -> f64 {
        let mi = candidates[i].0;
        let mj = candidates[j].0;
        // Opposite-polarity constraints are NEVER redundant with each other
        if mi.polarity * mj.polarity < 0 {
            return 0.0_f64;
        }
        let ti = &token_sets[i];
        let tj = &token_sets[j];
        if ti.is_empty() || tj.is_empty() {
            return 0.0_f64;
        }
        let inter = ti.intersection(tj).count() as f64;
        let union = (ti.len() + tj.len()) as f64 - inter;
        let mut sim = if union <= 0.0_f64 {
            0.0_f64
        } else {
            inter / union
        };
        // Protect distinct dates/numbers/quantities from paraphrase suppression
        if !numeric_sets[i].is_empty()
            && !numeric_sets[j].is_empty()
            && numeric_sets[i] != numeric_sets[j]
        {
            sim *= 0.15_f64;
        }
        sim
    };

    let mut chosen: Vec<usize> = Vec::with_capacity(k);
    let mut used = vec![false; n];

    // Pick highest-relevance item first (candidates are already sorted, verify deterministically)
    let first_idx = (0..n)
        .max_by(|&a, &b| {
            norm_rels[a]
                .total_cmp(&norm_rels[b])
                .then_with(|| candidates[b].0.id.cmp(&candidates[a].0.id))
        })
        .unwrap_or(0);
    chosen.push(first_idx);
    used[first_idx] = true;

    while chosen.len() < k {
        let mut best_idx: Option<usize> = None;
        let mut best_mmr = f64::NEG_INFINITY;

        for i in 0..n {
            if used[i] {
                continue;
            }
            let max_sim = chosen
                .iter()
                .map(|&s| pair_sim(i, s))
                .fold(0.0_f64, f64::max);
            let score = lambda * norm_rels[i] - (1.0_f64 - lambda) * max_sim;
            let is_better = match best_idx {
                None => true,
                Some(bi) => {
                    score > best_mmr + 1e-12_f64
                        || ((score - best_mmr).abs() <= 1e-12_f64
                            && (norm_rels[i] > norm_rels[bi] + 1e-12_f64
                                || ((norm_rels[i] - norm_rels[bi]).abs() <= 1e-12_f64
                                    && candidates[i].0.id < candidates[bi].0.id)))
                }
            };
            if is_better {
                best_mmr = score;
                best_idx = Some(i);
            }
        }

        let Some(next) = best_idx else {
            break;
        };
        used[next] = true;
        chosen.push(next);
    }

    chosen.into_iter().map(|idx| candidates[idx].0).collect()
}
