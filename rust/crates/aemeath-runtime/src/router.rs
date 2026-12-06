use crate::planner::DailyPlannerService;
use crate::policy::CapabilityBroker;
use aemeath_core::{AppConfig, MemoryEgressDestination};
use aemeath_knowledge::{ContextWindowManager, LocalKnowledgeService};
use aemeath_memory::{CanonicalMemoryManager, ForgetTargetResolution, PreferenceExtractionService};
use anyhow::Result;
use serde::{Deserialize, Serialize};
use std::sync::Arc;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct LocalIntentResult {
    pub handled: bool,
    pub reply: String,
    pub action_tag: String,
    pub proposed_task_id: Option<String>,
}

/// 100% offline-capable local command & intent router:
/// Handles reminders, daily brief, daily schedule planning, explicit remember/forget,
/// approval-gated scratch notes, `/compact`, local knowledge search, and `/antigravity` handoff formatting.
pub struct LocalIntentRouter {
    planner: Arc<DailyPlannerService>,
    memory: Arc<CanonicalMemoryManager>,
    extractor: Arc<PreferenceExtractionService>,
    rag: Arc<LocalKnowledgeService>,
    broker: Arc<CapabilityBroker>,
    context: Arc<ContextWindowManager>,
}

impl LocalIntentRouter {
    pub fn new(
        planner: Arc<DailyPlannerService>,
        memory: Arc<CanonicalMemoryManager>,
        extractor: Arc<PreferenceExtractionService>,
        rag: Arc<LocalKnowledgeService>,
        broker: Arc<CapabilityBroker>,
        context: Arc<ContextWindowManager>,
    ) -> Self {
        Self {
            planner,
            memory,
            extractor,
            rag,
            broker,
            context,
        }
    }

    pub fn try_handle(
        &self,
        thread_id: &str,
        input: &str,
        config: &AppConfig,
    ) -> Result<LocalIntentResult> {
        let trimmed = input.trim();
        let lower = trimmed.to_lowercase();

        // 0. /incognito command (toggles or sets is_incognito thread flag: zero memory extraction)
        if lower == "/incognito"
            || lower == "/incognito on"
            || lower == "/incognito off"
            || lower == "/incognito status"
        {
            let current = self
                .memory
                .db()
                .get_thread(thread_id)?
                .map(|t| t.is_incognito)
                .unwrap_or(false);
            let next = match lower.as_str() {
                "/incognito on" => true,
                "/incognito off" => false,
                "/incognito status" => current,
                _ => !current,
            };
            if lower != "/incognito status" {
                self.memory.db().set_thread_incognito(thread_id, next)?;
                let _ = self.memory.db().append_audit_log(
                    "privacy",
                    "thread_incognito",
                    if next { "enabled" } else { "disabled" },
                    &format!("thread_id={thread_id}"),
                );
            }
            return Ok(LocalIntentResult {
                handled: true,
                reply: if next {
                    "Incognito mode is **ON** for this thread: automatic memory extraction and memory writes are completely suppressed.".to_string()
                } else {
                    "Incognito mode is **OFF** for this thread: normal privacy-tiered memory behavior resumed.".to_string()
                },
                action_tag: "incognito_mode".into(),
                proposed_task_id: None,
            });
        }

        // 1. /compact command
        if lower == "/compact" {
            let comp = self.context.compact_thread(thread_id)?;
            return Ok(LocalIntentResult {
                handled: true,
                reply: format!(
                    "Compacted conversation (#{}): ~{} -> ~{} tokens.\n\n{}",
                    comp.compaction_count,
                    comp.original_token_estimate,
                    comp.compacted_token_estimate,
                    comp.summary_markdown
                ),
                action_tag: "compact".into(),
                proposed_task_id: None,
            });
        }

        // 2. Daily brief
        if lower == "daily brief" || trimmed == "今日简报" || trimmed == "每日简报" {
            let brief = self.planner.build_daily_brief()?;
            return Ok(LocalIntentResult {
                handled: true,
                reply: brief,
                action_tag: "daily_brief".into(),
                proposed_task_id: None,
            });
        }

        // 3. Daily schedule planner
        if lower.contains("plan my day")
            || trimmed.contains("规划今天的日程")
            || trimmed.contains("今日日程规划")
        {
            let plan = self.planner.build_daily_plan()?;
            return Ok(LocalIntentResult {
                handled: true,
                reply: plan.summary_markdown,
                action_tag: "daily_plan".into(),
                proposed_task_id: None,
            });
        }

        // 3.5. Overdue reminder rollover ("rollover overdue" / "/rollover" / "顺延逾期提醒")
        if lower == "/rollover"
            || lower == "rollover overdue"
            || lower.starts_with("rollover overdue ")
            || trimmed.contains("顺延逾期提醒")
            || trimmed.contains("逾期提醒顺延")
        {
            let rep = self.planner.rollover_overdue_reminders()?;
            let reply = if rep.rolled_over_ids.is_empty() {
                "No overdue pending reminders to roll over.".to_string()
            } else {
                format!(
                    "Rolled over {} overdue reminder(s) to today (ids: {}).",
                    rep.rolled_over_ids.len(),
                    rep.rolled_over_ids.join(", ")
                )
            };
            return Ok(LocalIntentResult {
                handled: true,
                reply,
                action_tag: "reminders_rolled_over".into(),
                proposed_task_id: None,
            });
        }

        // 4. Natural-language reminders
        if let Some(rem) = self.planner.parse_and_create_reminder(trimmed, "chat")? {
            return Ok(LocalIntentResult {
                handled: true,
                reply: format!(
                    "Reminder set: **{}** (due `{}`{})",
                    rem.title,
                    rem.due_at_utc,
                    if rem.recurrence.is_empty() {
                        String::new()
                    } else {
                        format!(", repeats {}", rem.recurrence)
                    }
                ),
                action_tag: "reminder_created".into(),
                proposed_task_id: None,
            });
        }

        // 5. P0-10 Safe Forget command ("forget ..." / "忘掉..." / "忘记...")
        //    Disables graph expansion, fuzzy top-K mass tombstoning, AND substring-only auto-erasure:
        //    - Rejects empty target
        //    - Directly forgets ONLY on exact active memory ID or unique exact normalized content
        //    - Any substring-only, key-only, or multi-candidate match returns candidate list with IDs
        //      asking for explicit `forget <id>` confirmation (0 forgotten!)
        if lower == "forget"
            || lower.starts_with("forget ")
            || trimmed.starts_with("忘掉")
            || trimmed.starts_with("忘记")
        {
            let target = if lower == "forget" {
                ""
            } else if lower.starts_with("forget ") {
                trimmed[7..].trim()
            } else if let Some(rest) = trimmed.strip_prefix("忘掉") {
                rest.trim()
            } else if let Some(rest) = trimmed.strip_prefix("忘记") {
                rest.trim()
            } else {
                ""
            };

            if target.is_empty() {
                return Ok(LocalIntentResult {
                    handled: true,
                    reply:
                        "Please specify a memory ID or exact phrase to forget (e.g. `forget <id>`)."
                            .to_string(),
                    action_tag: "forget_invalid".into(),
                    proposed_task_id: None,
                });
            }

            match self.memory.resolve_forget_target(target)? {
                ForgetTargetResolution::NotFound => {
                    return Ok(LocalIntentResult {
                        handled: true,
                        reply: format!(
                            "No matching active memory found for `{target}`. Nothing was erased."
                        ),
                        action_tag: "forget_not_found".into(),
                        proposed_task_id: None,
                    });
                }
                ForgetTargetResolution::ExactMatch(item) => {
                    let erased = self.memory.db().forget_memory_item(&item.id, true)?;
                    return Ok(LocalIntentResult {
                        handled: true,
                        reply: if erased {
                            format!(
                                "Forgotten and cryptographically erased 1 matching memory item (id=`{}`) with anti-relearn tombstone.",
                                item.id
                            )
                        } else {
                            format!("Memory `{}` was already forgotten or not found.", item.id)
                        },
                        action_tag: "memory_forgotten".into(),
                        proposed_task_id: None,
                    });
                }
                ForgetTargetResolution::NeedsConfirmation(candidates) => {
                    let mut out = format!(
                        "Found {} matching memory candidate(s) for `{target}`. To prevent accidental deletion, please confirm by running `forget <id>`:\n",
                        candidates.len()
                    );
                    for (idx, item) in candidates.iter().enumerate() {
                        let preview: String = if item.is_encrypted {
                            item.search_summary.chars().take(80).collect()
                        } else {
                            item.content.chars().take(80).collect()
                        };
                        out.push_str(&format!(
                            "{}. `{}` [{} | {}]: {}\n",
                            idx + 1,
                            item.id,
                            item.sensitivity_tier,
                            item.category,
                            preview
                        ));
                    }
                    return Ok(LocalIntentResult {
                        handled: true,
                        reply: out,
                        action_tag: "forget_needs_confirmation".into(),
                        proposed_task_id: None,
                    });
                }
            }
        }

        // 6. Explicit remember command ("remember ..." / "记住...")
        if lower.starts_with("remember ")
            || trimmed.starts_with("记住")
            || trimmed.starts_with("帮我记")
        {
            let is_incognito = self
                .memory
                .db()
                .get_thread(thread_id)?
                .map(|t| t.is_incognito)
                .unwrap_or(false);
            if is_incognito {
                return Ok(LocalIntentResult {
                    handled: true,
                    reply: "Incognito mode is active on this thread — memory saving is suppressed. Run `/incognito off` to save memories.".to_string(),
                    action_tag: "incognito_suppressed".into(),
                    proposed_task_id: None,
                });
            }
            let outcome = self.extractor.process_user_turn(trimmed, false)?;
            let reply = if outcome.blocked_l3_count > 0 {
                "Blocked L3 secret from chat memory. Please store credentials directly in the encrypted Knowledge Vault.".to_string()
            } else if !outcome.auto_saved_ids.is_empty() {
                format!(
                    "Saved to unified V8 memory (id={}).",
                    outcome.auto_saved_ids[0]
                )
            } else {
                "Memory already exists or was blocked by a forget tombstone.".to_string()
            };
            return Ok(LocalIntentResult {
                handled: true,
                reply,
                action_tag: "memory_saved".into(),
                proposed_task_id: None,
            });
        }

        // 7. Approval-gated scratch note ("save note Title: body")
        if let Some(rest) = trimmed
            .strip_prefix("save note ")
            .or_else(|| trimmed.strip_prefix("保存笔记 "))
        {
            let (title, body) = rest
                .split_once(':')
                .or_else(|| rest.split_once('：'))
                .unwrap_or(("Quick Note", rest));
            let payload = serde_json::json!({
                "title": title.trim(),
                "content": body.trim()
            });
            let key = format!("note:{}:{}", title.trim(), body.trim().len());
            let task = self.broker.propose_task(
                config.execution_profile,
                &format!("Save Note: {}", title.trim()),
                "scratch_note.upsert",
                &payload,
                &format!(
                    "Write notes/{}.md ({} chars)",
                    title.trim(),
                    body.trim().len()
                ),
                &key,
            )?;
            return Ok(LocalIntentResult {
                handled: true,
                reply: format!(
                    "Queued approval-gated R1 task `{}` — review and approve in **Tasks & Approvals**.",
                    task.title
                ),
                action_tag: "task_proposed".into(),
                proposed_task_id: Some(task.id),
            });
        }

        // 8. Explicit local KB search ("/kb <query>" or "/rag <query>")
        if let Some(q) = trimmed
            .strip_prefix("/kb ")
            .or_else(|| trimmed.strip_prefix("/rag "))
        {
            let hits = self.rag.search_sync(q, 5)?;
            if hits.is_empty() {
                return Ok(LocalIntentResult {
                    handled: true,
                    reply: format!("No local knowledge matches found for `{q}`."),
                    action_tag: "rag_search".into(),
                    proposed_task_id: None,
                });
            }
            let mut out = format!("### Local Knowledge Matches for `{q}`\n");
            for h in hits {
                out.push_str(&format!(
                    "- **{}** (score {:.3}): {}\n",
                    h.citation,
                    h.score,
                    h.content.lines().next().unwrap_or("")
                ));
            }
            return Ok(LocalIntentResult {
                handled: true,
                reply: out,
                action_tag: "rag_search".into(),
                proposed_task_id: None,
            });
        }

        // 9. Package Antigravity handoff context (`/antigravity <prompt>`) with Option B L2 pseudonymization
        if let Some(prompt) = trimmed.strip_prefix("/antigravity ") {
            let (mem_block, _) = self.memory.recall_for_destination(
                prompt,
                6,
                MemoryEgressDestination::Antigravity,
                config.work_mode,
            )?;
            let rag_hits = self.rag.search_sync(prompt, 3).unwrap_or_default();
            let rag_summary: String = rag_hits
                .iter()
                .map(|h| {
                    format!(
                        "- {}: {}",
                        h.citation,
                        h.content.lines().next().unwrap_or("")
                    )
                })
                .collect::<Vec<_>>()
                .join("\n");
            let packaged = format!(
                "<aemeath_context>\n## Memories (Option B Pseudonymized: {})\n{}\n\n## Local Knowledge\n{}\n</aemeath_context>\n<user_message>\n{}\n</user_message>",
                mem_block.pseudonymized_count, mem_block.prompt_text, rag_summary, prompt
            );
            return Ok(LocalIntentResult {
                handled: true,
                reply: format!("Packaged Antigravity handoff payload ({} bytes, {} L2 items pseudonymized):\n\n```xml\n{}\n```", packaged.len(), mem_block.pseudonymized_count, packaged),
                action_tag: "antigravity_handoff".into(),
                proposed_task_id: None,
            });
        }

        Ok(LocalIntentResult {
            handled: false,
            reply: String::new(),
            action_tag: String::new(),
            proposed_task_id: None,
        })
    }
}
