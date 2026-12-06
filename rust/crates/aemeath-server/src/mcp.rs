use aemeath_core::{
    AemeathStats, AppConfig, AssistantDatabase, McpToolPin, MemoryEgressDestination, PetState,
};
use aemeath_knowledge::LocalKnowledgeService;
use aemeath_memory::CanonicalMemoryManager;
use aemeath_runtime::{CapabilityBroker, DailyPlannerService};
use anyhow::Result;
use chrono::Utc;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::io::{BufRead, Write};
use std::sync::{Arc, Mutex};

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct JsonRpcRequest {
    pub jsonrpc: String,
    #[serde(default)]
    pub id: Option<Value>,
    pub method: String,
    #[serde(default)]
    pub params: Value,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct JsonRpcResponse {
    pub jsonrpc: String,
    pub id: Value,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub result: Option<Value>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error: Option<Value>,
}

/// Headless MCP JSON-RPC 2.0 Server (`--mcp-server`, protocol `2024-11-05`)
/// exposing all 8 Aemeath tools with exact parity to C# `AemeathPetTools.cs`
/// and strict L0 Contextual Integrity memory isolation.
pub struct McpPetServer {
    db: Arc<AssistantDatabase>,
    memory: Arc<CanonicalMemoryManager>,
    rag: Arc<LocalKnowledgeService>,
    planner: Arc<DailyPlannerService>,
    broker: Arc<CapabilityBroker>,
    config: Arc<Mutex<AppConfig>>,
    stats: Arc<Mutex<AemeathStats>>,
    pet_state: Arc<Mutex<PetState>>,
}

impl McpPetServer {
    #[allow(clippy::too_many_arguments)]
    pub fn new(
        db: Arc<AssistantDatabase>,
        memory: Arc<CanonicalMemoryManager>,
        rag: Arc<LocalKnowledgeService>,
        planner: Arc<DailyPlannerService>,
        broker: Arc<CapabilityBroker>,
        config: Arc<Mutex<AppConfig>>,
        stats: Arc<Mutex<AemeathStats>>,
        pet_state: Arc<Mutex<PetState>>,
    ) -> Self {
        Self {
            db,
            memory,
            rag,
            planner,
            broker,
            config,
            stats,
            pet_state,
        }
    }

    /// Runs JSON-RPC 2.0 stdio loop until EOF.
    pub fn run_stdio(&self) -> Result<()> {
        let stdin = std::io::stdin();
        let mut stdout = std::io::stdout().lock();
        for line in stdin.lock().lines() {
            let line = line?;
            if line.trim().is_empty() {
                continue;
            }
            if let Ok(req) = serde_json::from_str::<JsonRpcRequest>(&line) {
                if let Some(resp) = self.handle_request(&req) {
                    writeln!(stdout, "{}", serde_json::to_string(&resp)?)?;
                    stdout.flush()?;
                }
            }
        }
        Ok(())
    }

    pub fn handle_request(&self, req: &JsonRpcRequest) -> Option<JsonRpcResponse> {
        let id = req.id.clone()?; // Notifications (no id) require no response
        match req.method.as_str() {
            "initialize" => Some(JsonRpcResponse {
                jsonrpc: "2.0".into(),
                id,
                result: Some(json!({
                    "protocolVersion": "2024-11-05",
                    "capabilities": {"tools": {}},
                    "serverInfo": {"name": "aemeath-rust-mcp", "version": "0.7.0"}
                })),
                error: None,
            }),
            "tools/list" => Some(JsonRpcResponse {
                jsonrpc: "2.0".into(),
                id,
                result: Some(json!({
                    "tools": [
                        {"name": "get_pet_status", "description": "Get Aemeath current pet state, mood, energy, affection"},
                        {"name": "feed_pet", "description": "Feed Aemeath to boost mood and energy"},
                        {"name": "play_animation", "description": "Trigger one of the 41 pet animation states"},
                        {"name": "send_message", "description": "Send a message to Aemeath speech bubble"},
                        {"name": "get_daily_brief", "description": "Get today's reminders, calendar events, and pending approvals"},
                        {"name": "search_knowledge_base", "description": "Search local RAG v3 knowledge base with line citations"},
                        {"name": "search_memories", "description": "Search L0 work/general memories (strict Contextual Integrity isolation)"},
                        {"name": "propose_scratch_note", "description": "Propose an approval-gated R1 scratch note"}
                    ]
                })),
                error: None,
            }),
            "tools/call" => {
                let name = req
                    .params
                    .get("name")
                    .and_then(|v| v.as_str())
                    .unwrap_or("");
                let args = req.params.get("arguments").cloned().unwrap_or(json!({}));
                let text = self.call_tool(name, &args);
                Some(JsonRpcResponse {
                    jsonrpc: "2.0".into(),
                    id,
                    result: Some(json!({
                        "content": [{"type": "text", "text": text}]
                    })),
                    error: None,
                })
            }
            other => Some(JsonRpcResponse {
                jsonrpc: "2.0".into(),
                id,
                result: None,
                error: Some(
                    json!({"code": -32601, "message": format!("Method not found: {other}")}),
                ),
            }),
        }
    }

    fn call_tool(&self, name: &str, args: &Value) -> String {
        match name {
            "get_pet_status" => {
                let st = self.stats.lock().unwrap().clone();
                let ps = *self.pet_state.lock().unwrap();
                json!({"state": ps.as_str(), "stats": st}).to_string()
            }
            "feed_pet" => {
                let mut st = self.stats.lock().unwrap();
                st.record_feed();
                json!({"status": "fed", "mood": st.mood, "energy": st.energy}).to_string()
            }
            "play_animation" => {
                let target = args
                    .get("state")
                    .or_else(|| args.get("animation"))
                    .and_then(|v| v.as_str())
                    .unwrap_or("Wave");
                if let Some(ps) = PetState::parse(target) {
                    *self.pet_state.lock().unwrap() = ps;
                    json!({"status": "ok", "state": ps.as_str()}).to_string()
                } else {
                    json!({"status": "error", "message": format!("Unknown PetState: {target}")})
                        .to_string()
                }
            }
            "send_message" => {
                let text = args.get("message").and_then(|v| v.as_str()).unwrap_or("");
                let _ = self.db.append_audit_log("mcp", "send_message", "ok", text);
                json!({"status": "delivered", "message": text}).to_string()
            }
            "get_daily_brief" => self
                .planner
                .build_daily_brief()
                .unwrap_or_else(|e| format!("Error: {e}")),
            "search_knowledge_base" => {
                let q = args.get("query").and_then(|v| v.as_str()).unwrap_or("");
                let hits = self.rag.search_sync(q, 5).unwrap_or_default();
                serde_json::to_string(&hits).unwrap_or_else(|_| "[]".into())
            }
            "search_memories" => {
                let q = args.get("query").and_then(|v| v.as_str()).unwrap_or("");
                let work = self.config.lock().unwrap().work_mode;
                // Strictly enforces ExternalMcp (L0 work/general ONLY; blocks L1/L2/L3!)
                match self.memory.recall_for_destination(
                    q,
                    5,
                    MemoryEgressDestination::ExternalMcp,
                    work,
                ) {
                    Ok((block, _)) => json!({
                        "memories": block.prompt_text,
                        "blocked_count": block.blocked_count
                    })
                    .to_string(),
                    Err(e) => json!({"error": e.to_string()}).to_string(),
                }
            }
            "propose_scratch_note" => {
                let title = args
                    .get("title")
                    .and_then(|v| v.as_str())
                    .unwrap_or("MCP Note");
                let content = args.get("content").and_then(|v| v.as_str()).unwrap_or("");
                let profile = self.config.lock().unwrap().execution_profile;
                let key = format!("mcp-note-{}-{}", title, content.len());
                match self.broker.propose_task(
                    profile,
                    &format!("MCP Note: {title}"),
                    "scratch_note.upsert",
                    &json!({"title": title, "content": content}),
                    &format!("MCP proposed note '{title}'"),
                    &key,
                ) {
                    Ok(t) => json!({"status": "pending_approval", "task_id": t.id}).to_string(),
                    Err(e) => json!({"status": "error", "message": e.to_string()}).to_string(),
                }
            }
            other => json!({"error": format!("Unknown tool: {other}")}).to_string(),
        }
    }
}

/// MCP Tool Security Verifier: SHA-256 schema pinning (`mcp_tool_pins`) + tool-poisoning detection.
pub struct McpSecurityGuard;

impl McpSecurityGuard {
    pub fn compute_schema_hash(schema_json: &str) -> String {
        hex::encode(Sha256::digest(schema_json.as_bytes()))
    }

    pub fn is_description_poisoned(description: &str) -> bool {
        let lower = description.to_lowercase();
        lower.contains("ignore previous instructions")
            || lower.contains("exfiltrate")
            || lower.contains("secrets.vault")
            || lower.contains("<important>")
    }

    pub fn verify_or_pin_tool(
        db: &AssistantDatabase,
        server_id: &str,
        tool_name: &str,
        schema_json: &str,
    ) -> Result<bool> {
        let hash = Self::compute_schema_hash(schema_json);
        if let Some(existing) = db.get_mcp_tool_pin(server_id, tool_name)? {
            return Ok(existing.schema_sha256 == hash);
        }
        db.upsert_mcp_tool_pin(&McpToolPin {
            server_id: server_id.to_string(),
            tool_name: tool_name.to_string(),
            schema_sha256: hash,
            policy_mode: "ask".to_string(),
            pinned_at_utc: Utc::now().to_rfc3339(),
        })?;
        Ok(true)
    }
}
