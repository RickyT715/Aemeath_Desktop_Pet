use crate::paths::atomic_write_bytes;
use anyhow::Result;
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::path::{Path, PathBuf};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
pub enum ExecutionProfile {
    #[default]
    LocalOnly,
    Hybrid,
    Cloud,
}

impl ExecutionProfile {
    pub fn as_str(&self) -> &'static str {
        match self {
            Self::LocalOnly => "LocalOnly",
            Self::Hybrid => "Hybrid",
            Self::Cloud => "Cloud",
        }
    }

    pub fn parse(s: &str) -> Self {
        match s.trim().to_lowercase().as_str() {
            "hybrid" => Self::Hybrid,
            "cloud" => Self::Cloud,
            _ => Self::LocalOnly,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct PersonaConfig {
    pub preset: String,
    pub custom_system_prompt: String,
    pub user_display_name: String,
}

impl Default for PersonaConfig {
    fn default() -> Self {
        Self {
            preset: "aemeath_companion".to_string(),
            custom_system_prompt: String::new(),
            user_display_name: "Traveler".to_string(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct TtsConfig {
    pub enabled: bool,
    pub provider: String,
    pub local_tts_url: String,
    pub local_tts_backend: String,
    pub edge_voice: String,
    pub gptsovits_url: String,
    pub gptsovits_preset: String,
    pub ref_audio_path: String,
    pub ref_prompt_text: String,
    pub ref_prompt_lang: String,
    pub speech_rate: f32,
    pub volume: f32,
}

impl Default for TtsConfig {
    fn default() -> Self {
        Self {
            enabled: false,
            provider: "edgetts".to_string(),
            local_tts_url: "http://127.0.0.1:8880".to_string(),
            local_tts_backend: "openai_compat".to_string(),
            edge_voice: "zh-CN-XiaoyiNeural".to_string(),
            gptsovits_url: "http://127.0.0.1:9880".to_string(),
            gptsovits_preset: "aemeath_v4_sota".to_string(),
            ref_audio_path: String::new(),
            ref_prompt_text: String::new(),
            ref_prompt_lang: "zh".to_string(),
            speech_rate: 1.0,
            volume: 0.85,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct SttConfig {
    pub enabled: bool,
    pub provider: String,
    pub local_whisper_url: String,
    pub language: String,
    pub push_to_talk_hotkey: String,
}

impl Default for SttConfig {
    fn default() -> Self {
        Self {
            enabled: false,
            provider: "local_whisper".to_string(),
            local_whisper_url: "http://127.0.0.1:8178".to_string(),
            language: "zh".to_string(),
            push_to_talk_hotkey: "Ctrl+F2".to_string(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct VisionConfig {
    pub enabled: bool,
    pub provider: String,
    pub ollama_model: String,
    pub interval_seconds: u32,
    pub skip_fullscreen: bool,
    pub max_capture_dimension: u32,
    pub daily_budget_cap: u32,
    pub blacklisted_processes: Vec<String>,
}

impl Default for VisionConfig {
    fn default() -> Self {
        Self {
            enabled: false,
            provider: "ollama".to_string(),
            ollama_model: "qwen2.5vl:3b".to_string(),
            interval_seconds: 120,
            skip_fullscreen: false, // Unified V6 default: do NOT skip fullscreen games/video unless toggled
            max_capture_dimension: 640,
            daily_budget_cap: 120,
            blacklisted_processes: vec![
                "keepass".into(),
                "1password".into(),
                "bitwarden".into(),
                "mstsc".into(),
            ],
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct SyncConfig {
    pub enabled: bool,
    pub sync_folder: String,
    pub encrypt_e2ee: bool,
    pub auto_sync_interval_minutes: u32,
}

impl Default for SyncConfig {
    fn default() -> Self {
        Self {
            enabled: false,
            sync_folder: String::new(),
            encrypt_e2ee: true,
            auto_sync_interval_minutes: 15,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct FeishuConfig {
    pub enabled: bool,
    pub app_id: String,
    pub calendar_id: String,
    pub use_webhook: bool,
}

impl Default for FeishuConfig {
    fn default() -> Self {
        Self {
            enabled: false,
            app_id: String::new(),
            calendar_id: "primary".to_string(),
            use_webhook: true,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct McpServerEntry {
    pub id: String,
    pub command: String,
    pub args: Vec<String>,
    pub enabled: bool,
}

impl Default for McpServerEntry {
    fn default() -> Self {
        Self {
            id: String::new(),
            command: String::new(),
            args: Vec::new(),
            enabled: true,
        }
    }
}

/// Non-secret application configuration persisted at `<data_dir>/config.json`.
/// Zero plaintext secrets are ever serialized here — all API keys live in `secrets.vault` (DPAPI).
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct AppConfig {
    pub execution_profile: ExecutionProfile,
    pub ai_provider: String,
    pub claude_model: String,
    pub gemini_model: String,
    pub ollama_base_url: String,
    pub ollama_chat_model: String,
    pub ollama_embedding_model: String,
    pub reranker_base_url: String,
    pub reranker_model: String,
    pub openai_compat_base_url: String,
    pub openai_compat_model: String,
    pub proxy_base_url: String,
    pub antigravity_model: String,
    pub internal_api_port: u16,
    pub agent_api_port: u16,
    pub pet_enabled: bool,
    pub work_mode: bool,
    pub proactive_chatter_enabled: bool,
    pub suppress_singing: bool,
    pub black_cat_enabled: bool,
    pub pet_scale: f32,
    pub pet_opacity: f32,
    pub click_through: bool,
    pub persona: PersonaConfig,
    pub tts: TtsConfig,
    pub stt: SttConfig,
    pub vision: VisionConfig,
    pub sync: SyncConfig,
    pub feishu: FeishuConfig,
    pub mcp_servers: Vec<McpServerEntry>,
    pub context_token_budget: usize,
    pub rag_allowed_roots: Vec<String>,
    #[serde(default = "default_theme")]
    pub theme: String,
    #[serde(default)]
    pub reduce_motion: bool,
    #[serde(default = "default_true")]
    pub keep_pet_above_fullscreen: bool,
    #[serde(default)]
    pub auto_click_through_in_fullscreen: bool,
    #[serde(default = "default_true")]
    pub enable_window_perching: bool,
    #[serde(default = "default_true")]
    pub enable_coding_companion_reactions: bool,
    #[serde(default = "default_true")]
    pub enable_shutdown_wave: bool,
    #[serde(default)]
    pub enable_weather_reactions: bool,
}

fn default_theme() -> String {
    "dark".to_string()
}

fn default_true() -> bool {
    true
}

impl Default for AppConfig {
    fn default() -> Self {
        Self {
            execution_profile: ExecutionProfile::LocalOnly,
            ai_provider: "ollama".to_string(),
            claude_model: "claude-sonnet-4-20250514".to_string(),
            gemini_model: "gemini-2.0-flash".to_string(),
            ollama_base_url: "http://127.0.0.1:11434".to_string(),
            ollama_chat_model: "qwen2.5:7b".to_string(),
            ollama_embedding_model: "qwen3-embedding:0.6b".to_string(),
            reranker_base_url: "http://127.0.0.1:8081".to_string(),
            reranker_model: "qwen3-reranker:0.6b".to_string(),
            openai_compat_base_url: "https://api.openai.com/v1".to_string(),
            openai_compat_model: "gpt-4o-mini".to_string(),
            proxy_base_url: "http://localhost:42069".to_string(),
            antigravity_model: "gemini-2.5-pro".to_string(),
            internal_api_port: 18901,
            agent_api_port: 18900,
            pet_enabled: true,
            work_mode: false,
            proactive_chatter_enabled: true,
            suppress_singing: false,
            black_cat_enabled: false,
            pet_scale: 1.0,
            pet_opacity: 1.0,
            click_through: false,
            persona: PersonaConfig::default(),
            tts: TtsConfig::default(),
            stt: SttConfig::default(),
            vision: VisionConfig::default(),
            sync: SyncConfig::default(),
            feishu: FeishuConfig::default(),
            mcp_servers: Vec::new(),
            context_token_budget: 24_000,
            rag_allowed_roots: Vec::new(),
            theme: default_theme(),
            reduce_motion: false,
            keep_pet_above_fullscreen: true,
            auto_click_through_in_fullscreen: false,
            enable_window_perching: true,
            enable_coding_companion_reactions: true,
            enable_shutdown_wave: true,
            enable_weather_reactions: false,
        }
    }
}

impl AppConfig {
    /// Applies the 1-click Work PC Mode preset: disables desktop pet, black cat, screen capture,
    /// activity tracking, and proactive chatter while preserving planner, calendar, and Feishu.
    pub fn apply_work_mode(&mut self) {
        self.work_mode = true;
        self.pet_enabled = false;
        self.black_cat_enabled = false;
        self.proactive_chatter_enabled = false;
        self.vision.enabled = false;
        self.persona.preset = "aemeath_work".to_string();
    }

    /// Restores Home Companion Mode preset.
    pub fn apply_home_mode(&mut self) {
        self.work_mode = false;
        self.pet_enabled = true;
        self.proactive_chatter_enabled = true;
        self.persona.preset = "aemeath_companion".to_string();
    }

    pub fn load_or_default(data_dir: &Path) -> Self {
        let path = data_dir.join("config.json");
        match std::fs::read_to_string(&path) {
            Ok(raw) => serde_json::from_str(&raw).unwrap_or_default(),
            Err(_) => Self::default(),
        }
    }

    pub fn save(&self, data_dir: &Path) -> Result<PathBuf> {
        let path = data_dir.join("config.json");
        let json = serde_json::to_string_pretty(self)?;
        atomic_write_bytes(&path, json.as_bytes())?;
        Ok(path)
    }
}

/// Machine-local device profile stored in `<data_dir>/device-profile.json` (never synced across devices).
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct DeviceProfile {
    pub device_id: String,
    pub device_name: String,
    pub mode: String, // "home" | "work"
    pub enabled_plugins: HashMap<String, bool>,
}

impl Default for DeviceProfile {
    fn default() -> Self {
        let mut enabled_plugins = HashMap::new();
        enabled_plugins.insert("builtin-activity-tracker".to_string(), true);
        enabled_plugins.insert("external-chrome-monitor".to_string(), false);
        enabled_plugins.insert("external-pomodoro-pipe".to_string(), true);
        enabled_plugins.insert("feishu-assistant".to_string(), false);

        let host = std::env::var("COMPUTERNAME")
            .or_else(|_| std::env::var("HOSTNAME"))
            .unwrap_or_else(|_| "windows-pc".to_string());

        Self {
            device_id: format!("dev-{}", &uuid::Uuid::new_v4().simple().to_string()[..12]),
            device_name: host,
            mode: "home".to_string(),
            enabled_plugins,
        }
    }
}

impl DeviceProfile {
    pub fn load_or_create(data_dir: &Path) -> Self {
        let path = data_dir.join("device-profile.json");
        if let Ok(raw) = std::fs::read_to_string(&path) {
            if let Ok(mut parsed) = serde_json::from_str::<Self>(&raw) {
                if parsed.device_id.trim().is_empty() {
                    parsed.device_id =
                        format!("dev-{}", &uuid::Uuid::new_v4().simple().to_string()[..12]);
                    let _ = parsed.save(data_dir);
                }
                return parsed;
            }
        }
        let created = Self::default();
        let _ = created.save(data_dir);
        created
    }

    pub fn save(&self, data_dir: &Path) -> Result<PathBuf> {
        let path = data_dir.join("device-profile.json");
        let json = serde_json::to_string_pretty(self)?;
        atomic_write_bytes(&path, json.as_bytes())?;
        Ok(path)
    }

    pub fn is_plugin_enabled(&self, plugin_id: &str) -> bool {
        self.enabled_plugins
            .get(plugin_id)
            .copied()
            .unwrap_or(false)
    }

    pub fn set_plugin_enabled(&mut self, plugin_id: &str, enabled: bool) {
        self.enabled_plugins.insert(plugin_id.to_string(), enabled);
    }

    pub fn apply_work_preset(&mut self) {
        self.mode = "work".to_string();
        self.enabled_plugins
            .insert("builtin-activity-tracker".to_string(), false);
        self.enabled_plugins
            .insert("external-chrome-monitor".to_string(), false);
        self.enabled_plugins
            .insert("feishu-assistant".to_string(), true);
    }

    pub fn apply_home_preset(&mut self) {
        self.mode = "home".to_string();
        self.enabled_plugins
            .insert("builtin-activity-tracker".to_string(), true);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn app_config_defaults_and_legacy_json_compatibility() {
        let legacy: AppConfig = serde_json::from_str(r#"{"pet_enabled": true}"#).unwrap();
        assert!(legacy.keep_pet_above_fullscreen);
        assert!(!legacy.auto_click_through_in_fullscreen);
        assert!(legacy.enable_window_perching);
        assert!(legacy.enable_coding_companion_reactions);
        assert!(legacy.enable_shutdown_wave);
        assert!(!legacy.enable_weather_reactions);

        let def = AppConfig::default();
        assert!(def.keep_pet_above_fullscreen);
        assert!(!def.auto_click_through_in_fullscreen);
        assert!(def.enable_window_perching);
        assert!(def.enable_coding_companion_reactions);
        assert!(def.enable_shutdown_wave);
        assert!(!def.enable_weather_reactions);
    }
}
