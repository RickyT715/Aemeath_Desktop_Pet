use crate::runtime_host::{current_process_memory, AppHost};
use crate::theme::{
    accent_card_frame, apply_aemeath_theme, banner_frame, card_frame, danger_button,
    empty_state_frame, icon_text, install_fonts, palette_passes_wcag_aa, pill_button,
    primary_button, subtle_danger_button, ThemeMode, ThemePalette,
};
use aemeath_ai::{is_true_local_ollama_destination, AgentInvokeRequest};
use aemeath_core::{
    resolve_sprites_directory, secret_keys, AppConfig, AssistantTask, AuditLogEntry,
    CanonicalMemoryItem, ConnectorItem, ConnectorSource, ConversationMessage, ConversationThread,
    DataBackupService, ExecutionProfile, ExecutionReceipt, KnowledgeRoot, KnowledgeVaultEntry,
    MemorySensitivityTier, PendingMemoryProposal, PetState, PluginDescriptor, Reminder,
    VaultHealthStatus,
};
use aemeath_engine::{
    current_time_greeting, AnimationEngine, BehaviorEngine, CatBehaviorEngine, GlitchEffect,
    PaperPlane, ParticleSystem, PhysicsEngine,
};
use aemeath_knowledge::{redact_secrets, ContextBudgetSnapshot, KnowledgeSearchHit};
use aemeath_runtime::IntegrationPluginService;
use chrono::{DateTime, Local, Utc};
use egui::{
    Color32, ColorImage, Key, Margin, RichText, Rounding, Stroke, TextureHandle, TextureOptions,
    ViewportBuilder, ViewportId,
};
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum NavTab {
    Today,
    Conversation,
    Knowledge,
    Tasks,
    Memory,
    Privacy,
}

impl NavTab {
    const ALL: [NavTab; 6] = [
        Self::Today,
        Self::Conversation,
        Self::Knowledge,
        Self::Tasks,
        Self::Memory,
        Self::Privacy,
    ];

    fn title(self) -> &'static str {
        match self {
            Self::Today => "Today",
            Self::Conversation => "Conversation",
            Self::Knowledge => "Knowledge & Feeds",
            Self::Tasks => "Tasks & Approvals",
            Self::Memory => "Memory Center",
            Self::Privacy => "Privacy & Status",
        }
    }

    fn subtitle(self) -> &'static str {
        match self {
            Self::Today => "Daily Brief, Reminders & Schedule Planner",
            Self::Conversation => "Native ReAct Agent, KV-Cache Context & Incognito",
            Self::Knowledge => "Local RAG v4 (FTS5 + SQ8) & Read-Only Connectors",
            Self::Tasks => "R0-R4 Approval Policy Broker & Reversible Receipts",
            Self::Memory => "V8.1.1 Privacy-Aware Memory, L2 Proposals & L3 Vault",
            Self::Privacy => "Execution Profile, DPAPI Vault, E2EE Sync & Audit Log",
        }
    }

    fn nav_label(self) -> &'static str {
        match self {
            Self::Today => "Today",
            Self::Conversation => "Conversation",
            Self::Knowledge => "Knowledge",
            Self::Tasks => "Tasks",
            Self::Memory => "Memory",
            Self::Privacy => "Privacy",
        }
    }

    fn glyph(self) -> (&'static str, &'static str) {
        match self {
            Self::Today => ("\u{E787}", "[1]"),
            Self::Conversation => ("\u{E8BD}", "[2]"),
            Self::Knowledge => ("\u{E82D}", "[3]"),
            Self::Tasks => ("\u{EA18}", "[4]"),
            Self::Memory => ("\u{E945}", "[5]"),
            Self::Privacy => ("\u{E72E}", "[6]"),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum NoticeSeverity {
    Info,
    Success,
    Warning,
    Error,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum AuditFilter {
    All,
    Privacy,
    Memory,
    Approval,
    Sync,
}

impl AuditFilter {
    fn label(self) -> &'static str {
        match self {
            Self::All => "All",
            Self::Privacy => "Privacy",
            Self::Memory => "Memory",
            Self::Approval => "Approval",
            Self::Sync => "Sync",
        }
    }

    fn matches(self, entry: &AuditLogEntry) -> bool {
        let cat = entry.category.to_lowercase();
        match self {
            Self::All => true,
            Self::Privacy => {
                cat.contains("privacy") || cat.contains("vault") || cat.contains("egress")
            }
            Self::Memory => cat.contains("memory"),
            Self::Approval => {
                cat.contains("approval") || cat.contains("capability") || cat.contains("broker")
            }
            Self::Sync => cat.contains("sync"),
        }
    }
}

#[derive(Debug, Clone)]
struct AttachedContextChip {
    id: String,
    kind: String,
    label: String,
    redacted_content: String,
    expires_at: Instant,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum ContextAttachMode {
    None,
    Snippet,
    File,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum PendingFarewellAction {
    HidePetOnly,
    EnterWorkMode,
    CloseApp,
}

/// Cached UI projection refreshed ONLY on user mutation or 1-second timer tick,
/// eliminating all per-frame 30 FPS SQLite, RAG, vault, and decryption queries.
pub(crate) struct CachedTabData {
    pub last_refresh: Instant,
    pub dirty: bool,
    pub refresh_count: u64,

    // Global shell & status bar
    pub working_set_mb: f64,
    pub pending_approval_count: usize,
    pub active_thread_is_incognito: bool,
    pub active_thread_title: String,
    pub vault_has_sync_passphrase: bool,
    pub vault_health: VaultHealthStatus,

    // Today tab
    pub reminders: Vec<Reminder>,
    pub overdue_count: usize,
    pub due_today_count: usize,
    pub calendar_event_count: usize,

    // Conversation tab
    pub threads: Vec<ConversationThread>,
    pub messages: Vec<ConversationMessage>,
    pub context_budget: Option<ContextBudgetSnapshot>,
    pub cached_thread_id: String,
    pub was_chat_busy: bool,

    // Knowledge tab
    pub kb_roots: Vec<KnowledgeRoot>,
    pub kb_search_hits: Vec<KnowledgeSearchHit>,
    pub kb_last_query: String,
    pub kb_query_dirty: bool,
    pub kb_query_changed_at: Option<Instant>,
    pub kb_search_count: u64,
    pub connector_sources: Vec<ConnectorSource>,
    pub connector_calendar_items: Vec<ConnectorItem>,
    pub connector_mail_items: Vec<ConnectorItem>,

    // Tasks tab
    pub pending_tasks: Vec<AssistantTask>,
    pub receipts: Vec<ExecutionReceipt>,

    // Memory tab
    pub active_memory_count: usize,
    pub vector_count: usize,
    pub pending_l2_proposals: Vec<PendingMemoryProposal>,
    pub vault_entries: Vec<KnowledgeVaultEntry>,
    pub memory_items: Vec<CanonicalMemoryItem>,
    pub decrypted_memory_previews: HashMap<String, String>,
    pub mem_last_query: String,
    pub mem_query_dirty: bool,
    pub mem_query_changed_at: Option<Instant>,

    // Privacy tab
    pub plugins: Vec<PluginDescriptor>,
    pub audit_logs: Vec<AuditLogEntry>,
}

impl CachedTabData {
    fn new() -> Self {
        Self {
            last_refresh: Instant::now() - Duration::from_secs(10),
            dirty: true,
            refresh_count: 0,
            working_set_mb: 0.0,
            pending_approval_count: 0,
            active_thread_is_incognito: false,
            active_thread_title: "Conversation".to_string(),
            vault_has_sync_passphrase: false,
            vault_health: VaultHealthStatus {
                is_healthy: true,
                stored_key_count: 0,
                vault_path: String::new(),
                last_error: None,
            },
            reminders: Vec::new(),
            overdue_count: 0,
            due_today_count: 0,
            calendar_event_count: 0,
            threads: Vec::new(),
            messages: Vec::new(),
            context_budget: None,
            cached_thread_id: String::new(),
            was_chat_busy: false,
            kb_roots: Vec::new(),
            kb_search_hits: Vec::new(),
            kb_last_query: String::new(),
            kb_query_dirty: false,
            kb_query_changed_at: None,
            kb_search_count: 0,
            connector_sources: Vec::new(),
            connector_calendar_items: Vec::new(),
            connector_mail_items: Vec::new(),
            pending_tasks: Vec::new(),
            receipts: Vec::new(),
            active_memory_count: 0,
            vector_count: 0,
            pending_l2_proposals: Vec::new(),
            vault_entries: Vec::new(),
            memory_items: Vec::new(),
            decrypted_memory_previews: HashMap::new(),
            mem_last_query: String::new(),
            mem_query_dirty: false,
            mem_query_changed_at: None,
            plugins: Vec::new(),
            audit_logs: Vec::new(),
        }
    }

    pub fn mark_dirty(&mut self) {
        self.dirty = true;
    }

    pub fn has_pending_debounce(&self) -> bool {
        self.kb_query_dirty || self.mem_query_dirty
    }
}

pub struct AemeathGuiApp {
    host: Arc<AppHost>,
    rt: Arc<tokio::runtime::Runtime>,
    active_tab: NavTab,
    theme_mode: ThemeMode,
    cache: CachedTabData,

    // Pet engine state
    anim: AnimationEngine,
    behavior: BehaviorEngine,
    physics: PhysicsEngine,
    particles: ParticleSystem,
    plane: PaperPlane,
    glitch: GlitchEffect,
    cat: CatBehaviorEngine,
    pet_texture: Option<TextureHandle>,
    speech_bubble: String,
    last_frame_time: Instant,
    last_synced_host_state: PetState,
    pending_farewell: Option<(PendingFarewellAction, Instant)>,
    allow_immediate_close: bool,

    // Dismissible notice banner
    notice_text: String,
    notice_severity: NoticeSeverity,

    // Today tab inputs
    reminder_input: String,
    ics_path_input: String,
    planner_output: String,

    // Conversation tab
    active_thread_id: String,
    chat_input: String,
    chat_busy: Arc<Mutex<bool>>,
    delete_thread_armed_until: Option<Instant>,
    attached_contexts: Vec<AttachedContextChip>,
    context_attach_mode: ContextAttachMode,
    context_attach_input: String,

    // Knowledge tab
    kb_folder_input: String,
    kb_search_input: String,
    kb_status: String,
    connector_path_input: String,

    // Tasks tab
    note_title_input: String,
    note_body_input: String,
    task_payload_editors: HashMap<String, String>,

    // Memory tab
    mem_add_input: String,
    mem_tier_idx: usize, // 0=Auto, 1=L0, 2=L1, 3=L2
    mem_search_input: String,
    vault_title_input: String,
    vault_secret_input: String,
    vault_secret_reveal: bool,
    vault_unlocked: bool,
    mem_status: String,

    // Privacy & Settings
    secret_key_idx: usize,
    secret_value_input: String,
    sync_folder_input: String,
    sync_passphrase_input: String,
    sync_passphrase_reveal: bool,
    audit_filter: AuditFilter,

    // Modals & Quick Command Palette
    show_settings: bool,
    show_stats: bool,
    show_quick_palette: bool,
    quick_palette_just_opened: bool,
    quick_palette_input: String,
    quick_palette_result: String,

    // Self-test automation
    self_test_mode: bool,
    self_test_frames: usize,
    self_test_reported: bool,
    boot_instant: Instant,
}

impl AemeathGuiApp {
    pub fn new(
        cc: &eframe::CreationContext<'_>,
        host: Arc<AppHost>,
        rt: Arc<tokio::runtime::Runtime>,
        self_test_mode: bool,
        boot_instant: Instant,
    ) -> Self {
        Self::from_ctx(&cc.egui_ctx, host, rt, self_test_mode, boot_instant)
    }

    pub(crate) fn from_ctx(
        ctx: &egui::Context,
        host: Arc<AppHost>,
        rt: Arc<tokio::runtime::Runtime>,
        self_test_mode: bool,
        boot_instant: Instant,
    ) -> Self {
        install_fonts(ctx);
        let (theme_setting, sync_folder_input) = {
            let cfg = host.config.lock().unwrap();
            (cfg.theme.clone(), cfg.sync.sync_folder.clone())
        };
        let theme_mode = ThemeMode::resolve(&theme_setting, ctx.system_theme());
        apply_aemeath_theme(ctx, theme_mode);

        let sprites = resolve_sprites_directory();
        let mut app = Self {
            host,
            rt,
            active_tab: NavTab::Today,
            theme_mode,
            cache: CachedTabData::new(),
            anim: AnimationEngine::new(sprites),
            behavior: BehaviorEngine::default(),
            physics: PhysicsEngine::default(),
            particles: ParticleSystem::default(),
            plane: PaperPlane::default(),
            glitch: GlitchEffect::default(),
            cat: CatBehaviorEngine::default(),
            pet_texture: None,
            speech_bubble: current_time_greeting().to_string(),
            last_frame_time: Instant::now(),
            last_synced_host_state: PetState::Idle,
            pending_farewell: None,
            allow_immediate_close: false,
            notice_text: String::new(),
            notice_severity: NoticeSeverity::Info,
            reminder_input: String::new(),
            ics_path_input: String::new(),
            planner_output: String::new(),
            active_thread_id: "default".to_string(),
            chat_input: String::new(),
            chat_busy: Arc::new(Mutex::new(false)),
            delete_thread_armed_until: None,
            attached_contexts: Vec::new(),
            context_attach_mode: ContextAttachMode::None,
            context_attach_input: String::new(),
            kb_folder_input: String::new(),
            kb_search_input: String::new(),
            kb_status: String::new(),
            connector_path_input: String::new(),
            note_title_input: String::new(),
            note_body_input: String::new(),
            task_payload_editors: HashMap::new(),
            mem_add_input: String::new(),
            mem_tier_idx: 0,
            mem_search_input: String::new(),
            vault_title_input: String::new(),
            vault_secret_input: String::new(),
            vault_secret_reveal: false,
            vault_unlocked: false,
            mem_status: String::new(),
            secret_key_idx: 0,
            secret_value_input: String::new(),
            sync_folder_input,
            sync_passphrase_input: String::new(),
            sync_passphrase_reveal: false,
            audit_filter: AuditFilter::All,
            show_settings: false,
            show_stats: false,
            show_quick_palette: false,
            quick_palette_just_opened: false,
            quick_palette_input: String::new(),
            quick_palette_result: String::new(),
            self_test_mode,
            self_test_frames: 0,
            self_test_reported: false,
            boot_instant,
        };
        app.refresh_cache_snapshot();
        app
    }

    fn set_notice(&mut self, severity: NoticeSeverity, text: impl Into<String>) {
        self.notice_severity = severity;
        self.notice_text = text.into();
    }

    pub(crate) fn switch_tab(&mut self, tab: NavTab) {
        if self.active_tab != tab {
            if self.active_tab == NavTab::Memory {
                // Security guardrail: auto-lock L3 vault preview whenever leaving Memory tab
                self.vault_unlocked = false;
                self.vault_secret_reveal = false;
            }
            self.active_tab = tab;
            self.cache.mark_dirty();
        }
    }

    pub(crate) fn set_theme_mode(&mut self, ctx: &egui::Context, mode: ThemeMode, persist: bool) {
        self.theme_mode = mode;
        apply_aemeath_theme(ctx, mode);
        if persist {
            self.host.config.lock().unwrap().theme = mode.as_str().to_string();
            self.host.save_config();
        }
    }

    fn prune_expired_contexts(&mut self) {
        let now = Instant::now();
        self.attached_contexts.retain(|c| c.expires_at > now);
    }

    fn stop_all_captures(&mut self) {
        {
            let mut cfg = self.host.config.lock().unwrap();
            cfg.vision.enabled = false;
        }
        self.host.save_config();
        self.attached_contexts.clear();
        self.context_attach_mode = ContextAttachMode::None;
        self.context_attach_input.clear();
        self.set_notice(
            NoticeSeverity::Warning,
            "Stopped screen capture and cleared all attached desktop context.",
        );
        self.cache.mark_dirty();
    }

    pub(crate) fn maybe_refresh_cache(&mut self) {
        self.prune_expired_contexts();

        let busy_now = *self.chat_busy.lock().unwrap();
        if self.cache.was_chat_busy && !busy_now {
            self.cache.mark_dirty();
        }
        self.cache.was_chat_busy = busy_now;

        if self.cache.cached_thread_id != self.active_thread_id {
            self.cache.mark_dirty();
        }

        // Debounced KB search (runs once 250ms after typing pauses, never every frame)
        if self.cache.kb_query_dirty {
            let ready = self
                .cache
                .kb_query_changed_at
                .is_none_or(|t| t.elapsed() >= Duration::from_millis(250));
            if ready {
                self.run_kb_search_now();
            }
        }

        // Debounced Memory search (runs once 250ms after typing pauses, never every frame)
        if self.cache.mem_query_dirty {
            let ready = self
                .cache
                .mem_query_changed_at
                .is_none_or(|t| t.elapsed() >= Duration::from_millis(250));
            if ready {
                self.run_memory_search_now();
            }
        }

        if self.cache.dirty || self.cache.last_refresh.elapsed() >= Duration::from_secs(1) {
            self.refresh_cache_snapshot();
        }
    }

    pub(crate) fn run_kb_search_now(&mut self) {
        let q = self.kb_search_input.trim().to_string();
        self.cache.kb_query_dirty = false;
        self.cache.kb_query_changed_at = None;
        self.cache.kb_last_query = q.clone();
        if q.is_empty() {
            self.cache.kb_search_hits.clear();
        } else {
            self.cache.kb_search_hits = self.host.rag.search_sync(&q, 6).unwrap_or_default();
            self.cache.kb_search_count += 1;
        }
    }

    pub(crate) fn run_memory_search_now(&mut self) {
        let q = self.mem_search_input.trim().to_string();
        self.cache.mem_query_dirty = false;
        self.cache.mem_query_changed_at = None;
        self.cache.mem_last_query = q.clone();
        self.cache.memory_items = if q.is_empty() {
            self.host.db.list_memories(true).unwrap_or_default()
        } else {
            self.host
                .memory
                .recall_sync(&q, 15)
                .map(|r| r.items)
                .unwrap_or_default()
        };
        self.cache.decrypted_memory_previews.clear();
        for m in self.cache.memory_items.iter().take(20) {
            let text = self.host.crypto.resolve_plaintext_content(m);
            self.cache
                .decrypted_memory_previews
                .insert(m.id.clone(), text);
        }
    }

    pub(crate) fn refresh_cache_snapshot(&mut self) {
        self.cache.last_refresh = Instant::now();
        self.cache.dirty = false;
        self.cache.refresh_count += 1;

        // Global shell metrics
        self.cache.working_set_mb = current_process_memory().working_set_mb;
        let pending_tasks = self
            .host
            .db
            .list_tasks(Some("pending_approval"))
            .unwrap_or_default();
        self.cache.pending_approval_count = pending_tasks.len();

        let thread_opt = self
            .host
            .db
            .get_thread(&self.active_thread_id)
            .ok()
            .flatten();
        self.cache.active_thread_is_incognito = thread_opt.as_ref().is_some_and(|t| t.is_incognito);
        self.cache.active_thread_title = thread_opt
            .map(|t| t.title)
            .unwrap_or_else(|| "Conversation".to_string());
        self.cache.cached_thread_id = self.active_thread_id.clone();

        self.cache.vault_health = self.host.secrets.get_health();
        self.cache.vault_has_sync_passphrase = self
            .host
            .secrets
            .get_secret(secret_keys::SYNC_PASSPHRASE)
            .is_some_and(|s| !s.trim().is_empty());

        match self.active_tab {
            NavTab::Today => {
                let reminders = self.host.db.list_reminders(false).unwrap_or_default();
                let now_utc = Utc::now();
                let today_local = Local::now().date_naive();
                let mut overdue = 0usize;
                let mut due_today = 0usize;
                for rem in &reminders {
                    if let Ok(dt) = DateTime::parse_from_rfc3339(&rem.due_at_utc) {
                        let dt_utc = dt.with_timezone(&Utc);
                        if dt_utc < now_utc {
                            overdue += 1;
                        } else if dt.with_timezone(&Local).date_naive() == today_local {
                            due_today += 1;
                        }
                    }
                }
                self.cache.reminders = reminders;
                self.cache.overdue_count = overdue;
                self.cache.due_today_count = due_today;
                self.cache.calendar_event_count = self
                    .host
                    .db
                    .list_connector_items(Some("calendar_event"), 50)
                    .map(|v| v.len())
                    .unwrap_or(0);
            }
            NavTab::Conversation => {
                self.cache.threads = self.host.db.list_threads().unwrap_or_default();
                self.cache.messages = self
                    .host
                    .db
                    .list_messages(&self.active_thread_id)
                    .unwrap_or_default();
                self.cache.context_budget = self
                    .host
                    .context
                    .build_window(&self.active_thread_id, "prefix", None)
                    .ok()
                    .map(|w| w.budget);
            }
            NavTab::Knowledge => {
                self.cache.kb_roots = self.host.rag.list_roots().unwrap_or_default();
                self.cache.connector_sources =
                    self.host.connectors.list_sources().unwrap_or_default();
                self.cache.connector_calendar_items = self
                    .host
                    .db
                    .list_connector_items(Some("calendar_event"), 15)
                    .unwrap_or_default();
                self.cache.connector_mail_items = self
                    .host
                    .db
                    .list_connector_items(Some("email"), 15)
                    .unwrap_or_default();
            }
            NavTab::Tasks => {
                self.cache.pending_tasks = pending_tasks;
                self.cache.receipts = self.host.db.list_receipts(15).unwrap_or_default();
            }
            NavTab::Memory => {
                self.cache.active_memory_count = self
                    .host
                    .db
                    .list_memories(true)
                    .map(|v| v.len())
                    .unwrap_or(0);
                self.cache.vector_count = self.host.db.count_memory_vectors().unwrap_or(0);
                self.cache.pending_l2_proposals = self
                    .host
                    .db
                    .list_pending_proposals(true)
                    .unwrap_or_default();
                self.cache.vault_entries = self.host.db.list_vault_entries().unwrap_or_default();
                self.run_memory_search_now();
            }
            NavTab::Privacy => {
                let prof = self.host.device_profile.lock().unwrap().clone();
                self.cache.plugins =
                    IntegrationPluginService::list_plugins(&self.host.data_dir, &prof);
                self.cache.audit_logs = self.host.db.list_audit_logs(40).unwrap_or_default();
            }
        }
    }

    fn handle_keyboard_shortcuts(&mut self, ctx: &egui::Context) {
        let mut next_tab = None;
        let mut toggle_quick = false;
        let mut toggle_settings = false;
        let mut toggle_incognito = false;
        let mut toggle_work = false;
        let mut esc_pressed = false;

        ctx.input(|i| {
            let cmd = i.modifiers.command || i.modifiers.ctrl;
            let shift = i.modifiers.shift;
            if cmd && !shift {
                if i.key_pressed(Key::Num1) {
                    next_tab = Some(NavTab::Today);
                } else if i.key_pressed(Key::Num2) {
                    next_tab = Some(NavTab::Conversation);
                } else if i.key_pressed(Key::Num3) {
                    next_tab = Some(NavTab::Knowledge);
                } else if i.key_pressed(Key::Num4) {
                    next_tab = Some(NavTab::Tasks);
                } else if i.key_pressed(Key::Num5) {
                    next_tab = Some(NavTab::Memory);
                } else if i.key_pressed(Key::Num6) {
                    next_tab = Some(NavTab::Privacy);
                } else if i.key_pressed(Key::K) {
                    toggle_quick = true;
                } else if i.key_pressed(Key::Comma) {
                    toggle_settings = true;
                }
            } else if cmd && shift {
                if i.key_pressed(Key::I) {
                    toggle_incognito = true;
                } else if i.key_pressed(Key::W) {
                    toggle_work = true;
                }
            }
            if i.key_pressed(Key::Escape) {
                esc_pressed = true;
            }
        });

        if let Some(tab) = next_tab {
            self.switch_tab(tab);
        }
        if toggle_quick {
            self.show_quick_palette = !self.show_quick_palette;
            if self.show_quick_palette {
                self.quick_palette_just_opened = true;
            }
        }
        if toggle_settings {
            self.show_settings = !self.show_settings;
        }
        if toggle_incognito {
            self.handle_toggle_incognito();
        }
        if toggle_work {
            self.handle_toggle_work_mode();
        }
        if esc_pressed {
            if self.show_quick_palette {
                self.show_quick_palette = false;
            } else if self.show_settings {
                self.show_settings = false;
            } else if self.show_stats {
                self.show_stats = false;
            }
        }
    }

    fn handle_toggle_work_mode(&mut self) {
        let (work_now_before, pet_enabled, enable_shutdown_wave) = {
            let c = self.host.config.lock().unwrap();
            (c.work_mode, c.pet_enabled, c.enable_shutdown_wave)
        };
        if !work_now_before && pet_enabled && enable_shutdown_wave && !self.self_test_mode {
            self.request_pet_farewell(PendingFarewellAction::EnterWorkMode, None);
            return;
        }
        let work_now = toggle_work_mode_atomic(&self.host);
        if work_now {
            self.set_notice(
                NoticeSeverity::Info,
                "Switched to Work PC Mode (Pet, Black Cat & Capture Off; Planner/Feishu Active).",
            );
        } else {
            self.set_notice(
                NoticeSeverity::Success,
                "Switched to Home Companion Mode (Desktop Pet Enabled).",
            );
        }
        self.cache.mark_dirty();
    }

    fn handle_toggle_incognito(&mut self) {
        match toggle_active_thread_incognito(&self.host, &self.active_thread_id) {
            Ok(true) => {
                self.set_notice(
                    NoticeSeverity::Info,
                    "Incognito active for new messages — memory extraction, Sidecar writes, and sync are blocked.",
                );
                self.cache.mark_dirty();
            }
            Ok(false) => {
                self.set_notice(
                    NoticeSeverity::Info,
                    "Incognito turned OFF for new messages (previously stamped incognito messages remain protected).",
                );
                self.cache.mark_dirty();
            }
            Err(e) => self.set_notice(
                NoticeSeverity::Error,
                format!("Incognito toggle failed: {e}"),
            ),
        }
    }

    fn submit_chat_prompt(&mut self, prompt: String) {
        let trimmed = prompt.trim().to_string();
        if trimmed.is_empty() {
            return;
        }
        let host = self.host.clone();
        let tid = self.active_thread_id.clone();
        let busy_flag = self.chat_busy.clone();
        let context_json = if self.attached_contexts.is_empty() {
            serde_json::json!({})
        } else {
            let items: Vec<serde_json::Value> = self
                .attached_contexts
                .iter()
                .map(|c| {
                    serde_json::json!({
                        "kind": c.kind,
                        "label": c.label,
                        "content": c.redacted_content,
                    })
                })
                .collect();
            serde_json::json!({ "attached_context": items })
        };
        *busy_flag.lock().unwrap() = true;
        self.cache.mark_dirty();
        self.rt.spawn(async move {
            let cfg = host.config.lock().unwrap().clone();
            let _ = host
                .agent
                .invoke(
                    &AgentInvokeRequest {
                        message: trimmed,
                        thread_id: tid,
                        context: context_json,
                        screenshot: None,
                    },
                    &cfg,
                )
                .await;
            *busy_flag.lock().unwrap() = false;
        });
    }

    fn submit_reminder_input(&mut self) {
        let raw = self.reminder_input.trim().to_string();
        if raw.is_empty() {
            return;
        }
        match self.host.planner.parse_and_create_reminder(&raw, "ui") {
            Ok(Some(r)) => {
                self.set_notice(
                    NoticeSeverity::Success,
                    format!("Added reminder: {}", r.title),
                );
                self.reminder_input.clear();
            }
            _ => {
                let now = Utc::now();
                let _ = self.host.db.upsert_reminder(&Reminder {
                    id: uuid::Uuid::new_v4().to_string(),
                    title: raw.clone(),
                    notes: String::new(),
                    due_at_utc: (now + chrono::Duration::minutes(30)).to_rfc3339(),
                    recurrence: String::new(),
                    status: "pending".into(),
                    snoozed_until_utc: None,
                    source: "ui".into(),
                    created_at_utc: now.to_rfc3339(),
                    updated_at_utc: now.to_rfc3339(),
                });
                self.set_notice(
                    NoticeSeverity::Success,
                    format!("Added reminder (due in 30m): {raw}"),
                );
                self.reminder_input.clear();
            }
        }
        self.cache.mark_dirty();
    }

    fn spawn_particles_for_state(&mut self, state: PetState) {
        match state {
            PetState::Sing => self.particles.spawn(90.0, 40.0, "♪"),
            PetState::IdolDance => {
                self.particles.spawn(80.0, 36.0, "♪");
                self.particles.spawn(102.0, 32.0, "✦");
            }
            PetState::SipDrink => self.particles.spawn(92.0, 56.0, "♨"),
            PetState::Celebrate => {
                for i in 0..5 {
                    self.particles.spawn(60.0 + (i as f64) * 16.0, 44.0, "★");
                }
            }
            PetState::WeatherReact => {
                self.particles.spawn(75.0, 20.0, "💧");
                self.particles.spawn(105.0, 18.0, "❄");
            }
            PetState::ReactNotification => self.particles.spawn(92.0, 24.0, "!"),
            PetState::ShyBlush => {
                for i in 0..3 {
                    self.particles.spawn(74.0 + (i as f64) * 12.0, 36.0, "♥");
                }
            }
            PetState::WaveGoodbye => {
                self.particles.spawn(80.0, 32.0, "♥");
                self.particles.spawn(100.0, 28.0, "✦");
            }
            PetState::HologramHack => {
                self.particles.spawn(88.0, 42.0, "✦");
                if !self.behavior.context.reduce_motion {
                    self.glitch.trigger(0.3);
                }
            }
            PetState::ReadBook | PetState::TypeOnLaptop => {
                self.particles.spawn(90.0, 46.0, "✦");
            }
            PetState::SleepyNod | PetState::Sleep => self.particles.spawn(98.0, 30.0, "Z"),
            PetState::PomodoroBreak => self.particles.spawn(88.0, 38.0, "♥"),
            _ => {}
        }
    }

    pub(crate) fn apply_pet_state(
        &mut self,
        state: PetState,
        duration_secs: f64,
        override_priority: bool,
    ) -> bool {
        if !self
            .behavior
            .force_state_with_override(state, duration_secs, override_priority)
        {
            return false;
        }
        self.anim.play_state(state, true);
        *self.host.pet_state.lock().unwrap() = state;
        self.last_synced_host_state = state;
        if state == PetState::Sing {
            self.host.stats.lock().unwrap().total_songs += 1;
        } else if state == PetState::PaperPlane {
            self.host.stats.lock().unwrap().total_planes += 1;
            self.plane.launch(90.0, 80.0, true);
        }
        self.spawn_particles_for_state(state);
        true
    }

    pub(crate) fn trigger_celebrate(&mut self, bubble: &str) {
        if !self.host.config.lock().unwrap().pet_enabled {
            return;
        }
        if self.apply_pet_state(PetState::Celebrate, 2.2, false) {
            {
                let mut st = self.host.stats.lock().unwrap();
                st.mood += 5.0;
                st.affection += 2.0;
                st.clamp();
            }
            self.host.save_stats();
            self.speech_bubble = bubble.to_string();
        }
    }

    pub(crate) fn request_pet_farewell(
        &mut self,
        action: PendingFarewellAction,
        ctx: Option<&egui::Context>,
    ) {
        let (pet_enabled, enable_shutdown_wave) = {
            let c = self.host.config.lock().unwrap();
            (c.pet_enabled, c.enable_shutdown_wave)
        };
        if !pet_enabled
            || !enable_shutdown_wave
            || self.self_test_mode
            || self.pending_farewell.is_some()
        {
            self.complete_farewell_action(action, ctx);
            return;
        }
        self.pending_farewell = Some((action, Instant::now()));
        let _ = self.apply_pet_state(PetState::WaveGoodbye, 1.2, true);
        self.speech_bubble = "See you soon~ ✦".to_string();
    }

    fn complete_farewell_action(
        &mut self,
        action: PendingFarewellAction,
        ctx: Option<&egui::Context>,
    ) {
        self.pending_farewell = None;
        self.behavior.transition_to(PetState::Idle, 5.0);
        self.anim.set_state(PetState::Idle);
        *self.host.pet_state.lock().unwrap() = PetState::Idle;
        self.last_synced_host_state = PetState::Idle;

        match action {
            PendingFarewellAction::HidePetOnly => {
                {
                    self.host.config.lock().unwrap().pet_enabled = false;
                }
                self.host.save_config();
                self.cache.mark_dirty();
            }
            PendingFarewellAction::EnterWorkMode => {
                if !self.host.config.lock().unwrap().work_mode {
                    let _ = toggle_work_mode_atomic(&self.host);
                }
                self.set_notice(
                    NoticeSeverity::Info,
                    "Switched to Work PC Mode (Pet, Black Cat & Capture Off; Planner/Feishu Active).",
                );
                self.cache.mark_dirty();
            }
            PendingFarewellAction::CloseApp => {
                self.allow_immediate_close = true;
                if let Some(c) = ctx {
                    c.send_viewport_cmd(egui::ViewportCommand::Close);
                }
            }
        }
    }

    pub(crate) fn step_pet_simulation(&mut self, dt: f64, ctx: Option<&egui::Context>) {
        // Sync config flags & wall clock into BehaviorEngine context
        {
            let cfg = self.host.config.lock().unwrap();
            self.behavior.suppress_singing = cfg.suppress_singing;
            self.behavior.context.reduce_motion = cfg.reduce_motion;
            self.behavior.context.enable_black_cat = cfg.black_cat_enabled;
            self.behavior.context.refresh_from_local_clock();
        }

        // Bidirectional sync: pick up external `*self.host.pet_state` mutations (e.g. MCP play_animation)
        let external_state = *self.host.pet_state.lock().unwrap();
        if external_state != self.last_synced_host_state {
            let dur = if external_state.is_one_shot() {
                2.5
            } else {
                8.0
            };
            let _ = self.apply_pet_state(external_state, dur, true);
        }

        // Failsafe completion for WaveGoodbye (never hangs hide/close beyond 1.3s)
        if let Some((action, started)) = self.pending_farewell {
            if self.anim.is_finished() || started.elapsed() >= Duration::from_millis(1300) {
                self.complete_farewell_action(action, ctx);
                return;
            }
        }

        let next_opt = {
            let mut stats = self.host.stats.lock().unwrap();
            self.behavior.apply_sleep_energy_regen(dt, &mut stats);
            self.anim.set_mood(stats.mood);
            self.behavior.tick(dt, &stats)
        };
        if let Some(next) = next_opt {
            self.anim.play_state(next, true);
            *self.host.pet_state.lock().unwrap() = next;
            self.last_synced_host_state = next;
            if next == PetState::Sing {
                self.host.stats.lock().unwrap().total_songs += 1;
            } else if next == PetState::PaperPlane {
                self.host.stats.lock().unwrap().total_planes += 1;
                self.plane.launch(90.0, 80.0, true);
            }
            self.spawn_particles_for_state(next);
        }

        let _ = self.physics.step(self.behavior.state, dt);
        self.particles.step(dt);
        let _ = self.plane.step(dt, 180.0);
        self.glitch.step(dt);
        self.cat.step_follow(self.physics.x, self.physics.y);
    }

    fn render_pet_viewport(&mut self, ctx: &egui::Context) {
        let (pet_enabled, keep_above_fullscreen) = {
            let c = self.host.config.lock().unwrap();
            (c.pet_enabled, c.keep_pet_above_fullscreen)
        };
        if !pet_enabled {
            return;
        }

        let dt = self
            .last_frame_time
            .elapsed()
            .as_secs_f64()
            .clamp(0.001, 0.05);
        self.step_pet_simulation(dt, Some(ctx));
        if !self.host.config.lock().unwrap().pet_enabled {
            return;
        }

        let mut completed_one_shot = false;
        if let Some((frame, mirror, completed)) = self.anim.tick_frame_with_status(dt) {
            completed_one_shot = completed;
            let mut rgba = frame.rgba.clone();
            if mirror {
                let w = frame.width as usize;
                let h = frame.height as usize;
                for y in 0..h {
                    for x in 0..(w / 2) {
                        let l = (y * w + x) * 4;
                        let r = (y * w + (w - 1 - x)) * 4;
                        for c in 0..4 {
                            rgba.swap(l + c, r + c);
                        }
                    }
                }
            }
            let image = ColorImage::from_rgba_unmultiplied(
                [frame.width as usize, frame.height as usize],
                &rgba,
            );
            self.pet_texture = Some(ctx.load_texture("aemeath_pet", image, TextureOptions::LINEAR));
        }

        // Smoothly return one-shot animations to Idle (or finish WaveGoodbye hide/close)
        if completed_one_shot {
            if let Some((action, _)) = self.pending_farewell {
                self.complete_farewell_action(action, Some(ctx));
                return;
            }
            if let Some(next) = self.behavior.on_animation_completed() {
                self.anim.set_state(next);
                *self.host.pet_state.lock().unwrap() = next;
                self.last_synced_host_state = next;
            }
        }

        let palette = ThemePalette::for_mode(self.theme_mode);
        let vp_id = ViewportId::from_hash_of("aemeath_pet_overlay");
        let mut builder = ViewportBuilder::default()
            .with_title("Aemeath Pet")
            .with_inner_size([210.0, 230.0])
            .with_decorations(false)
            .with_transparent(true)
            .with_taskbar(false);
        // Never hide pet on fullscreen; keep topmost when keep_pet_above_fullscreen is enabled (default true)
        if keep_above_fullscreen {
            builder = builder.with_always_on_top();
        }

        ctx.show_viewport_immediate(vp_id, builder, |pet_ctx, _class| {
            let frame = egui::Frame::none().fill(Color32::TRANSPARENT);
            egui::CentralPanel::default()
                .frame(frame)
                .show(pet_ctx, |ui| {
                    if !self.speech_bubble.is_empty() {
                        egui::Frame::none()
                            .fill(palette.surface_card)
                            .stroke(Stroke::new(1.0_f32, palette.accent_cyan_text))
                            .rounding(Rounding::same(10.0))
                            .inner_margin(Margin::symmetric(8.0, 6.0))
                            .show(ui, |ui| {
                                ui.label(
                                    RichText::new(&self.speech_bubble)
                                        .size(12.0)
                                        .color(palette.text_primary),
                                );
                            });
                    }

                    if let Some(tex) = &self.pet_texture {
                        let resp = ui.add(
                            egui::Image::new(tex)
                                .fit_to_exact_size(egui::vec2(170.0, 170.0))
                                .sense(egui::Sense::click_and_drag()),
                        );
                        // Parity Gap #4: continuous 2.0s hover triggers PetHappy
                        let hover_triggered = {
                            let mut st = self.host.stats.lock().unwrap();
                            self.behavior.update_hover(resp.hovered(), dt, &mut st)
                        };
                        if hover_triggered {
                            self.anim.play_state(PetState::PetHappy, true);
                            *self.host.pet_state.lock().unwrap() = PetState::PetHappy;
                            self.last_synced_host_state = PetState::PetHappy;
                            self.speech_bubble = "嘿嘿~ 好舒服！".to_string();
                            for i in 0..3 {
                                self.particles.spawn(75.0 + (i as f64) * 12.0, 32.0, "✦");
                            }
                            self.host.save_stats();
                        }
                        if resp.clicked() {
                            if let Some((action, _)) = self.pending_farewell {
                                self.complete_farewell_action(action, Some(ctx));
                            } else {
                                let now_secs = self.boot_instant.elapsed().as_secs_f64();
                                let next_state = {
                                    let mut st = self.host.stats.lock().unwrap();
                                    self.behavior.record_pet_click(now_secs, &mut st)
                                };
                                self.anim.play_state(next_state, true);
                                *self.host.pet_state.lock().unwrap() = next_state;
                                self.last_synced_host_state = next_state;
                                if next_state == PetState::ShyBlush {
                                    self.speech_bubble = "呜…不要一直摸头啦…！".to_string();
                                    self.spawn_particles_for_state(PetState::ShyBlush);
                                } else {
                                    self.speech_bubble = "嘿嘿，我在呢！".to_string();
                                    self.particles.spawn(85.0, 30.0, "♥");
                                }
                                self.host.save_stats();
                            }
                        }
                        if resp.dragged() {
                            pet_ctx.send_viewport_cmd(egui::ViewportCommand::StartDrag);
                            let _ = self.apply_pet_state(PetState::Drag, 1.0, false);
                        }
                        if resp.drag_stopped() {
                            let _ = self.apply_pet_state(PetState::Landing, 1.5, true);
                        }
                        resp.context_menu(|ui| {
                            if ui.button("Wave / 打招呼").clicked() {
                                let _ = self.apply_pet_state(PetState::Wave, 1.5, false);
                                ui.close_menu();
                            }
                            if ui.button("Sing / 听歌").clicked() {
                                let _ = self.apply_pet_state(PetState::Sing, 10.0, false);
                                ui.close_menu();
                            }
                            if ui.button("Idol Dance / 偶像舞蹈").clicked() {
                                let _ = self.apply_pet_state(PetState::IdolDance, 10.0, false);
                                self.speech_bubble = "Fleet Snowfluff 闪亮登场~ ♪".to_string();
                                ui.close_menu();
                            }
                            if ui.button("Sip Tea / 喝茶").clicked() {
                                let _ = self.apply_pet_state(PetState::SipDrink, 8.0, false);
                                self.speech_bubble = "喝一口暖暖的茶休息一下~ ♨".to_string();
                                ui.close_menu();
                            }
                            if ui.button("Read Book / 看书").clicked() {
                                let _ = self.apply_pet_state(PetState::ReadBook, 12.0, false);
                                self.speech_bubble = "翻翻星炬学院笔记… ✦".to_string();
                                ui.close_menu();
                            }
                            if ui.button("Glitch / 故障特效").clicked() {
                                self.glitch.trigger(0.6);
                                ui.close_menu();
                            }
                            if ui.button("Work Mode (Hide Pet / 关闭桌宠)").clicked() {
                                self.request_pet_farewell(
                                    PendingFarewellAction::EnterWorkMode,
                                    Some(ctx),
                                );
                                ui.close_menu();
                            }
                        });
                    } else {
                        ui.label(
                            RichText::new("Aemeath")
                                .size(13.0)
                                .color(palette.accent_cyan_text)
                                .strong(),
                        );
                    }
                });
        });
    }

    pub(crate) fn render_ui(&mut self, ctx: &egui::Context) {
        self.handle_keyboard_shortcuts(ctx);
        self.maybe_refresh_cache();

        let p = ThemePalette::for_mode(self.theme_mode);
        let cfg_snap = self.host.config.lock().unwrap().clone();
        let has_active_capture = cfg_snap.vision.enabled || !self.attached_contexts.is_empty();

        // 1. Compact Top Header Bar
        egui::TopBottomPanel::top("top_bar")
            .frame(
                egui::Frame::none()
                    .fill(p.surface_canvas)
                    .stroke(Stroke::new(1.0_f32, p.border_subtle))
                    .inner_margin(Margin::symmetric(14.0, 8.0)),
            )
            .show(ctx, |ui| {
                ui.horizontal(|ui| {
                    ui.label(icon_text("\u{E734}", "*", 16.0, p.accent_cyan_text));
                    ui.label(
                        RichText::new(self.active_tab.title())
                            .size(18.0)
                            .strong()
                            .color(p.text_primary),
                    );
                    if ui.available_width() > 360.0 {
                        ui.label(RichText::new("·").color(p.text_muted));
                        ui.add(
                            egui::Label::new(
                                RichText::new(self.active_tab.subtitle())
                                    .size(12.0)
                                    .color(p.text_secondary),
                            )
                            .truncate(),
                        )
                        .on_hover_text(self.active_tab.subtitle());
                    }

                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        if ui
                            .button("Settings")
                            .on_hover_text("Open Settings (Ctrl+,)")
                            .clicked()
                        {
                            self.show_settings = !self.show_settings;
                        }
                        if ui
                            .button("Quick")
                            .on_hover_text("Quick Command Palette (Ctrl+K)")
                            .clicked()
                        {
                            self.show_quick_palette = !self.show_quick_palette;
                            if self.show_quick_palette {
                                self.quick_palette_just_opened = true;
                            }
                        }
                        if ui.button("Stats").clicked() {
                            self.show_stats = !self.show_stats;
                        }
                        // Security Guardrail §5.1: Top-level high-contrast active capture kill-switch
                        if has_active_capture
                            && ui
                                .add(danger_button("Stop Capture", &p))
                                .on_hover_text(
                                    "Immediately disable screen awareness and clear attached context",
                                )
                                .clicked()
                        {
                            self.stop_all_captures();
                        }
                    });
                });
            });

        // 2. Persistent Bottom Status Bar (Visible across all 6 tabs)
        egui::TopBottomPanel::bottom("status_bar")
            .exact_height(32.0)
            .frame(
                egui::Frame::none()
                    .fill(p.surface_status)
                    .stroke(Stroke::new(1.0_f32, p.border_subtle))
                    .inner_margin(Margin::symmetric(10.0, 4.0)),
            )
            .show(ctx, |ui| {
                ui.spacing_mut().item_spacing.x = 6.0;
                ui.horizontal(|ui| {
                    // Work Mode atomic toggle pill
                    let (wm_label, wm_bg, wm_fg) = if cfg_snap.work_mode {
                        ("Work Mode", p.pill_amber_bg, p.accent_amber_text)
                    } else {
                        ("Companion", p.pill_cyan_bg, p.accent_cyan_text)
                    };
                    if ui
                        .add(pill_button(wm_label, wm_bg, wm_fg, wm_fg))
                        .on_hover_text(
                            "Click to toggle Work PC Mode preset atomically (Ctrl+Shift+W): disables Pet, Black Cat, Capture, Proactive Chatter & applies work plugins",
                        )
                        .clicked()
                    {
                        self.handle_toggle_work_mode();
                    }

                    // Independent Pet On/Off toggle pill (never auto-hidden on fullscreen!)
                    let (pet_label, pet_bg, pet_fg) = if cfg_snap.pet_enabled {
                        ("Pet On", p.pill_cyan_bg, p.accent_cyan_text)
                    } else {
                        ("Pet Off", p.surface_elevated, p.text_secondary)
                    };
                    if ui
                        .add(pill_button(pet_label, pet_bg, pet_fg, p.border_interactive))
                        .on_hover_text(
                            "Toggle Desktop Pet overlay visibility (idle Work Mode runs at 1 Hz when Pet is Off)",
                        )
                        .clicked()
                    {
                        if cfg_snap.pet_enabled {
                            self.request_pet_farewell(
                                PendingFarewellAction::HidePetOnly,
                                Some(ctx),
                            );
                        } else {
                            {
                                let mut c = self.host.config.lock().unwrap();
                                c.pet_enabled = true;
                            }
                            self.host.save_config();
                            self.cache.mark_dirty();
                        }
                    }

                    // Active thread Incognito toggle pill
                    let incog_on = self.cache.active_thread_is_incognito;
                    let (inc_label, inc_bg, inc_fg, inc_border) = if incog_on {
                        (
                            "Incognito ON",
                            p.pill_incognito_bg,
                            p.accent_incognito_text,
                            p.accent_incognito_text,
                        )
                    } else {
                        (
                            "Incognito Off",
                            p.surface_elevated,
                            p.text_secondary,
                            p.border_subtle,
                        )
                    };
                    if ui
                        .add(pill_button(inc_label, inc_bg, inc_fg, inc_border))
                        .on_hover_text(
                            "Toggle Incognito for new messages in the active thread (Ctrl+Shift+I). Earlier non-incognito messages remain unchanged.",
                        )
                        .clicked()
                    {
                        self.handle_toggle_incognito();
                    }

                    // Execution Profile + Active Provider pill (never downgrades LocalOnly!)
                    let prov_full = format_provider_status_pill(&cfg_snap);
                    let prov_compact = if ui.available_width() < 340.0 {
                        match cfg_snap.execution_profile {
                            ExecutionProfile::LocalOnly => "Local-Only".to_string(),
                            ExecutionProfile::Hybrid => "Hybrid".to_string(),
                            ExecutionProfile::Cloud => "Cloud".to_string(),
                        }
                    } else {
                        prov_full.clone()
                    };
                    let (pr_bg, pr_fg) = match cfg_snap.execution_profile {
                        ExecutionProfile::LocalOnly => (p.pill_cyan_bg, p.accent_cyan_text),
                        ExecutionProfile::Hybrid => (p.pill_amber_bg, p.accent_amber_text),
                        ExecutionProfile::Cloud => (p.pill_pink_bg, p.accent_pink_text),
                    };
                    if ui
                        .add(pill_button(prov_compact, pr_bg, pr_fg, p.border_subtle))
                        .on_hover_text(format!(
                            "{prov_full} — Click to review Execution Profile in Privacy (Local-Only is never bypassed)"
                        ))
                        .clicked()
                    {
                        self.switch_tab(NavTab::Privacy);
                    }

                    // Sync E2EE state pill
                    let has_sync_folder = !self.sync_folder_input.trim().is_empty()
                        || !cfg_snap.sync.sync_folder.trim().is_empty();
                    let has_e2ee = self.cache.vault_has_sync_passphrase
                        || !self.sync_passphrase_input.trim().is_empty();
                    let (sync_label, sync_bg, sync_fg) = if has_sync_folder && has_e2ee {
                        ("Sync: E2EE", p.pill_success_bg, p.accent_success_text)
                    } else if has_sync_folder {
                        ("Sync: L0-Plain", p.pill_amber_bg, p.accent_amber_text)
                    } else if has_e2ee {
                        ("Sync: Ready", p.pill_success_bg, p.accent_success_text)
                    } else {
                        ("Sync: Off", p.surface_elevated, p.text_muted)
                    };
                    if ui
                        .add(pill_button(sync_label, sync_bg, sync_fg, p.border_subtle))
                        .on_hover_text("Open Cross-Device E2EE Sync settings in Privacy tab")
                        .clicked()
                    {
                        self.switch_tab(NavTab::Privacy);
                    }

                    // Right-aligned Theme Switcher & RAM telemetry
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        ui.label(
                            RichText::new(format!("RAM: {:.1} MB", self.cache.working_set_mb))
                                .size(11.5)
                                .color(p.text_muted),
                        );
                        if ui
                            .add(pill_button(
                                self.theme_mode.display_label(),
                                p.surface_elevated,
                                p.text_primary,
                                p.border_interactive,
                            ))
                            .on_hover_text("Switch between Starlight Night (Dark) and Holo Daylight (Light)")
                            .clicked()
                        {
                            let next = self.theme_mode.toggle();
                            self.set_theme_mode(ctx, next, true);
                        }
                    });
                });
            });

        // 3. Responsive Left Navigation Rail (6 Tabs)
        let compact_rail = ctx.screen_rect().width() < 860.0;
        let rail_width = if compact_rail { 142.0 } else { 184.0 };
        egui::SidePanel::left("nav_rail")
            .resizable(false)
            .exact_width(rail_width)
            .frame(
                egui::Frame::none()
                    .fill(p.surface_rail)
                    .stroke(Stroke::new(1.0_f32, p.border_subtle))
                    .inner_margin(Margin::symmetric(10.0, 10.0)),
            )
            .show(ctx, |ui| {
                ui.label(
                    RichText::new("AEMEATH HOLO")
                        .size(11.5)
                        .strong()
                        .color(p.accent_cyan_text),
                );
                ui.add_space(6.0);

                for (idx, tab) in NavTab::ALL.into_iter().enumerate() {
                    let selected = self.active_tab == tab;
                    let (glyph, fallback) = tab.glyph();
                    let row_bg = if selected {
                        p.surface_selected
                    } else {
                        Color32::TRANSPARENT
                    };
                    let row_stroke = if selected {
                        Stroke::new(1.0_f32, p.border_focus)
                    } else {
                        Stroke::NONE
                    };
                    let text_color = if selected {
                        p.text_primary
                    } else {
                        p.text_secondary
                    };

                    let resp = egui::Frame::none()
                        .fill(row_bg)
                        .stroke(row_stroke)
                        .rounding(Rounding::same(8.0))
                        .inner_margin(Margin::symmetric(8.0, 7.0))
                        .show(ui, |ui| {
                            ui.set_min_width(ui.available_width());
                            ui.horizontal(|ui| {
                                ui.label(icon_text(
                                    glyph,
                                    fallback,
                                    14.0,
                                    if selected {
                                        p.accent_cyan_text
                                    } else {
                                        p.text_muted
                                    },
                                ));
                                ui.label(
                                    RichText::new(tab.nav_label())
                                        .size(13.0)
                                        .color(text_color)
                                        .strong(),
                                );
                                ui.with_layout(
                                    egui::Layout::right_to_left(egui::Align::Center),
                                    |ui| {
                                        if tab == NavTab::Tasks
                                            && self.cache.pending_approval_count > 0
                                        {
                                            egui::Frame::none()
                                                .fill(p.pill_amber_bg)
                                                .rounding(Rounding::same(10.0))
                                                .inner_margin(Margin::symmetric(6.0, 1.0))
                                                .show(ui, |ui| {
                                                    ui.label(
                                                        RichText::new(format!(
                                                            "{}",
                                                            self.cache.pending_approval_count
                                                        ))
                                                        .size(11.5)
                                                        .strong()
                                                        .color(p.accent_amber_text),
                                                    );
                                                });
                                        } else if !compact_rail {
                                            ui.label(
                                                RichText::new(format!("^{}", idx + 1))
                                                    .size(11.5)
                                                    .color(p.text_muted),
                                            );
                                        }
                                    },
                                );
                            });
                        })
                        .response
                        .interact(egui::Sense::click())
                        .on_hover_text(format!("{} (Ctrl+{})", tab.title(), idx + 1));

                    if resp.clicked() {
                        self.switch_tab(tab);
                    }
                    ui.add_space(4.0);
                }

                ui.with_layout(egui::Layout::bottom_up(egui::Align::LEFT), |ui| {
                    ui.label(
                        RichText::new("Ctrl+K Quick · Ctrl+, Settings")
                            .size(11.5)
                            .color(p.text_muted),
                    );
                });
            });

        // 4. Main Content Area (with severity-typed dismissible banner)
        egui::CentralPanel::default()
            .frame(
                egui::Frame::none()
                    .fill(p.surface_canvas)
                    .inner_margin(Margin::symmetric(16.0, 12.0)),
            )
            .show(ctx, |ui| {
                if !self.notice_text.is_empty() {
                    let (bg, fg) = match self.notice_severity {
                        NoticeSeverity::Info => (p.pill_cyan_bg, p.accent_cyan_text),
                        NoticeSeverity::Success => (p.pill_success_bg, p.accent_success_text),
                        NoticeSeverity::Warning => (p.pill_amber_bg, p.accent_amber_text),
                        NoticeSeverity::Error => (p.pill_danger_bg, p.accent_danger_text),
                    };
                    let mut dismiss = false;
                    banner_frame(bg, fg).show(ui, |ui| {
                        ui.horizontal(|ui| {
                            ui.label(RichText::new(&self.notice_text).size(12.5).color(fg));
                            ui.with_layout(
                                egui::Layout::right_to_left(egui::Align::Center),
                                |ui| {
                                    if ui
                                        .add(
                                            egui::Button::new(
                                                RichText::new("×").size(13.0).color(fg),
                                            )
                                            .frame(false),
                                        )
                                        .on_hover_text("Dismiss notice")
                                        .clicked()
                                    {
                                        dismiss = true;
                                    }
                                },
                            );
                        });
                    });
                    if dismiss {
                        self.notice_text.clear();
                    }
                    ui.add_space(8.0);
                }

                match self.active_tab {
                    NavTab::Conversation => self.ui_conversation_tab(ui, &p),
                    _ => {
                        egui::ScrollArea::vertical()
                            .auto_shrink([false, false])
                            .show(ui, |ui| match self.active_tab {
                                NavTab::Today => self.ui_today_tab(ui, &p),
                                NavTab::Knowledge => self.ui_knowledge_tab(ui, &p),
                                NavTab::Tasks => self.ui_tasks_tab(ui, &p),
                                NavTab::Memory => self.ui_memory_tab(ui, &p),
                                NavTab::Privacy => self.ui_privacy_tab(ui, &p),
                                NavTab::Conversation => {}
                            });
                    }
                }
            });

        // 5. Modals (Quick Command Palette, Stats, Settings)
        if self.show_quick_palette {
            self.ui_quick_palette_modal(ctx, &p, &cfg_snap);
        }
        if self.show_stats {
            self.ui_stats_modal(ctx, &p);
        }
        if self.show_settings {
            self.ui_settings_modal(ctx, &p);
        }
    }
}

impl eframe::App for AemeathGuiApp {
    fn update(&mut self, ctx: &egui::Context, _frame: &mut eframe::Frame) {
        if ctx.input(|i| i.viewport().close_requested())
            && !self.allow_immediate_close
            && !self.self_test_mode
        {
            let (pet_enabled, enable_shutdown_wave) = {
                let c = self.host.config.lock().unwrap();
                (c.pet_enabled, c.enable_shutdown_wave)
            };
            if pet_enabled && enable_shutdown_wave {
                ctx.send_viewport_cmd(egui::ViewportCommand::CancelClose);
                self.request_pet_farewell(PendingFarewellAction::CloseApp, Some(ctx));
            }
        }

        self.render_pet_viewport(ctx);
        self.last_frame_time = Instant::now();

        // Automated live GUI self-test exercises BOTH Dark and Light themes across all 6 tabs
        if self.self_test_mode {
            let phase = self.self_test_frames;
            let desired_mode = if phase < NavTab::ALL.len() {
                ThemeMode::Dark
            } else {
                ThemeMode::Light
            };
            if self.theme_mode != desired_mode {
                self.set_theme_mode(ctx, desired_mode, false);
            }
            let target_tab = NavTab::ALL[phase % NavTab::ALL.len()];
            self.switch_tab(target_tab);
            self.self_test_frames += 1;
        }

        self.render_ui(ctx);

        if self.self_test_mode && self.self_test_frames >= 12 && !self.self_test_reported {
            self.self_test_reported = true;
            let mem = current_process_memory();
            let wcag_ok = palette_passes_wcag_aa(ThemePalette::dark())
                && palette_passes_wcag_aa(ThemePalette::light());
            let report = serde_json::json!({
                "gui_self_test": if wcag_ok { "PASS" } else { "FAIL" },
                "tabs_rendered": 6,
                "themes_tested": ["dark", "light"],
                "wcag_aa_verified": wcag_ok,
                "frames_rendered": self.self_test_frames,
                "cache_refreshes": self.cache.refresh_count,
                "startup_to_first_12_frames_ms": (self.boot_instant.elapsed().as_secs_f64() * 1000.0 * 100.0).round() / 100.0,
                "working_set_mb": (mem.working_set_mb * 100.0).round() / 100.0,
                "private_bytes_mb": (mem.private_bytes_mb * 100.0).round() / 100.0,
                "pet_sprites_cached": self.anim.cached_gif_count()
            });
            println!("GUI_SELF_TEST_JSON:{report}");
            ctx.send_viewport_cmd(egui::ViewportCommand::Close);
        }

        // Idle frame-pacing: 33ms ONLY when desktop pet is active; 1000ms idle tick in Work Mode!
        let pet_enabled = self.host.config.lock().unwrap().pet_enabled;
        let chat_busy = *self.chat_busy.lock().unwrap();
        let interval = compute_repaint_interval(
            pet_enabled,
            chat_busy,
            self.cache.has_pending_debounce(),
            self.self_test_mode,
        );
        ctx.request_repaint_after(interval);
    }
}

impl AemeathGuiApp {
    fn ui_today_tab(&mut self, ui: &mut egui::Ui, p: &ThemePalette) {
        // Card 1: Daily Overview & Grouped Wrapping Actions
        accent_card_frame(p, p.accent_cyan_text).show(ui, |ui| {
            ui.horizontal_wrapped(|ui| {
                ui.label(
                    RichText::new("Daily Brief & Schedule Planner")
                        .size(14.5)
                        .strong()
                        .color(p.text_primary),
                );
                ui.add_space(6.0);
                // Structured stat pills
                let (ov_bg, ov_fg) = if self.cache.overdue_count > 0 {
                    (p.pill_amber_bg, p.accent_amber_text)
                } else {
                    (p.surface_elevated, p.text_secondary)
                };
                egui::Frame::none()
                    .fill(ov_bg)
                    .rounding(Rounding::same(10.0))
                    .inner_margin(Margin::symmetric(8.0, 2.0))
                    .show(ui, |ui| {
                        ui.label(
                            RichText::new(format!("Overdue: {}", self.cache.overdue_count))
                                .size(11.5)
                                .strong()
                                .color(ov_fg),
                        );
                    });
                egui::Frame::none()
                    .fill(p.pill_cyan_bg)
                    .rounding(Rounding::same(10.0))
                    .inner_margin(Margin::symmetric(8.0, 2.0))
                    .show(ui, |ui| {
                        ui.label(
                            RichText::new(format!("Due Today: {}", self.cache.due_today_count))
                                .size(11.5)
                                .strong()
                                .color(p.accent_cyan_text),
                        );
                    });
                egui::Frame::none()
                    .fill(p.surface_elevated)
                    .rounding(Rounding::same(10.0))
                    .inner_margin(Margin::symmetric(8.0, 2.0))
                    .show(ui, |ui| {
                        ui.label(
                            RichText::new(format!(
                                "Calendar: {}",
                                self.cache.calendar_event_count
                            ))
                            .size(11.5)
                            .color(p.text_secondary),
                        );
                    });
                let (ap_bg, ap_fg) = if self.cache.pending_approval_count > 0 {
                    (p.pill_amber_bg, p.accent_amber_text)
                } else {
                    (p.surface_elevated, p.text_secondary)
                };
                if ui
                    .add(pill_button(
                        format!("Pending Approvals: {}", self.cache.pending_approval_count),
                        ap_bg,
                        ap_fg,
                        p.border_subtle,
                    ))
                    .clicked()
                {
                    self.switch_tab(NavTab::Tasks);
                }
            });

            ui.add_space(8.0);
            ui.label(
                RichText::new("Schedule & Feishu Actions")
                    .size(12.0)
                    .color(p.text_muted),
            );
            ui.horizontal_wrapped(|ui| {
                if ui.add(primary_button("Plan My Day", p)).clicked() {
                    if let Ok(plan) = self.host.planner.build_daily_plan() {
                        self.planner_output = plan.summary_markdown;
                        self.set_notice(NoticeSeverity::Success, "Generated today's schedule plan.");
                    }
                }
                if ui.button("Refresh Brief").clicked() {
                    if let Ok(brief) = self.host.planner.build_daily_brief() {
                        self.planner_output = brief;
                    }
                }
                if ui.button("Rollover Overdue").clicked() {
                    match self.host.planner.rollover_overdue_reminders() {
                        Ok(rep) => {
                            let msg = if rep.rolled_over_ids.is_empty() {
                                "No overdue reminders to roll over.".to_string()
                            } else {
                                format!(
                                    "Rolled over {} overdue reminder(s) to today.",
                                    rep.rolled_over_ids.len()
                                )
                            };
                            self.set_notice(NoticeSeverity::Success, msg);
                            self.cache.mark_dirty();
                        }
                        Err(e) => {
                            self.set_notice(NoticeSeverity::Error, format!("Rollover failed: {e}"))
                        }
                    }
                }
                if ui.button("Save Plan Note (R1)").clicked() {
                    if let Ok(plan) = self.host.planner.build_daily_plan() {
                        let profile = self.host.config.lock().unwrap().execution_profile;
                        let key = format!("daily-plan-{}", plan.date_label);
                        let _ = self.host.broker.propose_task(
                            profile,
                            &format!("Save Daily Plan {}", plan.date_label),
                            "scratch_note.upsert",
                            &serde_json::json!({
                                "title": format!("Daily Plan {}", plan.date_label),
                                "content": plan.summary_markdown
                            }),
                            "Write Markdown daily schedule plan to notes/",
                            &key,
                        );
                        self.set_notice(
                            NoticeSeverity::Info,
                            "Proposed Daily Plan note (R1) — review & approve in Tasks tab.",
                        );
                        self.cache.mark_dirty();
                    }
                }
                if ui.button("Sync Feishu Calendar").clicked() {
                    let host = self.host.clone();
                    self.rt.spawn(async move {
                        let cfg = host.config.lock().unwrap().clone();
                        let _ = host.feishu.sync_calendar_events(&cfg).await;
                    });
                    self.set_notice(NoticeSeverity::Info, "Triggered Feishu Calendar sync.");
                }
                if ui
                    .button("Send Plan to Feishu (R3)")
                    .on_hover_text(
                        "Proposes an inspectable R3 approval task in Tasks & Approvals (never sends silently)",
                    )
                    .clicked()
                {
                    if let Ok(plan) = self.host.planner.build_daily_plan() {
                        let profile = self.host.config.lock().unwrap().execution_profile;
                        let key = format!(
                            "feishu-plan-{}-{}",
                            plan.date_label,
                            Utc::now().timestamp()
                        );
                        match self.host.broker.propose_task(
                            profile,
                            &format!("Send Daily Plan {} to Feishu", plan.date_label),
                            "feishu.send_message",
                            &serde_json::json!({
                                "title": format!("Daily Plan {}", plan.date_label),
                                "text": plan.summary_markdown
                            }),
                            "Send Markdown daily schedule card to configured Feishu webhook (R3 external action)",
                            &key,
                        ) {
                            Ok(_) => {
                                self.set_notice(
                                    NoticeSeverity::Warning,
                                    "Proposed R3 Feishu send task — inspect payload & approve in Tasks tab.",
                                );
                                self.cache.mark_dirty();
                            }
                            Err(e) => self.set_notice(
                                NoticeSeverity::Warning,
                                format!("Feishu proposal blocked by policy: {e}"),
                            ),
                        }
                    }
                }
            });

            ui.add_space(6.0);
            ui.label(
                RichText::new("Quick Synthesis Recipes & Activity")
                    .size(12.0)
                    .color(p.text_muted),
            );
            ui.horizontal_wrapped(|ui| {
                for (id, label) in [
                    ("morning-standup", "Morning Standup"),
                    ("inbox-triage", "Inbox Triage"),
                    ("evening-retro", "Evening Retro"),
                ] {
                    if ui.button(label).clicked() {
                        if let Ok(out) = self.host.planner.run_workflow_recipe(id) {
                            self.planner_output = out;
                        }
                    }
                }
                if ui.button("Sample Foreground Activity").clicked() {
                    if let Some((proc_name, title)) =
                        aemeath_runtime::BuiltInActivityTrackerService::sample_foreground_window()
                    {
                        let _ = self
                            .host
                            .activity_tracker
                            .record_sample(&proc_name, &title, 15.0);
                        self.set_notice(
                            NoticeSeverity::Info,
                            format!("Recorded activity sample: {proc_name}"),
                        );
                    }
                }
            });
        });

        if !self.planner_output.is_empty() {
            ui.add_space(10.0);
            card_frame(p).show(ui, |ui| {
                ui.horizontal(|ui| {
                    ui.label(
                        RichText::new("Planner Output")
                            .size(14.0)
                            .strong()
                            .color(p.accent_cyan_text),
                    );
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        if ui.small_button("Clear").clicked() {
                            self.planner_output.clear();
                        }
                    });
                });
                ui.add_space(4.0);
                ui.label(RichText::new(&self.planner_output).monospace().size(12.0));
            });
        }

        // Card 2: Quick Capture (Reminder & .ics Import)
        ui.add_space(10.0);
        card_frame(p).show(ui, |ui| {
            ui.label(
                RichText::new("Quick Capture")
                    .size(14.5)
                    .strong()
                    .color(p.text_primary),
            );
            ui.add_space(4.0);
            ui.horizontal(|ui| {
                let edit_w = (ui.available_width() - 120.0).max(160.0);
                let resp = ui.add(
                    egui::TextEdit::singleline(&mut self.reminder_input)
                        .hint_text("e.g. remind me in 20m to stretch / 明天上午10点项目评审")
                        .desired_width(edit_w),
                );
                let enter = resp.lost_focus() && ui.input(|i| i.key_pressed(Key::Enter));
                if (ui.add(primary_button("Add Reminder", p)).clicked() || enter)
                    && !self.reminder_input.trim().is_empty()
                {
                    self.submit_reminder_input();
                }
            });
            ui.add_space(4.0);
            ui.horizontal(|ui| {
                let edit_w = (ui.available_width() - 120.0).max(160.0);
                let resp = ui.add(
                    egui::TextEdit::singleline(&mut self.ics_path_input)
                        .hint_text("Path to local .ics calendar file...")
                        .desired_width(edit_w),
                );
                let enter = resp.lost_focus() && ui.input(|i| i.key_pressed(Key::Enter));
                if (ui.button("Import .ics").clicked() || enter)
                    && !self.ics_path_input.trim().is_empty()
                {
                    match self
                        .host
                        .connectors
                        .import_ics_file(&PathBuf::from(self.ics_path_input.trim()))
                    {
                        Ok(n) => {
                            self.set_notice(
                                NoticeSeverity::Success,
                                format!("Imported {n} calendar event(s)."),
                            );
                            self.ics_path_input.clear();
                            self.cache.mark_dirty();
                        }
                        Err(e) => {
                            self.set_notice(NoticeSeverity::Error, format!("Import failed: {e}"))
                        }
                    }
                }
            });
        });

        // Card 3: Active Reminders (Cached, local formatted dates)
        ui.add_space(10.0);
        card_frame(p).show(ui, |ui| {
            ui.label(
                RichText::new("Active Reminders")
                    .size(14.5)
                    .strong()
                    .color(p.text_primary),
            );
            ui.add_space(6.0);
            if self.cache.reminders.is_empty() {
                empty_state_frame(p).show(ui, |ui| {
                    ui.label(
                        RichText::new(
                            "No active reminders — schedule one above like 'remind me in 20m to stretch'.",
                        )
                        .size(12.5)
                        .color(p.text_muted),
                    );
                });
            } else {
                let now_utc = Utc::now();
                let reminders = self.cache.reminders.clone();
                let mut mutated = false;
                for rem in reminders {
                    let local_due = format_utc_to_local_readable(&rem.due_at_utc);
                    let overdue = is_utc_overdue(&rem.due_at_utc, now_utc);
                    ui.horizontal_wrapped(|ui| {
                        let due_color = if overdue {
                            p.accent_amber_text
                        } else {
                            p.text_muted
                        };
                        ui.label(RichText::new(&rem.title).color(p.text_primary));
                        ui.label(
                            RichText::new(if overdue {
                                format!("[Overdue · {local_due}]")
                            } else {
                                format!("[{local_due}]")
                            })
                            .size(12.0)
                            .color(due_color),
                        );
                        if ui.small_button("Complete").clicked() {
                            let _ = self
                                .host
                                .db
                                .update_reminder_status(&rem.id, "completed", None);
                            self.trigger_celebrate("太棒啦，又完成了一项计划！★");
                            mutated = true;
                        }
                        if ui.small_button("+15m").clicked() {
                            let until = (Utc::now() + chrono::Duration::minutes(15)).to_rfc3339();
                            let _ = self.host.db.update_reminder_status(
                                &rem.id,
                                "snoozed",
                                Some(&until),
                            );
                            mutated = true;
                        }
                        if ui.add(subtle_danger_button("Delete", p)).clicked() {
                            let _ = self.host.db.delete_reminder(&rem.id);
                            mutated = true;
                        }
                    });
                }
                if mutated {
                    self.cache.mark_dirty();
                }
            }
        });
    }

    fn ui_conversation_tab(&mut self, ui: &mut egui::Ui, p: &ThemePalette) {
        let is_incog = self.cache.active_thread_is_incognito;

        // Compact 2-row top toolbar (Thread selector + Incognito + Context attach)
        card_frame(p).show(ui, |ui| {
            // Row 1: Thread ComboBox, + New, Incognito toggle, Compact, Two-step Delete, Budget
            ui.horizontal_wrapped(|ui| {
                let selected_label = if is_incog {
                    format!("[Incognito] {}", self.cache.active_thread_title)
                } else {
                    self.cache.active_thread_title.clone()
                };
                let mut thread_switched = false;
                let threads_snapshot = self.cache.threads.clone();
                egui::ComboBox::from_id_salt("thread_selector")
                    .selected_text(selected_label)
                    .width(180.0)
                    .show_ui(ui, |ui| {
                        let mut has_default = false;
                        for th in &threads_snapshot {
                            if th.id == "default" {
                                has_default = true;
                            }
                            let label = if th.is_incognito {
                                format!("[Incognito] {}", th.title)
                            } else {
                                th.title.clone()
                            };
                            if ui
                                .selectable_value(&mut self.active_thread_id, th.id.clone(), label)
                                .clicked()
                            {
                                thread_switched = true;
                            }
                        }
                        if !has_default
                            && ui
                                .selectable_value(
                                    &mut self.active_thread_id,
                                    "default".to_string(),
                                    "Conversation (default)",
                                )
                                .clicked()
                        {
                            thread_switched = true;
                        }
                    });
                if thread_switched {
                    self.delete_thread_armed_until = None;
                    self.cache.mark_dirty();
                }

                if ui.button("+ New").clicked() {
                    let id = format!("thread-{}", &uuid::Uuid::new_v4().simple().to_string()[..8]);
                    let now = Utc::now().to_rfc3339();
                    let _ = self.host.db.upsert_thread(&ConversationThread {
                        id: id.clone(),
                        title: format!("Chat {}", &id[7..]),
                        is_pinned: false,
                        is_incognito: false,
                        created_at_utc: now.clone(),
                        updated_at_utc: now,
                    });
                    self.active_thread_id = id;
                    self.delete_thread_armed_until = None;
                    self.cache.mark_dirty();
                }

                // Active thread Incognito toggle
                let (inc_bg, inc_fg, inc_border) = if is_incog {
                    (
                        p.pill_incognito_bg,
                        p.accent_incognito_text,
                        p.accent_incognito_text,
                    )
                } else {
                    (p.surface_elevated, p.text_secondary, p.border_interactive)
                };
                if ui
                    .add(pill_button(
                        if is_incog {
                            "Incognito: ON"
                        } else {
                            "Incognito: OFF"
                        },
                        inc_bg,
                        inc_fg,
                        inc_border,
                    ))
                    .clicked()
                {
                    self.handle_toggle_incognito();
                }

                if ui.button("Compact").clicked() {
                    if let Ok(c) = self.host.context.compact_thread(&self.active_thread_id) {
                        self.set_notice(
                            NoticeSeverity::Success,
                            format!(
                                "Compacted #{}: {} -> {} tokens",
                                c.compaction_count,
                                c.original_token_estimate,
                                c.compacted_token_estimate
                            ),
                        );
                        self.cache.mark_dirty();
                    }
                }

                // Two-step destructive delete confirmation (3s window)
                let armed = self
                    .delete_thread_armed_until
                    .is_some_and(|until| Instant::now() < until);
                if armed {
                    if ui.add(danger_button("Confirm Delete?", p)).clicked() {
                        let old_id = self.active_thread_id.clone();
                        let _ = self.host.db.delete_thread(&old_id);
                        self.active_thread_id = "default".to_string();
                        self.delete_thread_armed_until = None;
                        self.set_notice(NoticeSeverity::Warning, "Deleted conversation thread.");
                        self.cache.mark_dirty();
                    }
                } else if ui.add(subtle_danger_button("Delete", p)).clicked() {
                    self.delete_thread_armed_until = Some(Instant::now() + Duration::from_secs(3));
                }

                if let Some(budget) = &self.cache.context_budget {
                    ui.label(
                        RichText::new(format!(
                            "Tokens: {}/{} ({:.0}%)",
                            budget.total_tokens,
                            budget.budget_tokens,
                            budget.utilization_ratio * 100.0
                        ))
                        .size(11.5)
                        .color(p.text_muted),
                    );
                }
            });

            // Row 2: Explicit opt-in desktop context attach bar
            ui.add_space(4.0);
            ui.horizontal_wrapped(|ui| {
                ui.label(
                    RichText::new("Attach Context (10m auto-expire, redacted):")
                        .size(12.0)
                        .color(p.text_muted),
                );
                if ui.small_button("+ Window").clicked() {
                    if let Some((proc_name, title)) =
                        aemeath_runtime::BuiltInActivityTrackerService::sample_foreground_window()
                    {
                        let (safe_title, _) = redact_secrets(&title);
                        self.attached_contexts.push(AttachedContextChip {
                            id: uuid::Uuid::new_v4().to_string(),
                            kind: "window".to_string(),
                            label: format!("Window: {proc_name}"),
                            redacted_content: format!("Process: {proc_name} | Title: {safe_title}"),
                            expires_at: Instant::now() + Duration::from_secs(600),
                        });
                    } else {
                        self.set_notice(
                            NoticeSeverity::Info,
                            "No foreground window detected to attach.",
                        );
                    }
                }
                if ui.small_button("+ Snippet").clicked() {
                    self.context_attach_mode =
                        if self.context_attach_mode == ContextAttachMode::Snippet {
                            ContextAttachMode::None
                        } else {
                            ContextAttachMode::Snippet
                        };
                    self.context_attach_input.clear();
                }
                if ui.small_button("+ File").clicked() {
                    self.context_attach_mode =
                        if self.context_attach_mode == ContextAttachMode::File {
                            ContextAttachMode::None
                        } else {
                            ContextAttachMode::File
                        };
                    self.context_attach_input.clear();
                }
            });

            if self.context_attach_mode != ContextAttachMode::None {
                ui.add_space(4.0);
                ui.horizontal(|ui| {
                    let hint = match self.context_attach_mode {
                        ContextAttachMode::Snippet => {
                            "Paste explicit text snippet (auto-redacted)..."
                        }
                        ContextAttachMode::File => {
                            "Enter local text file path to attach excerpt..."
                        }
                        ContextAttachMode::None => "",
                    };
                    let edit_w = (ui.available_width() - 120.0).max(150.0);
                    let resp = ui.add(
                        egui::TextEdit::singleline(&mut self.context_attach_input)
                            .hint_text(hint)
                            .desired_width(edit_w),
                    );
                    let enter = resp.lost_focus() && ui.input(|i| i.key_pressed(Key::Enter));
                    if (ui.small_button("Attach").clicked() || enter)
                        && !self.context_attach_input.trim().is_empty()
                    {
                        match self.context_attach_mode {
                            ContextAttachMode::Snippet => {
                                let (clean, redacted) = redact_secrets(&self.context_attach_input);
                                let excerpt: String = clean.chars().take(1200).collect();
                                self.attached_contexts.push(AttachedContextChip {
                                    id: uuid::Uuid::new_v4().to_string(),
                                    kind: "snippet".to_string(),
                                    label: if redacted > 0 {
                                        format!("Snippet ({redacted} redacted)")
                                    } else {
                                        "Snippet".to_string()
                                    },
                                    redacted_content: excerpt,
                                    expires_at: Instant::now() + Duration::from_secs(600),
                                });
                                self.context_attach_mode = ContextAttachMode::None;
                                self.context_attach_input.clear();
                            }
                            ContextAttachMode::File => {
                                let path = PathBuf::from(self.context_attach_input.trim());
                                match std::fs::read_to_string(&path) {
                                    Ok(raw) => {
                                        let (clean, redacted) = redact_secrets(&raw);
                                        let excerpt: String = clean.chars().take(2000).collect();
                                        let fname = path
                                            .file_name()
                                            .and_then(|n| n.to_str())
                                            .unwrap_or("file");
                                        self.attached_contexts.push(AttachedContextChip {
                                            id: uuid::Uuid::new_v4().to_string(),
                                            kind: "file".to_string(),
                                            label: if redacted > 0 {
                                                format!("File: {fname} ({redacted} redacted)")
                                            } else {
                                                format!("File: {fname}")
                                            },
                                            redacted_content: excerpt,
                                            expires_at: Instant::now() + Duration::from_secs(600),
                                        });
                                        self.context_attach_mode = ContextAttachMode::None;
                                        self.context_attach_input.clear();
                                    }
                                    Err(e) => self.set_notice(
                                        NoticeSeverity::Error,
                                        format!("Failed to read file: {e}"),
                                    ),
                                }
                            }
                            ContextAttachMode::None => {}
                        }
                    }
                    if ui.small_button("Cancel").clicked() {
                        self.context_attach_mode = ContextAttachMode::None;
                        self.context_attach_input.clear();
                    }
                });
            }

            if !self.attached_contexts.is_empty() {
                ui.add_space(4.0);
                let mut remove_id: Option<String> = None;
                ui.horizontal_wrapped(|ui| {
                    for chip in &self.attached_contexts {
                        egui::Frame::none()
                            .fill(p.pill_pink_bg)
                            .stroke(Stroke::new(1.0_f32, p.accent_pink_text))
                            .rounding(Rounding::same(12.0))
                            .inner_margin(Margin::symmetric(8.0, 2.0))
                            .show(ui, |ui| {
                                ui.horizontal(|ui| {
                                    ui.label(
                                        RichText::new(&chip.label)
                                            .size(11.5)
                                            .color(p.accent_pink_text)
                                            .strong(),
                                    );
                                    if ui
                                        .add(
                                            egui::Button::new(
                                                RichText::new("×")
                                                    .size(11.5)
                                                    .color(p.accent_pink_text),
                                            )
                                            .frame(false),
                                        )
                                        .clicked()
                                    {
                                        remove_id = Some(chip.id.clone());
                                    }
                                });
                            });
                    }
                });
                if let Some(id) = remove_id {
                    self.attached_contexts.retain(|c| c.id != id);
                }
            }
        });

        ui.add_space(6.0);

        // Pinned message scroll area (reclaiming vertical room while keeping input bar anchored)
        let composer_reserve = if is_incog { 92.0 } else { 54.0 };
        let transcript_height = (ui.available_height() - composer_reserve).max(160.0);
        let busy = *self.chat_busy.lock().unwrap();
        let mut starter_prompt: Option<String> = None;
        let mut start_incog_starter = false;

        egui::ScrollArea::vertical()
            .id_salt("conversation_transcript")
            .max_height(transcript_height)
            .auto_shrink([false, false])
            .stick_to_bottom(true)
            .show(ui, |ui| {
                if self.cache.messages.is_empty() && !busy {
                    empty_state_frame(p).show(ui, |ui| {
                        ui.label(
                            RichText::new("Start a conversation with Aemeath")
                                .size(14.5)
                                .strong()
                                .color(p.text_primary),
                        );
                        ui.label(
                            RichText::new(
                                "Try a quick starter below, or type /kb <query>, /compact, or /incognito.",
                            )
                            .size(12.5)
                            .color(p.text_secondary),
                        );
                        ui.add_space(6.0);
                        ui.horizontal_wrapped(|ui| {
                            if ui.button("Daily Brief").clicked() {
                                starter_prompt = Some("daily brief".to_string());
                            }
                            if ui.button("Plan My Day").clicked() {
                                starter_prompt = Some("plan my day".to_string());
                            }
                            if ui.button("Search Knowledge Base").clicked() {
                                self.switch_tab(NavTab::Knowledge);
                            }
                            if ui.button("Start Incognito Chat").clicked() {
                                start_incog_starter = true;
                            }
                        });
                    });
                } else {
                    for m in self.cache.messages.iter().rev().take(40).rev() {
                        let is_user = m.role == "user";
                        let border = if m.is_incognito {
                            p.accent_incognito_text
                        } else if is_user {
                            p.accent_pink_text
                        } else {
                            p.accent_cyan_text
                        };
                        let bg = if is_user {
                            p.surface_elevated
                        } else {
                            p.surface_card
                        };
                        egui::Frame::none()
                            .fill(bg)
                            .stroke(Stroke::new(1.0_f32, border))
                            .rounding(Rounding::same(10.0))
                            .inner_margin(Margin::symmetric(12.0, 8.0))
                            .show(ui, |ui| {
                                ui.set_min_width(ui.available_width());
                                ui.horizontal_wrapped(|ui| {
                                    ui.label(
                                        RichText::new(if is_user { "You" } else { "Aemeath" })
                                            .size(12.0)
                                            .strong()
                                            .color(border),
                                    );
                                    ui.label(
                                        RichText::new(format!(
                                            "[{} · {}ms · {}]",
                                            m.provider_label,
                                            m.latency_ms,
                                            format_utc_to_local_readable(&m.created_at_utc)
                                        ))
                                        .size(11.5)
                                        .color(p.text_muted),
                                    );
                                    if m.is_incognito {
                                        egui::Frame::none()
                                            .fill(p.pill_incognito_bg)
                                            .rounding(Rounding::same(8.0))
                                            .inner_margin(Margin::symmetric(6.0, 1.0))
                                            .show(ui, |ui| {
                                                ui.label(
                                                    RichText::new("Incognito")
                                                        .size(11.5)
                                                        .color(p.accent_incognito_text),
                                                );
                                            });
                                    }
                                });
                                ui.add_space(2.0);
                                ui.label(
                                    RichText::new(&m.content)
                                        .size(13.5)
                                        .color(p.text_primary),
                                );
                            });
                        ui.add_space(6.0);
                    }
                }

                if busy {
                    accent_card_frame(p, p.accent_cyan_text).show(ui, |ui| {
                        ui.label(
                            RichText::new("Aemeath is thinking...")
                                .size(13.0)
                                .color(p.accent_cyan_text)
                                .strong(),
                        );
                    });
                }
            });

        if start_incog_starter && !self.cache.active_thread_is_incognito {
            self.handle_toggle_incognito();
        }
        if let Some(prompt) = starter_prompt {
            self.submit_chat_prompt(prompt);
        }

        // V8.1.1-aligned 1-line Incognito warning strip directly above composer
        if is_incog {
            ui.add_space(4.0);
            banner_frame(p.pill_incognito_bg, p.accent_incognito_text).show(ui, |ui| {
                ui.label(
                    RichText::new(
                        "Incognito active for new messages — memory extraction, \"remember\", Sidecar writes, and cross-device sync are blocked. (Earlier non-incognito messages in this thread remain unchanged.)",
                    )
                    .size(11.5)
                    .color(p.accent_incognito_text),
                );
            });
        }

        // Responsive Composer Bar (zero overflow at 760px, Enter-to-send)
        ui.add_space(6.0);
        ui.horizontal(|ui| {
            let input_width = (ui.available_width() - 90.0).max(160.0);
            let mut input_frame = egui::Frame::none();
            if is_incog {
                input_frame = input_frame
                    .stroke(Stroke::new(1.5_f32, p.accent_incognito_text))
                    .rounding(Rounding::same(8.0))
                    .inner_margin(Margin::same(1.0));
            }
            let resp = input_frame
                .show(ui, |ui| {
                    ui.add_enabled(
                        !busy,
                        egui::TextEdit::singleline(&mut self.chat_input)
                            .hint_text(
                                "Ask Aemeath (Enter to send) · /kb <query> · /compact · /incognito",
                            )
                            .desired_width(input_width),
                    )
                })
                .inner;
            let submit_enter =
                resp.lost_focus() && ui.input(|i| i.key_pressed(Key::Enter) && !i.modifiers.shift);
            let send_clicked = ui.add_enabled(!busy, primary_button("Send", p)).clicked();
            if (send_clicked || submit_enter) && !busy && !self.chat_input.trim().is_empty() {
                let prompt = std::mem::take(&mut self.chat_input);
                self.submit_chat_prompt(prompt);
            }
        });
    }

    fn ui_knowledge_tab(&mut self, ui: &mut egui::Ui, p: &ThemePalette) {
        // Card 1: Hybrid Local Search (Primary CTA, debounced & submit-triggered — ZERO per-frame search!)
        accent_card_frame(p, p.accent_cyan_text).show(ui, |ui| {
            ui.label(
                RichText::new("Hybrid Document Search (FTS5 + SQ8 SIMD)")
                    .size(14.5)
                    .strong()
                    .color(p.text_primary),
            );
            ui.add_space(4.0);
            ui.horizontal(|ui| {
                let edit_w = (ui.available_width() - 120.0).max(160.0);
                let resp = ui.add(
                    egui::TextEdit::singleline(&mut self.kb_search_input)
                        .hint_text("Search indexed local docs (Enter or Search Docs)...")
                        .desired_width(edit_w),
                );
                if resp.changed() {
                    self.cache.kb_query_dirty = true;
                    self.cache.kb_query_changed_at = Some(Instant::now());
                }
                let enter = resp.lost_focus() && ui.input(|i| i.key_pressed(Key::Enter));
                if ui.add(primary_button("Search Docs", p)).clicked() || enter {
                    self.run_kb_search_now();
                }
            });
            ui.add_space(6.0);

            if self.kb_search_input.trim().is_empty() {
                if self.cache.kb_roots.is_empty() {
                    empty_state_frame(p).show(ui, |ui| {
                        ui.label(
                            RichText::new(
                                "No folders indexed yet — add a local documentation folder below to enable offline citation search.",
                            )
                            .size(12.5)
                            .color(p.text_muted),
                        );
                    });
                }
            } else if self.cache.kb_search_hits.is_empty() && !self.cache.kb_query_dirty {
                empty_state_frame(p).show(ui, |ui| {
                    ui.label(
                        RichText::new(format!(
                            "No passages matched '{}' in indexed folders.",
                            self.cache.kb_last_query
                        ))
                        .size(12.5)
                        .color(p.text_muted),
                    );
                });
            } else {
                for h in &self.cache.kb_search_hits {
                    egui::Frame::none()
                        .fill(p.surface_elevated)
                        .stroke(Stroke::new(1.0_f32, p.border_subtle))
                        .rounding(Rounding::same(8.0))
                        .inner_margin(Margin::same(10.0))
                        .show(ui, |ui| {
                            ui.label(
                                RichText::new(format!("{}  (RRF {:.4})", h.citation, h.score))
                                    .size(12.5)
                                    .strong()
                                    .color(p.accent_cyan_text),
                            );
                            ui.label(
                                RichText::new(h.content.chars().take(240).collect::<String>())
                                    .size(12.5)
                                    .color(p.text_primary),
                            );
                        });
                    ui.add_space(4.0);
                }
            }
        });

        // Card 2: Indexed Local Folders (Secondary CTA)
        ui.add_space(10.0);
        card_frame(p).show(ui, |ui| {
            ui.label(
                RichText::new("Indexed Knowledge Folders")
                    .size(14.5)
                    .strong()
                    .color(p.text_primary),
            );
            ui.add_space(4.0);
            ui.horizontal(|ui| {
                let edit_w = (ui.available_width() - 120.0).max(160.0);
                let resp = ui.add(
                    egui::TextEdit::singleline(&mut self.kb_folder_input)
                        .hint_text("Local folder path to index (secret-redacted, honors .aemeathignore)...")
                        .desired_width(edit_w),
                );
                let enter = resp.lost_focus() && ui.input(|i| i.key_pressed(Key::Enter));
                if (ui.button("Index Folder").clicked() || enter)
                    && !self.kb_folder_input.trim().is_empty()
                {
                    match self
                        .host
                        .rag
                        .index_folder(&PathBuf::from(self.kb_folder_input.trim()), None)
                    {
                        Ok(rep) => {
                            self.kb_status = format!(
                                "Indexed {} files, {} chunks ({} secrets redacted)",
                                rep.files_indexed, rep.chunks_created, rep.secrets_redacted
                            );
                            self.set_notice(NoticeSeverity::Success, self.kb_status.clone());
                            self.kb_folder_input.clear();
                            self.cache.mark_dirty();
                        }
                        Err(e) => {
                            self.kb_status = format!("Index error: {e}");
                            self.set_notice(NoticeSeverity::Error, self.kb_status.clone());
                        }
                    }
                }
            });
            if !self.kb_status.is_empty() {
                ui.add_space(4.0);
                ui.label(
                    RichText::new(&self.kb_status)
                        .size(12.0)
                        .color(p.accent_success_text),
                );
            }
            ui.add_space(6.0);
            let roots = self.cache.kb_roots.clone();
            let mut removed = false;
            for r in roots {
                ui.horizontal_wrapped(|ui| {
                    ui.label(
                        RichText::new(format!("{} ({} docs)", r.display_name, r.doc_count))
                            .strong()
                            .color(p.text_primary),
                    );
                    ui.add(
                        egui::Label::new(
                            RichText::new(&r.folder_path).size(12.0).color(p.text_muted),
                        )
                        .truncate(),
                    )
                    .on_hover_text(&r.folder_path);
                    if ui.add(subtle_danger_button("Remove", p)).clicked() {
                        let _ = self.host.rag.remove_root(&r.id);
                        removed = true;
                    }
                });
            }
            if removed {
                self.cache.mark_dirty();
            }
        });

        // Card 3: Read-Only Local Connectors (.ics Calendar & .eml/.mbox Mail — WPF Parity)
        ui.add_space(10.0);
        card_frame(p).show(ui, |ui| {
            ui.horizontal_wrapped(|ui| {
                ui.label(
                    RichText::new("Read-Only Local Connectors (.ics / .eml / .mbox)")
                        .size(14.5)
                        .strong()
                        .color(p.text_primary),
                );
                if ui.button("Sync All Feeds").clicked() {
                    match self.host.connectors.sync_all_sources() {
                        Ok((sources, items)) => {
                            self.set_notice(
                                NoticeSeverity::Success,
                                format!("Synced {sources} connector source(s), {items} item(s)."),
                            );
                            self.cache.mark_dirty();
                        }
                        Err(e) => {
                            self.set_notice(NoticeSeverity::Error, format!("Sync failed: {e}"))
                        }
                    }
                }
            });
            ui.add_space(4.0);
            ui.horizontal_wrapped(|ui| {
                let edit_w = (ui.available_width() - 250.0).max(160.0);
                ui.add(
                    egui::TextEdit::singleline(&mut self.connector_path_input)
                        .hint_text("Local path to .ics calendar or .eml/.mbox mail file...")
                        .desired_width(edit_w),
                );
                if ui.button("+ Calendar (.ics)").clicked()
                    && !self.connector_path_input.trim().is_empty()
                {
                    match self
                        .host
                        .connectors
                        .import_ics_file(&PathBuf::from(self.connector_path_input.trim()))
                    {
                        Ok(n) => {
                            self.set_notice(
                                NoticeSeverity::Success,
                                format!("Added calendar feed ({n} events)."),
                            );
                            self.connector_path_input.clear();
                            self.cache.mark_dirty();
                        }
                        Err(e) => self.set_notice(
                            NoticeSeverity::Error,
                            format!("Calendar import failed: {e}"),
                        ),
                    }
                }
                if ui.button("+ Mail (.eml/.mbox)").clicked()
                    && !self.connector_path_input.trim().is_empty()
                {
                    let path = PathBuf::from(self.connector_path_input.trim());
                    let is_mbox = path
                        .extension()
                        .and_then(|e| e.to_str())
                        .is_some_and(|e| e.eq_ignore_ascii_case("mbox"));
                    let res = if is_mbox {
                        self.host.connectors.import_mbox_file(&path)
                    } else {
                        self.host.connectors.import_eml_file(&path)
                    };
                    match res {
                        Ok(n) => {
                            self.set_notice(
                                NoticeSeverity::Success,
                                format!("Added mail feed ({n} message(s), secret-redacted)."),
                            );
                            self.connector_path_input.clear();
                            self.cache.mark_dirty();
                        }
                        Err(e) => self
                            .set_notice(NoticeSeverity::Error, format!("Mail import failed: {e}")),
                    }
                }
            });

            ui.add_space(6.0);
            if self.cache.connector_sources.is_empty() {
                empty_state_frame(p).show(ui, |ui| {
                    ui.label(
                        RichText::new("No read-only calendar or mail connectors configured yet.")
                            .size(12.5)
                            .color(p.text_muted),
                    );
                });
            } else {
                let sources = self.cache.connector_sources.clone();
                let mut removed = false;
                for src in sources {
                    ui.horizontal_wrapped(|ui| {
                        ui.label(
                            RichText::new(format!("[{}] {}", src.kind, src.display_name))
                                .strong()
                                .color(p.accent_cyan_text),
                        );
                        ui.label(
                            RichText::new(format!(
                                "{} items · synced {}",
                                src.item_count,
                                format_utc_to_local_readable(&src.last_synced_utc)
                            ))
                            .size(12.0)
                            .color(p.text_muted),
                        );
                        if ui.add(subtle_danger_button("Remove", p)).clicked() {
                            let _ = self.host.connectors.remove_source(&src.id);
                            removed = true;
                        }
                    });
                }
                if removed {
                    self.cache.mark_dirty();
                }
            }

            if !self.cache.connector_calendar_items.is_empty() {
                ui.add_space(6.0);
                ui.label(
                    RichText::new("Recent Calendar Events")
                        .size(12.5)
                        .strong()
                        .color(p.text_secondary),
                );
                for ev in self.cache.connector_calendar_items.iter().take(6) {
                    ui.label(
                        RichText::new(format!(
                            "• {}  [{}]{}",
                            ev.title,
                            format_utc_to_local_readable(&ev.timestamp_utc),
                            if ev.location.is_empty() {
                                String::new()
                            } else {
                                format!(" · {}", ev.location)
                            }
                        ))
                        .size(12.5)
                        .color(p.text_primary),
                    );
                }
            }

            if !self.cache.connector_mail_items.is_empty() {
                ui.add_space(6.0);
                ui.label(
                    RichText::new("Recent Mail Messages (Redacted)")
                        .size(12.5)
                        .strong()
                        .color(p.text_secondary),
                );
                for mail in self.cache.connector_mail_items.iter().take(6) {
                    ui.label(
                        RichText::new(format!(
                            "• {} — {} [{}]",
                            mail.title,
                            mail.sender,
                            format_utc_to_local_readable(&mail.timestamp_utc)
                        ))
                        .size(12.5)
                        .color(p.text_primary),
                    );
                }
            }
        });
    }

    fn ui_tasks_tab(&mut self, ui: &mut egui::Ui, p: &ThemePalette) {
        // 1. Pending Approvals ABOVE scratch note composer (Spec §3.2 P1.3!)
        let has_pending = !self.cache.pending_tasks.is_empty();
        let approval_frame = if has_pending {
            accent_card_frame(p, p.accent_amber_text)
        } else {
            card_frame(p)
        };
        approval_frame.show(ui, |ui| {
            ui.horizontal_wrapped(|ui| {
                ui.label(
                    RichText::new(format!(
                        "Pending Approvals ({})",
                        self.cache.pending_tasks.len()
                    ))
                    .size(14.5)
                    .strong()
                    .color(if has_pending {
                        p.accent_amber_text
                    } else {
                        p.text_primary
                    }),
                );
                ui.label(
                    RichText::new("R1-R3 actions always require explicit preview & approval")
                        .size(12.0)
                        .color(p.text_muted),
                );
            });
            ui.add_space(6.0);

            if self.cache.pending_tasks.is_empty() {
                empty_state_frame(p).show(ui, |ui| {
                    ui.label(
                        RichText::new(
                            "No pending approvals — proposed notes, calendar exports, and external Feishu actions appear here for review.",
                        )
                        .size(12.5)
                        .color(p.text_muted),
                    );
                });
            } else {
                let pending = self.cache.pending_tasks.clone();
                for t in pending {
                    let risk_color = if t.risk_class.starts_with("R3")
                        || t.risk_class.starts_with("R4")
                    {
                        p.accent_danger_text
                    } else {
                        p.accent_amber_text
                    };
                    egui::Frame::none()
                        .fill(p.surface_elevated)
                        .stroke(Stroke::new(1.0_f32, risk_color))
                        .rounding(Rounding::same(8.0))
                        .inner_margin(Margin::same(10.0))
                        .show(ui, |ui| {
                            ui.horizontal_wrapped(|ui| {
                                ui.label(
                                    RichText::new(&t.title)
                                        .size(13.5)
                                        .strong()
                                        .color(p.text_primary),
                                );
                                ui.label(
                                    RichText::new(format!("[{} | {}]", t.capability_id, t.risk_class))
                                        .size(11.5)
                                        .strong()
                                        .color(risk_color),
                                );
                            });
                            ui.label(
                                RichText::new(&t.preview_text)
                                    .size(12.5)
                                    .color(p.text_secondary),
                            );

                            let is_editing = self.task_payload_editors.contains_key(&t.id);
                            if is_editing {
                                ui.add_space(4.0);
                                ui.label(
                                    RichText::new("Editable JSON Payload:")
                                        .size(12.0)
                                        .color(p.accent_cyan_text),
                                );
                                if let Some(buf) = self.task_payload_editors.get_mut(&t.id) {
                                    ui.add(
                                        egui::TextEdit::multiline(buf)
                                            .code_editor()
                                            .desired_rows(4)
                                            .desired_width(ui.available_width()),
                                    );
                                }
                            }

                            ui.add_space(6.0);
                            ui.horizontal_wrapped(|ui| {
                                if ui.add(primary_button("Approve & Run", p)).clicked() {
                                    let edited = self.task_payload_editors.get(&t.id).cloned();
                                    let json_valid = edited
                                        .as_deref()
                                        .is_none_or(|raw| serde_json::from_str::<serde_json::Value>(raw).is_ok());
                                    if !json_valid {
                                        self.set_notice(
                                            NoticeSeverity::Error,
                                            "Edited payload is not valid JSON — fix syntax before approving.",
                                        );
                                    } else {
                                        match self
                                            .host
                                            .broker
                                            .approve_and_execute(&t.id, edited.as_deref())
                                        {
                                            Ok(r) => {
                                                self.task_payload_editors.remove(&t.id);
                                                self.set_notice(NoticeSeverity::Success, r.summary);
                                                self.trigger_celebrate("任务完成啦！★");
                                                self.cache.mark_dirty();
                                            }
                                            Err(e) => {
                                                self.set_notice(
                                                    NoticeSeverity::Error,
                                                    format!("Execution error: {e}"),
                                                );
                                                self.cache.mark_dirty();
                                            }
                                        }
                                    }
                                }
                                if ui
                                    .button(if is_editing {
                                        "Hide Payload"
                                    } else {
                                        "Edit Payload"
                                    })
                                    .clicked()
                                {
                                    if is_editing {
                                        self.task_payload_editors.remove(&t.id);
                                    } else {
                                        let pretty = serde_json::from_str::<serde_json::Value>(
                                            &t.payload_json,
                                        )
                                        .and_then(|v| serde_json::to_string_pretty(&v))
                                        .unwrap_or_else(|_| t.payload_json.clone());
                                        self.task_payload_editors.insert(t.id.clone(), pretty);
                                    }
                                }
                                if ui.add(subtle_danger_button("Reject", p)).clicked() {
                                    let _ = self.host.broker.reject_task(&t.id);
                                    self.task_payload_editors.remove(&t.id);
                                    self.set_notice(
                                        NoticeSeverity::Info,
                                        format!("Rejected task '{}'.", t.title),
                                    );
                                    self.cache.mark_dirty();
                                }
                            });
                        });
                    ui.add_space(6.0);
                }
            }
        });

        // 2. Propose Reversible Scratch Note (below Pending Approvals, multiline body!)
        ui.add_space(10.0);
        card_frame(p).show(ui, |ui| {
            ui.label(
                RichText::new("Propose Reversible Scratch Note (R1)")
                    .size(14.5)
                    .strong()
                    .color(p.text_primary),
            );
            ui.add_space(4.0);
            ui.horizontal(|ui| {
                ui.label("Title:");
                let title_w = (ui.available_width() - 10.0).max(160.0);
                ui.add(
                    egui::TextEdit::singleline(&mut self.note_title_input)
                        .hint_text("Scratch note title...")
                        .desired_width(title_w),
                );
            });
            ui.add_space(4.0);
            ui.label(
                RichText::new("Markdown Body:")
                    .size(12.0)
                    .color(p.text_secondary),
            );
            ui.add(
                egui::TextEdit::multiline(&mut self.note_body_input)
                    .hint_text("Write Markdown note content...")
                    .desired_rows(4)
                    .desired_width(ui.available_width()),
            );
            ui.add_space(6.0);
            if ui.button("Propose R1 Note").clicked() {
                if self.note_title_input.trim().is_empty() || self.note_body_input.trim().is_empty()
                {
                    self.set_notice(
                        NoticeSeverity::Warning,
                        "Enter both a note title and body before proposing an R1 note.",
                    );
                } else {
                    let profile = self.host.config.lock().unwrap().execution_profile;
                    let key = format!(
                        "ui-note-{}-{}",
                        self.note_title_input.trim(),
                        uuid::Uuid::new_v4().simple()
                    );
                    let _ = self.host.broker.propose_task(
                        profile,
                        &format!("Save Note: {}", self.note_title_input.trim()),
                        "scratch_note.upsert",
                        &serde_json::json!({
                            "title": self.note_title_input.trim(),
                            "content": self.note_body_input
                        }),
                        "Create/update Markdown scratch note under notes/",
                        &key,
                    );
                    self.note_title_input.clear();
                    self.note_body_input.clear();
                    self.set_notice(
                        NoticeSeverity::Success,
                        "Proposed R1 scratch note — inspect & approve above.",
                    );
                    self.cache.mark_dirty();
                }
            }
        });

        // 3. Execution Receipts & Undo
        ui.add_space(10.0);
        card_frame(p).show(ui, |ui| {
            ui.label(
                RichText::new("Execution Receipts")
                    .size(14.5)
                    .strong()
                    .color(p.text_primary),
            );
            ui.add_space(6.0);
            if self.cache.receipts.is_empty() {
                empty_state_frame(p).show(ui, |ui| {
                    ui.label(
                        RichText::new("No execution receipts recorded yet.")
                            .size(12.5)
                            .color(p.text_muted),
                    );
                });
            } else {
                let receipts = self.cache.receipts.clone();
                let mut mutated = false;
                for r in receipts {
                    ui.horizontal_wrapped(|ui| {
                        ui.label(
                            RichText::new(format!(
                                "{} ({})",
                                r.summary,
                                format_utc_to_local_readable(&r.executed_at_utc)
                            ))
                            .size(12.5)
                            .color(p.text_primary),
                        );
                        if r.can_undo && ui.small_button("Undo").clicked() {
                            match self.host.broker.undo_receipt(&r.id) {
                                Ok(msg) => {
                                    self.set_notice(NoticeSeverity::Success, msg);
                                    mutated = true;
                                }
                                Err(e) => self.set_notice(
                                    NoticeSeverity::Warning,
                                    format!("Undo unavailable: {e}"),
                                ),
                            }
                        }
                    });
                }
                if mutated {
                    self.cache.mark_dirty();
                }
            }
        });
    }

    fn ui_memory_tab(&mut self, ui: &mut egui::Ui, p: &ThemePalette) {
        // Card 1: Memory Summary & Maintenance
        card_frame(p).show(ui, |ui| {
            ui.horizontal_wrapped(|ui| {
                ui.label(
                    RichText::new(format!(
                        "Schema v10 · Active: {} · SQ8 Vectors: {} · Pending L2: {} · L3 Vault: {}",
                        self.cache.active_memory_count,
                        self.cache.vector_count,
                        self.cache.pending_l2_proposals.len(),
                        self.cache.vault_entries.len()
                    ))
                    .size(12.5)
                    .color(p.accent_cyan_text)
                    .strong(),
                );
            });
            ui.add_space(6.0);
            ui.horizontal_wrapped(|ui| {
                if ui.button("Reindex Vectors").clicked() {
                    if let Ok(n) = self.host.vectors.reindex_all_sync() {
                        self.mem_status = format!("Reindexed {n} SQ8 memory vector(s).");
                        self.set_notice(NoticeSeverity::Success, self.mem_status.clone());
                        self.cache.mark_dirty();
                    }
                }
                if ui.button("AutoDream Consolidate").clicked() {
                    if let Ok(r) = self.host.consolidation.run_consolidation() {
                        self.mem_status = format!(
                            "AutoDream: merged={} decayed={} links={} scenes={}",
                            r.duplicates_merged,
                            r.decayed_archived,
                            r.links_created,
                            r.scenes_rebuilt
                        );
                        self.set_notice(NoticeSeverity::Success, self.mem_status.clone());
                        self.cache.mark_dirty();
                    }
                }
                if ui.button("Export MEMORY.md").clicked() {
                    if let Ok(md) = self.host.memory.export_memory_markdown(false) {
                        let path = self.host.data_dir.join("MEMORY.md");
                        let _ = std::fs::write(&path, md);
                        self.mem_status = format!("Exported {}", path.display());
                        self.set_notice(NoticeSeverity::Success, self.mem_status.clone());
                    }
                }
            });
            if !self.mem_status.is_empty() {
                ui.add_space(4.0);
                ui.label(
                    RichText::new(&self.mem_status)
                        .size(12.0)
                        .color(p.accent_success_text),
                );
            }
        });

        // Option A Pending L2 Proposals (High-emphasis Amber card when non-empty)
        if !self.cache.pending_l2_proposals.is_empty() {
            ui.add_space(10.0);
            accent_card_frame(p, p.accent_amber_text).show(ui, |ui| {
                ui.label(
                    RichText::new(
                        "Pending Sensitive Private Memories (L2 · Confirmation Required)",
                    )
                    .size(14.0)
                    .strong()
                    .color(p.accent_amber_text),
                );
                ui.add_space(6.0);
                let proposals = self.cache.pending_l2_proposals.clone();
                let mut mutated = false;
                for prop in proposals {
                    egui::Frame::none()
                        .fill(p.surface_elevated)
                        .stroke(Stroke::new(1.0_f32, p.accent_amber_text))
                        .rounding(Rounding::same(8.0))
                        .inner_margin(Margin::same(10.0))
                        .show(ui, |ui| {
                            ui.label(
                                RichText::new(format!(
                                    "[L2 Encrypted Proposal] {}",
                                    prop.proposed_content
                                ))
                                .size(12.5)
                                .color(p.text_primary),
                            );
                            ui.horizontal_wrapped(|ui| {
                                if ui
                                    .add(primary_button("Approve (L2 Encrypted)", p))
                                    .clicked()
                                {
                                    let _ = self.host.extractor.approve_proposal(&prop.id);
                                    mutated = true;
                                }
                                if ui
                                    .add(danger_button("Reject & Block Re-learn", p))
                                    .clicked()
                                {
                                    let _ = self.host.extractor.reject_and_block_proposal(&prop.id);
                                    mutated = true;
                                }
                            });
                        });
                    ui.add_space(4.0);
                }
                if mutated {
                    self.cache.mark_dirty();
                }
            });
        }

        // Card 2: Add & Search Active Memories
        ui.add_space(10.0);
        card_frame(p).show(ui, |ui| {
            ui.label(
                RichText::new("Add & Recall Memories")
                    .size(14.5)
                    .strong()
                    .color(p.text_primary),
            );
            ui.add_space(4.0);
            ui.horizontal_wrapped(|ui| {
                let tier_labels = ["Auto", "L0 General", "L1 Preference", "L2 Private"];
                if ui
                    .button(format!("Tier: {}", tier_labels[self.mem_tier_idx]))
                    .clicked()
                {
                    self.mem_tier_idx = (self.mem_tier_idx + 1) % tier_labels.len();
                }
                let edit_w = (ui.available_width() - 120.0).max(160.0);
                let resp = ui.add(
                    egui::TextEdit::singleline(&mut self.mem_add_input)
                        .hint_text("Add personal fact or preference...")
                        .desired_width(edit_w),
                );
                let enter = resp.lost_focus() && ui.input(|i| i.key_pressed(Key::Enter));
                if (ui.add(primary_button("Add Memory", p)).clicked() || enter)
                    && !self.mem_add_input.trim().is_empty()
                {
                    let explicit = match self.mem_tier_idx {
                        1 => Some(MemorySensitivityTier::L0General),
                        2 => Some(MemorySensitivityTier::L1PersonalPreference),
                        3 => Some(MemorySensitivityTier::L2SensitivePrivate),
                        _ => None,
                    };
                    let _ = self.host.memory.add_or_evolve_memory(
                        &self.mem_add_input,
                        "preference",
                        "belief",
                        "",
                        explicit,
                        "memory_center_ui",
                        0.95,
                        0.85,
                    );
                    self.mem_add_input.clear();
                    self.cache.mark_dirty();
                }
            });

            ui.add_space(6.0);
            ui.horizontal(|ui| {
                let edit_w = (ui.available_width() - 100.0).max(160.0);
                let resp = ui.add(
                    egui::TextEdit::singleline(&mut self.mem_search_input)
                        .hint_text("4-Way RRF Recall Search...")
                        .desired_width(edit_w),
                );
                if resp.changed() {
                    self.cache.mem_query_dirty = true;
                    self.cache.mem_query_changed_at = Some(Instant::now());
                }
                let enter = resp.lost_focus() && ui.input(|i| i.key_pressed(Key::Enter));
                if ui.button("Recall").clicked() || enter {
                    self.run_memory_search_now();
                }
            });

            ui.add_space(6.0);
            if self.cache.memory_items.is_empty() {
                empty_state_frame(p).show(ui, |ui| {
                    ui.label(
                        RichText::new("No matching active memories found.")
                            .size(12.5)
                            .color(p.text_muted),
                    );
                });
            } else {
                let items = self.cache.memory_items.clone();
                let mut mutated = false;
                for m in items.iter().take(15) {
                    let text = self
                        .cache
                        .decrypted_memory_previews
                        .get(&m.id)
                        .cloned()
                        .unwrap_or_else(|| m.content.clone());
                    ui.horizontal_wrapped(|ui| {
                        ui.label(
                            RichText::new(format!("[{} | {}]", m.sensitivity_tier, m.category))
                                .size(11.5)
                                .strong()
                                .color(p.accent_cyan_text),
                        );
                        ui.label(RichText::new(text).size(13.0).color(p.text_primary));
                        if ui.add(subtle_danger_button("Forget & Block", p)).clicked() {
                            let _ = self.host.db.forget_memory_item(&m.id, true);
                            mutated = true;
                        }
                    });
                }
                if mutated {
                    self.cache.mark_dirty();
                }
            }
        });

        // Card 3: L3 Knowledge Vault (Masked input + Reveal toggle + auto-lock on tab switch)
        ui.add_space(10.0);
        card_frame(p).show(ui, |ui| {
            ui.horizontal_wrapped(|ui| {
                ui.label(
                    RichText::new("L3 Knowledge Vault (Zero Vectors · Never Auto-Recalled)")
                        .size(14.5)
                        .strong()
                        .color(p.text_primary),
                );
                if ui
                    .button(if self.vault_unlocked {
                        "Lock Vault"
                    } else {
                        "Unlock Vault"
                    })
                    .clicked()
                {
                    self.vault_unlocked = !self.vault_unlocked;
                }
            });
            ui.add_space(6.0);
            ui.horizontal_wrapped(|ui| {
                ui.label("Title:");
                ui.add(
                    egui::TextEdit::singleline(&mut self.vault_title_input)
                        .hint_text("e.g. Wi-Fi / Recovery Key")
                        .desired_width(150.0),
                );
                ui.label("Secret:");
                ui.add(
                    egui::TextEdit::singleline(&mut self.vault_secret_input)
                        .password(!self.vault_secret_reveal)
                        .hint_text("Masked L3 secret value")
                        .desired_width(170.0),
                );
                if ui
                    .button(if self.vault_secret_reveal {
                        "Hide"
                    } else {
                        "Reveal"
                    })
                    .clicked()
                {
                    self.vault_secret_reveal = !self.vault_secret_reveal;
                }
                if ui.add(primary_button("Store in Vault", p)).clicked()
                    && !self.vault_title_input.trim().is_empty()
                    && !self.vault_secret_input.trim().is_empty()
                {
                    if let Ok(entry) = self.host.crypto.create_vault_entry(
                        self.vault_title_input.trim(),
                        "private_secret",
                        self.vault_secret_input.trim(),
                    ) {
                        let _ = self.host.db.upsert_vault_entry(&entry);
                        self.vault_title_input.clear();
                        self.vault_secret_input.clear();
                        self.vault_secret_reveal = false;
                        self.set_notice(
                            NoticeSeverity::Success,
                            "Stored encrypted secret in L3 Knowledge Vault.",
                        );
                        self.cache.mark_dirty();
                    }
                }
            });
            ui.add_space(6.0);
            if self.cache.vault_entries.is_empty() {
                empty_state_frame(p).show(ui, |ui| {
                    ui.label(
                        RichText::new("No secrets locked in the L3 Vault.")
                            .size(12.5)
                            .color(p.text_muted),
                    );
                });
            } else {
                let entries = self.cache.vault_entries.clone();
                let mut mutated = false;
                for v in entries {
                    ui.horizontal_wrapped(|ui| {
                        let shown = if self.vault_unlocked {
                            self.host
                                .crypto
                                .decrypt_vault_entry(&v)
                                .unwrap_or_else(|| "<decrypt failed>".into())
                        } else {
                            "•••••••••••• (Locked)".into()
                        };
                        ui.label(
                            RichText::new(format!("{} : {}", v.title, shown))
                                .size(12.5)
                                .color(p.text_primary),
                        );
                        if ui.add(subtle_danger_button("Delete", p)).clicked() {
                            let _ = self.host.db.delete_vault_entry(&v.id);
                            mutated = true;
                        }
                    });
                }
                if mutated {
                    self.cache.mark_dirty();
                }
            }
        });
    }

    fn ui_privacy_tab(&mut self, ui: &mut egui::Ui, p: &ThemePalette) {
        // Card 1: Execution Profile & DPAPI Vault
        card_frame(p).show(ui, |ui| {
            ui.label(
                RichText::new("Execution Profile & Network Egress Gate")
                    .size(14.5)
                    .strong()
                    .color(p.text_primary),
            );
            ui.add_space(4.0);
            let mut profile_changed = false;
            ui.horizontal_wrapped(|ui| {
                let mut cfg = self.host.config.lock().unwrap();
                for (prof, label) in [
                    (ExecutionProfile::LocalOnly, "Local-Only (Zero Cloud)"),
                    (ExecutionProfile::Hybrid, "Hybrid (Redacted)"),
                    (ExecutionProfile::Cloud, "Cloud"),
                ] {
                    if ui
                        .selectable_value(&mut cfg.execution_profile, prof, label)
                        .changed()
                    {
                        profile_changed = true;
                    }
                }
            });
            if profile_changed {
                self.host.save_config();
                self.cache.mark_dirty();
            }

            ui.add_space(8.0);
            let health = &self.cache.vault_health;
            let health_color = if health.is_healthy {
                p.accent_success_text
            } else {
                p.accent_danger_text
            };
            ui.label(
                RichText::new(format!(
                    "Windows DPAPI Vault: {} ({} keys stored at {})",
                    if health.is_healthy {
                        "Healthy"
                    } else {
                        "Error"
                    },
                    health.stored_key_count,
                    health.vault_path
                ))
                .size(12.5)
                .color(health_color),
            );

            let key_choices = [
                secret_keys::ANTHROPIC_API_KEY,
                secret_keys::GEMINI_API_KEY,
                secret_keys::OPENAI_COMPAT_API_KEY,
                secret_keys::FEISHU_WEBHOOK_URL,
                secret_keys::SYNC_PASSPHRASE,
            ];
            ui.add_space(4.0);
            ui.horizontal_wrapped(|ui| {
                if ui
                    .button(format!("Key: {}", key_choices[self.secret_key_idx]))
                    .clicked()
                {
                    self.secret_key_idx = (self.secret_key_idx + 1) % key_choices.len();
                }
                ui.add(
                    egui::TextEdit::singleline(&mut self.secret_value_input)
                        .password(true)
                        .hint_text("Secret value (sealed via Windows DPAPI)...")
                        .desired_width(200.0),
                );
                if ui.add(primary_button("Seal in DPAPI Vault", p)).clicked()
                    && !self.secret_value_input.trim().is_empty()
                {
                    let key = key_choices[self.secret_key_idx];
                    let val = normalize_secret_input_for_vault(key, &self.secret_value_input);
                    self.host.secrets.set_secret(key, val);
                    self.secret_value_input.clear();
                    self.set_notice(
                        NoticeSeverity::Success,
                        "Secret sealed in Windows DPAPI secrets.vault.",
                    );
                    self.cache.mark_dirty();
                }
            });
        });

        // Card 2: Cross-Device E2EE Sync & Portable Backup (Wrapping layout — zero clipping at 760x520!)
        ui.add_space(10.0);
        card_frame(p).show(ui, |ui| {
            ui.label(
                RichText::new("Cross-Device E2EE Sync & Verified Portable Backup")
                    .size(14.5)
                    .strong()
                    .color(p.text_primary),
            );
            ui.add_space(4.0);
            let effective_e2ee_active = !self.sync_passphrase_input.trim().is_empty()
                || self.cache.vault_has_sync_passphrase;
            let (e2ee_bg, e2ee_fg, e2ee_text) = if effective_e2ee_active {
                (
                    p.pill_success_bg,
                    p.accent_success_text,
                    "Sync Security: AES-256-GCM E2EE ACTIVE (L0/L1/L2 encrypted; unencrypted peer envelopes strictly rejected)",
                )
            } else {
                (
                    p.pill_amber_bg,
                    p.accent_amber_text,
                    "Sync Security: PLAINTEXT MODE (L0 ONLY — L1/L2 excluded; enter or seal a passphrase to enable E2EE)",
                )
            };
            banner_frame(e2ee_bg, e2ee_fg).show(ui, |ui| {
                ui.label(RichText::new(e2ee_text).size(12.0).color(e2ee_fg));
            });

            ui.add_space(6.0);
            ui.horizontal_wrapped(|ui| {
                ui.label("Sync Folder:");
                let folder_w = (ui.available_width() - 10.0).clamp(180.0, 420.0);
                let resp = ui.add(
                    egui::TextEdit::singleline(&mut self.sync_folder_input)
                        .hint_text("Shared sync folder (e.g. OneDrive/AemeathSync)...")
                        .desired_width(folder_w),
                );
                if resp.changed() {
                    self.host.config.lock().unwrap().sync.sync_folder =
                        self.sync_folder_input.clone();
                }
            });
            ui.add_space(4.0);
            ui.horizontal_wrapped(|ui| {
                ui.label("E2EE Passphrase:");
                ui.add(
                    egui::TextEdit::singleline(&mut self.sync_passphrase_input)
                        .password(!self.sync_passphrase_reveal)
                        .hint_text("Optional override (or uses sealed DPAPI passphrase)")
                        .desired_width(190.0),
                );
                if ui
                    .button(if self.sync_passphrase_reveal {
                        "Hide"
                    } else {
                        "Reveal"
                    })
                    .clicked()
                {
                    self.sync_passphrase_reveal = !self.sync_passphrase_reveal;
                }
                if ui.add(primary_button("Sync Devices Now", p)).clicked()
                    && !self.sync_folder_input.trim().is_empty()
                {
                    let dev_id = self.host.device_profile.lock().unwrap().device_id.clone();
                    let dev_name = self.host.device_profile.lock().unwrap().device_name.clone();
                    let vault_sync_pass = self
                        .host
                        .secrets
                        .get_secret(secret_keys::SYNC_PASSPHRASE)
                        .filter(|s| !s.trim().is_empty());
                    let pass_owned =
                        resolve_gui_sync_passphrase(&self.sync_passphrase_input, vault_sync_pass);
                    self.host.save_config();
                    match self.host.sync_service.sync_now_with_name(
                        &PathBuf::from(self.sync_folder_input.trim()),
                        &dev_id,
                        &dev_name,
                        pass_owned.as_deref(),
                    ) {
                        Ok(r) => {
                            self.set_notice(
                                NoticeSeverity::Success,
                                format!(
                                    "Synced ({})! exported={} imported={} tombstones={} rejected_plain={} rejected_replay={}",
                                    if pass_owned.is_some() {
                                        "E2EE"
                                    } else {
                                        "L0-Plain"
                                    },
                                    r.exported_memories,
                                    r.imported_memories,
                                    r.imported_tombstones,
                                    r.rejected_unencrypted_envelopes,
                                    r.rejected_replayed_envelopes
                                ),
                            );
                            self.cache.mark_dirty();
                        }
                        Err(e) => {
                            self.set_notice(NoticeSeverity::Error, format!("Sync failed: {e}"))
                        }
                    }
                }
                if ui
                    .button("Export Portable Backup")
                    .on_hover_text("Export verified portable backup (excludes secrets.vault)")
                    .clicked()
                {
                    let target = self.host.data_dir.join(format!(
                        "backup-{}",
                        Utc::now().format("%Y%m%d-%H%M%S")
                    ));
                    match DataBackupService::export_backup(
                        &self.host.db,
                        &self.host.data_dir,
                        &target,
                    ) {
                        Ok(m) => self.set_notice(
                            NoticeSeverity::Success,
                            format!("Exported {} files to {}", m.files.len(), target.display()),
                        ),
                        Err(e) => {
                            self.set_notice(NoticeSeverity::Error, format!("Backup error: {e}"))
                        }
                    }
                }
            });
        });

        // Card 3: Plug-and-Play Device Plugins (Cached)
        ui.add_space(10.0);
        card_frame(p).show(ui, |ui| {
            ui.label(
                RichText::new("Plug-and-Play Device Plugins (device-profile.json)")
                    .size(14.5)
                    .strong()
                    .color(p.text_primary),
            );
            ui.add_space(4.0);
            let plugins = self.cache.plugins.clone();
            let mut mutated = false;
            for pl in plugins {
                let mut enabled = pl.enabled;
                if ui
                    .checkbox(&mut enabled, format!("{} — {}", pl.name, pl.description))
                    .changed()
                {
                    let mut prof = self.host.device_profile.lock().unwrap();
                    prof.set_plugin_enabled(&pl.id, enabled);
                    let _ = prof.save(&self.host.data_dir);
                    mutated = true;
                }
            }
            if mutated {
                self.cache.mark_dirty();
            }
        });

        // Card 4: Filterable Audit Log with semantic outcome coloring
        ui.add_space(10.0);
        card_frame(p).show(ui, |ui| {
            ui.horizontal_wrapped(|ui| {
                ui.label(
                    RichText::new("Recent Security & Action Audit Log")
                        .size(14.5)
                        .strong()
                        .color(p.text_primary),
                );
                for f in [
                    AuditFilter::All,
                    AuditFilter::Privacy,
                    AuditFilter::Memory,
                    AuditFilter::Approval,
                    AuditFilter::Sync,
                ] {
                    ui.selectable_value(&mut self.audit_filter, f, f.label());
                }
            });
            ui.add_space(4.0);
            let filtered: Vec<&AuditLogEntry> = self
                .cache
                .audit_logs
                .iter()
                .filter(|a| self.audit_filter.matches(a))
                .take(20)
                .collect();
            if filtered.is_empty() {
                empty_state_frame(p).show(ui, |ui| {
                    ui.label(
                        RichText::new("No audit entries match the selected filter.")
                            .size(12.5)
                            .color(p.text_muted),
                    );
                });
            } else {
                for a in filtered {
                    let out_low = a.outcome.to_lowercase();
                    let out_color = if out_low.contains("block")
                        || out_low.contains("fail")
                        || out_low.contains("reject")
                        || out_low.contains("err")
                    {
                        p.accent_danger_text
                    } else if out_low.contains("redact")
                        || out_low.contains("queue")
                        || out_low.contains("pend")
                    {
                        p.accent_amber_text
                    } else {
                        p.accent_success_text
                    };
                    ui.horizontal_wrapped(|ui| {
                        ui.label(
                            RichText::new(format!(
                                "[{}] {}/{}",
                                format_utc_to_local_readable(&a.timestamp_utc),
                                a.category,
                                a.action
                            ))
                            .monospace()
                            .size(12.0)
                            .color(p.text_secondary),
                        );
                        ui.label(
                            RichText::new(&a.outcome)
                                .monospace()
                                .size(12.0)
                                .strong()
                                .color(out_color),
                        );
                        if !a.details.is_empty() {
                            ui.label(
                                RichText::new(&a.details)
                                    .monospace()
                                    .size(12.0)
                                    .color(p.text_muted),
                            );
                        }
                    });
                }
            }
        });
    }

    fn ui_quick_palette_modal(
        &mut self,
        ctx: &egui::Context,
        p: &ThemePalette,
        cfg_snap: &AppConfig,
    ) {
        let mut open = self.show_quick_palette;
        egui::Window::new("Quick Command Palette (Ctrl+K)")
            .open(&mut open)
            .collapsible(false)
            .resizable(false)
            .anchor(egui::Align2::CENTER_TOP, egui::vec2(0.0, 72.0))
            .default_width(540.0)
            .max_width(540.0)
            .show(ctx, |ui| {
                ui.horizontal(|ui| {
                    let edit_w = (ui.available_width() - 80.0).max(200.0);
                    let resp = ui.add(
                        egui::TextEdit::singleline(&mut self.quick_palette_input)
                            .hint_text(
                                "Type a command or ask Aemeath (daily brief / /kb <q> / remind me in 15m...)",
                            )
                            .desired_width(edit_w),
                    );
                    if self.quick_palette_just_opened {
                        resp.request_focus();
                        self.quick_palette_just_opened = false;
                    }
                    let enter = resp.lost_focus() && ui.input(|i| i.key_pressed(Key::Enter));
                    if (ui.add(primary_button("Run", p)).clicked() || enter)
                        && !self.quick_palette_input.trim().is_empty()
                    {
                        let cmd = std::mem::take(&mut self.quick_palette_input);
                        self.quick_palette_result = format!("Dispatched to Conversation: {cmd}");
                        self.submit_chat_prompt(cmd);
                        self.switch_tab(NavTab::Conversation);
                    }
                });

                if !self.quick_palette_result.is_empty() {
                    ui.add_space(6.0);
                    ui.label(
                        RichText::new(&self.quick_palette_result)
                            .size(12.5)
                            .color(p.accent_cyan_text),
                    );
                }

                ui.add_space(6.0);
                ui.separator();
                ui.horizontal_wrapped(|ui| {
                    ui.label(
                        RichText::new(format!("[{}]", format_provider_status_pill(cfg_snap)))
                            .size(11.5)
                            .color(p.accent_cyan_text),
                    );
                    if cfg_snap.work_mode {
                        ui.label(
                            RichText::new("[Work Mode]")
                                .size(11.5)
                                .color(p.accent_amber_text),
                        );
                    }
                    if self.cache.active_thread_is_incognito {
                        ui.label(
                            RichText::new("[Incognito]")
                                .size(11.5)
                                .color(p.accent_incognito_text),
                        );
                    }
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        ui.label(
                            RichText::new("Esc to dismiss")
                                .size(11.5)
                                .color(p.text_muted),
                        );
                    });
                });
            });
        self.show_quick_palette = open;
    }

    fn ui_stats_modal(&mut self, ctx: &egui::Context, p: &ThemePalette) {
        let mut open = self.show_stats;
        egui::Window::new("Aemeath Companion Stats")
            .open(&mut open)
            .collapsible(false)
            .show(ctx, |ui| {
                let st = self.host.stats.lock().unwrap().clone();
                ui.label(format!("Mood: {:.0} / 100", st.mood));
                ui.add(
                    egui::ProgressBar::new((st.mood / 100.0) as f32).fill(p.accent_primary_fill),
                );
                ui.label(format!("Energy: {:.0} / 100", st.energy));
                ui.add(
                    egui::ProgressBar::new((st.energy / 100.0) as f32).fill(p.accent_success_text),
                );
                ui.label(format!("Affection: {:.0} / 100", st.affection));
                ui.add(
                    egui::ProgressBar::new((st.affection / 100.0) as f32).fill(p.accent_pink_text),
                );
                ui.separator();
                ui.label(
                    RichText::new(format!(
                        "Days: {} | Chats: {} | Pets: {} | Songs: {} | Planes: {}",
                        st.days_together,
                        st.total_chats,
                        st.total_pets,
                        st.total_songs,
                        st.total_planes
                    ))
                    .size(12.0)
                    .color(p.text_secondary),
                );
                ui.add_space(6.0);
                if ui
                    .add(primary_button("Feed Aemeath (+Energy/+Mood)", p))
                    .clicked()
                {
                    self.host.stats.lock().unwrap().record_feed();
                    self.host.save_stats();
                }
            });
        self.show_stats = open;
    }

    fn ui_settings_modal(&mut self, ctx: &egui::Context, p: &ThemePalette) {
        let mut open = self.show_settings;
        let mut apply_theme_setting: Option<String> = None;
        let mut save_clicked = false;

        egui::Window::new("Settings (Zero-Secret config.json · Ctrl+,)")
            .open(&mut open)
            .collapsible(false)
            .default_width(480.0)
            .show(ctx, |ui| {
                let mut cfg = self.host.config.lock().unwrap();
                ui.label(
                    RichText::new("Appearance")
                        .size(14.0)
                        .strong()
                        .color(p.accent_cyan_text),
                );
                ui.horizontal_wrapped(|ui| {
                    ui.label("Theme:");
                    for (val, label) in [
                        ("dark", "Dark (Starlight Night)"),
                        ("light", "Light (Holo Daylight)"),
                        ("system", "Follow System"),
                    ] {
                        if ui
                            .selectable_value(&mut cfg.theme, val.to_string(), label)
                            .changed()
                        {
                            apply_theme_setting = Some(cfg.theme.clone());
                        }
                    }
                });
                ui.checkbox(&mut cfg.reduce_motion, "Reduce Motion (Accessibility)");

                ui.separator();
                ui.label(
                    RichText::new("AI & Companion")
                        .size(14.0)
                        .strong()
                        .color(p.accent_cyan_text),
                );
                ui.horizontal_wrapped(|ui| {
                    ui.label("AI Provider:");
                    for prov in ["ollama", "claude", "gemini", "openai_compat", "proxy"] {
                        ui.selectable_value(&mut cfg.ai_provider, prov.to_string(), prov);
                    }
                });
                ui.horizontal_wrapped(|ui| {
                    ui.label("Persona Preset:");
                    for preset in [
                        "aemeath_companion",
                        "aemeath_work",
                        "concise_coder",
                        "custom",
                    ] {
                        ui.selectable_value(&mut cfg.persona.preset, preset.to_string(), preset);
                    }
                });
                ui.horizontal(|ui| {
                    ui.label("Ollama URL:");
                    ui.text_edit_singleline(&mut cfg.ollama_base_url);
                });
                ui.horizontal(|ui| {
                    ui.label("Ollama Chat Model:");
                    ui.text_edit_singleline(&mut cfg.ollama_chat_model);
                });
                ui.checkbox(&mut cfg.tts.enabled, "Enable TTS Voice Output");
                ui.checkbox(&mut cfg.vision.enabled, "Enable Opt-In Screen Awareness");
                // Guardrail §5.5: explicit fullscreen copy (default: off, never hides pet)
                ui.checkbox(
                    &mut cfg.vision.skip_fullscreen,
                    "Defer reminder popups / screen capture during fullscreen apps (never hides pet)",
                );
                ui.checkbox(
                    &mut cfg.keep_pet_above_fullscreen,
                    "Keep pet visible above borderless fullscreen games & video",
                );
                ui.checkbox(
                    &mut cfg.auto_click_through_in_fullscreen,
                    "Auto click-through in fullscreen games (pet stays visible)",
                );
                ui.checkbox(&mut cfg.enable_window_perching, "Enable Window Title-Bar Perching");
                ui.checkbox(
                    &mut cfg.enable_coding_companion_reactions,
                    "Enable Coding Companion Laptop Reactions",
                );
                ui.checkbox(&mut cfg.enable_shutdown_wave, "Play Wave Goodbye Before Hide/Quit");
                ui.checkbox(
                    &mut cfg.enable_weather_reactions,
                    "Enable Opt-In Weather Umbrella Reactions",
                );
                ui.checkbox(&mut cfg.black_cat_enabled, "Enable Black Cat Companion");
                ui.add_space(6.0);
                if ui.add(primary_button("Save Settings", p)).clicked() {
                    save_clicked = true;
                }
            });

        if let Some(setting) = apply_theme_setting {
            let resolved = ThemeMode::resolve(&setting, ctx.system_theme());
            self.set_theme_mode(ctx, resolved, false);
            self.host.save_config();
        }
        if save_clicked {
            self.host.save_config();
            self.set_notice(NoticeSeverity::Success, "Saved config.json cleanly.");
            self.cache.mark_dirty();
        }
        self.show_settings = open;
    }
}

/// Computes idle frame-pacing interval: 33ms ONLY when desktop pet is enabled;
/// 1000ms idle tick in Work Mode (`pet_enabled == false`), cutting idle wakeups by >95%.
pub(crate) fn compute_repaint_interval(
    pet_enabled: bool,
    chat_busy: bool,
    has_pending_debounce: bool,
    self_test_mode: bool,
) -> Duration {
    if self_test_mode {
        Duration::from_millis(5)
    } else if pet_enabled {
        Duration::from_millis(33)
    } else if chat_busy {
        Duration::from_millis(120)
    } else if has_pending_debounce {
        Duration::from_millis(260)
    } else {
        Duration::from_millis(1000)
    }
}

/// Formats an ISO-8601 UTC timestamp into local readable `YYYY-MM-DD HH:mm`.
pub(crate) fn format_utc_to_local_readable(utc_iso: &str) -> String {
    DateTime::parse_from_rfc3339(utc_iso.trim())
        .map(|dt| {
            dt.with_timezone(&Local)
                .format("%Y-%m-%d %H:%M")
                .to_string()
        })
        .unwrap_or_else(|_| utc_iso.to_string())
}

/// Returns `true` if `utc_iso` parses as a valid RFC 3339 timestamp earlier than `now_utc`.
pub(crate) fn is_utc_overdue(utc_iso: &str, now_utc: DateTime<Utc>) -> bool {
    DateTime::parse_from_rfc3339(utc_iso.trim())
        .map(|dt| dt.with_timezone(&Utc) < now_utc)
        .unwrap_or(false)
}

/// Formats Execution Profile + effective provider label honoring real LocalOnly boundaries.
pub(crate) fn format_provider_status_pill(cfg: &AppConfig) -> String {
    let prov = cfg.ai_provider.trim().to_lowercase();
    match cfg.execution_profile {
        ExecutionProfile::LocalOnly => {
            if prov == "ollama" && is_true_local_ollama_destination(cfg) {
                format!("Local-Only · Ollama {}", cfg.ollama_chat_model)
            } else if prov == "local" || prov == "offline" {
                "Local-Only · Rule/FTS5".to_string()
            } else {
                "Local-Only · Offline (Cloud Blocked)".to_string()
            }
        }
        ExecutionProfile::Hybrid => format!("Hybrid · {} (Redacted)", cfg.ai_provider),
        ExecutionProfile::Cloud => format!("Cloud · {}", cfg.ai_provider),
    }
}

/// Atomically toggles Work PC Mode (`apply_work_mode` + `apply_work_preset`) vs Home Mode
/// (`apply_home_mode` + `apply_home_preset`) and persists both `config.json` and `device-profile.json`.
pub(crate) fn toggle_work_mode_atomic(host: &AppHost) -> bool {
    let new_work_mode = {
        let mut cfg = host.config.lock().unwrap();
        let mut prof = host.device_profile.lock().unwrap();
        if cfg.work_mode {
            cfg.apply_home_mode();
            prof.apply_home_preset();
        } else {
            cfg.apply_work_mode();
            prof.apply_work_preset();
        }
        cfg.work_mode
    };
    host.save_config();
    host.save_device_profile();
    new_work_mode
}

/// Toggles the active thread's `is_incognito` flag in SQLite (V8.1.1 per-message semantics).
pub(crate) fn toggle_active_thread_incognito(
    host: &AppHost,
    thread_id: &str,
) -> anyhow::Result<bool> {
    let current = host
        .db
        .get_thread(thread_id)?
        .map(|t| t.is_incognito)
        .unwrap_or(false);
    let next = !current;
    host.db.set_thread_incognito(thread_id, next)?;
    Ok(next)
}

/// P1-01: Preserve exact leading/trailing whitespace for `SYNC_PASSPHRASE` (matching `sync.rs`
/// and WPF `SettingsWindow.xaml.cs`), while trimming API keys / webhook URLs.
pub(crate) fn normalize_secret_input_for_vault<'a>(key: &str, raw: &'a str) -> &'a str {
    if key == secret_keys::SYNC_PASSPHRASE {
        raw
    } else {
        raw.trim()
    }
}

/// P1-01: Selects the effective E2EE sync passphrase without trimming leading/trailing
/// whitespace from non-empty inputs (matching `sync.rs` and WPF `SettingsWindow.xaml.cs`).
pub(crate) fn resolve_gui_sync_passphrase(
    input: &str,
    vault_pass: Option<String>,
) -> Option<String> {
    if !input.trim().is_empty() {
        Some(input.to_string())
    } else {
        vault_pass.filter(|s| !s.trim().is_empty())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use tempfile::tempdir;

    #[test]
    fn v811_p1_01_gui_preserves_sync_passphrase_whitespace() {
        let spaced = "  pass-with-spaces-2026  ";
        assert_eq!(
            normalize_secret_input_for_vault(secret_keys::SYNC_PASSPHRASE, spaced),
            spaced,
            "Vault save for SYNC_PASSPHRASE must preserve leading/trailing whitespace!"
        );
        assert_eq!(
            normalize_secret_input_for_vault(secret_keys::ANTHROPIC_API_KEY, "  sk-ant-123  "),
            "sk-ant-123"
        );
        assert_eq!(
            resolve_gui_sync_passphrase(spaced, None).as_deref(),
            Some(spaced),
            "Sync Now input must preserve leading/trailing whitespace!"
        );
        assert_eq!(
            resolve_gui_sync_passphrase("   ", Some(spaced.to_string())).as_deref(),
            Some(spaced),
            "Whitespace-only input falls back to vault passphrase without trimming it!"
        );
        assert_eq!(resolve_gui_sync_passphrase("   ", None), None);
    }

    #[test]
    fn idle_frame_pacing_drops_to_1hz_when_pet_is_off() {
        assert_eq!(
            compute_repaint_interval(true, false, false, false),
            Duration::from_millis(33)
        );
        assert_eq!(
            compute_repaint_interval(false, false, false, false),
            Duration::from_millis(1000)
        );
        assert_eq!(
            compute_repaint_interval(false, true, false, false),
            Duration::from_millis(120)
        );
        assert_eq!(
            compute_repaint_interval(false, false, true, false),
            Duration::from_millis(260)
        );
    }

    #[test]
    fn reminder_utc_timestamp_formats_to_local_readable_and_detects_overdue() {
        let formatted = format_utc_to_local_readable("2026-12-06T12:30:00Z");
        assert_eq!(
            formatted.len(),
            16,
            "Expected YYYY-MM-DD HH:mm, got {formatted}"
        );
        assert!(formatted.contains('-'));
        assert!(formatted.contains(':'));
        assert!(!formatted.contains('T'));
        assert!(!formatted.ends_with('Z'));

        let now = DateTime::parse_from_rfc3339("2026-12-06T12:00:00Z")
            .unwrap()
            .with_timezone(&Utc);
        assert!(is_utc_overdue("2026-12-06T11:59:00Z", now));
        assert!(!is_utc_overdue("2026-12-06T12:05:00Z", now));
    }

    #[test]
    fn provider_status_pill_reflects_local_only_boundary() {
        let mut cfg = AppConfig {
            execution_profile: ExecutionProfile::LocalOnly,
            ai_provider: "ollama".into(),
            ollama_base_url: "http://127.0.0.1:11434".into(),
            ..Default::default()
        };
        assert!(format_provider_status_pill(&cfg).contains("Local-Only · Ollama"));

        cfg.ai_provider = "claude".into();
        assert!(format_provider_status_pill(&cfg).contains("Cloud Blocked"));

        cfg.execution_profile = ExecutionProfile::Hybrid;
        assert!(format_provider_status_pill(&cfg).contains("Hybrid · claude"));
    }

    #[test]
    fn gui_cached_tab_data_incognito_work_mode_and_dual_theme_render() {
        let dir = tempdir().unwrap();
        let host = AppHost::initialize(Some(dir.path()), true).unwrap();
        let rt = Arc::new(tokio::runtime::Runtime::new().unwrap());
        let ctx = egui::Context::default();

        let mut app = AemeathGuiApp::from_ctx(&ctx, host.clone(), rt, false, Instant::now());

        // 1. Verify CachedTabData does NOT re-query SQLite on subsequent frames within 1s when clean
        let initial_refreshes = app.cache.refresh_count;
        app.maybe_refresh_cache();
        app.maybe_refresh_cache();
        assert_eq!(
            app.cache.refresh_count, initial_refreshes,
            "Clean CachedTabData must not re-query SQLite on every frame!"
        );

        // 2. Verify atomic Work Mode toggle persists config + device profile & disables pet/black_cat/vision
        assert!(toggle_work_mode_atomic(&host));
        {
            let cfg = host.config.lock().unwrap();
            let prof = host.device_profile.lock().unwrap();
            assert!(cfg.work_mode);
            assert!(!cfg.pet_enabled);
            assert!(!cfg.black_cat_enabled);
            assert!(!cfg.proactive_chatter_enabled);
            assert!(!cfg.vision.enabled);
            assert_eq!(prof.mode, "work");
            assert!(!prof.is_plugin_enabled("builtin-activity-tracker"));
            assert!(prof.is_plugin_enabled("feishu-assistant"));
        }
        assert!(!toggle_work_mode_atomic(&host));
        assert!(host.config.lock().unwrap().pet_enabled);

        // 3. Verify Incognito toggle updates SQLite thread state & cache reflects it
        assert!(toggle_active_thread_incognito(&host, &app.active_thread_id).unwrap());
        app.cache.mark_dirty();
        app.maybe_refresh_cache();
        assert!(app.cache.active_thread_is_incognito);
        assert!(!toggle_active_thread_incognito(&host, &app.active_thread_id).unwrap());
        app.cache.mark_dirty();
        app.maybe_refresh_cache();
        assert!(!app.cache.active_thread_is_incognito);

        // 4. Verify switching away from Memory tab auto-locks L3 vault preview
        app.switch_tab(NavTab::Memory);
        app.vault_unlocked = true;
        app.switch_tab(NavTab::Today);
        assert!(!app.vault_unlocked);

        // 5. Render ALL 6 tabs in BOTH Dark and Light themes at 760x520 min window size cleanly!
        let raw_input = egui::RawInput {
            screen_rect: Some(egui::Rect::from_min_size(
                egui::Pos2::ZERO,
                egui::vec2(760.0, 520.0),
            )),
            ..Default::default()
        };
        for mode in [ThemeMode::Dark, ThemeMode::Light] {
            app.set_theme_mode(&ctx, mode, false);
            for tab in NavTab::ALL {
                app.switch_tab(tab);
                let _ = ctx.run(raw_input.clone(), |c| {
                    app.render_ui(c);
                });
            }
        }
        // Verify zero redundant per-frame KB searches when search input is empty
        assert_eq!(app.cache.kb_search_count, 0);

        // 6. Verify KB search runs ONLY when triggered/debounced, NOT on every frame while query stays populated
        let kb_dir = dir.path().join("kb");
        std::fs::create_dir_all(&kb_dir).unwrap();
        std::fs::write(
            kb_dir.join("starlight.md"),
            "# Starlight Holo\nStarlight Holo uses WCAG 2.2 AA verified palettes.\n",
        )
        .unwrap();
        host.rag.index_folder(&kb_dir, Some("TestDocs")).unwrap();
        app.switch_tab(NavTab::Knowledge);
        app.kb_search_input = "Starlight Holo".to_string();
        app.run_kb_search_now();
        assert_eq!(app.cache.kb_search_count, 1);
        assert_eq!(app.cache.kb_search_hits.len(), 1);
        // Render 5 consecutive frames with non-empty kb_search_input: search_count MUST remain 1!
        for _ in 0..5 {
            let _ = ctx.run(raw_input.clone(), |c| {
                app.render_ui(c);
            });
        }
        assert_eq!(
            app.cache.kb_search_count, 1,
            "Knowledge tab must NOT invoke rag.search_sync on every frame!"
        );
    }

    #[test]
    fn gui_pet_bidirectional_sync_celebrate_and_wave_goodbye_lifecycle() {
        let dir = tempdir().unwrap();
        let host = AppHost::initialize(Some(dir.path()), true).unwrap();
        let rt = Arc::new(tokio::runtime::Runtime::new().unwrap());
        let ctx = egui::Context::default();

        let mut app = AemeathGuiApp::from_ctx(&ctx, host.clone(), rt, false, Instant::now());

        // 1. Default fullscreen safeguard: keep_pet_above_fullscreen == true, pet_enabled == true
        assert!(host.config.lock().unwrap().keep_pet_above_fullscreen);
        assert!(host.config.lock().unwrap().pet_enabled);

        // 2. External MCP mutation of `*host.pet_state` syncs into BehaviorEngine + AnimationEngine
        *host.pet_state.lock().unwrap() = PetState::IdolDance;
        app.step_pet_simulation(0.016, None);
        assert_eq!(app.behavior.state, PetState::IdolDance);
        assert_eq!(app.anim.current_state, PetState::IdolDance);

        // 3. Task/Reminder completion triggers Celebrate + 5 confetti particles when pet is enabled
        app.trigger_celebrate("任务完成啦！★");
        assert_eq!(app.behavior.state, PetState::Celebrate);
        assert_eq!(*host.pet_state.lock().unwrap(), PetState::Celebrate);
        assert!(app.particles.particles.iter().any(|p| p.glyph == "★"));

        // 4. WaveGoodbye farewell plays first when pet_enabled && enable_shutdown_wave
        app.request_pet_farewell(PendingFarewellAction::HidePetOnly, None);
        assert_eq!(app.behavior.state, PetState::WaveGoodbye);
        assert!(app.pending_farewell.is_some());
        assert!(host.config.lock().unwrap().pet_enabled);

        // Second click during WaveGoodbye skips straight to immediate hide
        app.request_pet_farewell(PendingFarewellAction::HidePetOnly, None);
        assert!(app.pending_farewell.is_none());
        assert!(!host.config.lock().unwrap().pet_enabled);

        // 5. Work Mode / Pet-Off safety: trigger_celebrate is a clean no-op when !pet_enabled
        app.trigger_celebrate("Should no-op while pet is hidden");
        assert_eq!(app.behavior.state, PetState::Idle);

        // 6. Disabling enable_shutdown_wave skips WaveGoodbye immediately when hiding pet
        {
            let mut c = host.config.lock().unwrap();
            c.pet_enabled = true;
            c.enable_shutdown_wave = false;
        }
        app.request_pet_farewell(PendingFarewellAction::HidePetOnly, None);
        assert!(app.pending_farewell.is_none());
        assert!(!host.config.lock().unwrap().pet_enabled);
        assert_eq!(app.behavior.state, PetState::Idle);
    }
}
