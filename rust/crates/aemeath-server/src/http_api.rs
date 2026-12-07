use crate::auth::verify_bearer_auth;
use aemeath_ai::{
    AgentInvokeRequest, AgentStreamEvent, NativeReactAgent, VisionService, VoiceService,
};
use aemeath_core::{AemeathStats, AppConfig, AssistantDatabase, MemoryEgressDestination, PetState};
use aemeath_knowledge::LocalKnowledgeService;
use aemeath_memory::{CanonicalMemoryManager, PreferenceExtractionService};
use axum::extract::{Query, State};
use axum::http::{HeaderMap, HeaderValue, Method, StatusCode};
use axum::response::sse::{Event, KeepAlive, Sse};
use axum::response::IntoResponse;
use axum::routing::{delete, get, post};
use axum::{Json, Router};
use base64::engine::general_purpose::STANDARD as B64;
use base64::Engine;
use futures_util::stream;
use serde::Deserialize;
use serde_json::{json, Value};
use std::convert::Infallible;
use std::path::PathBuf;
use std::sync::{Arc, Mutex};
use std::time::Instant;
use tower_http::cors::CorsLayer;

pub struct ServerState {
    pub db: Arc<AssistantDatabase>,
    pub memory: Arc<CanonicalMemoryManager>,
    pub extractor: Arc<PreferenceExtractionService>,
    pub rag: Arc<LocalKnowledgeService>,
    pub agent: Arc<NativeReactAgent>,
    pub voice: Arc<VoiceService>,
    pub vision: Arc<VisionService>,
    pub config: Arc<Mutex<AppConfig>>,
    pub stats: Arc<Mutex<AemeathStats>>,
    pub pet_state: Arc<Mutex<PetState>>,
    pub data_dir: PathBuf,
    pub auth_token: String,
    pub started_at: Instant,
}

pub fn build_router(state: Arc<ServerState>) -> Router {
    let cors = CorsLayer::new()
        .allow_origin([
            HeaderValue::from_static("http://localhost"),
            HeaderValue::from_static("http://127.0.0.1"),
        ])
        .allow_methods([Method::GET, Method::POST, Method::DELETE])
        .allow_headers([
            axum::http::header::AUTHORIZATION,
            axum::http::header::CONTENT_TYPE,
        ]);

    Router::new()
        // Open liveness probes
        .route("/health", get(health))
        .route("/v1/live", get(live))
        // Protected runtime & config routes (Bearer auth)
        .route("/v1/readiness", get(readiness))
        .route("/config/sync", post(config_sync))
        // ReAct Agent routes
        .route("/agent/invoke", post(agent_invoke))
        .route("/agent/stream", post(agent_stream))
        // Unified V7 Memory routes
        .route("/memory/extract", post(memory_extract))
        .route("/memory/retrieve", get(memory_retrieve))
        .route("/memory/status", get(memory_status))
        .route("/memory/forget", delete(memory_forget))
        // RAG routes
        .route("/rag/ingest", post(rag_ingest))
        .route("/rag/query", post(rag_query))
        .route("/rag/status", get(rag_status))
        // STT & Vision routes
        .route("/stt/transcribe", post(stt_transcribe))
        .route("/vision/analyze", post(vision_analyze))
        // Internal WPF-parity bridge routes (127.0.0.1:18901 parity)
        .route("/internal/health", get(internal_health))
        .route("/internal/stats", get(internal_stats))
        .route("/internal/pet/state", get(internal_pet_state))
        .route("/internal/screen", get(internal_screen))
        .route("/internal/music/control", post(internal_music_control))
        .route("/internal/rag/search", post(internal_rag_search))
        .route("/internal/memory/search", post(internal_memory_search))
        .layer(cors)
        .with_state(state)
}

fn check_auth(headers: &HeaderMap, state: &ServerState) -> Result<(), (StatusCode, Json<Value>)> {
    if verify_bearer_auth(headers, &state.auth_token) {
        Ok(())
    } else {
        Err((
            StatusCode::UNAUTHORIZED,
            Json(json!({"detail": "Unauthorized"})),
        ))
    }
}

async fn health(State(st): State<Arc<ServerState>>) -> Json<Value> {
    Json(json!({
        "status": "ok",
        "version": "0.7.0-rust",
        "uptime": st.started_at.elapsed().as_secs_f64()
    }))
}

async fn live(State(st): State<Arc<ServerState>>) -> Json<Value> {
    Json(json!({
        "status": "live",
        "version": "0.7.0-rust",
        "uptime": st.started_at.elapsed().as_secs_f64()
    }))
}

async fn readiness(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    Ok(Json(json!({
        "status": "ready",
        "agent_ready": true,
        "reason": "Native Rust ReAct agent active (zero Python sidecar required)",
        "version": "0.7.0-rust",
        "uptime": st.started_at.elapsed().as_secs_f64()
    })))
}

async fn config_sync(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
    Json(patch): Json<Value>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    let mut updated = Vec::new();
    {
        let mut cfg = st.config.lock().unwrap();
        if let Some(p) = patch.get("ai_provider").and_then(|v| v.as_str()) {
            cfg.ai_provider = p.to_string();
            updated.push("ai_provider");
        }
        if let Some(p) = patch.get("persona_prompt").and_then(|v| v.as_str()) {
            cfg.persona.custom_system_prompt = p.to_string();
            cfg.persona.preset = "custom".to_string();
            updated.push("persona_prompt");
        }
        if let Some(w) = patch.get("work_mode").and_then(|v| v.as_bool()) {
            if w {
                cfg.apply_work_mode();
            } else {
                cfg.apply_home_mode();
            }
            updated.push("work_mode");
        }
    }
    Ok(Json(json!({
        "status": "ok",
        "updated": if updated.is_empty() { "none".to_string() } else { updated.join(",") },
        "agent": "ready"
    })))
}

async fn agent_invoke(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
    Json(req): Json<AgentInvokeRequest>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    let cfg = st.config.lock().unwrap().clone();
    match st.agent.invoke(&req, &cfg).await {
        Ok(resp) => Ok(Json(serde_json::to_value(resp).unwrap_or_default())),
        Err(e) => Err((
            StatusCode::INTERNAL_SERVER_ERROR,
            Json(json!({"status": "error", "message": e.to_string()})),
        )),
    }
}

async fn agent_stream(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
    Json(req): Json<AgentInvokeRequest>,
) -> Result<impl IntoResponse, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    let cfg = st.config.lock().unwrap().clone();
    let resp = st.agent.invoke(&req, &cfg).await;
    let mut events = Vec::new();
    match resp {
        Ok(r) => {
            for tc in r.tool_calls {
                events.push(AgentStreamEvent {
                    kind: "tool_call".into(),
                    content: Some(tc.name.clone()),
                    data: Some(json!({"name": tc.name, "args": tc.args})),
                });
            }
            events.push(AgentStreamEvent {
                kind: "token".into(),
                content: Some(r.reply),
                data: None,
            });
            events.push(AgentStreamEvent {
                kind: "done".into(),
                content: None,
                data: None,
            });
        }
        Err(e) => {
            events.push(AgentStreamEvent {
                kind: "error".into(),
                content: Some(e.to_string()),
                data: None,
            });
            events.push(AgentStreamEvent {
                kind: "done".into(),
                content: None,
                data: None,
            });
        }
    }

    let sse_stream = stream::iter(events.into_iter().map(|ev| {
        let data = serde_json::to_string(&ev).unwrap_or_default();
        Ok::<Event, Infallible>(Event::default().data(data))
    }));
    Ok(Sse::new(sse_stream).keep_alive(KeepAlive::default()))
}

#[derive(Deserialize)]
struct ExtractBody {
    user_message: String,
    #[serde(default)]
    turn_had_untrusted_data: bool,
}

async fn memory_extract(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
    Json(body): Json<ExtractBody>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    match st
        .extractor
        .process_user_turn(&body.user_message, body.turn_had_untrusted_data)
    {
        Ok(out) => Ok(Json(json!({
            "auto_saved_ids": out.auto_saved_ids,
            "queued_proposal_ids": out.queued_proposal_ids,
            "blocked_l3_count": out.blocked_l3_count,
            "skipped_taint": out.skipped_taint
        }))),
        Err(e) => Err((
            StatusCode::INTERNAL_SERVER_ERROR,
            Json(json!({"error": e.to_string()})),
        )),
    }
}

#[derive(Deserialize)]
struct RetrieveQuery {
    q: Option<String>,
    top_k: Option<usize>,
}

async fn memory_retrieve(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
    Query(q): Query<RetrieveQuery>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    let query = q.q.unwrap_or_default();
    let top_k = q.top_k.unwrap_or(5).clamp(1, 20);
    let work_mode = st.config.lock().unwrap().work_mode;
    let query_scopes =
        aemeath_memory::PrivacySensitivityClassifier::infer_scopes(&query.to_lowercase(), "");
    let qscopes_opt = if query.trim().is_empty() {
        None
    } else {
        Some(query_scopes.as_slice())
    };
    match st.memory.recall_sync(&query, top_k) {
        Ok(res) => {
            let mut blocked_count = 0usize;
            let mut allowed_ids = Vec::new();
            let memories: Vec<Value> = res
                .items
                .iter()
                .filter_map(|m| {
                    let decision = aemeath_memory::ContextualIntegrityGate::evaluate(
                        m,
                        MemoryEgressDestination::LocalUi,
                        qscopes_opt,
                        work_mode,
                    );
                    if decision.kind == aemeath_core::EgressDecisionKind::Block {
                        blocked_count += 1;
                        return None;
                    }
                    allowed_ids.push(m.id.clone());
                    let safe = if m.is_encrypted {
                        m.search_summary.clone()
                    } else {
                        m.content.clone()
                    };
                    Some(json!({
                        "id": m.id,
                        "content": safe,
                        "type": m.memory_type,
                        "tier": m.sensitivity_tier,
                        "created_at": m.created_at_utc,
                        "importance": m.importance
                    }))
                })
                .collect();
            if !allowed_ids.is_empty() {
                st.memory.touch_recalled_memory_ids(&allowed_ids);
            }
            Ok(Json(json!({
                "memories": memories,
                "blocked_count": blocked_count,
                "work_mode": work_mode,
                "telemetry": res.telemetry
            })))
        }
        Err(e) => Err((
            StatusCode::INTERNAL_SERVER_ERROR,
            Json(json!({"error": e.to_string()})),
        )),
    }
}

async fn memory_status(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    let active = st.db.list_memories(true).unwrap_or_default();
    let vectors = st.db.count_memory_vectors().unwrap_or(0);
    let pending = st.db.list_pending_proposals(true).unwrap_or_default();
    let vault = st.db.list_vault_entries().unwrap_or_default();
    Ok(Json(json!({
        "active_memories": active.len(),
        "vector_count": vectors,
        "pending_l2_proposals": pending.len(),
        "l3_vault_entries": vault.len(),
        "schema_version": st.db.schema_version().unwrap_or(11)
    })))
}

#[derive(Deserialize)]
struct ForgetBody {
    query: Option<String>,
    memory_id: Option<String>,
    memory_ids: Option<Vec<String>>,
}

async fn memory_forget(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
    Json(body): Json<ForgetBody>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;

    let mut explicit_ids: Vec<String> = Vec::new();
    if let Some(id) = body
        .memory_id
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
    {
        explicit_ids.push(id.to_string());
    }
    if let Some(ids) = body.memory_ids {
        for id in ids {
            let trimmed = id.trim();
            if !trimmed.is_empty() && !explicit_ids.iter().any(|x| x == trimmed) {
                explicit_ids.push(trimmed.to_string());
            }
        }
    }

    if !explicit_ids.is_empty() {
        let mut deleted = 0usize;
        for id in &explicit_ids {
            let erased = st.db.forget_memory_item(id, true).map_err(|e| {
                (
                    StatusCode::INTERNAL_SERVER_ERROR,
                    Json(json!({"status": "error", "error": e.to_string()})),
                )
            })?;
            if erased {
                deleted += 1;
            }
        }
        return Ok(Json(json!({
            "status": "forgotten",
            "deleted_count": deleted
        })));
    }

    let query = body.query.as_deref().map(str::trim).unwrap_or("");
    if query.is_empty() {
        return Err((
            StatusCode::BAD_REQUEST,
            Json(json!({
                "status": "error",
                "error": "Forget target cannot be empty; specify memory_id, memory_ids, or non-empty query"
            })),
        ));
    }

    // P0-10 Safe Forget: never tombstone from a substring-only unique hit (exact ID or exact
    // normalized content only; otherwise return candidate list with deleted_count = 0).
    let resolution = st.memory.resolve_forget_target(query).map_err(|e| {
        (
            StatusCode::INTERNAL_SERVER_ERROR,
            Json(json!({"status": "error", "error": e.to_string()})),
        )
    })?;

    match resolution {
        aemeath_memory::ForgetTargetResolution::NotFound => Ok(Json(json!({
            "status": "not_found",
            "deleted_count": 0,
            "candidates": []
        }))),
        aemeath_memory::ForgetTargetResolution::ExactMatch(item) => {
            let id = item.id;
            let erased = st.db.forget_memory_item(&id, true).map_err(|e| {
                (
                    StatusCode::INTERNAL_SERVER_ERROR,
                    Json(json!({"status": "error", "error": e.to_string()})),
                )
            })?;
            let deleted = usize::from(erased);
            Ok(Json(json!({
                "status": "forgotten",
                "deleted_count": deleted,
                "forgotten_id": id
            })))
        }
        aemeath_memory::ForgetTargetResolution::NeedsConfirmation(candidates) => {
            let candidate_list: Vec<Value> = candidates
                .iter()
                .map(|m| {
                    let preview: String = if m.is_encrypted {
                        m.search_summary.chars().take(120).collect()
                    } else {
                        m.content.chars().take(120).collect()
                    };
                    json!({
                        "id": m.id,
                        "category": m.category,
                        "tier": m.sensitivity_tier,
                        "preview": preview
                    })
                })
                .collect();

            Ok(Json(json!({
                "status": "confirmation_required",
                "deleted_count": 0,
                "message": "Non-exact or ambiguous match; re-submit with explicit memory_id or memory_ids to confirm erasure.",
                "candidates": candidate_list
            })))
        }
    }
}

#[derive(Deserialize)]
struct RagIngestBody {
    path: String,
}

async fn rag_ingest(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
    Json(body): Json<RagIngestBody>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    if body.path.contains("..") {
        return Err((
            StatusCode::FORBIDDEN,
            Json(json!({"status": "error", "message": "Path traversal blocked"})),
        ));
    }
    let path = PathBuf::from(&body.path);
    let canon = std::fs::canonicalize(&path).map_err(|e| {
        (
            StatusCode::BAD_REQUEST,
            Json(json!({"status": "error", "message": e.to_string()})),
        )
    })?;
    let canon_data = std::fs::canonicalize(&st.data_dir).unwrap_or_else(|_| st.data_dir.clone());
    let allowed_roots = st.config.lock().unwrap().rag_allowed_roots.clone();
    let in_allowed = canon.starts_with(&canon_data)
        || allowed_roots.iter().any(|r| {
            std::fs::canonicalize(r)
                .map(|cr| canon.starts_with(&cr))
                .unwrap_or(false)
        });
    if !in_allowed {
        return Err((
            StatusCode::FORBIDDEN,
            Json(json!({"status": "error", "message": "Path outside allowed RAG roots"})),
        ));
    }
    match st.rag.index_folder(&canon, None) {
        Ok(rep) => Ok(Json(json!({
            "status": "ok",
            "documents_ingested": rep.files_indexed.to_string(),
            "chunks_created": rep.chunks_created
        }))),
        Err(e) => Err((
            StatusCode::BAD_REQUEST,
            Json(json!({"status": "error", "message": e.to_string()})),
        )),
    }
}

#[derive(Deserialize)]
struct RagQueryBody {
    query: String,
    #[serde(default = "default_top_k")]
    top_k: usize,
}
fn default_top_k() -> usize {
    5
}

async fn rag_query(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
    Json(body): Json<RagQueryBody>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    match st.rag.search_sync(&body.query, body.top_k) {
        Ok(hits) => {
            let results: Vec<Value> = hits
                .into_iter()
                .map(|h| json!({"content": h.content, "source": h.citation, "score": h.score}))
                .collect();
            Ok(Json(json!({"status": "ok", "results": results})))
        }
        Err(e) => Err((
            StatusCode::INTERNAL_SERVER_ERROR,
            Json(json!({"status": "error", "message": e.to_string()})),
        )),
    }
}

async fn rag_status(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    let roots = st.rag.list_roots().unwrap_or_default();
    let doc_count: i32 = roots.iter().map(|r| r.doc_count).sum();
    Ok(Json(json!({
        "initialized": true,
        "document_count": doc_count,
        "root_count": roots.len(),
        "collection_name": "assistant_db_rag_v3"
    })))
}

#[derive(Deserialize)]
struct SttBody {
    audio_base64: String,
    provider: Option<String>,
    #[serde(default = "default_lang")]
    language: String,
}
fn default_lang() -> String {
    "zh".to_string()
}

async fn stt_transcribe(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
    Json(body): Json<SttBody>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    let bytes = B64.decode(&body.audio_base64).map_err(|e| {
        (
            StatusCode::BAD_REQUEST,
            Json(json!({"error": format!("Invalid base64: {e}")})),
        )
    })?;
    let cfg = st.config.lock().unwrap().clone();
    match st
        .voice
        .transcribe_stt(&cfg, bytes, body.provider.as_deref(), &body.language)
        .await
    {
        Ok(r) => Ok(Json(serde_json::to_value(r).unwrap_or_default())),
        Err(e) => {
            let msg = e.to_string();
            let status = if is_local_only_policy_error(&msg) {
                StatusCode::FORBIDDEN
            } else {
                StatusCode::BAD_GATEWAY
            };
            Err((
                status,
                Json(
                    json!({"text": "", "language": body.language, "confidence": 0.0, "error": msg}),
                ),
            ))
        }
    }
}

#[derive(Deserialize)]
struct VisionBody {
    image_base64: String,
    #[serde(default = "default_vision_prompt")]
    prompt: String,
    provider: Option<String>,
}
fn default_vision_prompt() -> String {
    "Describe what you see in this image.".to_string()
}

async fn vision_analyze(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
    Json(body): Json<VisionBody>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    let cfg = st.config.lock().unwrap().clone();
    match st
        .vision
        .analyze_image(
            &cfg,
            &body.image_base64,
            &body.prompt,
            body.provider.as_deref(),
        )
        .await
    {
        Ok(analysis) => Ok(Json(json!({"status": "ok", "analysis": analysis}))),
        Err(e) => {
            let msg = e.to_string();
            if is_local_only_policy_error(&msg) {
                Err((
                    StatusCode::FORBIDDEN,
                    Json(json!({"status": "blocked", "analysis": msg})),
                ))
            } else {
                Ok(Json(json!({"status": "error", "analysis": msg})))
            }
        }
    }
}

fn is_local_only_policy_error(msg: &str) -> bool {
    msg.contains("LocalOnly")
        || msg.contains("strict loopback")
        || msg.contains("Blocked HTTP redirect")
}

// =========================================================================
// Internal WPF-parity bridge routes (/internal/*)
// =========================================================================

async fn internal_health(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    Ok(Json(json!({"status": "ok", "engine": "aemeath-rust"})))
}

async fn internal_stats(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    let stats = st.stats.lock().unwrap().clone();
    Ok(Json(serde_json::to_value(stats).unwrap_or_default()))
}

async fn internal_pet_state(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    let ps = *st.pet_state.lock().unwrap();
    Ok(Json(json!({"state": ps.as_str()})))
}

async fn internal_screen(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    Ok(Json(
        json!({"status": "ok", "context": "Local screen context bridge active"}),
    ))
}

async fn internal_music_control(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
    Json(body): Json<Value>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    Ok(Json(json!({"status": "ok", "received": body})))
}

#[derive(Deserialize)]
struct InternalSearchBody {
    query: String,
    #[serde(default = "default_top_k")]
    limit: usize,
}

async fn internal_rag_search(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
    Json(body): Json<InternalSearchBody>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    let hits = st
        .rag
        .search_sync(&body.query, body.limit)
        .unwrap_or_default();
    Ok(Json(json!({"results": hits})))
}

async fn internal_memory_search(
    headers: HeaderMap,
    State(st): State<Arc<ServerState>>,
    Json(body): Json<InternalSearchBody>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    check_auth(&headers, &st)?;
    let work_mode = st.config.lock().unwrap().work_mode;
    let (block, telemetry) = st
        .memory
        .recall_for_destination(
            &body.query,
            body.limit,
            MemoryEgressDestination::ExternalMcp,
            work_mode,
        )
        .unwrap_or_else(|_| {
            (
                aemeath_memory::PreparedMemoryPromptBlock {
                    prompt_text: String::new(),
                    included_ids: Vec::new(),
                    pseudonym_map: Default::default(),
                    pseudonymized_count: 0,
                    blocked_count: 0,
                },
                aemeath_memory::MemoryRecallTelemetry {
                    vector_hits: 0,
                    fts_hits: 0,
                    tripartite_hits: 0,
                    graph_expansions: 0,
                    embedding_model: String::new(),
                    latency_us: 0,
                },
            )
        });
    Ok(Json(json!({
        "prompt_text": block.prompt_text,
        "included_ids": block.included_ids,
        "blocked_count": block.blocked_count,
        "telemetry": telemetry
    })))
}
