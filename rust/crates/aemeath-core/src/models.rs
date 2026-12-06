use serde::{Deserialize, Serialize};

/// All 26 states for Aemeath's behavior FSM (exact parity with C# `Models/PetState.cs`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum PetState {
    Idle,
    FlyLeft,
    FlyRight,
    Fall,
    Drag,
    Thrown,
    Landing,
    Wave,
    Laugh,
    Sigh,
    PetHappy,
    Sing,
    PlayGame,
    PaperPlane,
    Glitch,
    Sleep,
    LookAtUser,
    Chat,
    CatLap,
    PetCat,
    PeekEdge,
    LieOnWindow,
    HideTaskbar,
    ClingEdge,
    Speaking,
    ScreenComment,
}

impl PetState {
    pub const ALL: [PetState; 26] = [
        Self::Idle,
        Self::FlyLeft,
        Self::FlyRight,
        Self::Fall,
        Self::Drag,
        Self::Thrown,
        Self::Landing,
        Self::Wave,
        Self::Laugh,
        Self::Sigh,
        Self::PetHappy,
        Self::Sing,
        Self::PlayGame,
        Self::PaperPlane,
        Self::Glitch,
        Self::Sleep,
        Self::LookAtUser,
        Self::Chat,
        Self::CatLap,
        Self::PetCat,
        Self::PeekEdge,
        Self::LieOnWindow,
        Self::HideTaskbar,
        Self::ClingEdge,
        Self::Speaking,
        Self::ScreenComment,
    ];

    pub fn as_str(&self) -> &'static str {
        match self {
            Self::Idle => "Idle",
            Self::FlyLeft => "FlyLeft",
            Self::FlyRight => "FlyRight",
            Self::Fall => "Fall",
            Self::Drag => "Drag",
            Self::Thrown => "Thrown",
            Self::Landing => "Landing",
            Self::Wave => "Wave",
            Self::Laugh => "Laugh",
            Self::Sigh => "Sigh",
            Self::PetHappy => "PetHappy",
            Self::Sing => "Sing",
            Self::PlayGame => "PlayGame",
            Self::PaperPlane => "PaperPlane",
            Self::Glitch => "Glitch",
            Self::Sleep => "Sleep",
            Self::LookAtUser => "LookAtUser",
            Self::Chat => "Chat",
            Self::CatLap => "CatLap",
            Self::PetCat => "PetCat",
            Self::PeekEdge => "PeekEdge",
            Self::LieOnWindow => "LieOnWindow",
            Self::HideTaskbar => "HideTaskbar",
            Self::ClingEdge => "ClingEdge",
            Self::Speaking => "Speaking",
            Self::ScreenComment => "ScreenComment",
        }
    }

    pub fn parse(name: &str) -> Option<Self> {
        let lower = name.trim().to_lowercase();
        Self::ALL
            .into_iter()
            .find(|s| s.as_str().to_lowercase() == lower)
    }

    pub fn animation_info(&self) -> AnimationInfo {
        match self {
            Self::FlyRight => AnimationInfo {
                gif_file: "normal_flying.gif",
                looping: true,
                fps: 9.0,
                mirror: false,
            },
            Self::FlyLeft => AnimationInfo {
                gif_file: "normal_flying.gif",
                looping: true,
                fps: 9.0,
                mirror: true,
            },
            Self::Landing | Self::PetHappy | Self::PetCat => AnimationInfo {
                gif_file: "happy_jumping.gif",
                looping: false,
                fps: 9.0,
                mirror: false,
            },
            Self::Wave | Self::PaperPlane => AnimationInfo {
                gif_file: "happy_hand_waving.gif",
                looping: false,
                fps: 9.0,
                mirror: false,
            },
            Self::Laugh | Self::Chat | Self::Speaking | Self::ScreenComment => AnimationInfo {
                gif_file: "laugh.gif",
                looping: true,
                fps: 9.0,
                mirror: false,
            },
            Self::Sigh | Self::Sleep => AnimationInfo {
                gif_file: "sign.gif",
                looping: true,
                fps: 9.0,
                mirror: false,
            },
            Self::Sing => AnimationInfo {
                gif_file: "listening_music.gif",
                looping: true,
                fps: 25.0,
                mirror: false,
            },
            _ => AnimationInfo {
                gif_file: "normal.gif",
                looping: true,
                fps: 9.0,
                mirror: false,
            },
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct AnimationInfo {
    pub gif_file: &'static str,
    pub looping: bool,
    pub fps: f64,
    pub mirror: bool,
}

/// All 12 states for the optional Black Cat companion.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum CatState {
    CatIdle,
    CatWalk,
    CatNap,
    CatGroom,
    CatPounce,
    CatWatch,
    CatRub,
    CatStartled,
    CatPurr,
    CatPerch,
    CatChase,
    CatBat,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct AemeathStats {
    pub mood: f64,
    pub energy: f64,
    pub affection: f64,
    pub days_together: u32,
    pub total_chats: u64,
    pub total_pets: u64,
    pub total_songs: u64,
    pub total_planes: u64,
    pub first_met_utc: String,
    pub last_interaction_utc: String,
}

impl Default for AemeathStats {
    fn default() -> Self {
        let now = chrono::Utc::now().to_rfc3339();
        Self {
            mood: 75.0,
            energy: 75.0,
            affection: 50.0,
            days_together: 1,
            total_chats: 0,
            total_pets: 0,
            total_songs: 0,
            total_planes: 0,
            first_met_utc: now.clone(),
            last_interaction_utc: now,
        }
    }
}

impl AemeathStats {
    pub fn clamp(&mut self) {
        self.mood = self.mood.clamp(0.0, 100.0);
        self.energy = self.energy.clamp(0.0, 100.0);
        self.affection = self.affection.clamp(0.0, 100.0);
    }

    pub fn record_pet(&mut self) {
        self.mood += 6.0;
        self.affection += 2.0;
        self.total_pets += 1;
        self.last_interaction_utc = chrono::Utc::now().to_rfc3339();
        self.clamp();
    }

    pub fn record_feed(&mut self) {
        self.mood += 8.0;
        self.energy += 15.0;
        self.affection += 3.0;
        self.last_interaction_utc = chrono::Utc::now().to_rfc3339();
        self.clamp();
    }

    pub fn record_chat(&mut self) {
        self.mood += 3.0;
        self.affection += 1.5;
        self.total_chats += 1;
        self.last_interaction_utc = chrono::Utc::now().to_rfc3339();
        self.clamp();
    }
}

/// V7 4-Tier Contextual Integrity privacy sensitivity levels.
#[derive(
    Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Serialize, Deserialize, Default,
)]
pub enum MemorySensitivityTier {
    #[default]
    L0General = 0,
    L1PersonalPreference = 1,
    L2SensitivePrivate = 2,
    L3VaultSecret = 3,
}

impl MemorySensitivityTier {
    pub fn code(&self) -> &'static str {
        match self {
            Self::L0General => "L0",
            Self::L1PersonalPreference => "L1",
            Self::L2SensitivePrivate => "L2",
            Self::L3VaultSecret => "L3",
        }
    }

    pub fn parse(s: &str) -> Self {
        match s.trim().to_uppercase().as_str() {
            "L1" | "L1_PERSONALPREFERENCE" | "PREFERENCE" => Self::L1PersonalPreference,
            "L2" | "L2_SENSITIVEPRIVATE" | "PRIVATE" => Self::L2SensitivePrivate,
            "L3" | "L3_VAULTSECRET" | "VAULT" | "SECRET" => Self::L3VaultSecret,
            _ => Self::L0General,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum MemoryEgressDestination {
    LocalUi,
    LocalOllama,
    CloudLlm,
    Antigravity,
    WorkFeishu,
    ExternalMcp,
    CrossDeviceSyncPlain,
    CrossDeviceSyncEncrypted,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum EgressDecisionKind {
    AllowDirect,
    AllowScoped,
    Pseudonymize,
    Block,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Reminder {
    pub id: String,
    pub title: String,
    #[serde(default)]
    pub notes: String,
    #[serde(alias = "dueAtUtc")]
    pub due_at_utc: String,
    #[serde(default)]
    pub recurrence: String,
    #[serde(default = "default_pending")]
    pub status: String,
    #[serde(default, alias = "snoozedUntilUtc")]
    pub snoozed_until_utc: Option<String>,
    #[serde(default)]
    pub source: String,
    #[serde(default, alias = "createdAtUtc")]
    pub created_at_utc: String,
    #[serde(default, alias = "updatedAtUtc")]
    pub updated_at_utc: String,
}

fn default_pending() -> String {
    "pending".to_string()
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct CanonicalMemoryItem {
    pub id: String,
    pub category: String,
    pub memory_key: String,
    pub content: String,
    pub confidence: f64,
    pub provenance: String,
    pub revision: i32,
    pub status: String,
    pub prevent_relearn: bool,
    pub expires_at_utc: Option<String>,
    pub created_at_utc: String,
    pub updated_at_utc: String,
    pub valid_from_utc: String,
    pub valid_until_utc: Option<String>,
    pub superseded_by_id: String,
    pub memory_type: String,
    pub importance: f64,
    pub access_count: i32,
    pub last_accessed_utc: Option<String>,
    pub entities_json: String,
    pub sensitivity_tier: String,
    pub scope_tags: String,
    pub scene_key: String,
    pub is_encrypted: bool,
    pub ciphertext_blob: Option<Vec<u8>>,
    pub nonce_b64: String,
    pub tag_b64: String,
    pub search_summary: String,
    pub evidence_quote: String,
    pub content_hash: String,
    pub ttl_days: Option<i32>,
    // Schema v8 additive fields
    pub aad_version: i32,
    pub stability_days: f64,
    pub cited_used_count: i32,
    pub is_pinned: bool,
    pub polarity: i32,
    pub speaker_source: String,
    pub invalidated_at_utc: Option<String>,
    // Schema v9 additive fields
    pub last_cited_utc: String,
}

impl Default for CanonicalMemoryItem {
    fn default() -> Self {
        let now = chrono::Utc::now().to_rfc3339();
        Self {
            id: uuid::Uuid::new_v4().to_string(),
            category: "fact".to_string(),
            memory_key: String::new(),
            content: String::new(),
            confidence: 0.85,
            provenance: "user".to_string(),
            revision: 1,
            status: "active".to_string(),
            prevent_relearn: false,
            expires_at_utc: None,
            created_at_utc: now.clone(),
            updated_at_utc: now.clone(),
            valid_from_utc: now,
            valid_until_utc: None,
            superseded_by_id: String::new(),
            memory_type: "semantic".to_string(),
            importance: 0.65,
            access_count: 0,
            last_accessed_utc: None,
            entities_json: "[]".to_string(),
            sensitivity_tier: "L0".to_string(),
            scope_tags: r#"["general"]"#.to_string(),
            scene_key: String::new(),
            is_encrypted: false,
            ciphertext_blob: None,
            nonce_b64: String::new(),
            tag_b64: String::new(),
            search_summary: String::new(),
            evidence_quote: String::new(),
            content_hash: String::new(),
            ttl_days: None,
            aad_version: 0,
            stability_days: 14.0,
            cited_used_count: 0,
            is_pinned: false,
            polarity: 1,
            speaker_source: "user".to_string(),
            invalidated_at_utc: None,
            last_cited_utc: String::new(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct MemoryVectorRecord {
    pub memory_id: String,
    pub model: String,
    pub dimensions: i32,
    pub vector_blob: Vec<u8>,
    pub quantization: String,
    pub scale: f32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct PendingMemoryProposal {
    pub id: String,
    pub proposed_content: String,
    pub category: String,
    pub memory_type: String,
    pub memory_key: String,
    pub sensitivity_tier: String,
    pub scope_tags: String,
    pub scene_key: String,
    pub confidence: f64,
    pub evidence_quote: String,
    pub is_encrypted: bool,
    pub ciphertext_blob: Option<Vec<u8>>,
    pub nonce_b64: String,
    pub tag_b64: String,
    pub status: String,
    pub created_at_utc: String,
    pub resolved_at_utc: Option<String>,
    // Schema v8 additive fields
    pub proposal_kind: String,
    pub conflicting_memory_id: String,
    pub aad_version: i32,
}

impl Default for PendingMemoryProposal {
    fn default() -> Self {
        Self {
            id: uuid::Uuid::new_v4().to_string(),
            proposed_content: String::new(),
            category: "preference".to_string(),
            memory_type: "belief".to_string(),
            memory_key: String::new(),
            sensitivity_tier: "L2".to_string(),
            scope_tags: r#"["general"]"#.to_string(),
            scene_key: "personal_private".to_string(),
            confidence: 0.72,
            evidence_quote: String::new(),
            is_encrypted: false,
            ciphertext_blob: None,
            nonce_b64: String::new(),
            tag_b64: String::new(),
            status: "pending".to_string(),
            created_at_utc: chrono::Utc::now().to_rfc3339(),
            resolved_at_utc: None,
            proposal_kind: "sensitive_l2".to_string(),
            conflicting_memory_id: String::new(),
            aad_version: 0,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct KnowledgeVaultEntry {
    pub id: String,
    pub title: String,
    pub category: String,
    pub ciphertext_blob: Vec<u8>,
    pub nonce_b64: String,
    pub tag_b64: String,
    pub created_at_utc: String,
    pub updated_at_utc: String,
    #[serde(default)]
    pub aad_version: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct VectorIndexQueueItem {
    pub id: String,
    pub target_kind: String,
    pub target_id: String,
    pub attempts: i32,
    pub next_retry_utc: String,
    pub created_at_utc: String,
    #[serde(default)]
    pub target_revision: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SyncPeerCursor {
    pub device_id: String,
    pub last_seq: i64,
    pub updated_at_utc: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PendingSidecarDelete {
    pub memory_id: String,
    pub content_hash: String,
    pub queued_at_utc: String,
    pub attempts: i32,
    pub last_error: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct MemoryForesight {
    pub id: String,
    pub memory_id: Option<String>,
    pub trigger_cue: String,
    pub expires_at_utc: Option<String>,
    pub status: String,
    pub created_at_utc: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct MemorySceneRecord {
    pub scene_key: String,
    pub title: String,
    pub scope_tag: String,
    pub max_sensitivity_tier: String,
    pub summary_markdown: String,
    pub source_memory_ids_json: String,
    pub updated_at_utc: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct MemoryLink {
    pub id: String,
    pub source_memory_id: String,
    pub target_memory_id: String,
    pub relation_type: String,
    pub weight: f64,
    pub created_at_utc: String,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum RiskClass {
    R0ReadLocal,
    R1WriteLocalReversible,
    R2ReadExternal,
    R3MutateExternal,
    R4SystemAdmin,
}

impl RiskClass {
    pub fn as_str(&self) -> &'static str {
        match self {
            Self::R0ReadLocal => "R0_ReadLocal",
            Self::R1WriteLocalReversible => "R1_WriteLocalReversible",
            Self::R2ReadExternal => "R2_ReadExternal",
            Self::R3MutateExternal => "R3_MutateExternal",
            Self::R4SystemAdmin => "R4_SystemAdmin",
        }
    }

    pub fn parse(s: &str) -> Self {
        match s {
            "R0_ReadLocal" => Self::R0ReadLocal,
            "R1_WriteLocalReversible" => Self::R1WriteLocalReversible,
            "R2_ReadExternal" => Self::R2ReadExternal,
            "R3_MutateExternal" => Self::R3MutateExternal,
            _ => Self::R4SystemAdmin,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AssistantTask {
    pub id: String,
    pub title: String,
    pub capability_id: String,
    pub risk_class: String,
    pub state: String,
    pub idempotency_key: String,
    pub preview_text: String,
    pub payload_json: String,
    pub result_summary: String,
    pub error_message: String,
    pub created_at_utc: String,
    pub updated_at_utc: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExecutionReceipt {
    pub id: String,
    pub task_id: String,
    pub capability_id: String,
    pub summary: String,
    pub affected_resource: String,
    pub undo_payload_json: String,
    pub can_undo: bool,
    pub undone_at_utc: Option<String>,
    pub executed_at_utc: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ScratchNote {
    pub note_id: String,
    pub slug: String,
    pub title: String,
    pub relative_path: String,
    pub current_version: i32,
    pub updated_at_utc: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ConversationThread {
    pub id: String,
    pub title: String,
    pub is_pinned: bool,
    #[serde(default)]
    pub is_incognito: bool,
    pub created_at_utc: String,
    pub updated_at_utc: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct ConversationMessage {
    pub id: String,
    pub thread_id: String,
    pub role: String,
    pub content: String,
    pub llm_safe_content: String,
    pub is_incognito: bool,
    pub provider_label: String,
    pub latency_ms: i64,
    pub citations_json: String,
    pub created_at_utc: String,
}

impl Default for ConversationMessage {
    fn default() -> Self {
        Self {
            id: uuid::Uuid::new_v4().to_string(),
            thread_id: "default".to_string(),
            role: "user".to_string(),
            content: String::new(),
            llm_safe_content: String::new(),
            is_incognito: false,
            provider_label: "Local".to_string(),
            latency_ms: 0,
            citations_json: "[]".to_string(),
            created_at_utc: chrono::Utc::now().to_rfc3339(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ThreadCompaction {
    pub thread_id: String,
    pub compacted_up_to_message_id: String,
    pub summary_json: String,
    pub summary_markdown: String,
    pub original_token_estimate: i64,
    pub compacted_token_estimate: i64,
    pub compaction_count: i32,
    pub updated_at_utc: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct KnowledgeRoot {
    pub id: String,
    pub folder_path: String,
    pub display_name: String,
    pub added_at_utc: String,
    pub last_indexed_utc: String,
    pub doc_count: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct KnowledgeDocument {
    pub id: String,
    pub root_id: String,
    pub relative_path: String,
    pub full_path: String,
    pub content_hash: String,
    pub line_count: i32,
    pub indexed_at_utc: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct KnowledgeChunk {
    pub id: String,
    pub doc_id: String,
    pub start_line: i32,
    pub end_line: i32,
    pub content: String,
    pub redacted_count: i32,
    #[serde(default)]
    pub section_breadcrumb: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ConnectorSource {
    pub id: String,
    pub kind: String,
    pub source_path: String,
    pub display_name: String,
    pub enabled: bool,
    pub last_synced_utc: String,
    pub item_count: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ConnectorItem {
    pub id: String,
    pub source_id: String,
    pub external_uid: String,
    pub kind: String,
    pub title: String,
    pub sender: String,
    pub location: String,
    pub timestamp_utc: String,
    pub preview_text: String,
    pub redacted_count: i32,
    pub updated_at_utc: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AutomationRule {
    pub id: String,
    pub name: String,
    pub trigger_kind: String,
    pub schedule_expr: String,
    pub target_path: String,
    pub action_kind: String,
    pub action_payload: String,
    pub enabled: bool,
    pub last_run_utc: Option<String>,
    pub created_at_utc: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ActivitySession {
    pub id: String,
    pub started_at_utc: String,
    pub ended_at_utc: String,
    pub process_name: String,
    pub window_title: String,
    pub category: String,
    pub duration_seconds: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AuditLogEntry {
    pub id: i64,
    pub timestamp_utc: String,
    pub category: String,
    pub action: String,
    pub outcome: String,
    pub details: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct LlmUsageRecord {
    pub id: i64,
    pub created_at_utc: String,
    pub provider: String,
    pub model: String,
    pub operation: String,
    pub prompt_tokens: i64,
    pub completion_tokens: i64,
    pub cached_tokens: i64,
    pub latency_ms: i64,
    pub estimated_cost_usd: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct McpToolPin {
    pub server_id: String,
    pub tool_name: String,
    pub schema_sha256: String,
    pub policy_mode: String,
    pub pinned_at_utc: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PluginDescriptor {
    pub id: String,
    pub name: String,
    pub version: String,
    pub description: String,
    pub kind: String, // "builtin" | "external"
    pub work_pc_safe: bool,
    pub enabled: bool,
}
