use crate::runtime_host::{current_process_memory, AppHost};
use aemeath_ai::AgentInvokeRequest;
use aemeath_core::{
    resolve_sprites_directory, secret_keys, DataBackupService, ExecutionProfile,
    MemorySensitivityTier, PetState,
};
use aemeath_engine::{
    current_time_greeting, AnimationEngine, BehaviorEngine, CatBehaviorEngine, GlitchEffect,
    PaperPlane, ParticleSystem, PhysicsEngine,
};
use aemeath_runtime::IntegrationPluginService;
use egui::{
    Color32, ColorImage, RichText, TextureHandle, TextureOptions, ViewportBuilder, ViewportId,
};
use std::path::PathBuf;
use std::sync::{Arc, Mutex};
use std::time::Instant;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum NavTab {
    Today,
    Conversation,
    Knowledge,
    Tasks,
    Memory,
    Privacy,
}

pub struct AemeathGuiApp {
    host: Arc<AppHost>,
    rt: Arc<tokio::runtime::Runtime>,
    active_tab: NavTab,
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
    // Today tab inputs
    reminder_input: String,
    ics_path_input: String,
    planner_output: String,
    // Conversation tab
    active_thread_id: String,
    chat_input: String,
    chat_busy: Arc<Mutex<bool>>,
    // Knowledge tab
    kb_folder_input: String,
    kb_search_input: String,
    kb_status: String,
    // Tasks tab
    note_title_input: String,
    note_body_input: String,
    // Memory tab
    mem_add_input: String,
    mem_tier_idx: usize, // 0=Auto, 1=L0, 2=L1, 3=L2
    mem_search_input: String,
    vault_title_input: String,
    vault_secret_input: String,
    vault_unlocked: bool,
    mem_status: String,
    // Privacy & Settings
    secret_key_idx: usize,
    secret_value_input: String,
    sync_folder_input: String,
    sync_passphrase_input: String,
    status_banner: String,
    // Modals
    show_settings: bool,
    show_stats: bool,
    // Self-test automation
    self_test_mode: bool,
    self_test_frames: usize,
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
        install_cjk_fonts(&cc.egui_ctx);
        apply_wcag_dark_theme(&cc.egui_ctx);

        let sprites = resolve_sprites_directory();
        let sync_folder_input = host.config.lock().unwrap().sync.sync_folder.clone();

        Self {
            host,
            rt,
            active_tab: NavTab::Today,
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
            reminder_input: String::new(),
            ics_path_input: String::new(),
            planner_output: String::new(),
            active_thread_id: "default".to_string(),
            chat_input: String::new(),
            chat_busy: Arc::new(Mutex::new(false)),
            kb_folder_input: String::new(),
            kb_search_input: String::new(),
            kb_status: String::new(),
            note_title_input: String::new(),
            note_body_input: String::new(),
            mem_add_input: String::new(),
            mem_tier_idx: 0,
            mem_search_input: String::new(),
            vault_title_input: String::new(),
            vault_secret_input: String::new(),
            vault_unlocked: false,
            mem_status: String::new(),
            secret_key_idx: 0,
            secret_value_input: String::new(),
            sync_folder_input,
            sync_passphrase_input: String::new(),
            status_banner: "Aemeath Pure-Rust Engine Ready (Schema v8 · Zero Python · Zero .NET)"
                .into(),
            show_settings: false,
            show_stats: false,
            self_test_mode,
            self_test_frames: 0,
            boot_instant,
        }
    }

    fn step_pet_simulation(&mut self, dt: f64) {
        let mut stats = self.host.stats.lock().unwrap();
        if let Some(next) = self.behavior.tick(dt, &stats) {
            self.anim.set_state(next);
            *self.host.pet_state.lock().unwrap() = next;
            if next == PetState::Sing {
                stats.total_songs += 1;
                self.particles.spawn(90.0, 40.0, "♪");
            } else if next == PetState::PaperPlane {
                stats.total_planes += 1;
                self.plane.launch(90.0, 80.0, true);
            }
        }
        drop(stats);

        let _ = self.physics.step(self.behavior.state, dt);
        self.particles.step(dt);
        let _ = self.plane.step(dt, 180.0);
        self.glitch.step(dt);
        self.cat.step_follow(self.physics.x, self.physics.y);
    }

    fn render_pet_viewport(&mut self, ctx: &egui::Context) {
        let pet_enabled = self.host.config.lock().unwrap().pet_enabled;
        if !pet_enabled {
            return;
        }

        let dt = self
            .last_frame_time
            .elapsed()
            .as_secs_f64()
            .clamp(0.001, 0.05);
        self.step_pet_simulation(dt);

        if let Some((frame, mirror)) = self.anim.tick_and_current_frame(dt) {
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

        let vp_id = ViewportId::from_hash_of("aemeath_pet_overlay");
        let builder = ViewportBuilder::default()
            .with_title("Aemeath Pet")
            .with_inner_size([210.0, 230.0])
            .with_decorations(false)
            .with_transparent(true)
            .with_always_on_top()
            .with_taskbar(false);

        ctx.show_viewport_immediate(vp_id, builder, |pet_ctx, _class| {
            let frame = egui::Frame::none().fill(Color32::TRANSPARENT);
            egui::CentralPanel::default()
                .frame(frame)
                .show(pet_ctx, |ui| {
                    if !self.speech_bubble.is_empty() {
                        egui::Frame::none()
                            .fill(Color32::from_rgba_unmultiplied(24, 28, 40, 225))
                            .rounding(8.0)
                            .inner_margin(6.0)
                            .show(ui, |ui| {
                                ui.label(
                                    RichText::new(&self.speech_bubble)
                                        .size(11.5)
                                        .color(Color32::from_rgb(236, 240, 250)),
                                );
                            });
                    }

                    if let Some(tex) = &self.pet_texture {
                        let resp = ui.add(
                            egui::Image::new(tex)
                                .fit_to_exact_size(egui::vec2(170.0, 170.0))
                                .sense(egui::Sense::click_and_drag()),
                        );
                        if resp.clicked() {
                            let mut st = self.host.stats.lock().unwrap();
                            st.record_pet();
                            self.behavior.transition_to(PetState::Wave, 2.5);
                            self.anim.set_state(PetState::Wave);
                            self.speech_bubble = "嘿嘿，我在呢！".to_string();
                            self.particles.spawn(85.0, 30.0, "♥");
                        }
                        if resp.dragged() {
                            pet_ctx.send_viewport_cmd(egui::ViewportCommand::StartDrag);
                            self.behavior.transition_to(PetState::Drag, 1.0);
                        }
                        if resp.drag_stopped() {
                            self.behavior.transition_to(PetState::Landing, 1.5);
                            self.anim.set_state(PetState::Landing);
                        }
                        resp.context_menu(|ui| {
                            if ui.button("Wave / 打招呼").clicked() {
                                self.behavior.transition_to(PetState::Wave, 2.5);
                                self.anim.set_state(PetState::Wave);
                                ui.close_menu();
                            }
                            if ui.button("Sing / 听歌").clicked() {
                                self.behavior.transition_to(PetState::Sing, 8.0);
                                self.anim.set_state(PetState::Sing);
                                ui.close_menu();
                            }
                            if ui.button("Glitch / 故障特效").clicked() {
                                self.glitch.trigger(0.6);
                                ui.close_menu();
                            }
                            if ui.button("Work Mode (Hide Pet / 关闭桌宠)").clicked() {
                                self.host.config.lock().unwrap().apply_work_mode();
                                self.host.save_config();
                                ui.close_menu();
                            }
                        });
                    } else {
                        ui.label(
                            RichText::new("✦ Aemeath").color(Color32::from_rgb(180, 170, 255)),
                        );
                    }
                });
        });
    }
}

impl eframe::App for AemeathGuiApp {
    fn update(&mut self, ctx: &egui::Context, _frame: &mut eframe::Frame) {
        self.render_pet_viewport(ctx);
        self.last_frame_time = Instant::now();

        // Automated live GUI self-test exercises all 6 tabs and reports real telemetry
        if self.self_test_mode {
            let tabs = [
                NavTab::Today,
                NavTab::Conversation,
                NavTab::Knowledge,
                NavTab::Tasks,
                NavTab::Memory,
                NavTab::Privacy,
            ];
            self.active_tab = tabs[self.self_test_frames % tabs.len()];
            self.self_test_frames += 1;
            if self.self_test_frames >= 12 {
                let mem = current_process_memory();
                let report = serde_json::json!({
                    "gui_self_test": "PASS",
                    "tabs_rendered": 6,
                    "frames_rendered": self.self_test_frames,
                    "startup_to_first_12_frames_ms": (self.boot_instant.elapsed().as_secs_f64() * 1000.0 * 100.0).round() / 100.0,
                    "working_set_mb": (mem.working_set_mb * 100.0).round() / 100.0,
                    "private_bytes_mb": (mem.private_bytes_mb * 100.0).round() / 100.0,
                    "pet_sprites_cached": self.anim.cached_gif_count()
                });
                println!("GUI_SELF_TEST_JSON:{report}");
                ctx.send_viewport_cmd(egui::ViewportCommand::Close);
            }
        }

        // Top Bar
        egui::TopBottomPanel::top("top_bar").show(ctx, |ui| {
            ui.horizontal(|ui| {
                ui.heading(
                    RichText::new("✦ Aemeath Command Center (Rust)")
                        .color(Color32::from_rgb(175, 162, 255)),
                );
                ui.separator();

                let (work_mode, pet_enabled) = {
                    let c = self.host.config.lock().unwrap();
                    (c.work_mode, c.pet_enabled)
                };
                if ui
                    .selectable_label(
                        work_mode,
                        if work_mode {
                            "Work Mode (Pet Off)"
                        } else {
                            "Home Mode (Pet On)"
                        },
                    )
                    .clicked()
                {
                    let mut c = self.host.config.lock().unwrap();
                    let mut p = self.host.device_profile.lock().unwrap();
                    if c.work_mode {
                        c.apply_home_mode();
                        p.apply_home_preset();
                        self.status_banner = "Switched to Home Companion Mode (Pet Enabled)".into();
                    } else {
                        c.apply_work_mode();
                        p.apply_work_preset();
                        self.status_banner =
                            "Switched to Work PC Mode (Pet & Capture Off; Planner/Feishu Active)"
                                .into();
                    }
                    drop(c);
                    drop(p);
                    self.host.save_config();
                    self.host.save_device_profile();
                }

                if ui
                    .button(if pet_enabled { "Hide Pet" } else { "Show Pet" })
                    .clicked()
                {
                    let mut c = self.host.config.lock().unwrap();
                    c.pet_enabled = !c.pet_enabled;
                    drop(c);
                    self.host.save_config();
                }
                if ui.button("Stats").clicked() {
                    self.show_stats = !self.show_stats;
                }
                if ui.button("Settings").clicked() {
                    self.show_settings = !self.show_settings;
                }

                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    let mem = current_process_memory();
                    ui.label(
                        RichText::new(format!("RAM: {:.1} MB", mem.working_set_mb))
                            .small()
                            .color(Color32::from_rgb(140, 220, 175)),
                    );
                });
            });
        });

        // Left Navigation Rail (6 Tabs)
        egui::SidePanel::left("nav_rail")
            .min_width(160.0)
            .show(ctx, |ui| {
                ui.add_space(8.0);
                for (tab, label) in [
                    (NavTab::Today, "1. Today & Planner"),
                    (NavTab::Conversation, "2. Conversation"),
                    (NavTab::Knowledge, "3. Knowledge & Feeds"),
                    (NavTab::Tasks, "4. Tasks & Approvals"),
                    (NavTab::Memory, "5. Memory Center (V7)"),
                    (NavTab::Privacy, "6. Privacy & Status"),
                ] {
                    if ui
                        .selectable_label(self.active_tab == tab, RichText::new(label).size(14.0))
                        .clicked()
                    {
                        self.active_tab = tab;
                    }
                    ui.add_space(4.0);
                }
                ui.separator();
                ui.label(
                    RichText::new(&self.status_banner)
                        .small()
                        .color(Color32::from_rgb(160, 170, 190)),
                );
            });

        // Main Panel
        egui::CentralPanel::default().show(ctx, |ui| {
            egui::ScrollArea::vertical().show(ui, |ui| match self.active_tab {
                NavTab::Today => self.ui_today_tab(ui),
                NavTab::Conversation => self.ui_conversation_tab(ui),
                NavTab::Knowledge => self.ui_knowledge_tab(ui),
                NavTab::Tasks => self.ui_tasks_tab(ui),
                NavTab::Memory => self.ui_memory_tab(ui),
                NavTab::Privacy => self.ui_privacy_tab(ui),
            });
        });

        if self.show_stats {
            egui::Window::new("Aemeath Stats")
                .open(&mut self.show_stats)
                .show(ctx, |ui| {
                    let st = self.host.stats.lock().unwrap().clone();
                    ui.label(format!("Mood: {:.0} / 100", st.mood));
                    ui.add(egui::ProgressBar::new((st.mood / 100.0) as f32));
                    ui.label(format!("Energy: {:.0} / 100", st.energy));
                    ui.add(egui::ProgressBar::new((st.energy / 100.0) as f32));
                    ui.label(format!("Affection: {:.0} / 100", st.affection));
                    ui.add(egui::ProgressBar::new((st.affection / 100.0) as f32));
                    ui.separator();
                    ui.label(format!(
                        "Days: {} | Chats: {} | Pets: {} | Songs: {} | Planes: {}",
                        st.days_together,
                        st.total_chats,
                        st.total_pets,
                        st.total_songs,
                        st.total_planes
                    ));
                    if ui.button("Feed Aemeath (+Energy/+Mood)").clicked() {
                        self.host.stats.lock().unwrap().record_feed();
                        self.host.save_stats();
                    }
                });
        }

        if self.show_settings {
            egui::Window::new("Settings (Zero-Secret config.json)")
                .open(&mut self.show_settings)
                .show(ctx, |ui| {
                    let mut cfg = self.host.config.lock().unwrap();
                    ui.horizontal(|ui| {
                        ui.label("AI Provider:");
                        for p in ["ollama", "claude", "gemini", "openai_compat", "proxy"] {
                            ui.selectable_value(&mut cfg.ai_provider, p.to_string(), p);
                        }
                    });
                    ui.horizontal(|ui| {
                        ui.label("Persona Preset:");
                        for p in [
                            "aemeath_companion",
                            "aemeath_work",
                            "concise_coder",
                            "custom",
                        ] {
                            ui.selectable_value(&mut cfg.persona.preset, p.to_string(), p);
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
                    ui.checkbox(
                        &mut cfg.vision.skip_fullscreen,
                        "Skip Fullscreen Games/Video (default: off)",
                    );
                    ui.checkbox(&mut cfg.black_cat_enabled, "Enable Black Cat Companion");
                    if ui.button("Save Settings").clicked() {
                        drop(cfg);
                        self.host.save_config();
                        self.status_banner = "Saved config.json cleanly".into();
                    }
                });
        }

        ctx.request_repaint_after(std::time::Duration::from_millis(33));
    }
}

impl AemeathGuiApp {
    fn ui_today_tab(&mut self, ui: &mut egui::Ui) {
        ui.heading("Today · Daily Brief, Reminders & Schedule Planner");
        ui.horizontal(|ui| {
            if ui.button("Refresh Daily Brief").clicked() {
                if let Ok(b) = self.host.planner.build_daily_brief() {
                    self.planner_output = b;
                }
            }
            if ui.button("Plan My Day").clicked() {
                if let Ok(p) = self.host.planner.build_daily_plan() {
                    self.planner_output = p.summary_markdown;
                }
            }
            if ui.button("Rollover Overdue").clicked() {
                match self.host.planner.rollover_overdue_reminders() {
                    Ok(rep) => {
                        self.status_banner = if rep.rolled_over_ids.is_empty() {
                            "No overdue reminders to roll over".into()
                        } else {
                            format!("Rolled over {} overdue reminder(s) to today", rep.rolled_over_ids.len())
                        };
                    }
                    Err(e) => self.status_banner = format!("Rollover failed: {e}"),
                }
            }
            if ui.button("Save Plan Note (R1 Approval)").clicked() {
                if let Ok(p) = self.host.planner.build_daily_plan() {
                    let profile = self.host.config.lock().unwrap().execution_profile;
                    let key = format!("daily-plan-{}", p.date_label);
                    let _ = self.host.broker.propose_task(
                        profile,
                        &format!("Save Daily Plan {}", p.date_label),
                        "scratch_note.upsert",
                        &serde_json::json!({"title": format!("Daily Plan {}", p.date_label), "content": p.summary_markdown}),
                        "Write Markdown daily schedule plan to notes/",
                        &key,
                    );
                    self.status_banner = "Proposed Daily Plan note -> review in Tasks & Approvals".into();
                }
            }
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
            if ui.button("Sync Feishu Calendar").clicked() {
                let host = self.host.clone();
                self.rt.spawn(async move {
                    let cfg = host.config.lock().unwrap().clone();
                    let _ = host.feishu.sync_calendar_events(&cfg).await;
                });
                self.status_banner = "Triggered Feishu Calendar sync".into();
            }
            if ui.button("Sample Foreground Activity").clicked() {
                if let Some((proc_name, title)) =
                    aemeath_runtime::BuiltInActivityTrackerService::sample_foreground_window()
                {
                    let _ = self.host.activity_tracker.record_sample(&proc_name, &title, 15.0);
                    self.status_banner = format!("Recorded activity sample: {proc_name}");
                }
            }
        });

        ui.separator();
        ui.horizontal(|ui| {
            ui.label("Natural-Language Reminder:");
            ui.text_edit_singleline(&mut self.reminder_input);
            if ui.button("Add Reminder").clicked() && !self.reminder_input.trim().is_empty() {
                match self
                    .host
                    .planner
                    .parse_and_create_reminder(&self.reminder_input, "ui")
                {
                    Ok(Some(r)) => {
                        self.status_banner = format!("Added reminder: {}", r.title);
                        self.reminder_input.clear();
                    }
                    _ => {
                        // Direct fallback reminder in +30m
                        let now = chrono::Utc::now();
                        let _ = self.host.db.upsert_reminder(&aemeath_core::Reminder {
                            id: uuid::Uuid::new_v4().to_string(),
                            title: self.reminder_input.trim().to_string(),
                            notes: String::new(),
                            due_at_utc: (now + chrono::Duration::minutes(30)).to_rfc3339(),
                            recurrence: String::new(),
                            status: "pending".into(),
                            snoozed_until_utc: None,
                            source: "ui".into(),
                            created_at_utc: now.to_rfc3339(),
                            updated_at_utc: now.to_rfc3339(),
                        });
                        self.reminder_input.clear();
                    }
                }
            }
        });

        ui.horizontal(|ui| {
            ui.label("Import .ics Calendar:");
            ui.text_edit_singleline(&mut self.ics_path_input);
            if ui.button("Import").clicked() && !self.ics_path_input.trim().is_empty() {
                match self
                    .host
                    .connectors
                    .import_ics_file(&PathBuf::from(self.ics_path_input.trim()))
                {
                    Ok(n) => self.status_banner = format!("Imported {n} calendar event(s)"),
                    Err(e) => self.status_banner = format!("Import failed: {e}"),
                }
            }
        });

        if !self.planner_output.is_empty() {
            ui.group(|ui| {
                ui.label(RichText::new(&self.planner_output).monospace());
            });
        }

        ui.separator();
        ui.label(RichText::new("Active Reminders").strong());
        let reminders = self.host.db.list_reminders(false).unwrap_or_default();
        for rem in reminders {
            ui.horizontal(|ui| {
                ui.label(format!("• {}  [{}]", rem.title, rem.due_at_utc));
                if ui.small_button("Complete").clicked() {
                    let _ = self
                        .host
                        .db
                        .update_reminder_status(&rem.id, "completed", None);
                }
                if ui.small_button("+15m").clicked() {
                    let until = (chrono::Utc::now() + chrono::Duration::minutes(15)).to_rfc3339();
                    let _ = self
                        .host
                        .db
                        .update_reminder_status(&rem.id, "snoozed", Some(&until));
                }
                if ui.small_button("Delete").clicked() {
                    let _ = self.host.db.delete_reminder(&rem.id);
                }
            });
        }
    }

    fn ui_conversation_tab(&mut self, ui: &mut egui::Ui) {
        ui.heading("Conversation · Native Rust ReAct Agent & KV-Cache Context");
        ui.horizontal(|ui| {
            if ui.button("+ New Thread").clicked() {
                let id = format!("thread-{}", &uuid::Uuid::new_v4().simple().to_string()[..8]);
                let now = chrono::Utc::now().to_rfc3339();
                let _ = self
                    .host
                    .db
                    .upsert_thread(&aemeath_core::ConversationThread {
                        id: id.clone(),
                        title: format!("Chat {}", &id[7..]),
                        is_pinned: false,
                        is_incognito: false,
                        created_at_utc: now.clone(),
                        updated_at_utc: now,
                    });
                self.active_thread_id = id;
            }
            if ui.button("Compact (/compact)").clicked() {
                if let Ok(c) = self.host.context.compact_thread(&self.active_thread_id) {
                    self.status_banner = format!(
                        "Compacted #{}: {} -> {} tokens",
                        c.compaction_count, c.original_token_estimate, c.compacted_token_estimate
                    );
                }
            }
            if let Ok(win) = self
                .host
                .context
                .build_window(&self.active_thread_id, "prefix", None)
            {
                ui.label(format!(
                    "KV-Prefix: {} | Tokens: {}/{} ({:.0}%)",
                    win.budget.stable_prefix_hash,
                    win.budget.total_tokens,
                    win.budget.budget_tokens,
                    win.budget.utilization_ratio * 100.0
                ));
            }
        });

        ui.separator();
        let msgs = self
            .host
            .db
            .list_messages(&self.active_thread_id)
            .unwrap_or_default();
        for m in msgs.iter().rev().take(20).rev() {
            let color = if m.role == "user" {
                Color32::from_rgb(165, 210, 255)
            } else {
                Color32::from_rgb(230, 234, 245)
            };
            ui.group(|ui| {
                ui.label(
                    RichText::new(format!(
                        "{} [{} · {}ms]",
                        m.role, m.provider_label, m.latency_ms
                    ))
                    .small()
                    .color(Color32::from_rgb(140, 150, 175)),
                );
                ui.label(RichText::new(&m.content).color(color));
            });
        }

        ui.separator();
        let busy = *self.chat_busy.lock().unwrap();
        ui.horizontal(|ui| {
            ui.add_enabled(
                !busy,
                egui::TextEdit::singleline(&mut self.chat_input)
                    .hint_text("Ask Aemeath, or try: daily brief / 记住... / /kb <query> / /antigravity <prompt>")
                    .desired_width(540.0),
            );
            if ui.add_enabled(!busy, egui::Button::new("Send")).clicked()
                && !self.chat_input.trim().is_empty()
            {
                let prompt = std::mem::take(&mut self.chat_input);
                let host = self.host.clone();
                let tid = self.active_thread_id.clone();
                let busy_flag = self.chat_busy.clone();
                *busy_flag.lock().unwrap() = true;
                self.rt.spawn(async move {
                    let cfg = host.config.lock().unwrap().clone();
                    let _ = host
                        .agent
                        .invoke(
                            &AgentInvokeRequest {
                                message: prompt,
                                thread_id: tid,
                                context: serde_json::json!({}),
                                screenshot: None,
                            },
                            &cfg,
                        )
                        .await;
                    *busy_flag.lock().unwrap() = false;
                });
            }
        });
    }

    fn ui_knowledge_tab(&mut self, ui: &mut egui::Ui) {
        ui.heading("Knowledge & Feeds · Local RAG v3 (FTS5 + SQ8 SIMD) & Connectors");
        ui.horizontal(|ui| {
            ui.label("Add Folder:");
            ui.text_edit_singleline(&mut self.kb_folder_input);
            if ui.button("Index Folder").clicked() && !self.kb_folder_input.trim().is_empty() {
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
                    }
                    Err(e) => self.kb_status = format!("Index error: {e}"),
                }
            }
        });
        if !self.kb_status.is_empty() {
            ui.label(&self.kb_status);
        }

        let roots = self.host.rag.list_roots().unwrap_or_default();
        for r in roots {
            ui.horizontal(|ui| {
                ui.label(format!(
                    "📁 {} ({} docs) — {}",
                    r.display_name, r.doc_count, r.folder_path
                ));
                if ui.small_button("Remove").clicked() {
                    let _ = self.host.rag.remove_root(&r.id);
                }
            });
        }

        ui.separator();
        ui.horizontal(|ui| {
            ui.label("Hybrid Search:");
            ui.text_edit_singleline(&mut self.kb_search_input);
        });
        if !self.kb_search_input.trim().is_empty() {
            let hits = self
                .host
                .rag
                .search_sync(&self.kb_search_input, 5)
                .unwrap_or_default();
            for h in hits {
                ui.group(|ui| {
                    ui.label(
                        RichText::new(format!("{} (RRF {:.4})", h.citation, h.score)).strong(),
                    );
                    ui.label(h.content.chars().take(240).collect::<String>());
                });
            }
        }
    }

    fn ui_tasks_tab(&mut self, ui: &mut egui::Ui) {
        ui.heading("Tasks & Approvals · R0–R4 Policy Broker & Undo Receipts");
        ui.horizontal(|ui| {
            ui.label("Note Title:");
            ui.text_edit_singleline(&mut self.note_title_input);
            ui.label("Body:");
            ui.text_edit_singleline(&mut self.note_body_input);
            if ui.button("Propose R1 Note").clicked() && !self.note_title_input.trim().is_empty() {
                let profile = self.host.config.lock().unwrap().execution_profile;
                let key = format!("ui-note-{}-{}", self.note_title_input, uuid::Uuid::new_v4().simple());
                let _ = self.host.broker.propose_task(
                    profile,
                    &format!("Save Note: {}", self.note_title_input),
                    "scratch_note.upsert",
                    &serde_json::json!({"title": self.note_title_input, "content": self.note_body_input}),
                    "Create/update Markdown scratch note under notes/",
                    &key,
                );
                self.note_title_input.clear();
                self.note_body_input.clear();
            }
        });

        ui.separator();
        ui.label(RichText::new("Pending Approvals").strong());
        let pending = self
            .host
            .db
            .list_tasks(Some("pending_approval"))
            .unwrap_or_default();
        for t in pending {
            ui.group(|ui| {
                ui.label(format!(
                    "{} [{} | {}]",
                    t.title, t.capability_id, t.risk_class
                ));
                ui.label(RichText::new(&t.preview_text).small());
                ui.horizontal(|ui| {
                    if ui.button("Approve & Run").clicked() {
                        match self.host.broker.approve_and_execute(&t.id, None) {
                            Ok(r) => self.status_banner = r.summary,
                            Err(e) => self.status_banner = format!("Execution error: {e}"),
                        }
                    }
                    if ui.button("Reject").clicked() {
                        let _ = self.host.broker.reject_task(&t.id);
                    }
                });
            });
        }

        ui.separator();
        ui.label(RichText::new("Execution Receipts").strong());
        for r in self.host.db.list_receipts(12).unwrap_or_default() {
            ui.horizontal(|ui| {
                ui.label(format!("✓ {} ({})", r.summary, r.executed_at_utc));
                if r.can_undo && ui.small_button("Undo").clicked() {
                    if let Ok(msg) = self.host.broker.undo_receipt(&r.id) {
                        self.status_banner = msg;
                    }
                }
            });
        }
    }

    fn ui_memory_tab(&mut self, ui: &mut egui::Ui) {
        ui.heading("Memory Center · V7 Unified Vector & Privacy-Aware Memory");
        let active_count = self
            .host
            .db
            .list_memories(true)
            .map(|v| v.len())
            .unwrap_or(0);
        let vec_count = self.host.db.count_memory_vectors().unwrap_or(0);
        let pending_l2 = self
            .host
            .db
            .list_pending_proposals(true)
            .unwrap_or_default();
        let vault_items = self.host.db.list_vault_entries().unwrap_or_default();

        ui.horizontal(|ui| {
            ui.label(format!(
                "Schema v10 | Active: {active_count} | SQ8 Vectors: {vec_count} | Pending L2: {} | L3 Vault: {}",
                pending_l2.len(),
                vault_items.len()
            ));
            if ui.button("Reindex Vectors").clicked() {
                if let Ok(n) = self.host.vectors.reindex_all_sync() {
                    self.mem_status = format!("Reindexed {n} SQ8 memory vectors");
                }
            }
            if ui.button("AutoDream Consolidate").clicked() {
                if let Ok(r) = self.host.consolidation.run_consolidation() {
                    self.mem_status = format!(
                        "AutoDream: merged={} decayed={} links={} scenes={}",
                        r.duplicates_merged, r.decayed_archived, r.links_created, r.scenes_rebuilt
                    );
                }
            }
            if ui.button("Export MEMORY.md").clicked() {
                if let Ok(md) = self.host.memory.export_memory_markdown(false) {
                    let path = self.host.data_dir.join("MEMORY.md");
                    let _ = std::fs::write(&path, md);
                    self.mem_status = format!("Exported {}", path.display());
                }
            }
        });
        if !self.mem_status.is_empty() {
            ui.label(RichText::new(&self.mem_status).color(Color32::from_rgb(140, 220, 175)));
        }

        ui.separator();
        ui.horizontal(|ui| {
            let tier_labels = ["Auto", "L0 General", "L1 Preference", "L2 Private"];
            if ui
                .button(format!("Tier: {}", tier_labels[self.mem_tier_idx]))
                .clicked()
            {
                self.mem_tier_idx = (self.mem_tier_idx + 1) % tier_labels.len();
            }
            ui.text_edit_singleline(&mut self.mem_add_input);
            if ui.button("Add Memory").clicked() && !self.mem_add_input.trim().is_empty() {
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
            }
        });

        // Option A Pending L2 Proposals
        if !pending_l2.is_empty() {
            ui.separator();
            ui.label(RichText::new("Option A · Pending L2 Sensitive Memory Proposals").strong());
            for p in pending_l2 {
                ui.group(|ui| {
                    ui.label(format!("[L2 Encrypted Preview] {}", p.proposed_content));
                    ui.horizontal(|ui| {
                        if ui.button("Approve (L2 Encrypted)").clicked() {
                            let _ = self.host.extractor.approve_proposal(&p.id);
                        }
                        if ui.button("Reject & Block Re-learn").clicked() {
                            let _ = self.host.extractor.reject_and_block_proposal(&p.id);
                        }
                    });
                });
            }
        }

        // Search & List Active Memories
        ui.separator();
        ui.horizontal(|ui| {
            ui.label("4-Way RRF Recall Search:");
            ui.text_edit_singleline(&mut self.mem_search_input);
        });
        let items = if self.mem_search_input.trim().is_empty() {
            self.host.db.list_memories(true).unwrap_or_default()
        } else {
            self.host
                .memory
                .recall_sync(&self.mem_search_input, 12)
                .map(|r| r.items)
                .unwrap_or_default()
        };
        for m in items.iter().take(15) {
            ui.horizontal(|ui| {
                let text = self.host.crypto.resolve_plaintext_content(m);
                ui.label(format!(
                    "[{} | {}] {}",
                    m.sensitivity_tier, m.category, text
                ));
                if ui.small_button("Forget & Block").clicked() {
                    let _ = self.host.db.forget_memory_item(&m.id, true);
                }
            });
        }

        // MIRIX-2.0 L3 Knowledge Vault
        ui.separator();
        ui.horizontal(|ui| {
            ui.label(
                RichText::new("L3 Knowledge Vault (Zero Vectors · Never Auto-Recalled)").strong(),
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
        ui.horizontal(|ui| {
            ui.label("Title:");
            ui.text_edit_singleline(&mut self.vault_title_input);
            ui.label("Secret:");
            ui.add(egui::TextEdit::singleline(&mut self.vault_secret_input).password(true));
            if ui.button("Store in Vault").clicked()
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
                }
            }
        });
        for v in vault_items {
            ui.horizontal(|ui| {
                let shown = if self.vault_unlocked {
                    self.host
                        .crypto
                        .decrypt_vault_entry(&v)
                        .unwrap_or_else(|| "<decrypt failed>".into())
                } else {
                    "•••••••••••• (Locked)".into()
                };
                ui.label(format!("🔐 {} : {}", v.title, shown));
                if ui.small_button("Delete").clicked() {
                    let _ = self.host.db.delete_vault_entry(&v.id);
                }
            });
        }
    }

    fn ui_privacy_tab(&mut self, ui: &mut egui::Ui) {
        ui.heading("Privacy, DPAPI Vault, Plugins & Cross-Device Sync");
        ui.horizontal(|ui| {
            ui.label("Execution Profile:");
            let mut cfg = self.host.config.lock().unwrap();
            ui.selectable_value(
                &mut cfg.execution_profile,
                ExecutionProfile::LocalOnly,
                "LocalOnly",
            );
            ui.selectable_value(
                &mut cfg.execution_profile,
                ExecutionProfile::Hybrid,
                "Hybrid",
            );
            ui.selectable_value(&mut cfg.execution_profile, ExecutionProfile::Cloud, "Cloud");
        });

        let health = self.host.secrets.get_health();
        ui.label(format!(
            "Windows DPAPI Vault: {} ({} keys stored at {})",
            if health.is_healthy {
                "Healthy"
            } else {
                "Error"
            },
            health.stored_key_count,
            health.vault_path
        ));

        let key_choices = [
            secret_keys::ANTHROPIC_API_KEY,
            secret_keys::GEMINI_API_KEY,
            secret_keys::OPENAI_COMPAT_API_KEY,
            secret_keys::FEISHU_WEBHOOK_URL,
            secret_keys::SYNC_PASSPHRASE,
        ];
        ui.horizontal(|ui| {
            if ui
                .button(format!("Key: {}", key_choices[self.secret_key_idx]))
                .clicked()
            {
                self.secret_key_idx = (self.secret_key_idx + 1) % key_choices.len();
            }
            ui.add(egui::TextEdit::singleline(&mut self.secret_value_input).password(true));
            if ui.button("Seal in DPAPI Vault").clicked()
                && !self.secret_value_input.trim().is_empty()
            {
                let key = key_choices[self.secret_key_idx];
                let val = normalize_secret_input_for_vault(key, &self.secret_value_input);
                self.host.secrets.set_secret(key, val);
                self.secret_value_input.clear();
                self.status_banner = "Secret sealed in Windows DPAPI secrets.vault".into();
            }
        });

        ui.separator();
        ui.label(RichText::new("Plug-and-Play Device Plugins (device-profile.json)").strong());
        let mut prof = self.host.device_profile.lock().unwrap();
        let plugins = IntegrationPluginService::list_plugins(&self.host.data_dir, &prof);
        for pl in plugins {
            let mut enabled = pl.enabled;
            if ui
                .checkbox(&mut enabled, format!("{} — {}", pl.name, pl.description))
                .changed()
            {
                prof.set_plugin_enabled(&pl.id, enabled);
                let _ = prof.save(&self.host.data_dir);
            }
        }
        drop(prof);

        ui.separator();
        let vault_sync_pass = self
            .host
            .secrets
            .get_secret(secret_keys::SYNC_PASSPHRASE)
            .filter(|s| !s.trim().is_empty());
        let effective_e2ee_active =
            !self.sync_passphrase_input.trim().is_empty() || vault_sync_pass.is_some();
        let e2ee_status_text = if effective_e2ee_active {
            "Sync Security: AES-256-GCM E2EE ACTIVE (L0/L1/L2 encrypted; unencrypted peer envelopes strictly rejected)"
        } else {
            "Sync Security: PLAINTEXT MODE (L0 ONLY — L1/L2 excluded across all statuses; enter or seal a passphrase to enable E2EE)"
        };
        let e2ee_color = if effective_e2ee_active {
            Color32::from_rgb(130, 225, 165)
        } else {
            Color32::from_rgb(245, 195, 110)
        };
        ui.label(RichText::new(e2ee_status_text).color(e2ee_color).small());
        ui.horizontal(|ui| {
            ui.label("Cross-Device Sync Folder:");
            ui.text_edit_singleline(&mut self.sync_folder_input);
            ui.label("E2EE Passphrase:");
            ui.add(egui::TextEdit::singleline(&mut self.sync_passphrase_input).password(true));
            if ui.button("Sync Devices Now").clicked() && !self.sync_folder_input.trim().is_empty()
            {
                let dev_id = self.host.device_profile.lock().unwrap().device_id.clone();
                let dev_name = self.host.device_profile.lock().unwrap().device_name.clone();
                let pass_owned =
                    resolve_gui_sync_passphrase(&self.sync_passphrase_input, vault_sync_pass);
                match self.host.sync_service.sync_now_with_name(
                    &PathBuf::from(self.sync_folder_input.trim()),
                    &dev_id,
                    &dev_name,
                    pass_owned.as_deref(),
                ) {
                    Ok(r) => {
                        self.status_banner = format!(
                            "Synced ({})! exported={} imported={} tombstones={} rejected_plain={} rejected_replay={}",
                            if pass_owned.is_some() { "E2EE" } else { "L0-Plain" },
                            r.exported_memories,
                            r.imported_memories,
                            r.imported_tombstones,
                            r.rejected_unencrypted_envelopes,
                            r.rejected_replayed_envelopes
                        );
                    }
                    Err(e) => self.status_banner = format!("Sync failed: {e}"),
                }
            }
        });

        if ui
            .button("Export Verified Portable Backup (Excludes secrets.vault)")
            .clicked()
        {
            let target = self.host.data_dir.join(format!(
                "backup-{}",
                chrono::Utc::now().format("%Y%m%d-%H%M%S")
            ));
            match DataBackupService::export_backup(&self.host.db, &self.host.data_dir, &target) {
                Ok(m) => {
                    self.status_banner =
                        format!("Exported {} files to {}", m.files.len(), target.display())
                }
                Err(e) => self.status_banner = format!("Backup error: {e}"),
            }
        }

        ui.separator();
        ui.label(RichText::new("Recent Security & Action Audit Log").strong());
        for a in self.host.db.list_audit_logs(10).unwrap_or_default() {
            ui.label(format!(
                "[{}] {}/{} -> {} ({})",
                a.timestamp_utc, a.category, a.action, a.outcome, a.details
            ));
        }
    }
}

fn install_cjk_fonts(ctx: &egui::Context) {
    let mut fonts = egui::FontDefinitions::default();
    let candidates = [
        r"C:\Windows\Fonts\msyh.ttc",
        r"C:\Windows\Fonts\msyh.ttf",
        r"C:\Windows\Fonts\simhei.ttf",
    ];
    for path in candidates {
        if let Ok(bytes) = std::fs::read(path) {
            fonts
                .font_data
                .insert("cjk_system".to_owned(), egui::FontData::from_owned(bytes));
            fonts
                .families
                .entry(egui::FontFamily::Proportional)
                .or_default()
                .push("cjk_system".to_owned());
            fonts
                .families
                .entry(egui::FontFamily::Monospace)
                .or_default()
                .push("cjk_system".to_owned());
            break;
        }
    }
    ctx.set_fonts(fonts);
}

fn apply_wcag_dark_theme(ctx: &egui::Context) {
    let mut visuals = egui::Visuals::dark();
    visuals.window_fill = Color32::from_rgb(18, 20, 26);
    visuals.panel_fill = Color32::from_rgb(22, 25, 34);
    visuals.override_text_color = Some(Color32::from_rgb(232, 236, 244));
    ctx.set_visuals(visuals);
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
}
