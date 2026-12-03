use aemeath_ai::{NativeReactAgent, UnifiedLlmClient, VisionService, VoiceService};
use aemeath_core::{
    atomic_write_bytes, resolve_data_directory, AemeathStats, AppConfig, AssistantDatabase,
    DeviceProfile, DpapiSecretStore, InMemorySecretStore, PetState, SecretStore,
};
use aemeath_knowledge::{ContextWindowManager, LocalConnectorService, LocalKnowledgeService};
use aemeath_memory::{
    CanonicalMemoryManager, CrossDeviceSyncService, LegacyMemoryMigrationService,
    MemoryConsolidationService, MemoryCryptoService, MemoryVectorIndexService,
    OllamaEmbeddingProvider, PreferenceExtractionService,
};
use aemeath_runtime::{
    BuiltInActivityTrackerService, CapabilityBroker, DailyPlannerService, FeishuAssistantService,
    LocalIntentRouter,
};
use aemeath_server::{build_router, McpPetServer, ServerState};
use anyhow::Result;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use std::time::Instant;

/// Unified Pure-Rust Composition Root replacing both .NET `AssistantHost` and Python `aemeath_agent`.
pub struct AppHost {
    pub data_dir: PathBuf,
    pub db: Arc<AssistantDatabase>,
    pub secrets: Arc<dyn SecretStore>,
    pub crypto: Arc<MemoryCryptoService>,
    pub vectors: Arc<MemoryVectorIndexService>,
    pub memory: Arc<CanonicalMemoryManager>,
    pub extractor: Arc<PreferenceExtractionService>,
    pub consolidation: Arc<MemoryConsolidationService>,
    pub sync_service: Arc<CrossDeviceSyncService>,
    pub rag: Arc<LocalKnowledgeService>,
    pub connectors: Arc<LocalConnectorService>,
    pub context: Arc<ContextWindowManager>,
    pub broker: Arc<CapabilityBroker>,
    pub planner: Arc<DailyPlannerService>,
    pub activity_tracker: Arc<BuiltInActivityTrackerService>,
    pub feishu: Arc<FeishuAssistantService>,
    pub agent: Arc<NativeReactAgent>,
    pub voice: Arc<VoiceService>,
    pub vision: Arc<VisionService>,
    pub config: Arc<Mutex<AppConfig>>,
    pub device_profile: Arc<Mutex<DeviceProfile>>,
    pub stats: Arc<Mutex<AemeathStats>>,
    pub pet_state: Arc<Mutex<PetState>>,
    pub auth_token: String,
    pub started_at: Instant,
}

impl AppHost {
    pub fn initialize(
        explicit_data_dir: Option<&Path>,
        use_in_memory_vault: bool,
    ) -> Result<Arc<Self>> {
        let started_at = Instant::now();
        let data_dir = resolve_data_directory(explicit_data_dir);
        std::fs::create_dir_all(&data_dir)?;

        let config = AppConfig::load_or_default(&data_dir);
        let device_profile = DeviceProfile::load_or_create(&data_dir);
        let stats = load_stats(&data_dir);

        let db = Arc::new(AssistantDatabase::open(&data_dir)?);
        let secrets: Arc<dyn SecretStore> = if use_in_memory_vault {
            Arc::new(InMemorySecretStore::new())
        } else {
            Arc::new(DpapiSecretStore::open(&data_dir))
        };

        let crypto = Arc::new(MemoryCryptoService::new(secrets.clone()));
        let ollama_embed = OllamaEmbeddingProvider::new(
            &config.ollama_base_url,
            &config.ollama_embedding_model,
            512,
        )
        .map(Arc::new);
        let vectors = Arc::new(MemoryVectorIndexService::new(
            db.clone(),
            ollama_embed.clone(),
        ));
        let memory = Arc::new(CanonicalMemoryManager::new(
            db.clone(),
            crypto.clone(),
            vectors.clone(),
        ));

        // Automatic one-time idempotent migration of pre-V7 legacy JSON memory files
        let migration = LegacyMemoryMigrationService::new(memory.clone());
        let _ = migration.run_once(&data_dir);

        let extractor = Arc::new(PreferenceExtractionService::new(memory.clone()));
        let consolidation = Arc::new(MemoryConsolidationService::new(memory.clone()));
        let sync_service = Arc::new(CrossDeviceSyncService::new(memory.clone()));
        let rag = Arc::new(LocalKnowledgeService::new(
            db.clone(),
            ollama_embed,
            Some(config.reranker_base_url.clone()),
        ));
        let connectors = Arc::new(LocalConnectorService::new(db.clone()));
        let context = Arc::new(ContextWindowManager::new(
            db.clone(),
            config.context_token_budget,
        ));
        let config_arc = Arc::new(Mutex::new(config.clone()));
        let feishu = Arc::new(FeishuAssistantService::new(db.clone(), secrets.clone()));
        let broker = Arc::new(
            CapabilityBroker::new(db.clone(), &data_dir)
                .with_feishu(feishu.clone(), config_arc.clone()),
        );
        let planner = Arc::new(DailyPlannerService::new(db.clone()));
        let activity_tracker = Arc::new(BuiltInActivityTrackerService::new(
            db.clone(),
            config.vision.blacklisted_processes.clone(),
        ));
        let router = Arc::new(LocalIntentRouter::new(
            planner.clone(),
            memory.clone(),
            extractor.clone(),
            rag.clone(),
            broker.clone(),
            context.clone(),
        ));
        let llm = Arc::new(UnifiedLlmClient::new(secrets.clone()));
        let stats_arc = Arc::new(Mutex::new(stats));
        let agent = Arc::new(NativeReactAgent::new(
            db.clone(),
            secrets.clone(),
            memory.clone(),
            extractor.clone(),
            rag.clone(),
            context.clone(),
            router.clone(),
            llm.clone(),
            stats_arc.clone(),
        ));
        let voice = Arc::new(VoiceService::new(secrets.clone()));
        let vision = Arc::new(VisionService::new(secrets.clone()));

        let auth_token = std::env::var("AEMEATH_AUTH_TOKEN").unwrap_or_else(|_| {
            format!(
                "{}{}",
                uuid::Uuid::new_v4().simple(),
                &uuid::Uuid::new_v4().simple().to_string()[..16]
            )
        });

        Ok(Arc::new(Self {
            data_dir,
            db,
            secrets,
            crypto,
            vectors,
            memory,
            extractor,
            consolidation,
            sync_service,
            rag,
            connectors,
            context,
            broker,
            planner,
            activity_tracker,
            feishu,
            agent,
            voice,
            vision,
            config: config_arc,
            device_profile: Arc::new(Mutex::new(device_profile)),
            stats: stats_arc,
            pet_state: Arc::new(Mutex::new(PetState::Idle)),
            auth_token,
            started_at,
        }))
    }

    pub fn build_server_state(&self) -> Arc<ServerState> {
        Arc::new(ServerState {
            db: self.db.clone(),
            memory: self.memory.clone(),
            extractor: self.extractor.clone(),
            rag: self.rag.clone(),
            agent: self.agent.clone(),
            voice: self.voice.clone(),
            vision: self.vision.clone(),
            config: self.config.clone(),
            stats: self.stats.clone(),
            pet_state: self.pet_state.clone(),
            data_dir: self.data_dir.clone(),
            auth_token: self.auth_token.clone(),
            started_at: self.started_at,
        })
    }

    pub fn build_mcp_server(&self) -> McpPetServer {
        McpPetServer::new(
            self.db.clone(),
            self.memory.clone(),
            self.rag.clone(),
            self.planner.clone(),
            self.broker.clone(),
            self.config.clone(),
            self.stats.clone(),
            self.pet_state.clone(),
        )
    }

    /// Spawns the loopback Axum HTTP+SSE server on `127.0.0.1:{port}` (use `0` for ephemeral).
    pub async fn spawn_http_server(self: &Arc<Self>, port: u16) -> Result<std::net::SocketAddr> {
        let router = build_router(self.build_server_state());
        let listener = tokio::net::TcpListener::bind(("127.0.0.1", port)).await?;
        let addr = listener.local_addr()?;
        tokio::spawn(async move {
            let _ = axum::serve(listener, router).await;
        });
        Ok(addr)
    }

    pub fn save_config(&self) {
        let cfg = self.config.lock().unwrap().clone();
        let _ = cfg.save(&self.data_dir);
    }

    pub fn save_device_profile(&self) {
        let prof = self.device_profile.lock().unwrap().clone();
        let _ = prof.save(&self.data_dir);
    }

    pub fn save_stats(&self) {
        let st = self.stats.lock().unwrap().clone();
        if let Ok(json) = serde_json::to_string_pretty(&st) {
            let _ = atomic_write_bytes(&self.data_dir.join("stats.json"), json.as_bytes());
        }
    }
}

fn load_stats(data_dir: &Path) -> AemeathStats {
    let path = data_dir.join("stats.json");
    std::fs::read_to_string(path)
        .ok()
        .and_then(|s| serde_json::from_str(&s).ok())
        .unwrap_or_default()
}

#[derive(Debug, Clone, Copy, serde::Serialize)]
pub struct ProcessMemoryStats {
    pub working_set_mb: f64,
    pub private_bytes_mb: f64,
}

#[cfg(windows)]
pub fn current_process_memory() -> ProcessMemoryStats {
    use windows::Win32::System::ProcessStatus::{
        K32GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS_EX,
    };
    use windows::Win32::System::Threading::GetCurrentProcess;

    let mut counters = PROCESS_MEMORY_COUNTERS_EX::default();
    let cb = std::mem::size_of::<PROCESS_MEMORY_COUNTERS_EX>() as u32;
    unsafe {
        let ok = K32GetProcessMemoryInfo(
            GetCurrentProcess(),
            (&mut counters as *mut PROCESS_MEMORY_COUNTERS_EX).cast(),
            cb,
        );
        if ok.as_bool() {
            return ProcessMemoryStats {
                working_set_mb: (counters.WorkingSetSize as f64) / 1_048_576.0,
                private_bytes_mb: (counters.PrivateUsage as f64) / 1_048_576.0,
            };
        }
    }
    ProcessMemoryStats {
        working_set_mb: 0.0,
        private_bytes_mb: 0.0,
    }
}

#[cfg(not(windows))]
pub fn current_process_memory() -> ProcessMemoryStats {
    ProcessMemoryStats {
        working_set_mb: 0.0,
        private_bytes_mb: 0.0,
    }
}
