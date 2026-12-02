use aemeath_core::{
    secret_keys, ActivitySession, AppConfig, AssistantDatabase, ConnectorItem, ConnectorSource,
    DeviceProfile, ExecutionProfile, PluginDescriptor, SecretStore,
};
use anyhow::{bail, Result};
use base64::engine::general_purpose::STANDARD as B64;
use base64::Engine;
use chrono::Utc;
use hmac::{Hmac, Mac};
use serde::{Deserialize, Serialize};
use sha2::Sha256;
use std::path::Path;
use std::sync::Arc;

/// Plug-and-Play Device Plugin Registry (`plugins/*/plugin.json` + 4 built-in plugins + machine-local `device-profile.json`).
pub struct IntegrationPluginService;

impl IntegrationPluginService {
    pub fn list_plugins(data_dir: &Path, profile: &DeviceProfile) -> Vec<PluginDescriptor> {
        let mut plugins = vec![
            PluginDescriptor {
                id: "builtin-activity-tracker".into(),
                name: "Built-In Activity Tracker".into(),
                version: "1.0.0".into(),
                description: "Local foreground window time tracking with privacy blacklist".into(),
                kind: "builtin".into(),
                work_pc_safe: false,
                enabled: profile.is_plugin_enabled("builtin-activity-tracker"),
            },
            PluginDescriptor {
                id: "external-chrome-monitor".into(),
                name: "External Activity Monitor Bridge".into(),
                version: "1.0.0".into(),
                description: "Optional external browser/activity SQLite bridge".into(),
                kind: "external".into(),
                work_pc_safe: false,
                enabled: profile.is_plugin_enabled("external-chrome-monitor"),
            },
            PluginDescriptor {
                id: "external-pomodoro-pipe".into(),
                name: "Pomodoro Named-Pipe Bridge".into(),
                version: "1.0.0".into(),
                description: "Receives Pomodoro work/break events via Windows Named Pipe".into(),
                kind: "external".into(),
                work_pc_safe: true,
                enabled: profile.is_plugin_enabled("external-pomodoro-pipe"),
            },
            PluginDescriptor {
                id: "feishu-assistant".into(),
                name: "Feishu / Lark Assistant".into(),
                version: "1.0.0".into(),
                description: "Read-only calendar sync (R0) and approval-gated webhook cards (R3)"
                    .into(),
                kind: "builtin".into(),
                work_pc_safe: true,
                enabled: profile.is_plugin_enabled("feishu-assistant"),
            },
        ];

        // Discover custom plugin manifests under `<data_dir>/plugins/*/plugin.json`
        let plugins_dir = data_dir.join("plugins");
        if let Ok(entries) = std::fs::read_dir(&plugins_dir) {
            for entry in entries.flatten() {
                let manifest = entry.path().join("plugin.json");
                if manifest.is_file() {
                    if let Ok(raw) = std::fs::read_to_string(&manifest) {
                        if let Ok(mut desc) = serde_json::from_str::<PluginDescriptor>(&raw) {
                            desc.enabled = profile.is_plugin_enabled(&desc.id);
                            plugins.push(desc);
                        }
                    }
                }
            }
        }
        plugins
    }
}

/// Built-In Foreground Activity Tracker (Schema v6 `activity_sessions`, blacklist & Work PC opt-out).
pub struct BuiltInActivityTrackerService {
    db: Arc<AssistantDatabase>,
    blacklist: Vec<String>,
}

impl BuiltInActivityTrackerService {
    pub fn new(db: Arc<AssistantDatabase>, blacklist: Vec<String>) -> Self {
        Self { db, blacklist }
    }

    pub fn record_sample(
        &self,
        process_name: &str,
        window_title: &str,
        duration_seconds: f64,
    ) -> Result<bool> {
        let lower_proc = process_name.to_lowercase();
        if self
            .blacklist
            .iter()
            .any(|b| lower_proc.contains(&b.to_lowercase()))
        {
            return Ok(false);
        }
        let category = categorize_process(&lower_proc);
        let safe_title = redact_window_title(window_title);
        let now = Utc::now();
        let started = (now - chrono::Duration::seconds(duration_seconds as i64)).to_rfc3339();
        self.db.upsert_activity_session(&ActivitySession {
            id: uuid::Uuid::new_v4().to_string(),
            started_at_utc: started,
            ended_at_utc: now.to_rfc3339(),
            process_name: process_name.to_string(),
            window_title: safe_title,
            category: category.to_string(),
            duration_seconds,
        })?;
        Ok(true)
    }

    #[cfg(windows)]
    pub fn sample_foreground_window() -> Option<(String, String)> {
        use windows::Win32::System::Threading::{
            OpenProcess, QueryFullProcessImageNameW, PROCESS_NAME_WIN32,
            PROCESS_QUERY_LIMITED_INFORMATION,
        };
        use windows::Win32::UI::WindowsAndMessaging::{
            GetForegroundWindow, GetWindowTextW, GetWindowThreadProcessId,
        };

        unsafe {
            let hwnd = GetForegroundWindow();
            if hwnd.0.is_null() {
                return None;
            }
            let mut title_buf = [0u16; 256];
            let len = GetWindowTextW(hwnd, &mut title_buf) as usize;
            let title = String::from_utf16_lossy(&title_buf[..len]);

            let mut pid = 0u32;
            GetWindowThreadProcessId(hwnd, Some(&mut pid));
            let mut proc_name = format!("pid-{pid}");
            if let Ok(handle) = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid) {
                let mut name_buf = [0u16; 512];
                let mut size = name_buf.len() as u32;
                if QueryFullProcessImageNameW(
                    handle,
                    PROCESS_NAME_WIN32,
                    windows::core::PWSTR(name_buf.as_mut_ptr()),
                    &mut size,
                )
                .is_ok()
                {
                    let full = String::from_utf16_lossy(&name_buf[..size as usize]);
                    if let Some(file) = Path::new(&full).file_name().and_then(|s| s.to_str()) {
                        proc_name = file.to_string();
                    }
                }
                let _ = windows::Win32::Foundation::CloseHandle(handle);
            }
            Some((proc_name, title))
        }
    }

    #[cfg(not(windows))]
    pub fn sample_foreground_window() -> Option<(String, String)> {
        None
    }
}

fn categorize_process(lower_proc: &str) -> &'static str {
    if lower_proc.contains("code")
        || lower_proc.contains("devenv")
        || lower_proc.contains("rustrover")
        || lower_proc.contains("cursor")
        || lower_proc.contains("terminal")
        || lower_proc.contains("wt.exe")
    {
        "coding"
    } else if lower_proc.contains("feishu")
        || lower_proc.contains("lark")
        || lower_proc.contains("slack")
        || lower_proc.contains("teams")
        || lower_proc.contains("wechat")
    {
        "communication"
    } else if lower_proc.contains("chrome")
        || lower_proc.contains("msedge")
        || lower_proc.contains("firefox")
    {
        "browsing"
    } else if lower_proc.contains("steam") || lower_proc.contains("wuthering") {
        "gaming"
    } else {
        "other"
    }
}

fn redact_window_title(title: &str) -> String {
    let lower = title.to_lowercase();
    if lower.contains("password") || lower.contains("incognito") || lower.contains("inprivate") {
        "[Redacted Sensitive Window]".to_string()
    } else {
        title.chars().take(120).collect()
    }
}

/// Feishu / Lark Assistant plugin: Webhook v2 HMAC-SHA256 interactive card sending (R3) & Calendar v4 sync (R0).
pub struct FeishuAssistantService {
    db: Arc<AssistantDatabase>,
    secrets: Arc<dyn SecretStore>,
    http: reqwest::Client,
}

impl FeishuAssistantService {
    pub fn new(db: Arc<AssistantDatabase>, secrets: Arc<dyn SecretStore>) -> Self {
        let http = reqwest::Client::builder()
            .timeout(std::time::Duration::from_secs(15))
            .build()
            .unwrap_or_default();
        Self { db, secrets, http }
    }

    /// Computes exact Feishu Custom Bot v2 signature: `Base64(HMAC-SHA256(key = "{ts}\n{secret}", msg = ""))`.
    pub fn sign_webhook_v2(timestamp_secs: i64, secret: &str) -> String {
        let key = format!("{timestamp_secs}\n{secret}");
        let mut mac =
            Hmac::<Sha256>::new_from_slice(key.as_bytes()).expect("HMAC accepts any key size");
        mac.update(b"");
        B64.encode(mac.finalize().into_bytes())
    }

    pub async fn send_interactive_card(
        &self,
        config: &AppConfig,
        title: &str,
        markdown_body: &str,
    ) -> Result<()> {
        if config.execution_profile == ExecutionProfile::LocalOnly {
            bail!("Feishu egress is blocked in LocalOnly execution profile");
        }
        let webhook_url = self
            .secrets
            .get_secret(secret_keys::FEISHU_WEBHOOK_URL)
            .ok_or_else(|| anyhow::anyhow!("Feishu webhook URL not configured in secrets.vault"))?;

        let ts = Utc::now().timestamp();
        let mut payload = serde_json::json!({
            "msg_type": "interactive",
            "card": {
                "header": { "title": { "tag": "plain_text", "content": title } },
                "elements": [{ "tag": "markdown", "content": markdown_body }]
            }
        });

        if let Some(sign_secret) = self
            .secrets
            .get_secret(secret_keys::FEISHU_WEBHOOK_SIGN_SECRET)
        {
            if !sign_secret.trim().is_empty() {
                payload["timestamp"] = serde_json::json!(ts.to_string());
                payload["sign"] = serde_json::json!(Self::sign_webhook_v2(ts, &sign_secret));
            }
        }

        self.http
            .post(&webhook_url)
            .json(&payload)
            .send()
            .await?
            .error_for_status()?;
        let _ = self.db.append_audit_log("feishu", "send_card", "ok", title);
        Ok(())
    }

    pub async fn sync_calendar_events(&self, config: &AppConfig) -> Result<usize> {
        if config.execution_profile == ExecutionProfile::LocalOnly {
            bail!("Feishu calendar sync is blocked in LocalOnly execution profile");
        }
        let app_secret = self
            .secrets
            .get_secret(secret_keys::FEISHU_APP_SECRET)
            .ok_or_else(|| anyhow::anyhow!("Feishu app_secret not configured"))?;
        if config.feishu.app_id.trim().is_empty() {
            bail!("Feishu app_id not configured");
        }

        #[derive(Deserialize)]
        struct TokenResp {
            tenant_access_token: Option<String>,
        }
        let tok: TokenResp = self
            .http
            .post("https://open.feishu.cn/open-apis/auth/v3/tenant_access_token/internal")
            .json(&serde_json::json!({
                "app_id": config.feishu.app_id,
                "app_secret": app_secret
            }))
            .send()
            .await?
            .error_for_status()?
            .json()
            .await?;

        let token = tok
            .tenant_access_token
            .ok_or_else(|| anyhow::anyhow!("Missing tenant_access_token from Feishu"))?;

        let cal_id = &config.feishu.calendar_id;
        let url = format!("https://open.feishu.cn/open-apis/calendar/v4/calendars/{cal_id}/events");
        let resp: serde_json::Value = self
            .http
            .get(&url)
            .bearer_auth(token)
            .send()
            .await?
            .error_for_status()?
            .json()
            .await?;

        let now = Utc::now().to_rfc3339();
        let source_id = "feishu-calendar-primary";
        let items = resp
            .pointer("/data/items")
            .and_then(|v| v.as_array())
            .cloned()
            .unwrap_or_default();

        self.db.upsert_connector_source(&ConnectorSource {
            id: source_id.into(),
            kind: "feishu_calendar".into(),
            source_path: format!("feishu://{cal_id}"),
            display_name: "Feishu Calendar".into(),
            enabled: true,
            last_synced_utc: now.clone(),
            item_count: items.len() as i32,
        })?;

        let mut synced = 0;
        for ev in items {
            let uid = ev
                .get("event_id")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .to_string();
            let title = ev
                .get("summary")
                .and_then(|v| v.as_str())
                .unwrap_or("Feishu Event")
                .to_string();
            if uid.is_empty() {
                continue;
            }
            self.db.upsert_connector_item(&ConnectorItem {
                id: uuid::Uuid::new_v4().to_string(),
                source_id: source_id.into(),
                external_uid: uid,
                kind: "calendar_event".into(),
                title,
                sender: "feishu".into(),
                location: ev
                    .pointer("/location/name")
                    .and_then(|v| v.as_str())
                    .unwrap_or("")
                    .to_string(),
                timestamp_utc: now.clone(),
                preview_text: ev
                    .get("description")
                    .and_then(|v| v.as_str())
                    .unwrap_or("")
                    .chars()
                    .take(300)
                    .collect(),
                redacted_count: 0,
                updated_at_utc: now.clone(),
            })?;
            synced += 1;
        }
        Ok(synced)
    }
}

/// Pomodoro Named-Pipe JSONL event model (`AemeathDesktopPet` pipe).
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PomodoroEvent {
    pub event_type: String, // work_started | work_finished | break_started | break_finished | task_added
    #[serde(default)]
    pub task_title: String,
    #[serde(default)]
    pub duration_minutes: u32,
}

impl PomodoroEvent {
    pub fn parse_json_line(line: &str) -> Result<Self> {
        Ok(serde_json::from_str(line.trim())?)
    }
}
