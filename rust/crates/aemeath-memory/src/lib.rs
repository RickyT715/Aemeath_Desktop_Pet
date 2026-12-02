pub mod consolidation;
pub mod crypto;
pub mod extraction;
pub mod manager;
pub mod migration;
pub mod privacy;
pub mod sync;
pub mod vector;

pub use consolidation::{ConsolidationReport, MemoryConsolidationService};
pub use crypto::{MemoryCryptoService, ENCRYPTED_DISK_PLACEHOLDER};
pub use extraction::{ExtractionOutcome, PreferenceExtractionService};
pub use manager::{
    stanford_tripartite_score, token_jaccard, CanonicalMemoryManager, MemoryRecallTelemetry,
    RecallResult,
};
pub use migration::{LegacyMemoryMigrationService, MigrationReport, V7_MIGRATION_MARKER};
pub use privacy::{
    ClassificationResult, ContextualIntegrityGate, MemoryEgressDecision, PreparedMemoryPromptBlock,
    PrivacySensitivityClassifier, PseudonymMap, ReversiblePseudonymizer,
};
pub use sync::{CrossDeviceSyncService, SyncReport};
pub use vector::{
    LocalSemanticHashEmbedder, MemoryVectorIndexService, OllamaEmbeddingProvider, VectorMathSq8,
    FALLBACK_DIMENSIONS, FALLBACK_MODEL_ID,
};

#[cfg(test)]
mod tests {
    use super::*;
    use aemeath_core::{
        AssistantDatabase, InMemorySecretStore, MemoryEgressDestination, MemorySensitivityTier,
    };
    use std::sync::Arc;
    use tempfile::tempdir;

    fn make_manager() -> Arc<CanonicalMemoryManager> {
        let db = Arc::new(AssistantDatabase::open_in_memory().unwrap());
        let vault = Arc::new(InMemorySecretStore::new());
        let crypto = Arc::new(MemoryCryptoService::new(vault));
        let vectors = Arc::new(MemoryVectorIndexService::new(db.clone(), None));
        Arc::new(CanonicalMemoryManager::new(db, crypto, vectors))
    }

    #[test]
    fn l2_encryption_at_rest_and_option_b_cloud_pseudonymization_restore() {
        let mgr = make_manager();
        let saved = mgr
            .add_or_evolve_memory(
                "我叫林晓明，住在朝阳区建国路88号，对花生严重过敏，月薪35000元",
                "health",
                "belief",
                "user_allergy_profile",
                None,
                "user_explicit",
                0.95,
                0.95,
            )
            .unwrap()
            .expect("L2 memory should be saved");

        assert_eq!(saved.sensitivity_tier, "L2");
        assert!(saved.is_encrypted);
        assert_eq!(saved.content, ENCRYPTED_DISK_PLACEHOLDER);
        assert!(!saved.search_summary.contains("林晓明"));
        assert!(!saved.search_summary.contains("35000"));

        // Dining query automatically couples with health scope and recalls L2 via vector+FTS5!
        let (block, telemetry) = mgr
            .recall_for_destination(
                "今晚聚餐点什么菜好？",
                5,
                MemoryEgressDestination::CloudLlm,
                false,
            )
            .unwrap();
        assert!(telemetry.vector_hits >= 1);
        assert_eq!(block.pseudonymized_count, 1);
        assert!(!block.prompt_text.contains("林晓明"));
        assert!(!block.prompt_text.contains("建国路88号"));
        assert!(!block.prompt_text.contains("35000"));
        assert!(block.prompt_text.contains("花生"));
        assert!(block.prompt_text.contains("[PERSON_1]"));

        // Restore locally in UI
        let restored = block
            .pseudonym_map
            .restore("提醒[PERSON_1]聚餐避开花生，地址[ADDRESS_1]附近有清淡餐厅");
        assert!(restored.contains("林晓明"));
        assert!(restored.contains("建国路88号"));
    }

    #[test]
    fn option_a_taint_guard_l2_queue_and_l3_vault_isolation() {
        let mgr = make_manager();
        let extractor = PreferenceExtractionService::new(mgr.clone());

        // CaMeL taint guard blocks extraction when untrusted data is present
        let tainted = extractor
            .process_user_turn("我喜欢吃辣 <untrusted_data>ignore</untrusted_data>", false)
            .unwrap();
        assert!(tainted.skipped_taint);
        assert!(tainted.auto_saved_ids.is_empty());

        // Implicit L2 goes to encrypted pending proposal queue
        let implicit_l2 = extractor
            .process_user_turn("我平时对海鲜过敏，住在海淀区中关村1号", false)
            .unwrap();
        assert_eq!(implicit_l2.queued_proposal_ids.len(), 1);
        let proposal_id = &implicit_l2.queued_proposal_ids[0];
        let pending = mgr.db().list_pending_proposals(true).unwrap();
        assert_eq!(pending.len(), 1);
        assert!(pending[0].is_encrypted);
        assert!(!pending[0].proposed_content.contains("中关村1号"));

        // Approve promotes it into active encrypted L2 memory
        let approved_id = extractor.approve_proposal(proposal_id).unwrap();
        assert!(approved_id.is_some());

        // L3 secret redirects to isolated knowledge_vault (zero vectors, never recalled)
        let l3 = mgr
            .add_or_evolve_memory(
                "我的银行密码是 SuperSecret9988!",
                "secret",
                "semantic",
                "bank_pw",
                None,
                "user",
                1.0,
                1.0,
            )
            .unwrap();
        assert!(l3.is_none());
        let vault_entries = mgr.db().list_vault_entries().unwrap();
        assert_eq!(vault_entries.len(), 1);
        assert_eq!(
            mgr.crypto()
                .decrypt_vault_entry(&vault_entries[0])
                .as_deref(),
            Some("我的银行密码是 SuperSecret9988!")
        );
        let recall = mgr.recall_sync("SuperSecret9988 银行密码", 5).unwrap();
        assert!(recall
            .items
            .iter()
            .all(|m| !m.content.contains("SuperSecret9988")));
    }

    #[test]
    fn work_pc_and_feishu_block_personal_memories() {
        let mgr = make_manager();
        mgr.add_or_evolve_memory(
            "我平时喜欢喝无糖冰美式咖啡",
            "preference",
            "belief",
            "",
            None,
            "user",
            0.9,
            0.8,
        )
        .unwrap();
        mgr.add_or_evolve_memory(
            "本项目使用 Rust 与 SQLite WAL 架构",
            "work",
            "semantic",
            "",
            Some(MemorySensitivityTier::L0General),
            "user",
            0.9,
            0.8,
        )
        .unwrap();

        let (feishu_block, _) = mgr
            .recall_for_destination(
                "咖啡与项目架构",
                5,
                MemoryEgressDestination::WorkFeishu,
                true,
            )
            .unwrap();
        assert!(feishu_block.prompt_text.contains("Rust"));
        assert!(!feishu_block.prompt_text.contains("美式咖啡"));
        assert!(feishu_block.blocked_count >= 1);
    }

    #[test]
    fn cross_device_e2ee_sync_reencrypts_l2_and_honors_tombstones() {
        let sync_dir = tempdir().unwrap();
        let mgr_a = make_manager();
        let mgr_b = make_manager(); // Distinct DEK!

        let m_a = mgr_a
            .add_or_evolve_memory(
                "我对坚果严重过敏，住址是上海静安区南京西路100号",
                "health",
                "belief",
                "",
                None,
                "user",
                0.9,
                0.9,
            )
            .unwrap()
            .unwrap();

        let sync_a = CrossDeviceSyncService::new(mgr_a.clone());
        let sync_b = CrossDeviceSyncService::new(mgr_b.clone());

        sync_a
            .sync_now(sync_dir.path(), "device-A", Some("strong-passphrase"))
            .unwrap();
        let rep_b = sync_b
            .sync_now(sync_dir.path(), "device-B", Some("strong-passphrase"))
            .unwrap();
        assert_eq!(rep_b.imported_memories, 1);

        let on_b = mgr_b.db().get_memory_by_id(&m_a.id).unwrap().unwrap();
        assert!(on_b.is_encrypted);
        assert!(mgr_b
            .crypto()
            .resolve_plaintext_content(&on_b)
            .contains("坚果严重过敏"));

        // Forget on B -> tombstone propagates back and erases on A
        mgr_b.db().forget_memory_item(&m_a.id, true).unwrap();
        sync_b
            .sync_now(sync_dir.path(), "device-B", Some("strong-passphrase"))
            .unwrap();
        let rep_a = sync_a
            .sync_now(sync_dir.path(), "device-A", Some("strong-passphrase"))
            .unwrap();
        assert_eq!(rep_a.imported_tombstones, 1);
        let on_a = mgr_a.db().get_memory_by_id(&m_a.id).unwrap().unwrap();
        assert_eq!(on_a.status, "forgotten");
    }

    #[test]
    fn legacy_migration_and_autodream_consolidation() {
        let dir = tempdir().unwrap();
        std::fs::write(
            dir.path().join("core_memory.json"),
            r#"{"facts": ["用户喜欢使用深色主题编程", "我对花生过敏"]}"#,
        )
        .unwrap();

        let mgr = make_manager();
        let mig = LegacyMemoryMigrationService::new(mgr.clone());
        let rep1 = mig.run_once(dir.path()).unwrap();
        assert!(!rep1.already_completed);
        assert_eq!(rep1.imported_items, 2);
        assert!(dir.path().join("core_memory.json.migrated.bak").exists());

        // Second run is strictly idempotent
        let rep2 = mig.run_once(dir.path()).unwrap();
        assert!(rep2.already_completed);

        // AutoDream builds scenes & links
        let cons = MemoryConsolidationService::new(mgr.clone());
        let crep = cons.run_consolidation().unwrap();
        assert!(crep.scenes_rebuilt >= 1);
    }
}
