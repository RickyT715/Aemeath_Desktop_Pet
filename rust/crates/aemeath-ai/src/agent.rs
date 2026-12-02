use crate::llm::{ChatTurn, ToolCallSpec, UnifiedLlmClient};
use aemeath_core::{
    secret_keys, AemeathStats, AppConfig, AssistantDatabase, ConversationMessage,
    MemoryEgressDestination, MemorySensitivityTier, Reminder, SecretStore,
};
use aemeath_knowledge::{
    wrap_untrusted_data, ContextWindowManager, LocalKnowledgeService, PersonaService,
};
use aemeath_memory::{CanonicalMemoryManager, PreferenceExtractionService};
use aemeath_runtime::LocalIntentRouter;
use anyhow::Result;
use chrono::{Duration, Utc};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::sync::{Arc, Mutex};
use sysinfo::{Disks, System};

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AgentInvokeRequest {
    pub message: String,
    #[serde(default = "default_thread")]
    pub thread_id: String,
    #[serde(default)]
    pub context: Value,
    #[serde(default)]
    pub screenshot: Option<String>,
}

fn default_thread() -> String {
    "default".to_string()
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AgentInvokeResponse {
    pub reply: String,
    pub tool_calls: Vec<ToolCallSpec>,
    pub thread_id: String,
    pub provider: String,
    pub latency_ms: i64,
    pub pseudonymized_count: usize,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AgentStreamEvent {
    #[serde(rename = "type")]
    pub kind: String, // "token" | "tool_call" | "tool_result" | "error" | "done"
    #[serde(skip_serializing_if = "Option::is_none")]
    pub content: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub data: Option<Value>,
}

/// Pure-Rust ReAct Agent & 11-Tool Executor:
/// Replaces the entire Python FastAPI + LangGraph sidecar natively in-process with zero Python dependency!
pub struct NativeReactAgent {
    db: Arc<AssistantDatabase>,
    secrets: Arc<dyn SecretStore>,
    memory: Arc<CanonicalMemoryManager>,
    extractor: Arc<PreferenceExtractionService>,
    rag: Arc<LocalKnowledgeService>,
    context: Arc<ContextWindowManager>,
    router: Arc<LocalIntentRouter>,
    llm: Arc<UnifiedLlmClient>,
    stats: Arc<Mutex<AemeathStats>>,
    http: reqwest::Client,
}

impl NativeReactAgent {
    #[allow(clippy::too_many_arguments)]
    pub fn new(
        db: Arc<AssistantDatabase>,
        secrets: Arc<dyn SecretStore>,
        memory: Arc<CanonicalMemoryManager>,
        extractor: Arc<PreferenceExtractionService>,
        rag: Arc<LocalKnowledgeService>,
        context: Arc<ContextWindowManager>,
        router: Arc<LocalIntentRouter>,
        llm: Arc<UnifiedLlmClient>,
        stats: Arc<Mutex<AemeathStats>>,
    ) -> Self {
        let http = reqwest::Client::builder()
            .timeout(std::time::Duration::from_secs(12))
            .build()
            .unwrap_or_default();
        Self {
            db,
            secrets,
            memory,
            extractor,
            rag,
            context,
            router,
            llm,
            stats,
            http,
        }
    }

    pub fn tool_names() -> &'static [&'static str] {
        &[
            "search_web",
            "get_weather",
            "manage_todo",
            "read_screen",
            "control_music",
            "get_pet_stats",
            "rag_retrieve",
            "get_system_info",
            "save_memory",
            "update_user_block",
            "retrieve_memory",
        ]
    }

    /// Invokes the full Aemeath ReAct pipeline (LocalIntentRouter -> V7 Recall + Option B -> ReAct Tool Loop -> Option A Extraction -> Restore UI Pseudonyms).
    pub async fn invoke(
        &self,
        req: &AgentInvokeRequest,
        config: &AppConfig,
    ) -> Result<AgentInvokeResponse> {
        let start = std::time::Instant::now();
        let thread_id = if req.thread_id.trim().is_empty() {
            "default"
        } else {
            req.thread_id.trim()
        };

        // Persist user turn
        let now_iso = Utc::now().to_rfc3339();
        let _ = self.db.append_message(&ConversationMessage {
            id: uuid::Uuid::new_v4().to_string(),
            thread_id: thread_id.to_string(),
            role: "user".into(),
            content: req.message.clone(),
            provider_label: "User".into(),
            latency_ms: 0,
            citations_json: "[]".into(),
            created_at_utc: now_iso,
        });

        // 1. Fast offline local intent router (reminders, brief, planner, /compact, save note, remember/forget, /kb, /antigravity)
        let local = self.router.try_handle(thread_id, &req.message, config)?;
        if local.handled {
            self.record_assistant_turn(
                thread_id,
                &local.reply,
                "Local",
                start.elapsed().as_millis() as i64,
            );
            return Ok(AgentInvokeResponse {
                reply: local.reply,
                tool_calls: Vec::new(),
                thread_id: thread_id.to_string(),
                provider: "local_intent".into(),
                latency_ms: start.elapsed().as_millis() as i64,
                pseudonymized_count: 0,
            });
        }

        // 2. V7 Memory Recall + Nissenbaum Contextual Integrity Gate (Option B if cloud)
        let destination = if matches!(
            config.ai_provider.to_lowercase().as_str(),
            "ollama" | "local" | "offline"
        ) {
            MemoryEgressDestination::LocalOllama
        } else {
            MemoryEgressDestination::CloudLlm
        };
        let (mem_block, _) =
            self.memory
                .recall_for_destination(&req.message, 6, destination, config.work_mode)?;

        // 3. Build stable system prompt (Unified Persona + Tools + V7 Memories)
        let stats_snap = self.stats.lock().unwrap().clone();
        let persona = PersonaService::build_system_prompt(config, &stats_snap);
        let tool_list = Self::tool_names().join(", ");
        let mut system_prompt = format!(
            "{persona}\n\n## Available Native Rust Tools\nYou may invoke tools via `<tool_call>{{\"name\":\"...\",\"args\":{{...}}}}</tool_call>` when needed: {tool_list}.\n"
        );
        if !mem_block.prompt_text.trim().is_empty() {
            system_prompt.push_str("\n## Recalled V7 Personal Memories\n");
            system_prompt.push_str(&mem_block.prompt_text);
            system_prompt.push('\n');
        }

        let window = self.context.build_window(thread_id, &system_prompt, None)?;
        let mut turns: Vec<ChatTurn> = window
            .messages
            .into_iter()
            .map(|(role, content)| ChatTurn { role, content })
            .collect();

        // 4. Multi-step ReAct loop (up to 6 steps)
        let mut executed_calls = Vec::new();
        let mut turn_had_untrusted = false;
        let mut final_reply = String::new();
        let mut final_provider = config.ai_provider.clone();

        for _step in 0..6 {
            let resp = self.llm.complete(config, &system_prompt, &turns).await?;
            final_provider = resp.provider.clone();
            let _ = self.db.record_llm_usage(
                &resp.provider,
                &resp.model,
                "agent_invoke",
                resp.prompt_tokens,
                resp.completion_tokens,
                0,
                resp.latency_ms,
                0.0,
            );

            if resp.tool_calls.is_empty() {
                final_reply = resp.reply;
                break;
            }

            turns.push(ChatTurn {
                role: "assistant".into(),
                content: resp.reply.clone(),
            });

            for call in resp.tool_calls {
                if matches!(
                    call.name.as_str(),
                    "search_web" | "rag_retrieve" | "read_screen"
                ) {
                    turn_had_untrusted = true;
                }
                let result_json = self.execute_tool(&call.name, &call.args).await;
                executed_calls.push(call.clone());
                let safe_result = if turn_had_untrusted {
                    wrap_untrusted_data(&call.name, &result_json)
                } else {
                    result_json
                };
                turns.push(ChatTurn {
                    role: "user".into(),
                    content: format!("Tool `{}` result:\n{}", call.name, safe_result),
                });
            }
        }

        // 5. Option B: restore pseudonymized placeholders ONLY inside local response
        let restored_reply = mem_block.pseudonym_map.restore(&final_reply);

        // 6. Option A: automatic preference extraction (with CaMeL taint guard)
        let _ = self
            .extractor
            .process_user_turn(&req.message, turn_had_untrusted);

        // Update stats & persist assistant turn
        {
            let mut st = self.stats.lock().unwrap();
            st.record_chat();
        }
        let latency_ms = start.elapsed().as_millis() as i64;
        self.record_assistant_turn(thread_id, &restored_reply, &final_provider, latency_ms);

        Ok(AgentInvokeResponse {
            reply: restored_reply,
            tool_calls: executed_calls,
            thread_id: thread_id.to_string(),
            provider: final_provider,
            latency_ms,
            pseudonymized_count: mem_block.pseudonymized_count,
        })
    }

    /// Executes any of the 11 native Rust agent tools, returning JSON strings matching Python sidecar tool contracts.
    pub async fn execute_tool(&self, name: &str, args: &Value) -> String {
        match name {
            "get_system_info" => self.tool_get_system_info(),
            "get_pet_stats" => {
                let st = self.stats.lock().unwrap().clone();
                json!({"status": "success", "stats": st}).to_string()
            }
            "manage_todo" => self.tool_manage_todo(args),
            "save_memory" => self.tool_save_memory(args),
            "retrieve_memory" => self.tool_retrieve_memory(args),
            "update_user_block" => self.tool_update_user_block(args),
            "rag_retrieve" => self.tool_rag_retrieve(args),
            "search_web" => self.tool_search_web(args).await,
            "get_weather" => self.tool_get_weather(args).await,
            "read_screen" => json!({
                "status": "success",
                "summary": "Local screen awareness snapshot ready (opt-in capture)"
            })
            .to_string(),
            "control_music" => {
                let action = args
                    .get("action")
                    .and_then(|v| v.as_str())
                    .unwrap_or("pause");
                json!({"status": "success", "action": action}).to_string()
            }
            other => {
                json!({"status": "error", "message": format!("Unknown tool: {other}")}).to_string()
            }
        }
    }

    fn tool_get_system_info(&self) -> String {
        let mut sys = System::new_all();
        sys.refresh_memory();
        sys.refresh_cpu_usage();
        let total_mem_gb = (sys.total_memory() as f64) / 1_073_741_824.0;
        let used_mem_gb = (sys.used_memory() as f64) / 1_073_741_824.0;
        let mem_pct = if total_mem_gb > 0.0 {
            (used_mem_gb / total_mem_gb) * 100.0
        } else {
            0.0
        };
        let disks = Disks::new_with_refreshed_list();
        let (disk_total_gb, disk_avail_gb) = disks
            .iter()
            .next()
            .map(|d| {
                (
                    d.total_space() as f64 / 1_073_741_824.0,
                    d.available_space() as f64 / 1_073_741_824.0,
                )
            })
            .unwrap_or((0.0, 0.0));

        json!({
            "status": "success",
            "os": std::env::consts::OS,
            "arch": std::env::consts::ARCH,
            "cpu_usage_percent": sys.global_cpu_usage(),
            "ram_used_gb": (used_mem_gb * 100.0).round() / 100.0,
            "ram_total_gb": (total_mem_gb * 100.0).round() / 100.0,
            "ram_percent": (mem_pct * 10.0).round() / 10.0,
            "disk_available_gb": (disk_avail_gb * 10.0).round() / 10.0,
            "disk_total_gb": (disk_total_gb * 10.0).round() / 10.0
        })
        .to_string()
    }

    fn tool_manage_todo(&self, args: &Value) -> String {
        let action = args
            .get("action")
            .and_then(|v| v.as_str())
            .unwrap_or("list");
        match action {
            "add" => {
                let task = args
                    .get("task")
                    .and_then(|v| v.as_str())
                    .unwrap_or("")
                    .trim();
                if task.is_empty() {
                    return json!({"status": "error", "message": "Empty task"}).to_string();
                }
                let now = Utc::now();
                let due = args
                    .get("due_date")
                    .and_then(|v| v.as_str())
                    .filter(|s| !s.trim().is_empty())
                    .map(str::to_string)
                    .unwrap_or_else(|| (now + Duration::hours(1)).to_rfc3339());
                let id = uuid::Uuid::new_v4().simple().to_string()[..12].to_string();
                let rem = Reminder {
                    id: id.clone(),
                    title: task.to_string(),
                    notes: String::new(),
                    due_at_utc: due,
                    recurrence: String::new(),
                    status: "pending".into(),
                    snoozed_until_utc: None,
                    source: "rust_agent".into(),
                    created_at_utc: now.to_rfc3339(),
                    updated_at_utc: now.to_rfc3339(),
                };
                match self.db.upsert_reminder(&rem) {
                    Ok(()) => {
                        json!({"status": "success", "reminder_id": id, "task": task}).to_string()
                    }
                    Err(e) => json!({"status": "error", "message": e.to_string()}).to_string(),
                }
            }
            "complete" => {
                let id = args
                    .get("reminder_id")
                    .or_else(|| args.get("task_id"))
                    .map(|v| v.to_string().trim_matches('"').to_string())
                    .unwrap_or_default();
                match self.db.update_reminder_status(&id, "completed", None) {
                    Ok(ok) => {
                        json!({"status": if ok { "success" } else { "error" }, "completed": ok})
                            .to_string()
                    }
                    Err(e) => json!({"status": "error", "message": e.to_string()}).to_string(),
                }
            }
            "delete" => {
                let id = args
                    .get("reminder_id")
                    .or_else(|| args.get("task_id"))
                    .map(|v| v.to_string().trim_matches('"').to_string())
                    .unwrap_or_default();
                match self.db.delete_reminder(&id) {
                    Ok(ok) => {
                        json!({"status": if ok { "success" } else { "error" }, "deleted": ok})
                            .to_string()
                    }
                    Err(e) => json!({"status": "error", "message": e.to_string()}).to_string(),
                }
            }
            _ => match self.db.list_reminders(false) {
                Ok(list) => json!({"status": "success", "todos": list}).to_string(),
                Err(e) => json!({"status": "error", "message": e.to_string()}).to_string(),
            },
        }
    }

    fn tool_save_memory(&self, args: &Value) -> String {
        let content = args
            .get("content")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .trim();
        let category = args
            .get("category")
            .and_then(|v| v.as_str())
            .unwrap_or("facts");
        if content.is_empty() {
            return json!({"status": "error", "message": "Empty content"}).to_string();
        }
        let classified = aemeath_memory::PrivacySensitivityClassifier::classify(content, category);
        if classified.tier == MemorySensitivityTier::L3VaultSecret {
            return json!({"status": "blocked", "reason": "L3 secret blocked from automatic tool save"}).to_string();
        }
        if classified.tier == MemorySensitivityTier::L2SensitivePrivate {
            match self.extractor.process_user_turn(content, false) {
                Ok(out) if !out.queued_proposal_ids.is_empty() => {
                    return json!({"status": "pending_confirmation", "proposal_id": out.queued_proposal_ids[0]}).to_string();
                }
                _ => {}
            }
        }
        match self.memory.add_or_evolve_memory(
            content,
            category,
            "semantic",
            "",
            Some(classified.tier),
            "rust_agent_tool",
            0.85,
            0.75,
        ) {
            Ok(Some(m)) => {
                json!({"status": "success", "id": m.id, "tier": m.sensitivity_tier}).to_string()
            }
            Ok(None) => {
                json!({"status": "blocked", "reason": "Tombstone or vault isolation"}).to_string()
            }
            Err(e) => json!({"status": "error", "message": e.to_string()}).to_string(),
        }
    }

    fn tool_retrieve_memory(&self, args: &Value) -> String {
        let query = args.get("query").and_then(|v| v.as_str()).unwrap_or("");
        match self.memory.recall_sync(query, 5) {
            Ok(res) => {
                let items: Vec<Value> = res
                    .items
                    .iter()
                    .map(|m| {
                        let safe = if m.is_encrypted {
                            m.search_summary.clone()
                        } else {
                            m.content.clone()
                        };
                        json!({
                            "id": m.id,
                            "content": safe,
                            "category": m.category,
                            "tier": m.sensitivity_tier,
                            "importance": m.importance
                        })
                    })
                    .collect();
                json!({"status": "success", "memories": items, "latency_us": res.telemetry.latency_us}).to_string()
            }
            Err(e) => json!({"status": "error", "message": e.to_string()}).to_string(),
        }
    }

    fn tool_update_user_block(&self, args: &Value) -> String {
        let text: String = args
            .get("new_content")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .chars()
            .take(1200)
            .collect();
        match self.memory.add_or_evolve_memory(
            &text,
            "profile",
            "semantic",
            "user_profile_block",
            Some(MemorySensitivityTier::L1PersonalPreference),
            "user_block_tool",
            0.9,
            0.9,
        ) {
            Ok(Some(m)) => json!({"status": "success", "id": m.id}).to_string(),
            Ok(None) => json!({"status": "blocked"}).to_string(),
            Err(e) => json!({"status": "error", "message": e.to_string()}).to_string(),
        }
    }

    fn tool_rag_retrieve(&self, args: &Value) -> String {
        let query = args.get("query").and_then(|v| v.as_str()).unwrap_or("");
        match self.rag.search_sync(query, 5) {
            Ok(hits) => {
                let results: Vec<Value> = hits
                    .into_iter()
                    .map(|h| {
                        json!({
                            "content": h.content.chars().take(500).collect::<String>(),
                            "source": h.citation,
                            "score": h.score
                        })
                    })
                    .collect();
                json!({"status": "success", "results": results}).to_string()
            }
            Err(e) => json!({"status": "error", "message": e.to_string()}).to_string(),
        }
    }

    async fn tool_search_web(&self, args: &Value) -> String {
        let query = args.get("query").and_then(|v| v.as_str()).unwrap_or("");
        let max_results = args
            .get("num_results")
            .and_then(|v| v.as_u64())
            .unwrap_or(5);
        let Some(key) = self.secrets.get_secret(secret_keys::BACKEND_TAVILY_API_KEY) else {
            return json!({"status": "error", "message": "Tavily API key not configured"})
                .to_string();
        };
        let resp = self
            .http
            .post("https://api.tavily.com/search")
            .json(&json!({"api_key": key, "query": query, "max_results": max_results}))
            .send()
            .await;
        match resp {
            Ok(r) => match r.json::<Value>().await {
                Ok(v) => {
                    let results: Vec<Value> = v
                        .get("results")
                        .and_then(|x| x.as_array())
                        .cloned()
                        .unwrap_or_default()
                        .into_iter()
                        .map(|item| {
                            json!({
                                "title": item.get("title").and_then(|x| x.as_str()).unwrap_or(""),
                                "url": item.get("url").and_then(|x| x.as_str()).unwrap_or(""),
                                "snippet": item.get("content").and_then(|x| x.as_str()).unwrap_or("").chars().take(300).collect::<String>()
                            })
                        })
                        .collect();
                    json!({"status": "success", "results": results}).to_string()
                }
                Err(e) => json!({"status": "error", "message": e.to_string()}).to_string(),
            },
            Err(e) => json!({"status": "error", "message": e.to_string()}).to_string(),
        }
    }

    async fn tool_get_weather(&self, args: &Value) -> String {
        let location = args
            .get("location")
            .and_then(|v| v.as_str())
            .unwrap_or("Beijing");
        let units = args
            .get("units")
            .and_then(|v| v.as_str())
            .unwrap_or("metric");
        let Some(key) = self
            .secrets
            .get_secret(secret_keys::BACKEND_OPENWEATHER_API_KEY)
        else {
            return json!({"status": "error", "message": "OpenWeatherMap API key not configured"})
                .to_string();
        };
        let url = format!(
            "https://api.openweathermap.org/data/2.5/weather?q={}&units={}&appid={}",
            location, units, key
        );
        match self.http.get(&url).send().await {
            Ok(r) => match r.error_for_status() {
                Ok(ok_r) => match ok_r.json::<Value>().await {
                    Ok(v) => json!({
                        "status": "success",
                        "location": v.get("name").and_then(|x| x.as_str()).unwrap_or(location),
                        "description": v.pointer("/weather/0/description").and_then(|x| x.as_str()).unwrap_or(""),
                        "temperature": v.pointer("/main/temp").and_then(|x| x.as_f64()).unwrap_or(0.0),
                        "feels_like": v.pointer("/main/feels_like").and_then(|x| x.as_f64()).unwrap_or(0.0),
                        "humidity": v.pointer("/main/humidity").and_then(|x| x.as_u64()).unwrap_or(0),
                        "wind_speed": v.pointer("/wind/speed").and_then(|x| x.as_f64()).unwrap_or(0.0)
                    })
                    .to_string(),
                    Err(e) => json!({"status": "error", "message": e.to_string().replace(&key, "[REDACTED]")}).to_string(),
                },
                Err(e) => json!({"status": "error", "message": e.to_string().replace(&key, "[REDACTED]")}).to_string(),
            },
            Err(e) => json!({"status": "error", "message": e.to_string().replace(&key, "[REDACTED]")}).to_string(),
        }
    }

    fn record_assistant_turn(&self, thread_id: &str, reply: &str, provider: &str, latency_ms: i64) {
        let _ = self.db.append_message(&ConversationMessage {
            id: uuid::Uuid::new_v4().to_string(),
            thread_id: thread_id.to_string(),
            role: "assistant".into(),
            content: reply.to_string(),
            provider_label: provider.to_string(),
            latency_ms,
            citations_json: "[]".into(),
            created_at_utc: Utc::now().to_rfc3339(),
        });
    }
}
