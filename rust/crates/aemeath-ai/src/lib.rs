pub mod agent;
pub mod llm;
pub mod vision;
pub mod voice;

pub use agent::{AgentInvokeRequest, AgentInvokeResponse, AgentStreamEvent, NativeReactAgent};
pub use llm::{parse_inline_tool_calls, ChatTurn, LlmResponse, ToolCallSpec, UnifiedLlmClient};
pub use vision::VisionService;
pub use voice::{SttResult, VoiceService};

#[cfg(test)]
mod tests {
    use super::*;
    use aemeath_core::{AemeathStats, AppConfig, AssistantDatabase, InMemorySecretStore};
    use aemeath_knowledge::{ContextWindowManager, LocalKnowledgeService};
    use aemeath_memory::{
        CanonicalMemoryManager, MemoryCryptoService, MemoryVectorIndexService,
        PreferenceExtractionService,
    };
    use aemeath_runtime::{CapabilityBroker, DailyPlannerService, LocalIntentRouter};
    use std::sync::{Arc, Mutex};
    use tempfile::tempdir;

    #[tokio::test]
    async fn native_react_agent_runs_all_local_tools_and_offline_chat() {
        let dir = tempdir().unwrap();
        let db = Arc::new(AssistantDatabase::open(dir.path()).unwrap());
        let vault: Arc<dyn aemeath_core::SecretStore> = Arc::new(InMemorySecretStore::new());
        let crypto = Arc::new(MemoryCryptoService::new(vault.clone()));
        let vectors = Arc::new(MemoryVectorIndexService::new(db.clone(), None));
        let memory = Arc::new(CanonicalMemoryManager::new(db.clone(), crypto, vectors));
        let extractor = Arc::new(PreferenceExtractionService::new(memory.clone()));
        let planner = Arc::new(DailyPlannerService::new(db.clone()));
        let rag = Arc::new(LocalKnowledgeService::new(db.clone(), None, None));
        let broker = Arc::new(CapabilityBroker::new(db.clone(), dir.path()));
        let ctx = Arc::new(ContextWindowManager::new(db.clone(), 8000));
        let router = Arc::new(LocalIntentRouter::new(
            planner,
            memory.clone(),
            extractor.clone(),
            rag.clone(),
            broker,
            ctx.clone(),
        ));
        let llm = Arc::new(UnifiedLlmClient::new(vault.clone()));
        let stats = Arc::new(Mutex::new(AemeathStats::default()));
        let agent =
            NativeReactAgent::new(db, vault, memory, extractor, rag, ctx, router, llm, stats);

        assert_eq!(NativeReactAgent::tool_names().len(), 11);

        // Execute native system info, todo, memory save/retrieve tools
        let sys_res: serde_json::Value = serde_json::from_str(
            &agent
                .execute_tool("get_system_info", &serde_json::json!({}))
                .await,
        )
        .unwrap();
        assert_eq!(sys_res["status"], "success");

        let todo_add: serde_json::Value = serde_json::from_str(
            &agent
                .execute_tool(
                    "manage_todo",
                    &serde_json::json!({"action": "add", "task": "Run Rust Benchmarks"}),
                )
                .await,
        )
        .unwrap();
        assert_eq!(todo_add["status"], "success");

        // L3 secret blocked by tool_save_memory
        let l3_res: serde_json::Value = serde_json::from_str(
            &agent
                .execute_tool(
                    "save_memory",
                    &serde_json::json!({"content": "my api key is sk-test1234567890abcdef"}),
                )
                .await,
        )
        .unwrap();
        assert_eq!(l3_res["status"], "blocked");

        // Full invoke in offline mode
        let cfg = AppConfig::default();
        let reply = agent
            .invoke(
                &AgentInvokeRequest {
                    message: "你好爱弥斯".into(),
                    thread_id: "t-agent".into(),
                    context: serde_json::json!({}),
                    screenshot: None,
                },
                &cfg,
            )
            .await
            .unwrap();
        assert!(reply.reply.contains("Rust"));
    }

    #[test]
    fn inline_tool_call_parser_and_vision_dhash() {
        let calls = parse_inline_tool_calls(
            r#"Checking stats <tool_call>{"name":"get_pet_stats","args":{}}</tool_call> done."#,
        );
        assert_eq!(calls.len(), 1);
        assert_eq!(calls[0].name, "get_pet_stats");

        let img = image::RgbaImage::from_fn(32, 32, |x, y| {
            image::Rgba([(x * 8) as u8, (y * 8) as u8, 128, 255])
        });
        let mut png = std::io::Cursor::new(Vec::new());
        image::DynamicImage::ImageRgba8(img)
            .write_to(&mut png, image::ImageFormat::Png)
            .unwrap();
        let h1 = VisionService::compute_dhash_64(png.get_ref()).unwrap();
        assert_eq!(VisionService::hamming_distance(h1, h1), 0);
    }
}
