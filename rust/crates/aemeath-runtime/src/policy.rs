use crate::plugins::FeishuAssistantService;
use aemeath_core::{
    AppConfig, AssistantDatabase, AssistantTask, ExecutionProfile, ExecutionReceipt, RiskClass,
    ScratchNote,
};
use anyhow::{bail, Result};
use chrono::Utc;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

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
/// - Real `file.organize` (reversible file moves) & `feishu.send_message` webhook dispatch wiring
pub struct CapabilityBroker {
    db: Arc<AssistantDatabase>,
    data_dir: PathBuf,
    feishu: Option<Arc<FeishuAssistantService>>,
    config: Option<Arc<Mutex<AppConfig>>>,
}

impl CapabilityBroker {
    pub fn new(db: Arc<AssistantDatabase>, data_dir: &Path) -> Self {
        Self {
            db,
            data_dir: data_dir.to_path_buf(),
            feishu: None,
            config: None,
        }
    }

    pub fn with_feishu(
        mut self,
        feishu: Arc<FeishuAssistantService>,
        config: Arc<Mutex<AppConfig>>,
    ) -> Self {
        self.feishu = Some(feishu);
        self.config = Some(config);
        self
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
        let mut task = self.claim_task_atomic(task_id, edited_payload)?;

        let payload: Value = serde_json::from_str(&task.payload_json).unwrap_or(Value::Null);
        let exec_result = match task.capability_id.as_str() {
            "scratch_note.upsert" | "file.patch_note" => self.exec_scratch_note(&task, &payload),
            "calendar.export_ics" => self.exec_export_ics(&task, &payload),
            "mail.create_draft" => self.exec_mail_draft(&task, &payload),
            "file.organize" => self.exec_file_organize(&task, &payload),
            "feishu.send_message" => self.exec_feishu_sync(&task, &payload),
            other => Err(anyhow::anyhow!(
                "Capability executor '{other}' is not implemented"
            )),
        };

        match exec_result {
            Ok(receipt) => {
                self.finalize_task_receipt(&mut task, &receipt)?;
                Ok(receipt)
            }
            Err(err) => {
                self.mark_task_failed(&mut task, &err.to_string());
                Err(err)
            }
        }
    }

    /// Async capability execution supporting real network dispatch (e.g., `feishu.send_message` webhook cards).
    pub async fn approve_and_execute_async(
        &self,
        task_id: &str,
        edited_payload: Option<&str>,
    ) -> Result<ExecutionReceipt> {
        let mut task = self.claim_task_atomic(task_id, edited_payload)?;

        let payload: Value = serde_json::from_str(&task.payload_json).unwrap_or(Value::Null);
        let exec_result = match task.capability_id.as_str() {
            "scratch_note.upsert" | "file.patch_note" => self.exec_scratch_note(&task, &payload),
            "calendar.export_ics" => self.exec_export_ics(&task, &payload),
            "mail.create_draft" => self.exec_mail_draft(&task, &payload),
            "file.organize" => self.exec_file_organize(&task, &payload),
            "feishu.send_message" => self.exec_feishu_async(&task, &payload).await,
            other => Err(anyhow::anyhow!(
                "Capability executor '{other}' is not implemented"
            )),
        };

        match exec_result {
            Ok(receipt) => {
                self.finalize_task_receipt(&mut task, &receipt)?;
                Ok(receipt)
            }
            Err(err) => {
                self.mark_task_failed(&mut task, &err.to_string());
                Err(err)
            }
        }
    }

    fn claim_task_atomic(
        &self,
        task_id: &str,
        edited_payload: Option<&str>,
    ) -> Result<AssistantTask> {
        if let Some(claimed) = self.db.claim_task_for_execution(task_id, edited_payload)? {
            return Ok(claimed);
        }
        if let Some(existing) = self.db.get_task_by_id(task_id)? {
            bail!(
                "Task '{task_id}' cannot be approved/executed because it is already in state '{}'",
                existing.state
            );
        }
        bail!("Task not found: {task_id}")
    }

    fn mark_task_failed(&self, task: &mut AssistantTask, error: &str) {
        task.state = "failed".to_string();
        task.error_message = error.to_string();
        task.updated_at_utc = Utc::now().to_rfc3339();
        let _ = self.db.upsert_task(task);
        let _ = self
            .db
            .append_audit_log("capability", &task.capability_id, "failed", error);
    }

    fn finalize_task_receipt(
        &self,
        task: &mut AssistantTask,
        receipt: &ExecutionReceipt,
    ) -> Result<()> {
        task.state = "completed".to_string();
        task.result_summary = receipt.summary.clone();
        task.updated_at_utc = Utc::now().to_rfc3339();
        self.db.upsert_task(task)?;
        self.db.insert_receipt(receipt)?;
        self.db.append_audit_log(
            "capability",
            &task.capability_id,
            "completed",
            &receipt.summary,
        )?;
        Ok(())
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
        let msg = if undo.get("kind").and_then(|v| v.as_str()) == Some("file.organize") {
            let mut restored = 0usize;
            if let Some(moves) = undo.get("moves").and_then(|v| v.as_array()) {
                for mv in moves.iter().rev() {
                    if let (Some(from), Some(to)) = (
                        mv.get("from").and_then(|v| v.as_str()),
                        mv.get("to").and_then(|v| v.as_str()),
                    ) {
                        let to_path = Path::new(to);
                        let from_path = Path::new(from);
                        if to_path.exists() && !from_path.exists() {
                            if let Some(parent) = from_path.parent() {
                                let _ = std::fs::create_dir_all(parent);
                            }
                            std::fs::rename(to_path, from_path)?;
                            restored += 1;
                        }
                    }
                }
            }
            format!("Restored {restored} organized file(s) to original paths")
        } else if let Some(path_str) = undo.get("path").and_then(|v| v.as_str()) {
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
        let target_str = payload
            .get("target_dir")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .trim();
        if target_str.is_empty() {
            bail!("file.organize requires a non-empty 'target_dir'");
        }
        if target_str.starts_with(r"\\") || target_str.starts_with("//") {
            bail!("UNC network paths are rejected for file.organize");
        }
        let canon_dir = std::fs::canonicalize(target_str)?;
        if !canon_dir.is_dir() {
            bail!("file.organize target_dir is not a directory: {target_str}");
        }
        let dry_run = payload
            .get("dry_run")
            .and_then(|v| v.as_bool())
            .unwrap_or(false);

        let mut planned_moves: Vec<(PathBuf, PathBuf)> = Vec::new();

        if let Some(explicit) = payload.get("moves").and_then(|v| v.as_array()) {
            for mv in explicit {
                let Some(from_rel) = mv.get("from").and_then(|v| v.as_str()) else {
                    continue;
                };
                let Some(to_subdir) = mv.get("to_subdir").and_then(|v| v.as_str()) else {
                    continue;
                };
                if from_rel.contains("..")
                    || to_subdir.contains("..")
                    || to_subdir.contains(':')
                    || Path::new(from_rel).is_absolute()
                    || Path::new(to_subdir).is_absolute()
                {
                    bail!("Path traversal or absolute path rejected in file.organize move");
                }
                let src = canon_dir.join(from_rel);
                if !src.is_file()
                    || src
                        .symlink_metadata()
                        .map(|m| m.file_type().is_symlink())
                        .unwrap_or(true)
                {
                    continue;
                }
                let canon_src = std::fs::canonicalize(&src)?;
                if !canon_src.starts_with(&canon_dir) {
                    bail!("Source path escapes target_dir in file.organize");
                }
                let Some(fname) = canon_src.file_name() else {
                    continue;
                };
                let rel_sub = to_subdir.trim_matches(['/', '\\']);
                let dst_dir = if rel_sub.is_empty() {
                    canon_dir.clone()
                } else {
                    canon_dir.join(rel_sub)
                };
                verify_dest_parent_within_root(&canon_dir, &dst_dir)?;
                let dst = dst_dir.join(fname);
                if !dst.exists() {
                    planned_moves.push((canon_src, dst));
                }
            }
        } else {
            for entry in std::fs::read_dir(&canon_dir)?.flatten() {
                let path = entry.path();
                let Ok(meta) = entry.metadata() else { continue };
                if !meta.is_file() || meta.file_type().is_symlink() {
                    continue;
                }
                let fname = entry.file_name().to_string_lossy().into_owned();
                if fname.starts_with('.') {
                    continue;
                }
                let ext = path
                    .extension()
                    .and_then(|e| e.to_str())
                    .map(|e| e.to_lowercase())
                    .unwrap_or_default();
                let subdir = categorize_file_extension(&ext);
                let dst_dir = canon_dir.join(subdir);
                verify_dest_parent_within_root(&canon_dir, &dst_dir)?;
                let dst = dst_dir.join(&fname);
                if !dst.exists() {
                    planned_moves.push((path, dst));
                }
            }
        }

        let mut executed_moves = Vec::new();
        if !dry_run {
            for (src, dst) in planned_moves {
                if let Some(parent) = dst.parent() {
                    verify_dest_parent_within_root(&canon_dir, parent)?;
                    std::fs::create_dir_all(parent)?;
                    let canon_parent = std::fs::canonicalize(parent)?;
                    if !canon_parent.starts_with(&canon_dir) {
                        bail!("Target parent directory escapes target_dir in file.organize");
                    }
                    let final_dst = canon_parent.join(
                        dst.file_name()
                            .ok_or_else(|| anyhow::anyhow!("Invalid destination file name"))?,
                    );
                    if final_dst
                        .symlink_metadata()
                        .map(|m| m.file_type().is_symlink())
                        .unwrap_or(false)
                    {
                        bail!("Refused to overwrite symlink destination in file.organize");
                    }
                    std::fs::rename(&src, &final_dst)?;
                    executed_moves.push(serde_json::json!({
                        "from": src.to_string_lossy(),
                        "to": final_dst.to_string_lossy()
                    }));
                }
            }
        }

        let moved_count = executed_moves.len();
        let summary = if dry_run {
            format!(
                "Dry-run file.organize in {} (0 files moved)",
                canon_dir.display()
            )
        } else {
            format!("Organized {moved_count} file(s) in {}", canon_dir.display())
        };
        let undo_json = if moved_count > 0 {
            serde_json::json!({
                "kind": "file.organize",
                "moves": executed_moves
            })
            .to_string()
        } else {
            String::new()
        };

        Ok(ExecutionReceipt {
            id: uuid::Uuid::new_v4().to_string(),
            task_id: task.id.clone(),
            capability_id: task.capability_id.clone(),
            summary,
            affected_resource: canon_dir.to_string_lossy().into_owned(),
            undo_payload_json: undo_json,
            can_undo: moved_count > 0,
            undone_at_utc: None,
            executed_at_utc: Utc::now().to_rfc3339(),
        })
    }

    async fn exec_feishu_async(
        &self,
        task: &AssistantTask,
        payload: &Value,
    ) -> Result<ExecutionReceipt> {
        let Some(feishu) = &self.feishu else {
            bail!("Feishu service is not wired into CapabilityBroker");
        };
        let cfg = self
            .config
            .as_ref()
            .map(|c| c.lock().unwrap().clone())
            .unwrap_or_default();
        let title = payload
            .get("title")
            .and_then(|v| v.as_str())
            .unwrap_or(&task.title);
        let body = payload
            .get("body")
            .or_else(|| payload.get("content"))
            .or_else(|| payload.get("markdown"))
            .and_then(|v| v.as_str())
            .unwrap_or("");
        if body.trim().is_empty() {
            bail!("feishu.send_message requires non-empty 'body'/'content'");
        }
        feishu.send_interactive_card(&cfg, title, body).await?;
        Ok(ExecutionReceipt {
            id: uuid::Uuid::new_v4().to_string(),
            task_id: task.id.clone(),
            capability_id: task.capability_id.clone(),
            summary: format!("Sent Feishu interactive card '{title}'"),
            affected_resource: format!("feishu:{title}"),
            undo_payload_json: String::new(),
            can_undo: false,
            undone_at_utc: None,
            executed_at_utc: Utc::now().to_rfc3339(),
        })
    }

    fn exec_feishu_sync(&self, task: &AssistantTask, payload: &Value) -> Result<ExecutionReceipt> {
        let Some(feishu) = self.feishu.clone() else {
            bail!("Feishu service is not wired into CapabilityBroker");
        };
        let cfg = self
            .config
            .as_ref()
            .map(|c| c.lock().unwrap().clone())
            .unwrap_or_default();
        let title = payload
            .get("title")
            .and_then(|v| v.as_str())
            .unwrap_or(&task.title)
            .to_string();
        let body = payload
            .get("body")
            .or_else(|| payload.get("content"))
            .or_else(|| payload.get("markdown"))
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        if body.trim().is_empty() {
            bail!("feishu.send_message requires non-empty 'body'/'content'");
        }
        if let Ok(handle) = tokio::runtime::Handle::try_current() {
            tokio::task::block_in_place(|| {
                handle.block_on(feishu.send_interactive_card(&cfg, &title, &body))
            })?;
        } else {
            let rt = tokio::runtime::Builder::new_current_thread()
                .enable_all()
                .build()?;
            rt.block_on(feishu.send_interactive_card(&cfg, &title, &body))?;
        }
        Ok(ExecutionReceipt {
            id: uuid::Uuid::new_v4().to_string(),
            task_id: task.id.clone(),
            capability_id: task.capability_id.clone(),
            summary: format!("Sent Feishu interactive card '{title}'"),
            affected_resource: format!("feishu:{title}"),
            undo_payload_json: String::new(),
            can_undo: false,
            undone_at_utc: None,
            executed_at_utc: Utc::now().to_rfc3339(),
        })
    }
}

/// Walks every existing path component from `canon_root` down to `dst_dir`, ensuring none are
/// symlinks/reparse points and that the deepest existing ancestor canonicalizes inside `canon_root`.
fn verify_dest_parent_within_root(canon_root: &Path, dst_dir: &Path) -> Result<()> {
    let rel = dst_dir.strip_prefix(canon_root).map_err(|_| {
        anyhow::anyhow!("Destination directory escapes target_dir in file.organize")
    })?;
    let mut cur = canon_root.to_path_buf();
    for comp in rel.components() {
        match comp {
            std::path::Component::Normal(seg) => {
                cur.push(seg);
                if let Ok(meta) = cur.symlink_metadata() {
                    if meta.file_type().is_symlink() {
                        bail!("Destination directory traverses a symlink in file.organize");
                    }
                    let canon_cur = std::fs::canonicalize(&cur)?;
                    if !canon_cur.starts_with(canon_root) {
                        bail!("Canonical destination escapes target_dir in file.organize");
                    }
                }
            }
            std::path::Component::CurDir => {}
            _ => bail!("Invalid destination path component in file.organize"),
        }
    }
    Ok(())
}

fn categorize_file_extension(ext: &str) -> &'static str {
    match ext {
        "md" | "txt" | "pdf" | "doc" | "docx" | "csv" | "xlsx" | "pptx" | "rtf" => "documents",
        "png" | "jpg" | "jpeg" | "gif" | "webp" | "svg" | "bmp" | "ico" => "images",
        "zip" | "tar" | "gz" | "7z" | "rar" => "archives",
        "rs" | "cs" | "py" | "js" | "ts" | "json" | "toml" | "yaml" | "yml" | "sql" | "html"
        | "css" => "code",
        _ => "other",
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
