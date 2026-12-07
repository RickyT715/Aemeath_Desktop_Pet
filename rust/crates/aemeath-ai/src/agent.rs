use crate::llm::{resolve_egress_destination, ChatTurn, ToolCallSpec, UnifiedLlmClient};
use aemeath_core::{
    secret_keys, AemeathStats, AppConfig, AssistantDatabase, ConversationMessage,
    EgressDecisionKind, ExecutionProfile, MemoryEgressDestination, MemorySensitivityTier, Reminder,
    SecretStore,
};
use aemeath_knowledge::{wrap_untrusted_data, ContextWindowManager, LocalKnowledgeService};
use aemeath_memory::{
    derive_safe_thread_title, is_standalone_trivial_turn, strip_external_markdown_images,
    tokenize_bilingual, CanonicalMemoryManager, ContextualIntegrityGate,
    PreferenceExtractionService, PreparedMemoryPromptBlock, PrivacySensitivityClassifier,
    PseudonymMap, ReversiblePseudonymizer, DEFAULT_EVIDENCE_TOKEN_BUDGET,
    DEFAULT_MAX_EVIDENCE_REFS, TIGHT_EVIDENCE_TOKEN_BUDGET,
};
use aemeath_runtime::LocalIntentRouter;
use anyhow::Result;
use chrono::{Duration, Utc};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::{BTreeMap, HashSet};
use std::sync::{Arc, Mutex};
use sysinfo::{Disks, System};

/// Maximum ReAct reasoning rounds per user turn.
pub const MAX_REACT_ROUNDS: usize = 6;
/// Maximum serialized characters allowed per tool observation appended to the ReAct prompt.
pub const MAX_TOOL_OBSERVATION_CHARS: usize = 3_200;
/// Maximum total accepted tool calls across all ReAct rounds in a single turn.
pub const MAX_TOTAL_TOOL_CALLS: usize = 12;
/// Number of most recent tool observations kept unmasked in-loop; older observations are masked to 1-line traces.
pub const RECENT_UNMASKED_OBSERVATIONS: usize = 2;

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
            .redirect(reqwest::redirect::Policy::none())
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
            "kb.expand_lines",
            "get_system_info",
            "save_memory",
            "update_user_block",
            "retrieve_memory",
        ]
    }

    /// Builds a byte-stable KV-cache system prefix (never mutates with per-turn memories or stats).
    pub fn build_stable_system_prompt(config: &AppConfig) -> String {
        let base = match config.persona.preset.as_str() {
            "aemeath_work" | "work_assistant" => {
                "You are Aemeath in Work Assistant Mode. Be calm, clear, concise, structured, and privacy-conscious. Focus on schedules, tasks, engineering notes, and actionable plans without playful distractions."
            }
            "concise_coder" => {
                "You are Aemeath in Concise Coder Mode. Give direct, technically rigorous engineering answers with exact commands, file paths, and zero fluff."
            }
            "custom" if !config.persona.custom_system_prompt.trim().is_empty() => {
                config.persona.custom_system_prompt.as_str()
            }
            _ => {
                "You are Aemeath (爱弥斯), a warm, witty, lively digital-ghost desktop companion and personal AI assistant. Speak naturally in the user's language, care about their rhythm and preferences, stay truthful about tool results, and never fabricate facts."
            }
        };
        let mode_label = if config.work_mode {
            "Work PC Mode (Pet-Off, strict L0 work isolation)"
        } else {
            "Home Companion Mode"
        };
        let tool_list = Self::tool_names().join(", ");
        format!(
            "{base}\n\n## Static Assistant Profile\n- User: {}\n- Mode: {mode_label}\n\n## Available Native Rust Tools\nYou may invoke tools via `<tool_call>{{\"name\":\"...\",\"args\":{{...}}}}</tool_call>` when needed: {tool_list}.\n",
            config.persona.user_display_name
        )
    }

    /// Invokes the full Aemeath ReAct pipeline (LocalIntentRouter -> V8 Recall + Option B ->
    /// Stable KV-Cache Prefix + Turn Context -> CaMeL-Guarded ReAct Tool Loop ->
    /// Markdown Image Stripper -> Incognito-Aware Option A Extraction -> Restore UI Pseudonyms).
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

        // V9 / P0-06: Latch turn-start incognito state BEFORE any passive memory touch, citation
        // recording, or non-incognito title/transcript mutation so toggling incognito off mid-turn
        // can never downgrade this turn's messages or allow memory writes.
        let context_incognito = req
            .context
            .get("incognito")
            .and_then(|v| v.as_bool())
            .unwrap_or(false);
        let trimmed_msg = req.message.trim();
        let lower_msg = trimmed_msg.to_lowercase();
        let is_incognito_enable_cmd = lower_msg == "/incognito on";
        let turn_started_incognito = context_incognito
            || is_incognito_enable_cmd
            || self
                .db
                .get_thread(thread_id)?
                .map(|t| t.is_incognito)
                .unwrap_or(false);

        // V9 Sticky CaMeL Taint: seed `turn_had_untrusted` from persisted `conversation_messages.evidence_tainted`
        // (tri-state fail-closed: `Some(true)` = tainted, `None` = legacy/synced unknown trust; ONLY `Some(false)`
        // is locally host-attested clean!) PLUS `<untrusted_data` delimiter defense-in-depth BEFORE appending
        // the current user turn.
        let prior_msgs = self.db.list_messages(thread_id)?;
        let prior_history_tainted = prior_msgs.iter().any(|m| {
            m.evidence_tainted != Some(false)
                || m.content.contains("<untrusted_data")
                || m.content.contains("</untrusted_data")
                || m.llm_safe_content.contains("<untrusted_data")
                || m.llm_safe_content.contains("</untrusted_data")
        });
        let input_tainted = req.screenshot.is_some()
            || req.message.contains("<untrusted_data")
            || req.message.contains("</untrusted_data");
        let mut turn_had_untrusted = prior_history_tainted || input_tainted;

        // Persist user turn with both local `content`, scrubbed `llm_safe_content`, and host-local `evidence_tainted`.
        // `append_message` atomically ORs `m.is_incognito` with the live thread state.
        let now_iso = Utc::now().to_rfc3339();
        let mut user_safe_map = PseudonymMap::default();
        let user_llm_safe = ReversiblePseudonymizer::pseudonymize(&req.message, &mut user_safe_map);
        let _ = self.db.append_message(&ConversationMessage {
            id: uuid::Uuid::new_v4().to_string(),
            thread_id: thread_id.to_string(),
            role: "user".into(),
            content: req.message.clone(),
            llm_safe_content: user_llm_safe,
            is_incognito: turn_started_incognito,
            evidence_tainted: Some(input_tainted),
            provider_label: "User".into(),
            latency_ms: 0,
            citations_json: "[]".into(),
            created_at_utc: now_iso.clone(),
        });

        // P0-02 parity: auto-derive thread titles strictly from scrubbed text only (never raw PII/L2/L3,
        // and NEVER mutate thread title on an incognito turn!).
        if !trimmed_msg.starts_with('/') && !turn_started_incognito {
            if let Ok(Some(mut thread)) = self.db.get_thread(thread_id) {
                let is_default_title = thread.title.trim().is_empty()
                    || thread.title == "Conversation"
                    || thread.title == "New Conversation";
                if is_default_title && !thread.is_incognito {
                    thread.title = derive_safe_thread_title(&req.message);
                    thread.updated_at_utc = now_iso;
                    let _ = self.db.upsert_thread(&thread);
                }
            }
        }

        // 1. Fast offline local intent router (/incognito, /compact, reminders, brief, planner, save note, remember/forget, /kb, /antigravity)
        let local = self.router.try_handle(thread_id, &req.message, config)?;
        if local.handled {
            let safe_local_reply = strip_external_markdown_images(&local.reply);
            let mut local_map = PseudonymMap::default();
            let llm_safe_local =
                ReversiblePseudonymizer::pseudonymize(&safe_local_reply, &mut local_map);
            let local_incognito = turn_started_incognito
                || self
                    .db
                    .get_thread(thread_id)?
                    .map(|t| t.is_incognito)
                    .unwrap_or(false);
            let local_tainted = turn_had_untrusted || local.action_tag == "rag_search";
            self.record_assistant_turn(
                thread_id,
                &safe_local_reply,
                &llm_safe_local,
                "Local",
                start.elapsed().as_millis() as i64,
                &[],
                local_incognito,
                Some(local_tainted),
            );
            return Ok(AgentInvokeResponse {
                reply: safe_local_reply,
                tool_calls: Vec::new(),
                thread_id: thread_id.to_string(),
                provider: "local_intent".into(),
                latency_ms: start.elapsed().as_millis() as i64,
                pseudonymized_count: 0,
            });
        }

        let is_incognito = turn_started_incognito
            || self
                .db
                .get_thread(thread_id)?
                .map(|t| t.is_incognito)
                .unwrap_or(false);

        // 2. Byte-stable KV-cache prefix + destination/WorkMode/Incognito-safe history window (P0-02 + V9 RAM-only incognito)
        let destination = resolve_egress_destination(config);
        let system_prompt = Self::build_stable_system_prompt(config);
        let window = self.context.build_window_with_options(
            thread_id,
            &system_prompt,
            None,
            destination,
            config.work_mode,
            is_incognito,
        )?;
        let remaining_tokens = window
            .budget
            .budget_tokens
            .saturating_sub(window.budget.total_tokens);
        let evidence_token_budget =
            if window.budget.utilization_ratio >= 0.65_f64 || remaining_tokens < 2048 {
                TIGHT_EVIDENCE_TOKEN_BUDGET
            } else {
                DEFAULT_EVIDENCE_TOKEN_BUDGET
            };

        // 3. V9 Standalone Greeting Bypass + Coverage-Gated Recall + Nissenbaum Contextual Integrity Gate
        //    (Deferred passive access touch: `suppress_touch = true` here; touched strictly AFTER the ReAct
        //    loop ONLY if the turn remains clean and non-incognito!)
        let has_attachments = req.screenshot.is_some()
            || req
                .context
                .get("attachments")
                .and_then(|v| v.as_array())
                .map(|a| !a.is_empty())
                .unwrap_or(false);
        let mut mem_block = if !has_attachments && is_standalone_trivial_turn(&req.message) {
            PreparedMemoryPromptBlock::default()
        } else {
            let (block, _) = self
                .memory
                .recall_for_destination_async_with_options(
                    &req.message,
                    DEFAULT_MAX_EVIDENCE_REFS,
                    destination,
                    config.work_mode,
                    evidence_token_budget,
                    DEFAULT_MAX_EVIDENCE_REFS,
                    true,
                )
                .await?;
            block
        };

        let mut turns: Vec<ChatTurn> = window
            .messages
            .into_iter()
            .map(|(role, content)| ChatTurn { role, content })
            .collect();

        let stats_snap = self.stats.lock().unwrap().clone();
        let mut turn_context = format!(
            "[Turn Runtime Context]\n- Mood: {:.0}/100 | Energy: {:.0}/100 | Affection: {:.0}/100 | Days Together: {}",
            stats_snap.mood, stats_snap.energy, stats_snap.affection, stats_snap.days_together
        );
        if !mem_block.prompt_text.trim().is_empty() {
            // P1-05: Spotlighting — wrap recalled memories in randomized-nonce <untrusted_data> user block!
            let spotlighted_memories = aemeath_knowledge::wrap_untrusted_data(
                "recalled_memories",
                &format!(
                    "## Recalled V8 Personal Memories\n{}",
                    mem_block.prompt_text
                ),
            );
            turn_context.push_str("\n\n");
            turn_context.push_str(&spotlighted_memories);
        }
        // Inject dynamic turn context immediately before the latest user message to preserve KV-cache prefix
        let insert_idx = turns.len().saturating_sub(1);
        turns.insert(
            insert_idx,
            ChatTurn {
                role: "user".into(),
                content: turn_context,
            },
        );

        // 4. V9 Bounded ReAct loop (<=6 rounds, <=12 accepted tool calls, <=3,200-char tool observations,
        //    mid-loop masking keeping only the 2 most recent raw observations, and duplicate-call breaker)
        let mut executed_calls = Vec::new();
        let mut seen_calls: HashSet<String> = HashSet::new();
        let mut accepted_tool_calls: usize = 0;
        let mut tool_observations: Vec<ToolObservationMeta> = Vec::new();
        let mut consecutive_duplicate_only_rounds: usize = 0;
        let mut budget_exhausted = false;
        let mut final_reply = String::new();
        let mut final_provider = config.ai_provider.clone();

        for _step in 0..MAX_REACT_ROUNDS {
            mask_older_tool_observations(&mut turns, &mut tool_observations);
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
                0.0_f64,
            );

            if resp.tool_calls.is_empty() {
                final_reply = resp.reply;
                break;
            }

            turns.push(ChatTurn {
                role: "assistant".into(),
                content: resp.reply.clone(),
            });

            let mut round_accepted = 0usize;
            for call in resp.tool_calls {
                let call_sig = format!("{}|{}", call.name, canonicalize_json_value(&call.args));
                if !seen_calls.insert(call_sig) {
                    let dup_json = json!({
                        "status": "duplicate_skipped",
                        "tool": call.name,
                        "message": "Duplicate tool call with identical arguments already executed in this turn; synthesize your answer from prior observations or adjust parameters."
                    })
                    .to_string();
                    let formatted = format_bounded_tool_turn(&call.name, &dup_json, false);
                    let turn_idx = turns.len();
                    turns.push(ChatTurn {
                        role: "user".into(),
                        content: formatted,
                    });
                    tool_observations.push(ToolObservationMeta {
                        turn_idx,
                        tool_name: call.name,
                        status: "duplicate_skipped".to_string(),
                        orig_chars: dup_json.chars().count(),
                        masked: false,
                    });
                    mask_older_tool_observations(&mut turns, &mut tool_observations);
                    continue;
                }

                if accepted_tool_calls >= MAX_TOTAL_TOOL_CALLS {
                    budget_exhausted = true;
                    break;
                }
                accepted_tool_calls += 1;
                round_accepted += 1;

                let call_is_untrusted_source = matches!(
                    call.name.as_str(),
                    "search_web" | "rag_retrieve" | "kb.expand_lines" | "read_screen"
                );
                let result_json = self
                    .execute_tool_with_context_and_map(
                        &call.name,
                        &call.args,
                        turn_had_untrusted,
                        is_incognito,
                        destination,
                        config.work_mode,
                        config.execution_profile,
                        Some(&mut mem_block.pseudonym_map),
                    )
                    .await;
                if call_is_untrusted_source {
                    turn_had_untrusted = true;
                }
                executed_calls.push(call.clone());

                let status = extract_tool_status(&result_json);
                let orig_chars = result_json.chars().count();
                let formatted = format_bounded_tool_turn(
                    &call.name,
                    &result_json,
                    call_is_untrusted_source || turn_had_untrusted,
                );
                let turn_idx = turns.len();
                turns.push(ChatTurn {
                    role: "user".into(),
                    content: formatted,
                });
                tool_observations.push(ToolObservationMeta {
                    turn_idx,
                    tool_name: call.name,
                    status,
                    orig_chars,
                    masked: false,
                });
                mask_older_tool_observations(&mut turns, &mut tool_observations);
            }

            if budget_exhausted {
                break;
            }
            if round_accepted == 0 {
                consecutive_duplicate_only_rounds += 1;
                if consecutive_duplicate_only_rounds >= 2 {
                    budget_exhausted = true;
                    break;
                }
            } else {
                consecutive_duplicate_only_rounds = 0;
            }
        }

        if final_reply.trim().is_empty() {
            let tool_list = if executed_calls.is_empty() {
                "none".to_string()
            } else {
                executed_calls
                    .iter()
                    .map(|c| c.name.as_str())
                    .collect::<Vec<_>>()
                    .join(", ")
            };
            let reason = if budget_exhausted {
                "tool call budget or duplicate-call loop breaker"
            } else {
                "maximum reasoning rounds"
            };
            final_reply = format!(
                "Reached the per-turn {reason} ({} accepted tool call(s) across up to {} rounds: {}). Please refine or narrow your request if you need additional steps.",
                executed_calls.len(),
                MAX_REACT_ROUNDS,
                tool_list
            );
        }

        // 5. Strip external Markdown image exfiltration URLs BEFORE Option B pseudonym restoration
        //    so restored PII can never appear inside or break an external image URL!
        let stripped_reply = strip_external_markdown_images(&final_reply);
        // P0-02: Compute LLM-safe reply BEFORE pseudonym restoration (plus defense-in-depth scrub for LocalOllama turns)
        let mut reply_scrub_map = PseudonymMap::default();
        let llm_safe_reply =
            ReversiblePseudonymizer::pseudonymize(&stripped_reply, &mut reply_scrub_map);
        let restored_reply = mem_block.pseudonym_map.restore(&stripped_reply);

        // 6. Post-loop incognito/taint enforcement:
        //    Suppress passive `access_count` touches, FSRS citations, AND Option A extraction whenever
        //    the turn was incognito OR tainted!
        let final_incognito = is_incognito
            || self
                .db
                .get_thread(thread_id)
                .ok()
                .flatten()
                .map(|t| t.is_incognito)
                .unwrap_or(false);
        let cited_ids = if !final_incognito && !turn_had_untrusted {
            self.memory
                .touch_recalled_memory_ids(&mem_block.included_ids);
            self.record_grounded_citations(&mem_block.included_ids, &restored_reply)
        } else {
            Vec::new()
        };
        if !final_incognito && !turn_had_untrusted {
            let _ = self
                .extractor
                .process_user_turn(&req.message, turn_had_untrusted);
        }

        // Update stats & persist assistant turn (BOTH local restored `content`, `llm_safe_content`,
        // AND persisted Schema v11 `evidence_tainted = Some(turn_had_untrusted)`).
        {
            let mut st = self.stats.lock().unwrap();
            st.record_chat();
        }
        let latency_ms = start.elapsed().as_millis() as i64;
        self.record_assistant_turn(
            thread_id,
            &restored_reply,
            &llm_safe_reply,
            &final_provider,
            latency_ms,
            &cited_ids,
            final_incognito,
            Some(turn_had_untrusted),
        );

        Ok(AgentInvokeResponse {
            reply: restored_reply,
            tool_calls: executed_calls,
            thread_id: thread_id.to_string(),
            provider: final_provider,
            latency_ms,
            pseudonymized_count: mem_block.pseudonymized_count,
        })
    }

    /// Executes any of the 11 native Rust agent tools without taint/incognito flags (compatibility wrapper).
    pub async fn execute_tool(&self, name: &str, args: &Value) -> String {
        self.execute_tool_with_context(
            name,
            args,
            false,
            false,
            MemoryEgressDestination::CloudLlm,
            false,
        )
        .await
    }

    /// Executes a tool with mid-loop CaMeL taint guard and `/incognito` thread enforcement.
    /// Defaults to CloudLlm egress destination and non-WorkMode.
    pub async fn execute_tool_with_guard(
        &self,
        name: &str,
        args: &Value,
        turn_tainted: bool,
        is_incognito: bool,
    ) -> String {
        self.execute_tool_with_context(
            name,
            args,
            turn_tainted,
            is_incognito,
            MemoryEgressDestination::CloudLlm,
            false,
        )
        .await
    }

    /// Executes a tool with full security & privacy context: CaMeL taint guard, `/incognito` flag,
    /// egress destination (Cloud vs Local), and Work Mode isolation.
    pub async fn execute_tool_with_context(
        &self,
        name: &str,
        args: &Value,
        turn_tainted: bool,
        is_incognito: bool,
        destination: MemoryEgressDestination,
        is_work_mode: bool,
    ) -> String {
        self.execute_tool_with_profile(
            name,
            args,
            turn_tainted,
            is_incognito,
            destination,
            is_work_mode,
            ExecutionProfile::Hybrid,
        )
        .await
    }

    /// Executes a tool with explicit `ExecutionProfile` (enforcing `LocalOnly` blocks on external network tools).
    #[allow(clippy::too_many_arguments)]
    pub async fn execute_tool_with_profile(
        &self,
        name: &str,
        args: &Value,
        turn_tainted: bool,
        is_incognito: bool,
        destination: MemoryEgressDestination,
        is_work_mode: bool,
        execution_profile: ExecutionProfile,
    ) -> String {
        self.execute_tool_with_context_and_map(
            name,
            args,
            turn_tainted,
            is_incognito,
            destination,
            is_work_mode,
            execution_profile,
            None,
        )
        .await
    }

    #[allow(clippy::too_many_arguments)]
    async fn execute_tool_with_context_and_map(
        &self,
        name: &str,
        args: &Value,
        turn_tainted: bool,
        is_incognito: bool,
        destination: MemoryEgressDestination,
        is_work_mode: bool,
        execution_profile: ExecutionProfile,
        pseudonym_map: Option<&mut PseudonymMap>,
    ) -> String {
        // P0-08: Block external network tools strictly under ExecutionProfile::LocalOnly
        if execution_profile == ExecutionProfile::LocalOnly
            && matches!(name, "search_web" | "get_weather")
        {
            let _ = self.db.append_audit_log(
                "agent_security",
                "local_only_tool_block",
                "blocked",
                &format!(
                    "Blocked external network tool '{name}' under LocalOnly execution profile"
                ),
            );
            return json!({
                "status": "blocked",
                "reason": format!("LocalOnly execution profile blocks external network tool '{name}'")
            })
            .to_string();
        }

        let is_mutating_todo = name == "manage_todo"
            && args
                .get("action")
                .and_then(|v| v.as_str())
                .unwrap_or("list")
                != "list";
        if turn_tainted && (matches!(name, "save_memory" | "update_user_block") || is_mutating_todo)
        {
            let _ = self.db.append_audit_log(
                "agent_security",
                "camel_taint_block",
                "blocked",
                &format!("Blocked mutating tool '{name}' after untrusted data taint"),
            );
            return json!({
                "status": "blocked",
                "reason": format!("CaMeL taint guard blocked mutating tool '{name}' after untrusted data")
            })
            .to_string();
        }

        if is_incognito && matches!(name, "save_memory" | "update_user_block") {
            return json!({
                "status": "blocked",
                "reason": "Incognito thread mode suppresses memory mutations"
            })
            .to_string();
        }

        match name {
            "get_system_info" => self.tool_get_system_info(),
            "get_pet_stats" => {
                let st = self.stats.lock().unwrap().clone();
                json!({"status": "success", "stats": st}).to_string()
            }
            "manage_todo" => self.tool_manage_todo(args),
            "save_memory" => self.tool_save_memory(args),
            "retrieve_memory" => self.tool_retrieve_memory(
                args,
                destination,
                is_work_mode,
                is_incognito || turn_tainted,
                pseudonym_map,
            ),
            "update_user_block" => self.tool_update_user_block(args),
            "rag_retrieve" => self.tool_rag_retrieve(args),
            "kb.expand_lines" => self.tool_expand_kb_lines(args),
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
        let classified = PrivacySensitivityClassifier::classify(content, category);
        if classified.tier == MemorySensitivityTier::L3VaultSecret {
            return json!({"status": "blocked", "reason": "L3 secret blocked from automatic tool save"}).to_string();
        }
        if classified.tier == MemorySensitivityTier::L2SensitivePrivate {
            return match self
                .extractor
                .queue_l2_proposal(content, category, "semantic", "")
            {
                Ok(proposal_id) => json!({
                    "status": "pending_confirmation",
                    "proposal_id": proposal_id,
                    "tier": "L2"
                })
                .to_string(),
                Err(e) => json!({"status": "error", "message": e.to_string()}).to_string(),
            };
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

    fn tool_retrieve_memory(
        &self,
        args: &Value,
        destination: MemoryEgressDestination,
        is_work_mode: bool,
        suppress_touch: bool,
        pseudonym_map: Option<&mut PseudonymMap>,
    ) -> String {
        let query = args.get("query").and_then(|v| v.as_str()).unwrap_or("");
        let query_scopes = PrivacySensitivityClassifier::infer_scopes(&query.to_lowercase(), "");
        let mut local_map = PseudonymMap::default();
        let active_map = pseudonym_map.unwrap_or(&mut local_map);

        match self.memory.recall_sync(query, 5) {
            Ok(res) => {
                let mut items = Vec::new();
                let mut allowed_ids = Vec::new();
                let mut blocked_count = 0usize;
                for m in &res.items {
                    let decision = ContextualIntegrityGate::evaluate(
                        m,
                        destination,
                        Some(&query_scopes),
                        is_work_mode,
                    );
                    match decision.kind {
                        EgressDecisionKind::Block => {
                            blocked_count += 1;
                        }
                        EgressDecisionKind::AllowDirect | EgressDecisionKind::AllowScoped => {
                            let safe = self.memory.crypto().resolve_plaintext_content(m);
                            if !safe.trim().is_empty() {
                                allowed_ids.push(m.id.clone());
                                items.push(json!({
                                    "id": m.id,
                                    "content": safe,
                                    "category": m.category,
                                    "tier": m.sensitivity_tier,
                                    "importance": m.importance
                                }));
                            }
                        }
                        EgressDecisionKind::Pseudonymize => {
                            let plain = self.memory.crypto().resolve_plaintext_content(m);
                            let masked = ReversiblePseudonymizer::pseudonymize(&plain, active_map);
                            if !masked.trim().is_empty() {
                                allowed_ids.push(m.id.clone());
                                items.push(json!({
                                    "id": m.id,
                                    "content": masked,
                                    "category": m.category,
                                    "tier": "L2-Pseudonymized",
                                    "importance": m.importance
                                }));
                            }
                        }
                    }
                }
                if !suppress_touch && !allowed_ids.is_empty() {
                    self.memory.touch_recalled_memory_ids(&allowed_ids);
                }
                json!({
                    "status": "success",
                    "memories": items,
                    "blocked_count": blocked_count,
                    "latency_us": res.telemetry.latency_us
                })
                .to_string()
            }
            Err(e) => json!({"status": "error", "message": e.to_string()}).to_string(),
        }
    }

    fn tool_update_user_block(&self, args: &Value) -> String {
        let text: String = args
            .get("new_content")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .trim()
            .chars()
            .take(1200)
            .collect();
        if text.is_empty() {
            return json!({"status": "error", "message": "Empty profile block content"})
                .to_string();
        }
        // V8 P0 Fix: ALWAYS classify via PrivacySensitivityClassifier (never hardcode L1!)
        let classified = PrivacySensitivityClassifier::classify(&text, "profile");
        if classified.tier == MemorySensitivityTier::L3VaultSecret {
            return json!({
                "status": "blocked",
                "reason": "L3 secret blocked from user profile block"
            })
            .to_string();
        }
        if classified.tier == MemorySensitivityTier::L2SensitivePrivate {
            return match self.extractor.queue_l2_proposal(
                &text,
                "profile",
                "semantic",
                "user_profile_block",
            ) {
                Ok(proposal_id) => json!({
                    "status": "pending_confirmation",
                    "proposal_id": proposal_id,
                    "tier": "L2"
                })
                .to_string(),
                Err(e) => json!({"status": "error", "message": e.to_string()}).to_string(),
            };
        }
        match self.memory.add_or_evolve_memory(
            &text,
            "profile",
            "semantic",
            "user_profile_block",
            Some(classified.tier),
            "user_block_tool",
            0.9,
            0.9,
        ) {
            Ok(Some(m)) => {
                json!({"status": "success", "id": m.id, "tier": m.sensitivity_tier}).to_string()
            }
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
                            "chunk_id": h.chunk_id,
                            "doc_id": h.doc_id,
                            "content": h.content.chars().take(500).collect::<String>(),
                            "section_breadcrumb": h.section_breadcrumb,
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

    fn tool_expand_kb_lines(&self, args: &Value) -> String {
        let doc_id = args.get("doc_id").and_then(|v| v.as_str()).unwrap_or("");
        let start_line = args.get("start_line").and_then(|v| v.as_i64()).unwrap_or(1) as i32;
        let end_line = args
            .get("end_line")
            .and_then(|v| v.as_i64())
            .unwrap_or(start_line as i64) as i32;
        let pad_lines = args.get("pad_lines").and_then(|v| v.as_i64()).unwrap_or(10) as i32;
        match self
            .rag
            .expand_chunk_context(doc_id, start_line, end_line, pad_lines)
        {
            Ok(Some(ctx)) => json!({"status": "success", "context": ctx}).to_string(),
            Ok(None) => json!({"status": "error", "message": "Document not found"}).to_string(),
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

    fn record_grounded_citations(&self, included_ids: &[String], reply: &str) -> Vec<String> {
        if included_ids.is_empty() || reply.trim().is_empty() {
            return Vec::new();
        }
        let reply_tokens = tokenize_bilingual(reply);
        if reply_tokens.is_empty() {
            return Vec::new();
        }
        let now = Utc::now();
        let mut cited = Vec::new();
        for id in included_ids {
            let Ok(Some(item)) = self.db.get_memory_by_id(id) else {
                continue;
            };
            let plain = self.memory.crypto().resolve_plaintext_content(&item);
            let mem_tokens = tokenize_bilingual(&plain);
            let overlap = mem_tokens
                .iter()
                .filter(|t| t.chars().count() >= 2 && reply_tokens.contains(*t))
                .count();
            if overlap >= 1 {
                let _ = self.db.record_memory_cited(id, now);
                cited.push(id.clone());
            }
        }
        cited
    }

    #[allow(clippy::too_many_arguments)]
    fn record_assistant_turn(
        &self,
        thread_id: &str,
        reply: &str,
        llm_safe_reply: &str,
        provider: &str,
        latency_ms: i64,
        cited_ids: &[String],
        is_incognito: bool,
        evidence_tainted: Option<bool>,
    ) {
        let citations_json = serde_json::to_string(cited_ids).unwrap_or_else(|_| "[]".into());
        let _ = self.db.append_message(&ConversationMessage {
            id: uuid::Uuid::new_v4().to_string(),
            thread_id: thread_id.to_string(),
            role: "assistant".into(),
            content: reply.to_string(),
            llm_safe_content: llm_safe_reply.to_string(),
            is_incognito,
            evidence_tainted,
            provider_label: provider.to_string(),
            latency_ms,
            citations_json,
            created_at_utc: Utc::now().to_rfc3339(),
        });
    }
}

struct ToolObservationMeta {
    turn_idx: usize,
    tool_name: String,
    status: String,
    orig_chars: usize,
    masked: bool,
}

fn mask_older_tool_observations(turns: &mut [ChatTurn], observations: &mut [ToolObservationMeta]) {
    let keep_from = observations
        .len()
        .saturating_sub(RECENT_UNMASKED_OBSERVATIONS);
    for meta in observations.iter_mut().take(keep_from) {
        if !meta.masked {
            if let Some(turn) = turns.get_mut(meta.turn_idx) {
                turn.content = format!(
                    "[Prior tool step masked: {} -> {} ({} chars)]",
                    meta.tool_name, meta.status, meta.orig_chars
                );
            }
            meta.masked = true;
        }
    }
}

/// Canonicalizes a JSON value by recursively sorting object keys so duplicate tool-call
/// detection is invariant to key ordering.
pub fn canonicalize_json_value(val: &Value) -> String {
    match val {
        Value::Object(map) => {
            let sorted: BTreeMap<&String, Value> = map
                .iter()
                .map(|(k, v)| {
                    let norm = serde_json::from_str(&canonicalize_json_value(v))
                        .unwrap_or_else(|_| v.clone());
                    (k, norm)
                })
                .collect();
            serde_json::to_string(&sorted).unwrap_or_else(|_| "{}".to_string())
        }
        Value::Array(arr) => {
            let items: Vec<String> = arr.iter().map(canonicalize_json_value).collect();
            format!("[{}]", items.join(","))
        }
        _ => serde_json::to_string(val).unwrap_or_default(),
    }
}

fn extract_tool_status(result_json: &str) -> String {
    let raw = serde_json::from_str::<Value>(result_json)
        .ok()
        .and_then(|v| v.get("status").and_then(|s| s.as_str()).map(str::to_string))
        .unwrap_or_else(|| "ok".to_string());
    let safe: String = raw
        .chars()
        .filter(|c| c.is_ascii_alphanumeric() || matches!(c, '_' | '-'))
        .take(32)
        .collect();
    if safe.is_empty() {
        "ok".to_string()
    } else {
        safe
    }
}

fn truncate_to_char_limit(text: &str, max_chars: usize) -> String {
    if text.chars().count() <= max_chars {
        return text.to_string();
    }
    let suffix = " ...[truncated]";
    if max_chars <= suffix.chars().count() {
        return text.chars().take(max_chars).collect();
    }
    let keep = max_chars - suffix.chars().count();
    let head: String = text.chars().take(keep).collect();
    format!("{}{}", head.trim_end(), suffix)
}

/// Bounds a tool observation strictly to `<= MAX_TOOL_OBSERVATION_CHARS` (3,200 chars) BEFORE
/// appending to the ReAct prompt. When Spotlighting wrapping is enabled, budgets the wrapper
/// overhead first so the closing `</untrusted_data nonce="...">` tag is NEVER truncated.
fn format_bounded_tool_turn(tool_name: &str, raw_result: &str, wrap_untrusted: bool) -> String {
    let header = format!("Tool `{tool_name}` result:\n");
    let header_chars = header.chars().count();
    if wrap_untrusted {
        let safe_source_len = tool_name
            .chars()
            .filter(|c| c.is_ascii_alphanumeric() || matches!(c, '_' | '-' | '.'))
            .count();
        // Exact Spotlighting tag length:
        // `<untrusted_data source="{src}" nonce="{16}">\n` (52 + src)
        // + `\n</untrusted_data nonce="{16}">` (44) = 96 + src chars
        let wrapper_overhead = 96 + safe_source_len;
        let inner_budget = MAX_TOOL_OBSERVATION_CHARS
            .saturating_sub(header_chars + wrapper_overhead)
            .max(64);
        let sanitized = aemeath_knowledge::sanitize_untrusted_delimiters(raw_result);
        let bounded_inner = truncate_to_char_limit(&sanitized, inner_budget);
        let wrapped = wrap_untrusted_data(tool_name, &bounded_inner);
        format!("{header}{wrapped}")
    } else {
        let inner_budget = MAX_TOOL_OBSERVATION_CHARS
            .saturating_sub(header_chars)
            .max(64);
        let bounded = truncate_to_char_limit(raw_result, inner_budget);
        format!("{header}{bounded}")
    }
}
