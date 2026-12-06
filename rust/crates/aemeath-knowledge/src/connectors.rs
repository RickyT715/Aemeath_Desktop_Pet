use crate::rag::redact_secrets;
use aemeath_core::{AssistantDatabase, ConnectorItem, ConnectorSource};
use anyhow::Result;
use chrono::{NaiveDate, NaiveDateTime, Utc};
use std::path::Path;
use std::sync::Arc;

/// Read-only local connectors for `.ics` (iCalendar), `.eml`, and `.mbox` files.
pub struct LocalConnectorService {
    db: Arc<AssistantDatabase>,
}

impl LocalConnectorService {
    pub fn new(db: Arc<AssistantDatabase>) -> Self {
        Self { db }
    }

    pub fn list_sources(&self) -> Result<Vec<ConnectorSource>> {
        self.db.list_connector_sources()
    }

    pub fn remove_source(&self, source_id: &str) -> Result<bool> {
        self.db.delete_connector_source(source_id)
    }

    /// Re-syncs all enabled local read-only connector sources (`.ics`, `.eml`, `.mbox`) from disk.
    pub fn sync_all_sources(&self) -> Result<(usize, usize)> {
        let sources = self.db.list_connector_sources()?;
        let mut synced_sources = 0usize;
        let mut total_items = 0usize;
        for src in sources {
            if !src.enabled {
                continue;
            }
            let path = Path::new(&src.source_path);
            if !path.exists() {
                continue;
            }
            let count = match src.kind.as_str() {
                "calendar_ics" => self.import_ics_file(path)?,
                "mail_eml" => self.import_eml_file(path)?,
                "mail_mbox" => self.import_mbox_file(path)?,
                _ => {
                    let ext = path
                        .extension()
                        .and_then(|e| e.to_str())
                        .unwrap_or("")
                        .to_lowercase();
                    match ext.as_str() {
                        "ics" => self.import_ics_file(path)?,
                        "mbox" => self.import_mbox_file(path)?,
                        _ => self.import_eml_file(path)?,
                    }
                }
            };
            synced_sources += 1;
            total_items += count;
        }
        Ok((synced_sources, total_items))
    }

    fn resolve_or_create_source_id(&self, source_path: &str, prefix: &str) -> Result<String> {
        if let Some(existing) = self.db.get_connector_source_by_path(source_path)? {
            return Ok(existing.id);
        }
        Ok(format!(
            "{prefix}-{}",
            &uuid::Uuid::new_v4().simple().to_string()[..12]
        ))
    }

    /// Imports calendar events from a local `.ics` file (read-only, R0).
    pub fn import_ics_file(&self, path: &Path) -> Result<usize> {
        let raw = std::fs::read_to_string(path)?;
        let now = Utc::now().to_rfc3339();
        let source_path = path.to_string_lossy().into_owned();
        let source_id = self.resolve_or_create_source_id(&source_path, "ics")?;
        let display = path
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("calendar.ics")
            .to_string();

        let events = parse_ics_events(&raw);
        let count = events.len();

        self.db.upsert_connector_source(&ConnectorSource {
            id: source_id.clone(),
            kind: "calendar_ics".to_string(),
            source_path,
            display_name: display,
            enabled: true,
            last_synced_utc: now.clone(),
            item_count: count as i32,
        })?;

        for (idx, ev) in events.into_iter().enumerate() {
            let (clean_desc, redacted) = redact_secrets(&ev.description);
            self.db.upsert_connector_item(&ConnectorItem {
                id: uuid::Uuid::new_v4().to_string(),
                source_id: source_id.clone(),
                external_uid: if ev.uid.is_empty() {
                    format!("ev-{idx}")
                } else {
                    ev.uid
                },
                kind: "calendar_event".to_string(),
                title: ev.summary,
                sender: String::new(),
                location: ev.location,
                timestamp_utc: ev.dtstart_iso,
                preview_text: clean_desc.chars().take(400).collect(),
                redacted_count: redacted,
                updated_at_utc: now.clone(),
            })?;
        }
        Ok(count)
    }

    /// Imports an RFC 2822 `.eml` email message (read-only, R0, secret-redacted).
    pub fn import_eml_file(&self, path: &Path) -> Result<usize> {
        let raw = std::fs::read_to_string(path)?;
        let now = Utc::now().to_rfc3339();
        let source_path = path.to_string_lossy().into_owned();
        let source_id = self.resolve_or_create_source_id(&source_path, "eml")?;
        let display = path
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("message.eml")
            .to_string();

        let msg = parse_rfc2822_message(&raw, &display);
        let (clean_body, redacted) = redact_secrets(&msg.body);

        self.db.upsert_connector_source(&ConnectorSource {
            id: source_id.clone(),
            kind: "mail_eml".to_string(),
            source_path,
            display_name: display,
            enabled: true,
            last_synced_utc: now.clone(),
            item_count: 1,
        })?;

        self.db.upsert_connector_item(&ConnectorItem {
            id: uuid::Uuid::new_v4().to_string(),
            source_id,
            external_uid: msg.message_id,
            kind: "email".to_string(),
            title: msg.subject,
            sender: msg.from,
            location: String::new(),
            timestamp_utc: msg.date_iso,
            preview_text: clean_body.chars().take(500).collect(),
            redacted_count: redacted,
            updated_at_utc: now,
        })?;
        Ok(1)
    }

    /// Imports messages from a `.mbox` archive (read-only, R0, secret-redacted).
    pub fn import_mbox_file(&self, path: &Path) -> Result<usize> {
        let raw = std::fs::read_to_string(path)?;
        let now = Utc::now().to_rfc3339();
        let source_path = path.to_string_lossy().into_owned();
        let source_id = self.resolve_or_create_source_id(&source_path, "mbox")?;
        let display = path
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("archive.mbox")
            .to_string();

        let mut chunks = Vec::new();
        let mut current = String::new();
        for line in raw.lines() {
            if line.starts_with("From ") && !current.trim().is_empty() {
                chunks.push(std::mem::take(&mut current));
            } else if !line.starts_with("From ") {
                current.push_str(line);
                current.push('\n');
            }
        }
        if !current.trim().is_empty() {
            chunks.push(current);
        }

        let count = chunks.len();
        self.db.upsert_connector_source(&ConnectorSource {
            id: source_id.clone(),
            kind: "mail_mbox".to_string(),
            source_path,
            display_name: display,
            enabled: true,
            last_synced_utc: now.clone(),
            item_count: count as i32,
        })?;

        for (idx, raw_msg) in chunks.into_iter().enumerate() {
            let msg = parse_rfc2822_message(&raw_msg, &format!("mbox-{idx}"));
            let (clean_body, redacted) = redact_secrets(&msg.body);
            self.db.upsert_connector_item(&ConnectorItem {
                id: uuid::Uuid::new_v4().to_string(),
                source_id: source_id.clone(),
                external_uid: msg.message_id,
                kind: "email".to_string(),
                title: msg.subject,
                sender: msg.from,
                location: String::new(),
                timestamp_utc: msg.date_iso,
                preview_text: clean_body.chars().take(500).collect(),
                redacted_count: redacted,
                updated_at_utc: now.clone(),
            })?;
        }
        Ok(count)
    }
}

struct ParsedIcsEvent {
    uid: String,
    summary: String,
    dtstart_iso: String,
    location: String,
    description: String,
}

fn parse_ics_events(raw: &str) -> Vec<ParsedIcsEvent> {
    let mut events = Vec::new();
    let mut in_event = false;
    let mut uid = String::new();
    let mut summary = String::new();
    let mut dtstart = String::new();
    let mut location = String::new();
    let mut description = String::new();

    for line in raw.lines() {
        let trimmed = line.trim();
        if trimmed.eq_ignore_ascii_case("BEGIN:VEVENT") {
            in_event = true;
            uid.clear();
            summary.clear();
            dtstart.clear();
            location.clear();
            description.clear();
        } else if trimmed.eq_ignore_ascii_case("END:VEVENT") && in_event {
            in_event = false;
            if !summary.is_empty() {
                events.push(ParsedIcsEvent {
                    uid: uid.clone(),
                    summary: summary.clone(),
                    dtstart_iso: parse_ics_timestamp(&dtstart),
                    location: location.clone(),
                    description: description.clone(),
                });
            }
        } else if in_event {
            if let Some((k, v)) = trimmed.split_once(':') {
                let key = k.split(';').next().unwrap_or("").to_uppercase();
                match key.as_str() {
                    "UID" => uid = v.trim().to_string(),
                    "SUMMARY" => summary = v.trim().to_string(),
                    "DTSTART" => dtstart = v.trim().to_string(),
                    "LOCATION" => location = v.trim().to_string(),
                    "DESCRIPTION" => description = v.trim().replace("\\n", "\n"),
                    _ => {}
                }
            }
        }
    }
    events
}

fn parse_ics_timestamp(raw: &str) -> String {
    let clean = raw.trim().trim_end_matches('Z');
    if let Ok(dt) = NaiveDateTime::parse_from_str(clean, "%Y%m%dT%H%M%S") {
        return format!("{}Z", dt.format("%Y-%m-%dT%H:%M:%S"));
    }
    if let Ok(d) = NaiveDate::parse_from_str(clean, "%Y%m%d") {
        return format!("{}T09:00:00Z", d.format("%Y-%m-%d"));
    }
    Utc::now().to_rfc3339()
}

struct ParsedEmail {
    message_id: String,
    subject: String,
    from: String,
    date_iso: String,
    body: String,
}

fn parse_rfc2822_message(raw: &str, fallback_id: &str) -> ParsedEmail {
    let normalized = raw.replace("\r\n", "\n");
    let (headers, body) = normalized.split_once("\n\n").unwrap_or((&normalized, ""));

    let mut message_id = String::new();
    let mut subject = "(No Subject)".to_string();
    let mut from = String::new();
    let mut date_iso = Utc::now().to_rfc3339();

    for line in headers.lines() {
        if let Some((k, v)) = line.split_once(':') {
            let val = v.trim();
            match k.trim().to_lowercase().as_str() {
                "message-id" => message_id = val.to_string(),
                "subject" => subject = val.to_string(),
                "from" => from = val.to_string(),
                "date" => {
                    if let Ok(dt) = chrono::DateTime::parse_from_rfc2822(val) {
                        date_iso = dt.with_timezone(&Utc).to_rfc3339();
                    }
                }
                _ => {}
            }
        }
    }

    if message_id.is_empty() {
        message_id = fallback_id.to_string();
    }
    ParsedEmail {
        message_id,
        subject,
        from,
        date_iso,
        body: body.trim().to_string(),
    }
}
