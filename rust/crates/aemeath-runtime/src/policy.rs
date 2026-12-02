use aemeath_core::{
    AssistantDatabase, AssistantTask, ExecutionProfile, ExecutionReceipt, RiskClass, ScratchNote,
};
use anyhow::{bail, Result};
use chrono::Utc;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::path::{Path, PathBuf};
use std::sync::Arc;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum PolicyVerdict {
    Allow,
    RequireApproval,
    Deny,
}

/// Evaluates capability execution permissions against (ExecutionProfile x RiskClass).
pub struct PolicyEngine;

impl PolicyEngine {
    pub fn evaluate(profile: ExecutionProfile, risk: RiskClass) -> PolicyVerdict {
        match risk {
            RiskClass::R0ReadLocal => PolicyVerdict::Allow,
            RiskClass::R1WriteLocalReversible => PolicyVerdict::RequireApproval,
            RiskClass::R2ReadExternal => match profile {
                ExecutionProfile::LocalOnly => PolicyVerdict::Deny,
                ExecutionProfile::Hybrid | ExecutionProfile::Cloud => PolicyVerdict::Allow,
            },
            RiskClass::R3MutateExternal => match profile {
                ExecutionProfile::LocalOnly => PolicyVerdict::Deny,
                ExecutionProfile::Hybrid | ExecutionProfile::Cloud => {
                    PolicyVerdict::RequireApproval
                }
            },
            RiskClass::R4SystemAdmin => PolicyVerdict::Deny,
        }
    }

    pub fn risk_for_capability(capability_id: &str) -> RiskClass {
        match capability_id {
            "scratch_note.upsert"
            | "file.patch_note"
            | "file.organize"
            | "calendar.export_ics"
            | "mail.create_draft" => RiskClass::R1WriteLocalReversible,
            "system.open_target" | "mcp.invoke_tool" | "feishu.send_message" => {
                RiskClass::R3MutateExternal
            }
            "feishu.sync_calendar" | "web.search" | "weather.read" => RiskClass::R2ReadExternal,
            _ if capability_id.starts_with("read.") => RiskClass::R0ReadLocal,
            _ => RiskClass::R4SystemAdmin,
        }
    }
}

/// Durable Policy-Gated Capability Broker:
/// - Idempotency keys prevent duplicate side-effects
/// - R1/R3 tasks queue in `assistant_tasks` (`pending_approval`) with human-readable diff previews
/// - Approved executions write `execution_receipts` with reversible `undo_payload_json`
pub struct CapabilityBroker {
    db: Arc<AssistantDatabase>,
    data_dir: PathBuf,
}

impl CapabilityBroker {
    pub fn new(db: Arc<AssistantDatabase>, data_dir: &Path) -> Self {
        Self {
            db,
            data_dir: data_dir.to_path_buf(),
        }
    }

    pub fn propose_task(
        &self,
        profile: ExecutionProfile,
        title: &str,
        capability_id: &str,
        payload: &Value,
        preview_text: &str,
        idempotency_key: &str,
    ) -> Result<AssistantTask> {
        if let Some(existing) = self.db.get_task_by_idempotency(idempotency_key)? {
            return Ok(existing);
        }

        let risk = PolicyEngine::risk_for_capability(capability_id);
        let verdict = PolicyEngine::evaluate(profile, risk);
        if verdict == PolicyVerdict::Deny {
            let _ = self.db.append_audit_log(
                "policy",
                capability_id,
                "denied",
                &format!("Denied under profile {:?} ({})", profile, risk.as_str()),
            );
            bail!(
                "Capability '{capability_id}' ({}) denied under execution profile {:?}",
                risk.as_str(),
                profile
            );
        }

        let now = Utc::now().to_rfc3339();
        let state = match verdict {
            PolicyVerdict::Allow => "approved",
            PolicyVerdict::RequireApproval => "pending_approval",
            PolicyVerdict::Deny => "denied",
        };

        let task = AssistantTask {
            id: uuid::Uuid::new_v4().to_string(),
            title: title.to_string(),
            capability_id: capability_id.to_string(),
            risk_class: risk.as_str().to_string(),
            state: state.to_string(),
            idempotency_key: idempotency_key.to_string(),
            preview_text: preview_text.to_string(),
            payload_json: serde_json::to_string(payload)?,
            result_summary: String::new(),
            error_message: String::new(),
            created_at_utc: now.clone(),
            updated_at_utc: now,
        };
        self.db.upsert_task(&task)?;
        Ok(task)
    }

    pub fn reject_task(&self, task_id: &str) -> Result<bool> {
        let Some(mut task) = self.db.get_task_by_id(task_id)? else {
            return Ok(false);
        };
        task.state = "rejected".to_string();
        task.updated_at_utc = Utc::now().to_rfc3339();
        self.db.upsert_task(&task)?;
        self.db
            .record_approval_decision(task_id, "rejected", None)?;
        self.db
            .append_audit_log("approval", &task.capability_id, "rejected", &task.title)?;
        Ok(true)
    }

    pub fn approve_and_execute(
        &self,
        task_id: &str,
        edited_payload: Option<&str>,
    ) -> Result<ExecutionReceipt> {
        let Some(mut task) = self.db.get_task_by_id(task_id)? else {
            bail!("Task not found: {task_id}");
        };
        if let Some(ed) = edited_payload {
            task.payload_json = ed.to_string();
        }
        self.db
            .record_approval_decision(task_id, "approved", edited_payload)?;

        let payload: Value = serde_json::from_str(&task.payload_json).unwrap_or(Value::Null);
        let receipt = match task.capability_id.as_str() {
            "scratch_note.upsert" | "file.patch_note" => self.exec_scratch_note(&task, &payload)?,
            "calendar.export_ics" => self.exec_export_ics(&task, &payload)?,
            "mail.create_draft" => self.exec_mail_draft(&task, &payload)?,
            "file.organize" => self.exec_file_organize(&task, &payload)?,
            _ => {
                // External capabilities (feishu.send_message / mcp.invoke_tool / system.open_target)
                // emit a receipt; async senders are invoked by caller or runtime dispatcher.
                ExecutionReceipt {
                    id: uuid::Uuid::new_v4().to_string(),
                    task_id: task.id.clone(),
                    capability_id: task.capability_id.clone(),
                    summary: format!("Approved & dispatched {}", task.capability_id),
                    affected_resource: task.title.clone(),
                    undo_payload_json: String::new(),
                    can_undo: false,
                    undone_at_utc: None,
                    executed_at_utc: Utc::now().to_rfc3339(),
                }
            }
        };

        task.state = "completed".to_string();
        task.result_summary = receipt.summary.clone();
        task.updated_at_utc = Utc::now().to_rfc3339();
        self.db.upsert_task(&task)?;
        self.db.insert_receipt(&receipt)?;
        self.db.append_audit_log(
            "capability",
            &task.capability_id,
            "completed",
            &receipt.summary,
        )?;
        Ok(receipt)
    }

    pub fn undo_receipt(&self, receipt_id: &str) -> Result<String> {
        let receipts = self.db.list_receipts(100)?;
        let Some(rec) = receipts.into_iter().find(|r| r.id == receipt_id) else {
            bail!("Receipt not found: {receipt_id}");
        };
        if !rec.can_undo {
            bail!("Receipt {receipt_id} is not undoable or was already undone");
        }
        let undo: Value = serde_json::from_str(&rec.undo_payload_json).unwrap_or(Value::Null);
        let msg = if let Some(path_str) = undo.get("path").and_then(|v| v.as_str()) {
            let path = Path::new(path_str);
            if let Some(prev) = undo.get("previous_content").and_then(|v| v.as_str()) {
                std::fs::write(path, prev)?;
                format!("Restored previous version of {path_str}")
            } else if path.exists() {
                std::fs::remove_file(path)?;
                format!("Removed newly created file {path_str}")
            } else {
                format!("Nothing to undo at {path_str}")
            }
        } else {
            "Marked receipt undone".to_string()
        };

        self.db.mark_receipt_undone(receipt_id)?;
        self.db
            .append_audit_log("capability", &rec.capability_id, "undone", &msg)?;
        Ok(msg)
    }

    fn exec_scratch_note(&self, task: &AssistantTask, payload: &Value) -> Result<ExecutionReceipt> {
        let title = payload
            .get("title")
            .and_then(|v| v.as_str())
            .unwrap_or("Untitled Note");
        let content = payload
            .get("content")
            .and_then(|v| v.as_str())
            .unwrap_or("");
        let slug = slugify(title);
        let notes_dir = self.data_dir.join("notes");
        std::fs::create_dir_all(&notes_dir)?;
        let file_path = notes_dir.join(format!("{slug}.md"));
        let prev_content = std::fs::read_to_string(&file_path).ok();

        std::fs::write(&file_path, content)?;
        let rel = format!("notes/{slug}.md");
        let ver = self.db.upsert_scratch_note(
            &ScratchNote {
                note_id: uuid::Uuid::new_v4().to_string(),
                slug,
                title: title.to_string(),
                relative_path: rel.clone(),
                current_version: 0,
                updated_at_utc: Utc::now().to_rfc3339(),
            },
            content,
        )?;

        let undo = serde_json::json!({
            "path": file_path.to_string_lossy(),
            "previous_content": prev_content
        });
        Ok(ExecutionReceipt {
            id: uuid::Uuid::new_v4().to_string(),
            task_id: task.id.clone(),
            capability_id: task.capability_id.clone(),
            summary: format!("Saved note '{title}' (v{ver}) to {rel}"),
            affected_resource: file_path.to_string_lossy().into_owned(),
            undo_payload_json: undo.to_string(),
            can_undo: true,
            undone_at_utc: None,
            executed_at_utc: Utc::now().to_rfc3339(),
        })
    }

    fn exec_export_ics(&self, task: &AssistantTask, payload: &Value) -> Result<ExecutionReceipt> {
        let title = payload
            .get("title")
            .and_then(|v| v.as_str())
            .unwrap_or("Aemeath Event");
        let dtstart = payload
            .get("dtstart")
            .and_then(|v| v.as_str())
            .unwrap_or("20261202T090000Z");
        let exports_dir = self.data_dir.join("exports");
        std::fs::create_dir_all(&exports_dir)?;
        let slug = slugify(title);
        let path = exports_dir.join(format!("{slug}.ics"));
        let ics = format!(
            "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Aemeath Rust//EN\r\nBEGIN:VEVENT\r\nUID:{}\r\nSUMMARY:{title}\r\nDTSTART:{dtstart}\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n",
            uuid::Uuid::new_v4()
        );
        std::fs::write(&path, ics)?;
        let undo =
            serde_json::json!({ "path": path.to_string_lossy(), "previous_content": Value::Null });
        Ok(ExecutionReceipt {
            id: uuid::Uuid::new_v4().to_string(),
            task_id: task.id.clone(),
            capability_id: task.capability_id.clone(),
            summary: format!("Exported .ics calendar file for '{title}'"),
            affected_resource: path.to_string_lossy().into_owned(),
            undo_payload_json: undo.to_string(),
            can_undo: true,
            undone_at_utc: None,
            executed_at_utc: Utc::now().to_rfc3339(),
        })
    }

    fn exec_mail_draft(&self, task: &AssistantTask, payload: &Value) -> Result<ExecutionReceipt> {
        let to = payload.get("to").and_then(|v| v.as_str()).unwrap_or("");
        let subject = payload
            .get("subject")
            .and_then(|v| v.as_str())
            .unwrap_or("Draft");
        let body = payload.get("body").and_then(|v| v.as_str()).unwrap_or("");
        let drafts_dir = self.data_dir.join("drafts");
        std::fs::create_dir_all(&drafts_dir)?;
        let path = drafts_dir.join(format!("{}.eml", slugify(subject)));
        let eml = format!("To: {to}\r\nSubject: {subject}\r\n\r\n{body}\r\n");
        std::fs::write(&path, eml)?;
        let undo =
            serde_json::json!({ "path": path.to_string_lossy(), "previous_content": Value::Null });
        Ok(ExecutionReceipt {
            id: uuid::Uuid::new_v4().to_string(),
            task_id: task.id.clone(),
            capability_id: task.capability_id.clone(),
            summary: format!("Saved local email draft '{subject}'"),
            affected_resource: path.to_string_lossy().into_owned(),
            undo_payload_json: undo.to_string(),
            can_undo: true,
            undone_at_utc: None,
            executed_at_utc: Utc::now().to_rfc3339(),
        })
    }

    fn exec_file_organize(
        &self,
        task: &AssistantTask,
        payload: &Value,
    ) -> Result<ExecutionReceipt> {
        let summary = payload
            .get("summary")
            .and_then(|v| v.as_str())
            .unwrap_or("Organized files in allowed folder");
        Ok(ExecutionReceipt {
            id: uuid::Uuid::new_v4().to_string(),
            task_id: task.id.clone(),
            capability_id: task.capability_id.clone(),
            summary: summary.to_string(),
            affected_resource: payload
                .get("target_dir")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .to_string(),
            undo_payload_json: String::new(),
            can_undo: false,
            undone_at_utc: None,
            executed_at_utc: Utc::now().to_rfc3339(),
        })
    }
}

pub fn slugify(title: &str) -> String {
    let mut s = String::new();
    for ch in title.chars() {
        if ch.is_alphanumeric() || ('\u{4E00}'..='\u{9FFF}').contains(&ch) {
            s.push(ch.to_ascii_lowercase());
        } else if !s.ends_with('-') && !s.is_empty() {
            s.push('-');
        }
    }
    let trimmed = s.trim_matches('-');
    if trimmed.is_empty() {
        "note".to_string()
    } else {
        trimmed.chars().take(48).collect()
    }
}
