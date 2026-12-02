pub mod planner;
pub mod plugins;
pub mod policy;
pub mod router;

pub use planner::{DailyPlan, DailyPlanItem, DailyPlannerService};
pub use plugins::{
    BuiltInActivityTrackerService, FeishuAssistantService, IntegrationPluginService, PomodoroEvent,
};
pub use policy::{slugify, CapabilityBroker, PolicyEngine, PolicyVerdict};
pub use router::{LocalIntentResult, LocalIntentRouter};

#[cfg(test)]
mod tests {
    use super::*;
    use aemeath_core::{
        AppConfig, AssistantDatabase, ExecutionProfile, InMemorySecretStore, RiskClass,
    };
    use aemeath_knowledge::{ContextWindowManager, LocalKnowledgeService};
    use aemeath_memory::{
        CanonicalMemoryManager, MemoryCryptoService, MemoryVectorIndexService,
        PreferenceExtractionService,
    };
    use std::sync::Arc;
    use tempfile::tempdir;

    #[test]
    fn policy_broker_approves_executes_and_undoes_scratch_note() {
        let dir = tempdir().unwrap();
        let db = Arc::new(AssistantDatabase::open(dir.path()).unwrap());
        let broker = CapabilityBroker::new(db.clone(), dir.path());

        // R3 denied in LocalOnly
        assert_eq!(
            PolicyEngine::evaluate(ExecutionProfile::LocalOnly, RiskClass::R3MutateExternal),
            PolicyVerdict::Deny
        );
        assert!(broker
            .propose_task(
                ExecutionProfile::LocalOnly,
                "Send Feishu",
                "feishu.send_message",
                &serde_json::json!({}),
                "send",
                "k-feishu-1"
            )
            .is_err());

        // R1 scratch note requires approval, then executes with undo receipt
        let task = broker
            .propose_task(
                ExecutionProfile::LocalOnly,
                "Save Rust Note",
                "scratch_note.upsert",
                &serde_json::json!({"title": "Rust Notes", "content": "Hello from Rust!"}),
                "Create notes/rust-notes.md",
                "k-note-1",
            )
            .unwrap();
        assert_eq!(task.state, "pending_approval");

        let receipt = broker.approve_and_execute(&task.id, None).unwrap();
        assert!(receipt.can_undo);
        let note_path = std::path::Path::new(&receipt.affected_resource);
        assert!(note_path.is_file());
        assert_eq!(
            std::fs::read_to_string(note_path).unwrap(),
            "Hello from Rust!"
        );

        broker.undo_receipt(&receipt.id).unwrap();
        assert!(!note_path.exists());
    }

    #[test]
    fn natural_language_reminder_planner_and_feishu_hmac() {
        let dir = tempdir().unwrap();
        let db = Arc::new(AssistantDatabase::open(dir.path()).unwrap());
        let planner = DailyPlannerService::new(db.clone());

        let r1 = planner
            .parse_and_create_reminder("remind me in 20m to stretch", "chat")
            .unwrap()
            .unwrap();
        assert_eq!(r1.title, "stretch");

        let r2 = planner
            .parse_and_create_reminder("每天早上9点提醒我写日报", "chat")
            .unwrap()
            .unwrap();
        assert_eq!(r2.title, "写日报");
        assert_eq!(r2.recurrence, "daily");

        let plan = planner.build_daily_plan().unwrap();
        assert_eq!(plan.items.len(), 2);
        assert!(!plan.free_focus_slots.is_empty());

        let sig = FeishuAssistantService::sign_webhook_v2(1700000000, "test-secret");
        assert!(!sig.is_empty());
    }

    #[test]
    fn local_intent_router_handles_offline_workflows_end_to_end() {
        let dir = tempdir().unwrap();
        let db = Arc::new(AssistantDatabase::open(dir.path()).unwrap());
        let vault = Arc::new(InMemorySecretStore::new());
        let crypto = Arc::new(MemoryCryptoService::new(vault));
        let vectors = Arc::new(MemoryVectorIndexService::new(db.clone(), None));
        let memory = Arc::new(CanonicalMemoryManager::new(db.clone(), crypto, vectors));
        let extractor = Arc::new(PreferenceExtractionService::new(memory.clone()));
        let planner = Arc::new(DailyPlannerService::new(db.clone()));
        let rag = Arc::new(LocalKnowledgeService::new(db.clone(), None, None));
        let broker = Arc::new(CapabilityBroker::new(db.clone(), dir.path()));
        let ctx = Arc::new(ContextWindowManager::new(db.clone(), 8000));
        let router = LocalIntentRouter::new(planner, memory, extractor, rag, broker, ctx);
        let cfg = AppConfig::default();

        let res1 = router
            .try_handle("t1", "记住我对花生严重过敏", &cfg)
            .unwrap();
        assert!(res1.handled);
        assert_eq!(res1.action_tag, "memory_saved");

        let res2 = router
            .try_handle("t1", "save note Plan: Finish Rust port", &cfg)
            .unwrap();
        assert!(res2.handled);
        assert!(res2.proposed_task_id.is_some());

        let res3 = router
            .try_handle("t1", "/antigravity 今晚聚餐推荐什么菜", &cfg)
            .unwrap();
        assert!(res3.handled);
        assert!(res3.reply.contains("花生"));
    }
}
