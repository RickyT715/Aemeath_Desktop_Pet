pub mod cron;
pub mod planner;
pub mod plugins;
pub mod policy;
pub mod router;

pub use cron::CronScheduleMatcher;
pub use planner::{DailyPlan, DailyPlanItem, DailyPlannerService, RolloverReport};
pub use plugins::{
    BuiltInActivityTrackerService, FeishuAssistantService, IntegrationPluginService, PomodoroEvent,
};
pub use policy::{slugify, CapabilityBroker, PolicyEngine, PolicyVerdict};
pub use router::{LocalIntentResult, LocalIntentRouter};

#[cfg(test)]
mod tests {
    use super::*;
    use aemeath_core::{
        AppConfig, AssistantDatabase, ExecutionProfile, InMemorySecretStore, RiskClass, SecretStore,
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

        // /incognito toggles incognito mode and suppresses memory saving
        let inc_on = router.try_handle("t-inc", "/incognito on", &cfg).unwrap();
        assert!(inc_on.handled);
        assert_eq!(inc_on.action_tag, "incognito_mode");
        assert!(db.get_thread("t-inc").unwrap().unwrap().is_incognito);

        let blocked_rem = router
            .try_handle("t-inc", "记住我喜欢喝抹茶拿铁", &cfg)
            .unwrap();
        assert!(blocked_rem.handled);
        assert_eq!(blocked_rem.action_tag, "incognito_suppressed");
        assert!(db
            .list_memories(true)
            .unwrap()
            .iter()
            .all(|m| !m.content.contains("抹茶拿铁")));

        let inc_off = router.try_handle("t-inc", "/incognito off", &cfg).unwrap();
        assert!(inc_off.handled);
        assert!(!db.get_thread("t-inc").unwrap().unwrap().is_incognito);
    }

    #[test]
    fn cap01_cron_schedule_matcher_5_field_ranges_and_steps() {
        use chrono::TimeZone;

        // 2026-12-07 is Monday (dow=1); 2026-12-06 is Sunday (dow=0/7); 2026-12-05 is Saturday (dow=6)
        let mon_0930 = chrono::Utc.with_ymd_and_hms(2026, 12, 7, 9, 30, 0).unwrap();
        let mon_0931 = chrono::Utc.with_ymd_and_hms(2026, 12, 7, 9, 31, 0).unwrap();
        let sat_0930 = chrono::Utc.with_ymd_and_hms(2026, 12, 5, 9, 30, 0).unwrap();
        let sun_0930 = chrono::Utc.with_ymd_and_hms(2026, 12, 6, 9, 30, 0).unwrap();

        let weekday_930 = CronScheduleMatcher::parse("30 9 * * 1-5").unwrap();
        assert!(weekday_930.matches(mon_0930));
        assert!(!weekday_930.matches(mon_0931));
        assert!(!weekday_930.matches(sat_0930));
        assert!(!weekday_930.matches(sun_0930));

        let every_15m = CronScheduleMatcher::parse("*/15 * * * *").unwrap();
        assert!(every_15m.matches(chrono::Utc.with_ymd_and_hms(2026, 12, 7, 14, 0, 0).unwrap()));
        assert!(every_15m.matches(
            chrono::Utc
                .with_ymd_and_hms(2026, 12, 7, 14, 15, 0)
                .unwrap()
        ));
        assert!(every_15m.matches(
            chrono::Utc
                .with_ymd_and_hms(2026, 12, 7, 14, 45, 0)
                .unwrap()
        ));
        assert!(!every_15m.matches(
            chrono::Utc
                .with_ymd_and_hms(2026, 12, 7, 14, 10, 0)
                .unwrap()
        ));

        let first_of_month = CronScheduleMatcher::parse("0 0 1 * *").unwrap();
        assert!(first_of_month.matches(chrono::Utc.with_ymd_and_hms(2026, 12, 1, 0, 0, 0).unwrap()));
        assert!(
            !first_of_month.matches(chrono::Utc.with_ymd_and_hms(2026, 12, 2, 0, 0, 0).unwrap())
        );
        assert!(
            !first_of_month.matches(chrono::Utc.with_ymd_and_hms(2026, 12, 1, 1, 0, 0).unwrap())
        );

        // Sunday alias 7
        let sunday_7 = CronScheduleMatcher::parse("30 9 * * 7").unwrap();
        assert!(sunday_7.matches(sun_0930));
        assert!(!sunday_7.matches(mon_0930));

        // Invalid cron rejected
        assert!(CronScheduleMatcher::parse("*/0 * * * *").is_err());
        assert!(CronScheduleMatcher::parse("0 9 * *").is_err());
    }

    #[test]
    fn cap02_daily_planner_overdue_reminder_rollover_is_idempotent() {
        let dir = tempdir().unwrap();
        let db = Arc::new(AssistantDatabase::open(dir.path()).unwrap());
        let planner = DailyPlannerService::new(db.clone());
        let now = chrono::Utc::now();

        db.upsert_reminder(&aemeath_core::Reminder {
            id: "rem-overdue-1".into(),
            title: "Submit quarterly report".into(),
            notes: String::new(),
            due_at_utc: (now - chrono::Duration::days(2)).to_rfc3339(),
            recurrence: String::new(),
            status: "pending".into(),
            snoozed_until_utc: None,
            source: "manual".into(),
            created_at_utc: (now - chrono::Duration::days(3)).to_rfc3339(),
            updated_at_utc: (now - chrono::Duration::days(3)).to_rfc3339(),
        })
        .unwrap();

        let plan_before = planner.build_daily_plan().unwrap();
        assert!(plan_before.items.iter().any(|i| i.is_overdue));
        assert!(plan_before.summary_markdown.contains("[OVERDUE]"));

        let rep1 = planner.rollover_overdue_reminders_at(now).unwrap();
        assert_eq!(rep1.overdue_found, 1);
        assert_eq!(rep1.rolled_over_ids, vec!["rem-overdue-1".to_string()]);
        assert_eq!(db.list_reminders(false).unwrap().len(), 1);

        // Second rollover at same instant produces 0 changes and zero duplicate rows
        let rep2 = planner.rollover_overdue_reminders_at(now).unwrap();
        assert_eq!(rep2.overdue_found, 0);
        assert!(rep2.rolled_over_ids.is_empty());
        assert_eq!(db.list_reminders(false).unwrap().len(), 1);
    }

    #[test]
    fn capability_broker_file_organize_moves_and_undoes_reversibly() {
        let dir = tempdir().unwrap();
        let target = dir.path().join("downloads");
        std::fs::create_dir_all(&target).unwrap();
        std::fs::write(target.join("spec.md"), "# Spec").unwrap();
        std::fs::write(target.join("photo.png"), "pngbytes").unwrap();
        std::fs::write(target.join("main.rs"), "fn main() {}").unwrap();

        let db = Arc::new(AssistantDatabase::open(dir.path()).unwrap());
        let broker = CapabilityBroker::new(db, dir.path());

        let task = broker
            .propose_task(
                ExecutionProfile::LocalOnly,
                "Organize Downloads",
                "file.organize",
                &serde_json::json!({"target_dir": target.to_string_lossy()}),
                "Sort files into documents/images/code",
                "org-test-1",
            )
            .unwrap();
        let receipt = broker.approve_and_execute(&task.id, None).unwrap();
        assert!(receipt.can_undo);
        assert!(target.join("documents").join("spec.md").is_file());
        assert!(target.join("images").join("photo.png").is_file());
        assert!(target.join("code").join("main.rs").is_file());

        // Undo restores all moved files back to original paths
        broker.undo_receipt(&receipt.id).unwrap();
        assert!(target.join("spec.md").is_file());
        assert!(target.join("photo.png").is_file());
        assert!(target.join("main.rs").is_file());
    }

    #[tokio::test]
    async fn capability_broker_wires_real_feishu_send_message_dispatch() {
        use tokio::io::{AsyncReadExt, AsyncWriteExt};

        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        let received = Arc::new(std::sync::Mutex::new(String::new()));
        let rec_clone = Arc::clone(&received);
        tokio::spawn(async move {
            if let Ok((mut sock, _)) = listener.accept().await {
                let mut buf = vec![0u8; 4096];
                if let Ok(n) = sock.read(&mut buf).await {
                    *rec_clone.lock().unwrap() = String::from_utf8_lossy(&buf[..n]).into_owned();
                }
                let _ = sock
                    .write_all(b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\n{}")
                    .await;
            }
        });

        let dir = tempdir().unwrap();
        let db = Arc::new(AssistantDatabase::open(dir.path()).unwrap());
        let secrets = Arc::new(InMemorySecretStore::new());
        secrets.set_secret(
            aemeath_core::secret_keys::FEISHU_WEBHOOK_URL,
            &format!("http://{addr}/hook"),
        );
        secrets.set_secret(
            aemeath_core::secret_keys::FEISHU_WEBHOOK_SIGN_SECRET,
            "feishu-test-secret",
        );

        let cfg = AppConfig {
            execution_profile: ExecutionProfile::Hybrid,
            ..Default::default()
        };
        let cfg_arc = Arc::new(std::sync::Mutex::new(cfg));
        let feishu = Arc::new(FeishuAssistantService::new(db.clone(), secrets));
        let broker = CapabilityBroker::new(db, dir.path()).with_feishu(feishu, cfg_arc);

        let task = broker
            .propose_task(
                ExecutionProfile::Hybrid,
                "Daily Standup Card",
                "feishu.send_message",
                &serde_json::json!({"title": "Standup", "body": "All V8 Rust checks green!"}),
                "Send Feishu card",
                "feishu-send-1",
            )
            .unwrap();
        let receipt = broker
            .approve_and_execute_async(&task.id, None)
            .await
            .unwrap();
        assert!(receipt.summary.contains("Standup"));

        let req_dump = received.lock().unwrap().clone();
        assert!(req_dump.contains("All V8 Rust checks green!"));
        assert!(req_dump.contains("\"sign\""));
    }

    #[test]
    fn v81_forget_10_safe_forget_returns_candidates_on_ambiguity_and_rollover_command() {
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
        let router = LocalIntentRouter::new(planner, memory.clone(), extractor, rag, broker, ctx);
        let cfg = AppConfig::default();

        let m1 = memory
            .add_or_evolve_memory(
                "我喜欢早起喝热美式咖啡",
                "preference",
                "belief",
                "pref.coffee.morning",
                None,
                "user",
                0.9,
                0.8,
            )
            .unwrap()
            .unwrap();
        let m2 = memory
            .add_or_evolve_memory(
                "下午工作喜欢喝冰燕麦拿铁咖啡",
                "preference",
                "belief",
                "pref.coffee.afternoon",
                None,
                "user",
                0.9,
                0.8,
            )
            .unwrap()
            .unwrap();
        let neighbor = memory
            .add_or_evolve_memory(
                "周六习惯去书店阅读技术书籍",
                "preference",
                "belief",
                "pref.reading",
                None,
                "user",
                0.9,
                0.8,
            )
            .unwrap()
            .unwrap();
        db.upsert_memory_link(&aemeath_core::MemoryLink {
            id: "lnk-forget-guard".into(),
            source_memory_id: m1.id.clone(),
            target_memory_id: neighbor.id.clone(),
            relation_type: "related_entity".into(),
            weight: 0.9,
            created_at_utc: chrono::Utc::now().to_rfc3339(),
        })
        .unwrap();

        // Empty forget target rejected cleanly
        let empty = router.try_handle("t1", "forget   ", &cfg).unwrap();
        assert!(empty.handled);
        assert_eq!(empty.action_tag, "forget_invalid");
        assert_eq!(db.list_memories(true).unwrap().len(), 3);

        // Ambiguous forget ("咖啡" matches 2 items) MUST return candidate list with IDs and erase ZERO!
        let ambig = router.try_handle("t1", "forget 咖啡", &cfg).unwrap();
        assert!(ambig.handled);
        assert_eq!(ambig.action_tag, "forget_needs_confirmation");
        assert!(ambig.reply.contains(&m1.id));
        assert!(ambig.reply.contains(&m2.id));
        assert_eq!(
            db.list_memories(true).unwrap().len(),
            3,
            "Ambiguous forget must NEVER erase sibling or graph-linked memories!"
        );

        // Exact ID forget erases ONLY m1, leaving m2 and graph neighbor active!
        let exact = router
            .try_handle("t1", &format!("forget {}", m1.id), &cfg)
            .unwrap();
        assert!(exact.handled);
        assert_eq!(exact.action_tag, "memory_forgotten");
        assert_eq!(
            db.get_memory_by_id(&m1.id).unwrap().unwrap().status,
            "forgotten"
        );
        assert_eq!(
            db.get_memory_by_id(&m2.id).unwrap().unwrap().status,
            "active"
        );
        assert_eq!(
            db.get_memory_by_id(&neighbor.id).unwrap().unwrap().status,
            "active"
        );

        // Router `/rollover` command triggers `rollover_overdue_reminders`
        let past = (chrono::Utc::now() - chrono::Duration::days(1)).to_rfc3339();
        db.upsert_reminder(&aemeath_core::Reminder {
            id: "rem-router-rollover".into(),
            title: "Overdue item".into(),
            notes: String::new(),
            due_at_utc: past.clone(),
            recurrence: String::new(),
            status: "pending".into(),
            snoozed_until_utc: None,
            source: "manual".into(),
            created_at_utc: past.clone(),
            updated_at_utc: past,
        })
        .unwrap();
        let rolled = router.try_handle("t1", "/rollover", &cfg).unwrap();
        assert!(rolled.handled);
        assert_eq!(rolled.action_tag, "reminders_rolled_over");

        // P0-10 parity: unique substring-only hit MUST NOT tombstone (returns candidate for confirmation)!
        let unique_item = memory
            .add_or_evolve_memory(
                "Team deploys Rust binaries with cargo workspace",
                "work",
                "semantic",
                "",
                None,
                "user_explicit",
                0.95,
                0.85,
            )
            .unwrap()
            .unwrap();
        let substr_res = router
            .try_handle("t1", "forget cargo workspace", &cfg)
            .unwrap();
        assert!(substr_res.handled);
        assert_eq!(
            substr_res.action_tag, "forget_needs_confirmation",
            "Unique substring-only hit must ask for confirmation, NEVER auto-tombstone!"
        );
        assert!(substr_res.reply.contains(&unique_item.id));
        assert_eq!(
            db.get_memory_by_id(&unique_item.id)
                .unwrap()
                .unwrap()
                .status,
            "active"
        );

        // Exact normalized content match (different casing + extra spaces) DOES tombstone!
        let exact_content_res = router
            .try_handle(
                "t1",
                "forget   TEAM   DEPLOYS RUST BINARIES WITH CARGO WORKSPACE ",
                &cfg,
            )
            .unwrap();
        assert!(exact_content_res.handled);
        assert_eq!(exact_content_res.action_tag, "memory_forgotten");
        assert_eq!(
            db.get_memory_by_id(&unique_item.id)
                .unwrap()
                .unwrap()
                .status,
            "forgotten"
        );
        assert!(rolled.reply.contains("rem-router-rollover"));
    }

    #[test]
    fn v81_p1_policy_broker_atomic_double_approve_unknown_executor_and_dest_validation() {
        let dir = tempdir().unwrap();
        let db = Arc::new(AssistantDatabase::open(dir.path()).unwrap());
        let broker = Arc::new(CapabilityBroker::new(db.clone(), dir.path()));

        // 1. Concurrent / repeated double-approve executes strictly ONCE!
        let task = broker
            .propose_task(
                ExecutionProfile::LocalOnly,
                "Single Exec Note",
                "scratch_note.upsert",
                &serde_json::json!({"title": "Once", "content": "Only once!"}),
                "Create notes/once.md",
                "k-double-approve",
            )
            .unwrap();

        let mut handles = Vec::new();
        for _ in 0..4 {
            let b = Arc::clone(&broker);
            let tid = task.id.clone();
            handles.push(std::thread::spawn(move || {
                b.approve_and_execute(&tid, None)
            }));
        }
        let mut ok_count = 0usize;
        let mut err_count = 0usize;
        for h in handles {
            match h.join().unwrap() {
                Ok(_) => ok_count += 1,
                Err(_) => err_count += 1,
            }
        }
        assert_eq!(ok_count, 1, "Atomic claim must allow strictly 1 execution!");
        assert_eq!(err_count, 3);
        assert_eq!(db.list_receipts(10).unwrap().len(), 1);

        // 2. Unimplemented capability executor (`mcp.invoke_tool`) returns explicit Err (never fake success!)
        let mcp_task = broker
            .propose_task(
                ExecutionProfile::Hybrid,
                "Invoke MCP",
                "mcp.invoke_tool",
                &serde_json::json!({"server": "demo", "tool": "noop"}),
                "Invoke MCP tool",
                "k-mcp-unimpl",
            )
            .unwrap();
        let mcp_res = broker.approve_and_execute(&mcp_task.id, None);
        assert!(
            mcp_res.is_err(),
            "Unimplemented capability executor MUST return Err, not fake success!"
        );
        assert_eq!(
            db.get_task_by_id(&mcp_task.id).unwrap().unwrap().state,
            "failed"
        );

        // 3. `file.organize` rejects path traversal / absolute destination subdir
        let org_dir = dir.path().join("org_target");
        std::fs::create_dir_all(&org_dir).unwrap();
        std::fs::write(org_dir.join("a.txt"), "hello").unwrap();
        let bad_org = broker
            .propose_task(
                ExecutionProfile::LocalOnly,
                "Bad Organize",
                "file.organize",
                &serde_json::json!({
                    "target_dir": org_dir.to_string_lossy(),
                    "moves": [{"from": "a.txt", "to_subdir": "../escape"}]
                }),
                "Escape attempt",
                "k-bad-org",
            )
            .unwrap();
        assert!(broker.approve_and_execute(&bad_org.id, None).is_err());
        assert!(org_dir.join("a.txt").is_file());
    }

    #[test]
    fn v81_p1_cron_local_time_and_per_minute_dedup() {
        use chrono::{Local, TimeZone};

        let local_dt = Local
            .with_ymd_and_hms(2026, 12, 7, 9, 30, 15)
            .single()
            .unwrap();
        let mut rule = aemeath_core::AutomationRule {
            id: "cron-1".into(),
            name: "Morning Rollover".into(),
            trigger_kind: "cron".into(),
            schedule_expr: "30 9 * * 1-5".into(),
            target_path: String::new(),
            action_kind: "rollover_overdue_reminders".into(),
            action_payload: String::new(),
            enabled: true,
            last_run_utc: None,
            created_at_utc: local_dt.with_timezone(&chrono::Utc).to_rfc3339(),
        };
        assert!(CronScheduleMatcher::should_fire_rule(&rule, local_dt));

        // Same local minute deduplicated after firing
        rule.last_run_utc = Some(local_dt.with_timezone(&chrono::Utc).to_rfc3339());
        let same_min_later = Local
            .with_ymd_and_hms(2026, 12, 7, 9, 30, 50)
            .single()
            .unwrap();
        assert!(!CronScheduleMatcher::should_fire_rule(
            &rule,
            same_min_later
        ));
    }
}
