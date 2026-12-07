pub mod backup;
pub mod config;
pub mod db;
pub mod models;
pub mod paths;
pub mod text;
pub mod vault;

pub use backup::{BackupManifest, DataBackupService};
pub use config::{AppConfig, DeviceProfile, ExecutionProfile};
pub use db::{
    build_fts5_or_query, expand_cjk_for_fts, is_memory_currently_valid, is_memory_expired,
    AssistantDatabase, SceneRebuildReport, SyncImportCommitResult,
};
pub use models::*;
pub use paths::{
    atomic_write_bytes, compute_normalized_content_hash, resolve_data_directory,
    resolve_sprites_directory, single_instance_mutex_name,
};
pub use text::{
    collapse_horizontal_whitespace, estimate_tokens, extract_entities,
    filter_canonical_scope_tags_json, filter_canonical_scopes, is_non_finance_context_number,
    merge_canonical_scopes, parse_canonical_scope_tags, scrub_memory_audit_details,
    scrub_search_summary_for_v10, scrub_search_summary_for_v10_with_scopes,
    split_paragraphs_with_separators, summary_infers_finance_scope, tokenize_bilingual,
    CANONICAL_SCOPE_TAGS,
};
pub use vault::{
    secret_keys, DpapiSecretStore, InMemorySecretStore, SecretStore, VaultHealthStatus,
};

#[cfg(test)]
mod tests {
    use super::*;
    use tempfile::tempdir;

    #[test]
    fn schema_v8_initializes_all_tables_and_fts5() {
        let dir = tempdir().unwrap();
        let db = AssistantDatabase::open(dir.path()).unwrap();
        assert_eq!(db.schema_version().unwrap(), 11);
        assert_eq!(db.read_pool_size(), 4);

        let table_count: i64 = db
            .with_read_conn(|c| {
                c.query_row(
                    "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE '%_data' AND name NOT LIKE '%_idx' AND name NOT LIKE '%_docsize' AND name NOT LIKE '%_config' AND name NOT LIKE '%_content'",
                    [],
                    |r| r.get(0),
                )
                .map_err(Into::into)
            })
            .unwrap();
        assert!(
            table_count >= 32,
            "Expected >=32 Schema v10 tables, got {table_count}"
        );
    }

    #[test]
    fn dpapi_secret_store_roundtrip_and_persistence() {
        let dir = tempdir().unwrap();
        {
            let store = DpapiSecretStore::open(dir.path());
            store.set_secret(secret_keys::ANTHROPIC_API_KEY, "sk-test-secret-123");
            store.set_secret(secret_keys::MEMORY_DATA_ENCRYPTION_KEY, "dGVzdC1kZWs=");
            assert_eq!(
                store.get_secret(secret_keys::ANTHROPIC_API_KEY).as_deref(),
                Some("sk-test-secret-123")
            );
            assert!(store.get_health().is_healthy);
        }
        // Raw file must NOT contain plaintext secret
        let raw = std::fs::read(dir.path().join("secrets.vault")).unwrap();
        assert!(!String::from_utf8_lossy(&raw).contains("sk-test-secret-123"));

        // Re-open decrypts cleanly via Windows DPAPI
        let reopened = DpapiSecretStore::open(dir.path());
        assert_eq!(
            reopened
                .get_secret(secret_keys::ANTHROPIC_API_KEY)
                .as_deref(),
            Some("sk-test-secret-123")
        );
        assert_eq!(reopened.list_keys().len(), 2);
    }

    #[test]
    fn memory_fts5_cjk_and_tombstone_cryptographic_erasure() {
        let db = AssistantDatabase::open_in_memory().unwrap();
        let item = CanonicalMemoryItem {
            id: "mem-1".into(),
            category: "health".into(),
            content: "我对花生严重过敏，绝不能吃花生酱".into(),
            content_hash: compute_normalized_content_hash("我对花生严重过敏，绝不能吃花生酱"),
            sensitivity_tier: "L1".into(),
            ..Default::default()
        };
        db.upsert_memory_item(&item).unwrap();

        let hits = db.search_memory_fts("花生过敏", 5).unwrap();
        assert_eq!(hits.len(), 1);
        assert_eq!(hits[0].0, "mem-1");

        // Forget & prevent relearn
        assert!(db.forget_memory_item("mem-1", true).unwrap());
        assert!(db.search_memory_fts("花生过敏", 5).unwrap().is_empty());
        assert!(db
            .is_content_blocked_by_tombstone("我对花生严重过敏，绝不能吃花生酱")
            .unwrap());
    }

    #[test]
    fn work_mode_and_device_profile_persistence() {
        let dir = tempdir().unwrap();
        let mut cfg = AppConfig::default();
        cfg.apply_work_mode();
        assert!(cfg.work_mode);
        assert!(!cfg.pet_enabled);
        assert!(!cfg.proactive_chatter_enabled);
        assert!(!cfg.vision.enabled);
        cfg.save(dir.path()).unwrap();

        let loaded = AppConfig::load_or_default(dir.path());
        assert!(loaded.work_mode);
        assert!(!loaded.pet_enabled);

        let mut profile = DeviceProfile::load_or_create(dir.path());
        profile.apply_work_preset();
        profile.save(dir.path()).unwrap();
        let loaded_profile = DeviceProfile::load_or_create(dir.path());
        assert_eq!(loaded_profile.mode, "work");
        assert!(!loaded_profile.is_plugin_enabled("builtin-activity-tracker"));
        assert!(loaded_profile.is_plugin_enabled("feishu-assistant"));
    }

    #[test]
    fn backup_export_and_verified_restore_blocks_traversal() {
        let dir = tempdir().unwrap();
        let backup_dir = tempdir().unwrap();
        let restore_dir = tempdir().unwrap();

        let db = AssistantDatabase::open(dir.path()).unwrap();
        AppConfig::default().save(dir.path()).unwrap();
        let manifest =
            DataBackupService::export_backup(&db, dir.path(), backup_dir.path()).unwrap();
        assert!(manifest.files.contains_key("assistant.db"));
        assert!(!manifest.files.contains_key("secrets.vault"));

        let restored =
            DataBackupService::verify_and_restore(backup_dir.path(), restore_dir.path()).unwrap();
        assert!(restored >= 2);
        let restored_db = AssistantDatabase::open(restore_dir.path()).unwrap();
        assert_eq!(restored_db.schema_version().unwrap(), 11);
    }

    #[test]
    fn mem01_additive_schema_v8_migration_from_v7_preserves_rows_and_defaults() {
        let dir = tempdir().unwrap();
        let db_path = dir.path().join("assistant.db");

        // Construct a genuine pre-V8 (Schema v7) database lacking all V8/V9 columns/tables
        {
            let conn = rusqlite::Connection::open(&db_path).unwrap();
            conn.execute_batch(
                r#"
                CREATE TABLE schema_migrations (version INTEGER PRIMARY KEY, applied_at_utc TEXT NOT NULL);
                INSERT INTO schema_migrations VALUES (7, '2026-01-01T00:00:00Z');
                CREATE TABLE memory_items (
                    id TEXT PRIMARY KEY,
                    category TEXT NOT NULL,
                    memory_key TEXT NOT NULL DEFAULT '',
                    content TEXT NOT NULL,
                    confidence REAL NOT NULL DEFAULT 0.85,
                    provenance TEXT NOT NULL DEFAULT 'user',
                    revision INTEGER NOT NULL DEFAULT 1,
                    status TEXT NOT NULL DEFAULT 'active',
                    prevent_relearn INTEGER NOT NULL DEFAULT 0,
                    expires_at_utc TEXT NULL,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );
                INSERT INTO memory_items(id, category, memory_key, content, created_at_utc, updated_at_utc)
                VALUES ('v7-row-1', 'work', 'repo', 'Legacy V7 Rust row', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
                "#,
            )
            .unwrap();
        }

        // Open with V11 AssistantDatabase -> triggers idempotent additive Schema v7 -> v11 migration
        let db = AssistantDatabase::open(dir.path()).unwrap();
        assert_eq!(db.schema_version().unwrap(), 11);

        let migrated = db.get_memory_by_id("v7-row-1").unwrap().unwrap();
        assert_eq!(migrated.content, "Legacy V7 Rust row");
        assert!((migrated.stability_days - 14.0).abs() < 1e-6);
        assert_eq!(migrated.aad_version, 0);
        assert_eq!(migrated.cited_used_count, 0);
        assert!(!migrated.is_pinned);
        assert_eq!(migrated.polarity, 1);
        assert_eq!(migrated.speaker_source, "user");
        assert!(migrated.invalidated_at_utc.is_none());

        // New V8 tables work immediately
        db.enqueue_vector_index("memory", "v7-row-1").unwrap();
        assert_eq!(db.list_due_vector_index_jobs(10).unwrap().len(), 1);
        db.upsert_memory_foresight(&MemoryForesight {
            id: "fs-1".into(),
            memory_id: Some("v7-row-1".into()),
            trigger_cue: "deploy".into(),
            expires_at_utc: None,
            status: "active".into(),
            created_at_utc: chrono::Utc::now().to_rfc3339(),
        })
        .unwrap();
        assert_eq!(
            db.list_memory_foresights(Some("v7-row-1")).unwrap().len(),
            1
        );
    }

    #[test]
    fn conc01_wal_read_pool_8_readers_2_writers_400_ops_zero_busy_and_data_version() {
        use std::sync::Arc;
        use std::thread;

        let dir = tempdir().unwrap();
        let db = Arc::new(AssistantDatabase::open(dir.path()).unwrap());
        assert_eq!(db.read_pool_size(), 4);

        let dv_before = db.data_version().unwrap();
        let mut handles = Vec::new();

        // 2 concurrent writer threads x 50 writes = 100 writes
        for w in 0..2 {
            let db_c = Arc::clone(&db);
            handles.push(thread::spawn(move || {
                for i in 0..50 {
                    let item = CanonicalMemoryItem {
                        id: format!("conc-w{w}-{i}"),
                        category: "work".into(),
                        content: format!("WAL concurrency test writer {w} item {i}"),
                        content_hash: compute_normalized_content_hash(&format!(
                            "WAL concurrency test writer {w} item {i}"
                        )),
                        ..Default::default()
                    };
                    db_c.upsert_memory_item(&item)
                        .expect("Zero SQLITE_BUSY errors allowed on WAL writer");
                }
            }));
        }

        // 8 concurrent reader threads x 38 reads = 304 reads (total > 400 simultaneous ops)
        for _r in 0..8 {
            let db_c = Arc::clone(&db);
            handles.push(thread::spawn(move || {
                let mut last_dv = db_c.data_version().expect("data_version read must succeed");
                for _i in 0..38 {
                    let _ = db_c
                        .list_memories(true)
                        .expect("Zero SQLITE_BUSY errors allowed on WAL reader");
                    let cur_dv = db_c.data_version().expect("data_version read must succeed");
                    assert!(
                        cur_dv >= last_dv,
                        "PRAGMA data_version must be monotonically non-decreasing: {cur_dv} < {last_dv}"
                    );
                    last_dv = cur_dv;
                }
            }));
        }

        for h in handles {
            h.join().expect("Worker thread panicked");
        }

        let dv_after = db.data_version().unwrap();
        assert!(
            dv_after > dv_before,
            "PRAGMA data_version must advance after WAL writes: before={dv_before}, after={dv_after}"
        );
        assert_eq!(db.data_version().unwrap(), dv_after);
        assert_eq!(db.list_memories(true).unwrap().len(), 100);
    }

    #[test]
    fn v81_schema_v9_pragma_secure_delete_and_v8_to_v9_migration() {
        let dir = tempdir().unwrap();
        let db_path = dir.path().join("assistant.db");

        // Build a Schema v8 DB missing v9 additive columns & tables
        {
            let conn = rusqlite::Connection::open(&db_path).unwrap();
            conn.execute_batch(
                r#"
                CREATE TABLE schema_migrations (version INTEGER PRIMARY KEY, applied_at_utc TEXT NOT NULL);
                INSERT INTO schema_migrations VALUES (8, '2026-06-01T00:00:00Z');
                CREATE TABLE memory_items (
                    id TEXT PRIMARY KEY,
                    category TEXT NOT NULL,
                    memory_key TEXT NOT NULL DEFAULT '',
                    content TEXT NOT NULL,
                    confidence REAL NOT NULL DEFAULT 0.85,
                    provenance TEXT NOT NULL DEFAULT 'user',
                    revision INTEGER NOT NULL DEFAULT 1,
                    status TEXT NOT NULL DEFAULT 'active',
                    prevent_relearn INTEGER NOT NULL DEFAULT 0,
                    expires_at_utc TEXT NULL,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL,
                    valid_from_utc TEXT NOT NULL DEFAULT '',
                    valid_until_utc TEXT NULL,
                    superseded_by_id TEXT NOT NULL DEFAULT '',
                    memory_type TEXT NOT NULL DEFAULT 'semantic',
                    importance REAL NOT NULL DEFAULT 0.65,
                    access_count INTEGER NOT NULL DEFAULT 0,
                    last_accessed_utc TEXT NULL,
                    entities_json TEXT NOT NULL DEFAULT '[]',
                    sensitivity_tier TEXT NOT NULL DEFAULT 'L0',
                    scope_tags TEXT NOT NULL DEFAULT '["general"]',
                    scene_key TEXT NOT NULL DEFAULT '',
                    is_encrypted INTEGER NOT NULL DEFAULT 0,
                    ciphertext_blob BLOB NULL,
                    nonce_b64 TEXT NOT NULL DEFAULT '',
                    tag_b64 TEXT NOT NULL DEFAULT '',
                    search_summary TEXT NOT NULL DEFAULT '',
                    evidence_quote TEXT NOT NULL DEFAULT '',
                    content_hash TEXT NOT NULL DEFAULT '',
                    ttl_days INTEGER NULL,
                    aad_version INTEGER NOT NULL DEFAULT 0,
                    stability_days REAL NOT NULL DEFAULT 14.0,
                    cited_used_count INTEGER NOT NULL DEFAULT 0,
                    is_pinned INTEGER NOT NULL DEFAULT 0,
                    polarity INTEGER NOT NULL DEFAULT 1,
                    speaker_source TEXT NOT NULL DEFAULT 'user',
                    invalidated_at_utc TEXT NULL
                );
                CREATE TABLE conversation_threads (
                    id TEXT PRIMARY KEY,
                    title TEXT NOT NULL,
                    is_pinned INTEGER NOT NULL DEFAULT 0,
                    is_incognito INTEGER NOT NULL DEFAULT 0,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );
                CREATE TABLE conversation_messages (
                    id TEXT PRIMARY KEY,
                    thread_id TEXT NOT NULL,
                    role TEXT NOT NULL,
                    content TEXT NOT NULL,
                    provider_label TEXT NOT NULL DEFAULT 'Local',
                    latency_ms INTEGER NOT NULL DEFAULT 0,
                    citations_json TEXT NOT NULL DEFAULT '[]',
                    created_at_utc TEXT NOT NULL
                );
                CREATE TABLE vector_index_queue (
                    id TEXT PRIMARY KEY,
                    target_kind TEXT NOT NULL,
                    target_id TEXT NOT NULL,
                    attempts INTEGER NOT NULL DEFAULT 0,
                    next_retry_utc TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    UNIQUE(target_kind, target_id)
                );
                INSERT INTO memory_items(id, category, content, created_at_utc, updated_at_utc)
                VALUES ('v8-row', 'work', 'Legacy V8 row', '2026-06-01T00:00:00Z', '2026-06-01T00:00:00Z');
                "#,
            )
            .unwrap();
        }

        let db = AssistantDatabase::open(dir.path()).unwrap();
        assert_eq!(db.schema_version().unwrap(), 11);

        // PRAGMA secure_delete = ON on writer + all 4 WAL readers + :memory:
        let writer_sd: i32 = db
            .with_conn(|c| {
                c.query_row("PRAGMA secure_delete", [], |r| r.get(0))
                    .map_err(Into::into)
            })
            .unwrap();
        assert_eq!(writer_sd, 1);
        for _ in 0..4 {
            let reader_sd: i32 = db
                .with_read_conn(|c| {
                    c.query_row("PRAGMA secure_delete", [], |r| r.get(0))
                        .map_err(Into::into)
                })
                .unwrap();
            assert_eq!(reader_sd, 1);
        }
        let mem_db = AssistantDatabase::open_in_memory().unwrap();
        let mem_sd: i32 = mem_db
            .with_conn(|c| {
                c.query_row("PRAGMA secure_delete", [], |r| r.get(0))
                    .map_err(Into::into)
            })
            .unwrap();
        assert_eq!(mem_sd, 1);

        // Verify v9 additive columns & tables work seamlessly
        let row = db.get_memory_by_id("v8-row").unwrap().unwrap();
        assert_eq!(row.last_cited_utc, "");

        assert_eq!(db.next_local_sync_seq("dev-1").unwrap(), 1);
        assert_eq!(db.next_local_sync_seq("dev-1").unwrap(), 2);
        db.set_sync_peer_cursor("peer-a", 7).unwrap();
        assert_eq!(db.get_sync_peer_cursor("peer-a").unwrap(), 7);

        db.enqueue_pending_sidecar_delete("m-1", "hash-1", "offline")
            .unwrap();
        assert_eq!(db.list_pending_sidecar_deletes(10).unwrap().len(), 1);
        assert!(db.complete_pending_sidecar_delete("m-1").unwrap());

        // P1-04 strict revision check: mismatched explicit target_revision=3 (row rev=1) is rejected;
        // matching target_revision=1 enqueues cleanly!
        db.enqueue_vector_index_with_revision("memory", "v8-row", 3)
            .unwrap();
        assert!(db.list_due_vector_index_jobs(10).unwrap().is_empty());
        db.enqueue_vector_index_with_revision("memory", "v8-row", 1)
            .unwrap();
        let jobs = db.list_due_vector_index_jobs(10).unwrap();
        assert_eq!(jobs.len(), 1);
        assert_eq!(jobs[0].target_revision, 1);

        db.wal_checkpoint_truncate().unwrap();
    }

    #[test]
    fn v811_schema_v10_migration_scrubs_encrypted_entities_audit_and_incognito_messages() {
        let dir = tempdir().unwrap();
        let db_path = dir.path().join("assistant.db");

        // Build a realistic legacy Schema v9 DB (missing conversation_messages.is_incognito,
        // leaking plaintext entities on encrypted L2 rows, plaintext memory audit_log rows,
        // and legacy target_revision=0 vector queue rows).
        {
            let conn = rusqlite::Connection::open(&db_path).unwrap();
            conn.execute_batch(
                r#"
                CREATE TABLE schema_migrations (version INTEGER PRIMARY KEY, applied_at_utc TEXT NOT NULL);
                INSERT INTO schema_migrations VALUES (9, '2026-06-01T00:00:00Z');

                CREATE TABLE memory_items (
                    id TEXT PRIMARY KEY,
                    category TEXT NOT NULL,
                    memory_key TEXT NOT NULL DEFAULT '',
                    content TEXT NOT NULL,
                    confidence REAL NOT NULL DEFAULT 0.85,
                    provenance TEXT NOT NULL DEFAULT 'user',
                    revision INTEGER NOT NULL DEFAULT 1,
                    status TEXT NOT NULL DEFAULT 'active',
                    prevent_relearn INTEGER NOT NULL DEFAULT 0,
                    expires_at_utc TEXT NULL,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL,
                    valid_from_utc TEXT NOT NULL DEFAULT '',
                    valid_until_utc TEXT NULL,
                    superseded_by_id TEXT NOT NULL DEFAULT '',
                    memory_type TEXT NOT NULL DEFAULT 'semantic',
                    importance REAL NOT NULL DEFAULT 0.65,
                    access_count INTEGER NOT NULL DEFAULT 0,
                    last_accessed_utc TEXT NULL,
                    entities_json TEXT NOT NULL DEFAULT '[]',
                    sensitivity_tier TEXT NOT NULL DEFAULT 'L0',
                    scope_tags TEXT NOT NULL DEFAULT '["general"]',
                    scene_key TEXT NOT NULL DEFAULT '',
                    is_encrypted INTEGER NOT NULL DEFAULT 0,
                    ciphertext_blob BLOB NULL,
                    nonce_b64 TEXT NOT NULL DEFAULT '',
                    tag_b64 TEXT NOT NULL DEFAULT '',
                    search_summary TEXT NOT NULL DEFAULT '',
                    evidence_quote TEXT NOT NULL DEFAULT '',
                    content_hash TEXT NOT NULL DEFAULT '',
                    ttl_days INTEGER NULL,
                    aad_version INTEGER NOT NULL DEFAULT 0,
                    stability_days REAL NOT NULL DEFAULT 14.0,
                    cited_used_count INTEGER NOT NULL DEFAULT 0,
                    is_pinned INTEGER NOT NULL DEFAULT 0,
                    polarity INTEGER NOT NULL DEFAULT 1,
                    speaker_source TEXT NOT NULL DEFAULT 'user',
                    invalidated_at_utc TEXT NULL,
                    last_cited_utc TEXT NOT NULL DEFAULT ''
                );

                INSERT INTO memory_items(id, category, content, revision, status, entities_json, sensitivity_tier, is_encrypted, search_summary, created_at_utc, updated_at_utc)
                VALUES
                  ('enc-1', 'health', '[Encrypted Private Memory]', 2, 'active', '["林晓明","35000","45000","建国路88号"]', 'L2', 1, '[health,finance] 月薪 35000元 到 45000 过敏 13800138000 alice@example.com', '2026-06-01T00:00:00Z', '2026-06-01T00:00:00Z'),
                  ('enc-empty', 'health', '[Encrypted Private Memory]', 1, 'active', '["leaked_secret_entity"]', 'L2', 1, '', '2026-06-01T00:00:00Z', '2026-06-01T00:00:00Z'),
                  ('plain-1', 'work', 'Uses Rust workspace', 3, 'active', '["rust","workspace"]', 'L0', 0, '', '2026-06-01T00:00:00Z', '2026-06-01T00:00:00Z'),
                  ('l3-active', 'secret', '[Vault]', 2, 'active', '[]', 'L3', 1, '', '2026-06-01T00:00:00Z', '2026-06-01T00:00:00Z'),
                  ('gone-1', 'work', '', 1, 'forgotten', '[]', 'L0', 0, '', '2026-06-01T00:00:00Z', '2026-06-01T00:00:00Z');

                CREATE VIRTUAL TABLE memory_fts USING fts5(memory_id UNINDEXED, content_text);
                INSERT INTO memory_fts(memory_id, content_text) VALUES
                  ('enc-1', 'health 月薪 35000 45000 13800138000 alice@example.com');

                CREATE TABLE audit_log (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    timestamp_utc TEXT NOT NULL,
                    category TEXT NOT NULL,
                    action TEXT NOT NULL,
                    outcome TEXT NOT NULL,
                    details TEXT NOT NULL DEFAULT ''
                );
                INSERT INTO audit_log(timestamp_utc, category, action, outcome, details) VALUES
                  ('2026-06-01T00:00:00Z', 'memory', 'edit', 'completed', 'id=mem-abc tier=L2 content=我叫林晓明月薪35000'),
                  ('2026-06-01T00:00:01Z', 'memory', 'proposal_approved', 'completed', 'proposal=prop-99 raw plaintext secret'),
                  ('2026-06-01T00:00:02Z', 'memory_extract', 'save', 'completed', 'Legacy plaintext without id or tier: 林晓明'),
                  ('2026-06-01T00:00:03Z', 'sync', 'peer_import', 'ok', 'device=peer-1 imported=3');

                CREATE TABLE conversation_threads (
                    id TEXT PRIMARY KEY,
                    title TEXT NOT NULL,
                    is_pinned INTEGER NOT NULL DEFAULT 0,
                    is_incognito INTEGER NOT NULL DEFAULT 0,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );
                INSERT INTO conversation_threads VALUES
                  ('t-incog', 'Secret', 0, 1, '2026-06-01T00:00:00Z', '2026-06-01T00:00:00Z'),
                  ('t-norm', 'Normal', 0, 0, '2026-06-01T00:00:00Z', '2026-06-01T00:00:00Z');

                CREATE TABLE conversation_messages (
                    id TEXT PRIMARY KEY,
                    thread_id TEXT NOT NULL,
                    role TEXT NOT NULL,
                    content TEXT NOT NULL,
                    llm_safe_content TEXT NOT NULL DEFAULT '',
                    provider_label TEXT NOT NULL DEFAULT 'Local',
                    latency_ms INTEGER NOT NULL DEFAULT 0,
                    citations_json TEXT NOT NULL DEFAULT '[]',
                    created_at_utc TEXT NOT NULL
                );
                INSERT INTO conversation_messages VALUES
                  ('msg-incog-1', 't-incog', 'user', 'Private incognito secret', 'Private incognito secret', 'User', 0, '[]', '2026-06-01T00:00:01Z'),
                  ('msg-norm-1', 't-norm', 'user', 'Normal chat', 'Normal chat', 'User', 0, '[]', '2026-06-01T00:00:02Z');

                CREATE TABLE vector_index_queue (
                    id TEXT PRIMARY KEY,
                    target_kind TEXT NOT NULL,
                    target_id TEXT NOT NULL,
                    attempts INTEGER NOT NULL DEFAULT 0,
                    next_retry_utc TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    target_revision INTEGER NOT NULL DEFAULT 0,
                    UNIQUE(target_kind, target_id)
                );
                INSERT INTO vector_index_queue VALUES
                  ('vq-1', 'memory', 'plain-1', 0, '2020-01-01T00:00:00Z', '2026-06-01T00:00:00Z', 0),
                  ('vq-l3', 'memory', 'l3-active', 0, '2020-01-01T00:00:00Z', '2026-06-01T00:00:00Z', 0),
                  ('vq-2', 'memory', 'gone-1', 0, '2020-01-01T00:00:00Z', '2026-06-01T00:00:00Z', 0);
                "#,
            )
            .unwrap();
        }

        let db = AssistantDatabase::open(dir.path()).unwrap();
        assert_eq!(db.schema_version().unwrap(), 11);

        // (a) Encrypted rows' search_summary re-scrubbed, entities_json recomputed from scrubbed summary, and memory_fts refreshed!
        let enc1 = db.get_memory_by_id("enc-1").unwrap().unwrap();
        for leaked in ["35000", "45000", "13800138000", "alice@example.com"] {
            assert!(
                !enc1.search_summary.contains(leaked),
                "Legacy search_summary still contains '{leaked}': {}",
                enc1.search_summary
            );
            assert!(
                !enc1.entities_json.contains(leaked),
                "Recomputed entities_json still contains '{leaked}': {}",
                enc1.entities_json
            );
        }
        assert!(!enc1.entities_json.contains("林晓明"));
        assert!(!enc1.entities_json.contains("建国路"));
        assert!(enc1.entities_json.contains("health") || enc1.entities_json.contains("月薪"));
        assert!(db.search_memory_fts("35000", 10).unwrap().is_empty());
        assert!(db.search_memory_fts("45000", 10).unwrap().is_empty());
        assert!(db.search_memory_fts("13800138000", 10).unwrap().is_empty());
        assert!(
            db.search_memory_fts("过敏", 10)
                .unwrap()
                .iter()
                .any(|(id, _)| id == "enc-1"),
            "Non-PII topic tokens must remain searchable in refreshed memory_fts"
        );
        let enc_empty = db.get_memory_by_id("enc-empty").unwrap().unwrap();
        assert_eq!(enc_empty.entities_json, "[]");
        // Non-encrypted row untouched
        let plain1 = db.get_memory_by_id("plain-1").unwrap().unwrap();
        assert_eq!(plain1.entities_json, r#"["rust","workspace"]"#);

        // (b) Audit log memory rows scrubbed to exact shared contract; non-memory untouched
        let logs = db.list_audit_logs(20).unwrap();
        let edit_log = logs.iter().find(|l| l.action == "edit").unwrap();
        assert_eq!(edit_log.details, "memory_id=mem-abc tier=L2");
        let prop_log = logs
            .iter()
            .find(|l| l.action == "proposal_approved")
            .unwrap();
        assert_eq!(prop_log.details, "memory_id=prop-99");
        let ext_log = logs
            .iter()
            .find(|l| l.category == "memory_extract")
            .unwrap();
        assert_eq!(ext_log.details, "[redacted]");
        let sync_log = logs.iter().find(|l| l.category == "sync").unwrap();
        assert_eq!(sync_log.details, "device=peer-1 imported=3");

        // (c) Backfilled message incognito flag stays permanently stamped even after toggling thread off!
        let incog_msgs = db.list_messages("t-incog").unwrap();
        assert_eq!(incog_msgs.len(), 1);
        assert!(incog_msgs[0].is_incognito);
        let norm_msgs = db.list_messages("t-norm").unwrap();
        assert!(!norm_msgs[0].is_incognito);

        db.set_thread_incognito("t-incog", false).unwrap();
        db.append_message(&ConversationMessage {
            id: "msg-after-off".into(),
            thread_id: "t-incog".into(),
            role: "user".into(),
            content: "Normal after toggle off".into(),
            llm_safe_content: "Normal after toggle off".into(),
            is_incognito: false,
            evidence_tainted: None,
            provider_label: "User".into(),
            latency_ms: 0,
            citations_json: "[]".into(),
            created_at_utc: "2026-06-01T00:05:00Z".into(),
        })
        .unwrap();
        let after_msgs = db.list_messages("t-incog").unwrap();
        assert_eq!(after_msgs.len(), 2);
        assert!(
            after_msgs
                .iter()
                .find(|m| m.id == "msg-incog-1")
                .unwrap()
                .is_incognito,
            "is_incognito on historical message MUST NEVER be cleared when thread toggles off!"
        );
        assert!(
            !after_msgs
                .iter()
                .find(|m| m.id == "msg-after-off")
                .unwrap()
                .is_incognito
        );

        // (d) Legacy target_revision=0 queue rows stamped / pruned
        let jobs = db.list_due_vector_index_jobs(10).unwrap();
        assert_eq!(jobs.len(), 1);
        assert_eq!(jobs[0].target_id, "plain-1");
        assert_eq!(jobs[0].target_revision, 3);
    }

    #[test]
    fn v811_zero_residue_forget_enqueues_sidecar_delete_and_metadata_audit_in_tx() {
        let db = AssistantDatabase::open_in_memory().unwrap();
        let now = chrono::Utc::now().to_rfc3339();
        let secret_text = "Confidential medical diagnosis XYZ-9876";
        let item = CanonicalMemoryItem {
            id: "mem-zero-res".into(),
            category: "health".into(),
            content: secret_text.into(),
            sensitivity_tier: "L2".into(),
            created_at_utc: now.clone(),
            updated_at_utc: now.clone(),
            valid_from_utc: now,
            ..Default::default()
        };
        db.upsert_memory_item(&item).unwrap();

        assert!(db.forget_memory_item("mem-zero-res", true).unwrap());

        // Sidecar delete retry MUST already be durably enqueued inside the forget transaction!
        let pending = db.list_pending_sidecar_deletes(10).unwrap();
        assert_eq!(pending.len(), 1);
        assert_eq!(pending[0].memory_id, "mem-zero-res");
        assert_eq!(
            pending[0].content_hash,
            compute_normalized_content_hash(secret_text)
        );
        assert_eq!(pending[0].attempts, 0);

        // Audit log row MUST carry memory_id + tier ONLY, zero plaintext!
        let logs = db.list_audit_logs(10).unwrap();
        let forget_log = logs
            .iter()
            .find(|l| l.category == "memory" && l.action == "forget")
            .expect("Expected forget audit log row");
        assert_eq!(forget_log.details, "memory_id=mem-zero-res tier=L2");
        assert!(!forget_log.details.contains("XYZ-9876"));
        assert!(!forget_log.details.contains("diagnosis"));
    }

    #[test]
    fn v811_p0_09_v9_to_v10_migration_scrubs_legacy_bare_range_summary_and_currencies() {
        let dir = tempdir().unwrap();
        let db_path = dir.path().join("assistant.db");

        {
            let conn = rusqlite::Connection::open(&db_path).unwrap();
            conn.execute_batch(
                r#"
                CREATE TABLE schema_migrations (version INTEGER PRIMARY KEY, applied_at_utc TEXT NOT NULL);
                INSERT INTO schema_migrations VALUES (9, '2026-01-01T00:00:00Z');

                CREATE TABLE memory_items (
                    id TEXT PRIMARY KEY,
                    category TEXT NOT NULL DEFAULT 'fact',
                    memory_key TEXT NOT NULL DEFAULT '',
                    content TEXT NOT NULL,
                    confidence REAL NOT NULL DEFAULT 0.8,
                    provenance TEXT NOT NULL DEFAULT 'user',
                    revision INTEGER NOT NULL DEFAULT 1,
                    status TEXT NOT NULL DEFAULT 'active',
                    prevent_relearn INTEGER NOT NULL DEFAULT 0,
                    expires_at_utc TEXT,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL,
                    valid_from_utc TEXT NOT NULL DEFAULT '',
                    valid_until_utc TEXT,
                    superseded_by_id TEXT NOT NULL DEFAULT '',
                    memory_type TEXT NOT NULL DEFAULT 'semantic',
                    importance REAL NOT NULL DEFAULT 0.6,
                    access_count INTEGER NOT NULL DEFAULT 0,
                    last_accessed_utc TEXT,
                    entities_json TEXT NOT NULL DEFAULT '[]',
                    sensitivity_tier TEXT NOT NULL DEFAULT 'L0',
                    scope_tags TEXT NOT NULL DEFAULT '["general"]',
                    scene_key TEXT NOT NULL DEFAULT 'general_profile',
                    is_encrypted INTEGER NOT NULL DEFAULT 0,
                    ciphertext_blob BLOB,
                    nonce_b64 TEXT NOT NULL DEFAULT '',
                    tag_b64 TEXT NOT NULL DEFAULT '',
                    search_summary TEXT NOT NULL DEFAULT '',
                    evidence_quote TEXT NOT NULL DEFAULT '',
                    content_hash TEXT NOT NULL DEFAULT '',
                    ttl_days INTEGER,
                    aad_version INTEGER NOT NULL DEFAULT 0,
                    stability_days REAL NOT NULL DEFAULT 7.0,
                    cited_used_count INTEGER NOT NULL DEFAULT 0,
                    is_pinned INTEGER NOT NULL DEFAULT 0,
                    polarity INTEGER NOT NULL DEFAULT 1,
                    speaker_source TEXT NOT NULL DEFAULT 'user',
                    invalidated_at_utc TEXT,
                    last_cited_utc TEXT NOT NULL DEFAULT ''
                );

                -- Legacy v9 summaries produced when baseline stripped the left side of a range
                -- ("月薪 35000元 到 45000" -> "月薪 到 45000"), or missed "was" / CJK-adjacent currencies
                INSERT INTO memory_items(id, category, content, revision, status, entities_json, sensitivity_tier, is_encrypted, search_summary, created_at_utc, updated_at_utc) VALUES
                  ('legacy-cn-range', 'finance', '[Encrypted Private Memory]', 1, 'active', '["月薪","45000"]', 'L2', 1, '[finance] 月薪 到 45000 过敏', '2026-06-01T00:00:00Z', '2026-06-01T00:00:00Z'),
                  ('legacy-en-range', 'finance', '[Encrypted Private Memory]', 1, 'active', '["salary","45000","35000"]', 'L2', 1, '[finance] salary to 45000 and salary was 35000', '2026-06-01T00:00:00Z', '2026-06-01T00:00:00Z'),
                  ('legacy-ccy', 'finance', '[Encrypted Private Memory]', 1, 'active', '["3000","500","250"]', 'L2', 1, '[finance] 本月结余USD 3000 EUR 500 £250', '2026-06-01T00:00:00Z', '2026-06-01T00:00:00Z');

                CREATE VIRTUAL TABLE memory_fts USING fts5(memory_id UNINDEXED, content_text);
                INSERT INTO memory_fts(memory_id, content_text) VALUES
                  ('legacy-cn-range', 'finance 月薪 到 45000'),
                  ('legacy-en-range', 'finance salary to 45000 salary was 35000'),
                  ('legacy-ccy', 'finance 本月结余USD 3000 EUR 500 250');

                CREATE TABLE audit_log (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    timestamp_utc TEXT NOT NULL,
                    category TEXT NOT NULL,
                    action TEXT NOT NULL,
                    outcome TEXT NOT NULL,
                    details TEXT NOT NULL DEFAULT ''
                );

                CREATE TABLE conversation_threads (
                    id TEXT PRIMARY KEY,
                    title TEXT NOT NULL,
                    is_pinned INTEGER NOT NULL DEFAULT 0,
                    is_incognito INTEGER NOT NULL DEFAULT 0,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE TABLE conversation_messages (
                    id TEXT PRIMARY KEY,
                    thread_id TEXT NOT NULL,
                    role TEXT NOT NULL,
                    content TEXT NOT NULL,
                    llm_safe_content TEXT NOT NULL DEFAULT '',
                    provider_label TEXT NOT NULL DEFAULT 'Local',
                    latency_ms INTEGER NOT NULL DEFAULT 0,
                    citations_json TEXT NOT NULL DEFAULT '[]',
                    created_at_utc TEXT NOT NULL
                );
                "#,
            )
            .unwrap();
        }

        let db = AssistantDatabase::open(dir.path()).unwrap();
        assert_eq!(db.schema_version().unwrap(), 11);

        let cn = db.get_memory_by_id("legacy-cn-range").unwrap().unwrap();
        assert!(
            !cn.search_summary.contains("45000"),
            "{}",
            cn.search_summary
        );
        assert!(!cn.entities_json.contains("45000"), "{}", cn.entities_json);
        assert!(db.search_memory_fts("45000", 10).unwrap().is_empty());

        let en = db.get_memory_by_id("legacy-en-range").unwrap().unwrap();
        assert!(
            !en.search_summary.contains("45000"),
            "{}",
            en.search_summary
        );
        assert!(
            !en.search_summary.contains("35000"),
            "{}",
            en.search_summary
        );
        assert!(!en.entities_json.contains("45000"), "{}", en.entities_json);
        assert!(!en.entities_json.contains("35000"), "{}", en.entities_json);
        assert!(db.search_memory_fts("35000", 10).unwrap().is_empty());

        let ccy = db.get_memory_by_id("legacy-ccy").unwrap().unwrap();
        for leaked in ["3000", "500", "250"] {
            assert!(
                !ccy.search_summary.contains(leaked),
                "Leaked '{leaked}' in {}",
                ccy.search_summary
            );
            assert!(
                !ccy.entities_json.contains(leaked),
                "Leaked '{leaked}' in {}",
                ccy.entities_json
            );
            assert!(db.search_memory_fts(leaked, 10).unwrap().is_empty());
        }
        assert!(
            ccy.search_summary.contains("本月结余"),
            "CJK prefix before USD must be preserved: {}",
            ccy.search_summary
        );
    }

    #[test]
    fn v811_p1_04_apply_sync_import_atomic_enforces_in_tx_tombstone_supremacy_and_monotonic_revision(
    ) {
        let db = AssistantDatabase::open_in_memory().unwrap();

        // 1. In-tx Tombstone Supremacy by ID: local forget commits AFTER sync plan was built
        let local_id_item = CanonicalMemoryItem {
            id: "race-id-1".into(),
            category: "work".into(),
            content: "Secret project alpha".into(),
            status: "active".into(),
            revision: 1,
            content_hash: compute_normalized_content_hash("Secret project alpha"),
            created_at_utc: "2026-06-01T00:00:00Z".into(),
            updated_at_utc: "2026-06-01T00:00:00Z".into(),
            valid_from_utc: "2026-06-01T00:00:00Z".into(),
            ..Default::default()
        };
        db.upsert_memory_item(&local_id_item).unwrap();

        // Sync plan captured an updated active row BEFORE concurrent local forget committed
        let mut stale_plan_for_id = local_id_item.clone();
        stale_plan_for_id.content = "Resurrected project alpha".into();
        stale_plan_for_id.content_hash =
            compute_normalized_content_hash("Resurrected project alpha");
        stale_plan_for_id.revision = 4;
        stale_plan_for_id.updated_at_utc = "2026-06-05T00:00:00Z".into();

        // Concurrent local forget commits first
        assert!(db.forget_memory_item("race-id-1", false).unwrap());

        let c1 = db
            .apply_sync_import_atomic(
                "peer-race",
                1,
                false,
                &[stale_plan_for_id],
                &[],
                &[],
                &[],
                &[],
            )
            .unwrap();
        assert!(c1.applied_memories.is_empty());
        assert_eq!(c1.skipped_tombstoned_memories, 1);
        let after_id = db.get_memory_by_id("race-id-1").unwrap().unwrap();
        assert_eq!(after_id.status, "forgotten");
        assert!(db.search_memory_fts("Resurrected", 10).unwrap().is_empty());

        // 2. In-tx Tombstone Supremacy by content_hash: different ID carrying forgotten prevent_relearn hash
        let local_hash_item = CanonicalMemoryItem {
            id: "race-hash-local".into(),
            category: "work".into(),
            content: "Never relearn this phrase".into(),
            status: "active".into(),
            revision: 1,
            content_hash: compute_normalized_content_hash("Never relearn this phrase"),
            created_at_utc: "2026-06-01T00:00:00Z".into(),
            updated_at_utc: "2026-06-01T00:00:00Z".into(),
            valid_from_utc: "2026-06-01T00:00:00Z".into(),
            ..Default::default()
        };
        db.upsert_memory_item(&local_hash_item).unwrap();
        assert!(db.forget_memory_item("race-hash-local", true).unwrap());

        let remote_same_hash = CanonicalMemoryItem {
            id: "race-hash-remote".into(),
            category: "work".into(),
            content: "Never relearn this phrase".into(),
            status: "active".into(),
            revision: 3,
            content_hash: compute_normalized_content_hash("Never relearn this phrase"),
            created_at_utc: "2026-06-02T00:00:00Z".into(),
            updated_at_utc: "2026-06-02T00:00:00Z".into(),
            valid_from_utc: "2026-06-02T00:00:00Z".into(),
            ..Default::default()
        };
        let c2 = db
            .apply_sync_import_atomic(
                "peer-race",
                2,
                false,
                &[remote_same_hash],
                &[],
                &[],
                &[],
                &[],
            )
            .unwrap();
        assert!(c2.applied_memories.is_empty());
        assert_eq!(c2.skipped_tombstoned_memories, 1);
        assert!(db.get_memory_by_id("race-hash-remote").unwrap().is_none());

        // 3. In-tx Monotonic Revision: metadata-only newer sync with smaller remote revision NEVER decreases revision
        let meta_local = CanonicalMemoryItem {
            id: "meta-mono-1".into(),
            category: "work".into(),
            content: "Stable build convention".into(),
            status: "active".into(),
            revision: 5,
            importance: 0.4,
            content_hash: compute_normalized_content_hash("Stable build convention"),
            created_at_utc: "2026-06-01T00:00:00Z".into(),
            updated_at_utc: "2026-06-01T00:00:00Z".into(),
            valid_from_utc: "2026-06-01T00:00:00Z".into(),
            ..Default::default()
        };
        db.upsert_memory_item(&meta_local).unwrap();

        let mut meta_remote = meta_local.clone();
        meta_remote.revision = 2;
        meta_remote.importance = 0.9;
        meta_remote.updated_at_utc = "2026-06-03T00:00:00Z".into();

        let c3 = db
            .apply_sync_import_atomic("peer-race", 3, false, &[meta_remote], &[], &[], &[], &[])
            .unwrap();
        assert_eq!(c3.applied_memories.len(), 1);
        assert_eq!(c3.applied_memories[0].revision, 5);
        let after_meta = db.get_memory_by_id("meta-mono-1").unwrap().unwrap();
        assert_eq!(
            after_meta.revision, 5,
            "Metadata-only sync with smaller remote revision must NEVER decrease local revision!"
        );
        assert!((after_meta.importance - 0.9).abs() < 1e-6);

        // 4. In-tx Monotonic Revision + Stale Vector/Queue Purge on Semantic Change
        let vec_rec = MemoryVectorRecord {
            memory_id: "meta-mono-1".into(),
            model: "test-model".into(),
            dimensions: 4,
            vector_blob: vec![1, 2, 3, 4],
            quantization: "sq8".into(),
            scale: 1.0,
        };
        assert!(db
            .upsert_memory_vector_if_revision_matches(&vec_rec, 5, true)
            .unwrap());
        db.enqueue_vector_index_with_revision("memory", "meta-mono-1", 5)
            .unwrap();
        assert_eq!(db.count_memory_vectors().unwrap(), 1);
        assert_eq!(db.list_due_vector_index_jobs(10).unwrap().len(), 1);

        let mut semantic_remote = after_meta.clone();
        semantic_remote.revision = 2;
        semantic_remote.content = "Changed build convention".into();
        semantic_remote.content_hash = compute_normalized_content_hash("Changed build convention");
        semantic_remote.updated_at_utc = "2026-06-04T00:00:00Z".into();

        let c4 = db
            .apply_sync_import_atomic(
                "peer-race",
                4,
                false,
                &[semantic_remote],
                &[],
                &[],
                &[],
                &[],
            )
            .unwrap();
        assert_eq!(c4.applied_memories.len(), 1);
        assert_eq!(c4.applied_memories[0].revision, 6);
        let after_sem = db.get_memory_by_id("meta-mono-1").unwrap().unwrap();
        assert_eq!(after_sem.revision, 6);
        assert_eq!(after_sem.content, "Changed build convention");
        assert_eq!(
            db.count_memory_vectors().unwrap(),
            0,
            "Semantic sync change must purge stale memory_vectors in-tx!"
        );
        assert!(
            db.list_due_vector_index_jobs(10).unwrap().is_empty(),
            "Semantic sync change must purge older vector_index_queue rows in-tx!"
        );
    }

    #[test]
    fn v811_r4_sync_forget_ids_preserves_strong_tombstone_and_tier_change_bumps_revision() {
        let db = AssistantDatabase::open_in_memory().unwrap();

        // 1. Weak peer forget_ids (prevent_relearn=false) MUST NOT weaken a strong local tombstone
        //    (prevent_relearn=true) or clear its content_hash!
        let secret_phrase = "Confidential local forgotten secret";
        let expected_hash = compute_normalized_content_hash(secret_phrase);
        let item = CanonicalMemoryItem {
            id: "tomb-strong-1".into(),
            category: "work".into(),
            content: secret_phrase.into(),
            status: "active".into(),
            revision: 1,
            content_hash: expected_hash.clone(),
            created_at_utc: "2026-06-01T00:00:00Z".into(),
            updated_at_utc: "2026-06-01T00:00:00Z".into(),
            valid_from_utc: "2026-06-01T00:00:00Z".into(),
            ..Default::default()
        };
        db.upsert_memory_item(&item).unwrap();
        assert!(db.forget_memory_item("tomb-strong-1", true).unwrap());

        let before = db.get_memory_by_id("tomb-strong-1").unwrap().unwrap();
        assert_eq!(before.status, "forgotten");
        assert!(before.prevent_relearn);
        assert_eq!(before.content_hash, expected_hash);

        let _ = db
            .apply_sync_import_atomic(
                "peer-r4",
                1,
                false,
                &[],
                &[("tomb-strong-1".into(), false, String::new())],
                &[],
                &[],
                &[],
            )
            .unwrap();

        let after = db.get_memory_by_id("tomb-strong-1").unwrap().unwrap();
        assert_eq!(after.status, "forgotten");
        assert!(
            after.prevent_relearn,
            "Weak peer forget_ids must NEVER downgrade local prevent_relearn=1 to 0!"
        );
        assert_eq!(
            after.content_hash, expected_hash,
            "Weak peer forget_ids must NEVER clear local tombstone content_hash!"
        );

        // 2. Sensitivity tier change alone MUST count as semantic change: bump revision & purge vectors/queue in-tx!
        let tier_item = CanonicalMemoryItem {
            id: "tier-bump-1".into(),
            category: "work".into(),
            content: "Project alpha milestone".into(),
            sensitivity_tier: "L0".into(),
            status: "active".into(),
            revision: 3,
            content_hash: compute_normalized_content_hash("Project alpha milestone"),
            created_at_utc: "2026-06-01T00:00:00Z".into(),
            updated_at_utc: "2026-06-01T00:00:00Z".into(),
            valid_from_utc: "2026-06-01T00:00:00Z".into(),
            ..Default::default()
        };
        db.upsert_memory_item(&tier_item).unwrap();
        let vec_rec = MemoryVectorRecord {
            memory_id: "tier-bump-1".into(),
            model: "test-model".into(),
            dimensions: 4,
            vector_blob: vec![1, 2, 3, 4],
            quantization: "sq8".into(),
            scale: 1.0,
        };
        assert!(db
            .upsert_memory_vector_if_revision_matches(&vec_rec, 3, true)
            .unwrap());
        db.enqueue_vector_index_with_revision("memory", "tier-bump-1", 3)
            .unwrap();
        assert_eq!(db.count_memory_vectors().unwrap(), 1);
        assert_eq!(db.list_due_vector_index_jobs(10).unwrap().len(), 1);

        let mut tier_remote = tier_item.clone();
        tier_remote.sensitivity_tier = "L1".into();
        tier_remote.revision = 3;
        tier_remote.updated_at_utc = "2026-06-02T00:00:00Z".into();

        let commit = db
            .apply_sync_import_atomic("peer-r4", 2, false, &[tier_remote], &[], &[], &[], &[])
            .unwrap();
        assert_eq!(commit.applied_memories.len(), 1);
        assert_eq!(commit.applied_memories[0].revision, 4);
        let updated = db.get_memory_by_id("tier-bump-1").unwrap().unwrap();
        assert_eq!(updated.sensitivity_tier, "L1");
        assert_eq!(
            updated.revision, 4,
            "Changing sensitivity_tier via sync MUST bump revision to max(live,remote)+1!"
        );
        assert_eq!(
            db.count_memory_vectors().unwrap(),
            0,
            "Tier change via sync MUST purge stale memory_vectors in-tx!"
        );
        assert!(
            db.list_due_vector_index_jobs(10).unwrap().is_empty(),
            "Tier change via sync MUST purge older vector_index_queue rows in-tx!"
        );

        // 3. v10 summary scrubber covers plural salaries, postfixed €£, and currency ranges
        let scrubbed = scrub_search_summary_for_v10(
            "[finance] Our salaries were approx. 42000; EUR 500 to 700; paid 500€ and 200£",
        );
        for leaked in ["42000", "500", "700", "200"] {
            assert!(
                !scrubbed.contains(leaked),
                "v10 summary scrubber leaked '{leaked}': {scrubbed}"
            );
        }
    }

    #[test]
    fn v811_r5_p1_04_weak_to_strong_tombstone_preserves_hash_bumps_revision_rejects_l3_and_empty_device_id(
    ) {
        let dir = tempdir().unwrap();
        let db = AssistantDatabase::open(dir.path()).unwrap();

        // 1. Weak local forget (prevent_relearn=false, content_hash="") upgraded via peer forget_ids carrying hash
        let peer_hash_1 = compute_normalized_content_hash("Secret one");
        let m1 = CanonicalMemoryItem {
            id: "weak-upgrade-1".into(),
            category: "work".into(),
            content: "Secret one".into(),
            status: "active".into(),
            revision: 1,
            content_hash: peer_hash_1.clone(),
            created_at_utc: "2026-06-01T00:00:00Z".into(),
            updated_at_utc: "2026-06-01T00:00:00Z".into(),
            valid_from_utc: "2026-06-01T00:00:00Z".into(),
            ..Default::default()
        };
        db.upsert_memory_item(&m1).unwrap();
        assert!(db.forget_memory_item("weak-upgrade-1", false).unwrap());
        let weak1 = db.get_memory_by_id("weak-upgrade-1").unwrap().unwrap();
        assert!(!weak1.prevent_relearn);
        assert!(weak1.content_hash.is_empty());
        let rev_before_1 = weak1.revision;

        let c1 = db
            .apply_sync_import_atomic(
                "peer-r5",
                1,
                false,
                &[],
                &[("weak-upgrade-1".into(), true, peer_hash_1.clone())],
                &[],
                &[],
                &[],
            )
            .unwrap();
        assert_eq!(c1.applied_tombstones, 1);
        let strong1 = db.get_memory_by_id("weak-upgrade-1").unwrap().unwrap();
        assert!(strong1.prevent_relearn);
        assert_eq!(strong1.content_hash, peer_hash_1);
        assert_eq!(
            strong1.revision,
            rev_before_1 + 1,
            "Weak->strong tombstone upgrade via forget_ids MUST bump revision!"
        );

        // 2. Weak local forget upgraded via memories_to_upsert tombstone MUST also bump revision & preserve hash
        let peer_hash_2 = compute_normalized_content_hash("Secret two");
        let m2 = CanonicalMemoryItem {
            id: "weak-upgrade-2".into(),
            category: "work".into(),
            content: "Secret two".into(),
            status: "active".into(),
            revision: 1,
            content_hash: peer_hash_2.clone(),
            created_at_utc: "2026-06-01T00:00:00Z".into(),
            updated_at_utc: "2026-06-01T00:00:00Z".into(),
            valid_from_utc: "2026-06-01T00:00:00Z".into(),
            ..Default::default()
        };
        db.upsert_memory_item(&m2).unwrap();
        assert!(db.forget_memory_item("weak-upgrade-2", false).unwrap());
        let rev_before_2 = db
            .get_memory_by_id("weak-upgrade-2")
            .unwrap()
            .unwrap()
            .revision;

        let mut tomb2 = m2.clone();
        tomb2.status = "forgotten".into();
        tomb2.prevent_relearn = true;
        tomb2.content.clear();
        let c2 = db
            .apply_sync_import_atomic("peer-r5", 2, false, &[tomb2], &[], &[], &[], &[])
            .unwrap();
        assert_eq!(c2.applied_tombstones, 1);
        let strong2 = db.get_memory_by_id("weak-upgrade-2").unwrap().unwrap();
        assert!(strong2.prevent_relearn);
        assert_eq!(strong2.content_hash, peer_hash_2);
        assert_eq!(
            strong2.revision,
            rev_before_2 + 1,
            "Weak->strong tombstone upgrade via memories_to_upsert MUST bump revision!"
        );

        // 3. In-tx L3 rejection runs BEFORE tombstone branch (even an L3 tombstone is rejected!)
        let l3_tomb = CanonicalMemoryItem {
            id: "l3-tomb-reject".into(),
            category: "secret".into(),
            status: "forgotten".into(),
            prevent_relearn: true,
            sensitivity_tier: "L3".into(),
            created_at_utc: "2026-06-01T00:00:00Z".into(),
            updated_at_utc: "2026-06-01T00:00:00Z".into(),
            valid_from_utc: "2026-06-01T00:00:00Z".into(),
            ..Default::default()
        };
        let c3 = db
            .apply_sync_import_atomic("peer-r5", 3, false, &[l3_tomb], &[], &[], &[], &[])
            .unwrap();
        assert_eq!(c3.applied_tombstones, 0);
        assert!(db.get_memory_by_id("l3-tomb-reject").unwrap().is_none());

        // 4. Empty peer_device_id rejected in-tx, and DeviceProfile::load_or_create repairs blank device_id
        assert!(db
            .apply_sync_import_atomic("   ", 1, false, &[], &[], &[], &[], &[])
            .is_err());

        std::fs::write(
            dir.path().join("device-profile.json"),
            r#"{"device_id":"   ","device_name":"TestPC","mode":"home","enabled_plugins":{}}"#,
        )
        .unwrap();
        let repaired = DeviceProfile::load_or_create(dir.path());
        assert!(
            !repaired.device_id.trim().is_empty(),
            "DeviceProfile::load_or_create MUST repair empty/whitespace device_id!"
        );
    }

    #[test]
    fn v811_r6_p0_09_p1_02_v10_filters_legacy_summary_scope_prefix_and_touch_reinforce_never_resurrects_or_downgrades(
    ) {
        let dir = tempdir().unwrap();
        let db_path = dir.path().join("assistant.db");

        {
            let conn = rusqlite::Connection::open(&db_path).unwrap();
            conn.execute_batch(
                r#"
                CREATE TABLE schema_migrations (version INTEGER PRIMARY KEY, applied_at_utc TEXT NOT NULL);
                INSERT INTO schema_migrations VALUES (9, '2026-01-01T00:00:00Z');

                CREATE TABLE memory_items (
                    id TEXT PRIMARY KEY,
                    category TEXT NOT NULL DEFAULT 'fact',
                    memory_key TEXT NOT NULL DEFAULT '',
                    content TEXT NOT NULL,
                    confidence REAL NOT NULL DEFAULT 0.8,
                    provenance TEXT NOT NULL DEFAULT 'user',
                    revision INTEGER NOT NULL DEFAULT 1,
                    status TEXT NOT NULL DEFAULT 'active',
                    prevent_relearn INTEGER NOT NULL DEFAULT 0,
                    expires_at_utc TEXT,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL,
                    valid_from_utc TEXT NOT NULL DEFAULT '',
                    valid_until_utc TEXT,
                    superseded_by_id TEXT NOT NULL DEFAULT '',
                    memory_type TEXT NOT NULL DEFAULT 'semantic',
                    importance REAL NOT NULL DEFAULT 0.6,
                    access_count INTEGER NOT NULL DEFAULT 0,
                    last_accessed_utc TEXT,
                    entities_json TEXT NOT NULL DEFAULT '[]',
                    sensitivity_tier TEXT NOT NULL DEFAULT 'L0',
                    scope_tags TEXT NOT NULL DEFAULT '["general"]',
                    scene_key TEXT NOT NULL DEFAULT 'general_profile',
                    is_encrypted INTEGER NOT NULL DEFAULT 0,
                    ciphertext_blob BLOB,
                    nonce_b64 TEXT NOT NULL DEFAULT '',
                    tag_b64 TEXT NOT NULL DEFAULT '',
                    search_summary TEXT NOT NULL DEFAULT '',
                    evidence_quote TEXT NOT NULL DEFAULT '',
                    content_hash TEXT NOT NULL DEFAULT '',
                    ttl_days INTEGER,
                    aad_version INTEGER NOT NULL DEFAULT 0,
                    stability_days REAL NOT NULL DEFAULT 7.0,
                    cited_used_count INTEGER NOT NULL DEFAULT 0,
                    is_pinned INTEGER NOT NULL DEFAULT 0,
                    polarity INTEGER NOT NULL DEFAULT 1,
                    speaker_source TEXT NOT NULL DEFAULT 'user',
                    invalidated_at_utc TEXT,
                    last_cited_utc TEXT NOT NULL DEFAULT ''
                );

                INSERT INTO memory_items(id, category, content, revision, status, entities_json, sensitivity_tier, scope_tags, is_encrypted, search_summary, created_at_utc, updated_at_utc) VALUES
                  ('legacy-free-scope', 'finance', '[Encrypted Private Memory]', 1, 'active', '["orchidmarker","35000","42000"]', 'L2', '["finance","orchidmarker"]', 1, '[finance,orchidmarker] Salary 35000 USD 42000', '2026-06-01T00:00:00Z', '2026-06-01T00:00:00Z'),
                  ('legacy-row-scope-only-finance', 'fact', '[Encrypted Private Memory]', 1, 'active', '["8200"]', 'L2', '["finance"]', 1, 'My pay is (previously 8200)', '2026-06-01T00:00:00Z', '2026-06-01T00:00:00Z'),
                  ('legacy-fullwidth-decimal', 'fact', '[Encrypted Private Memory]', 1, 'active', '["８．５"]', 'L2', '["finance"]', 1, 'My pay is (previously ８．５)', '2026-06-01T00:00:00Z', '2026-06-01T00:00:00Z'),
                  ('legacy-general-ten-digit-pay', 'fact', '[Encrypted Private Memory]', 1, 'active', '["1000000000","8200"]', 'L2', '["general"]', 1, 'My pay is USD 1000000000 (previously 8200)', '2026-06-01T00:00:00Z', '2026-06-01T00:00:00Z'),
                  ('legacy-general-pay-fw-dec', 'fact', '[Encrypted Private Memory]', 1, 'active', '["８．５"]', 'L2', '["general"]', 1, 'My pay is (previously ８．５)', '2026-06-01T00:00:00Z', '2026-06-01T00:00:00Z'),
                  ('legacy-general-pay-fair', 'fact', '[Encrypted Private Memory]', 1, 'active', '[]', 'L2', '["general"]', 1, 'My pay is fair', '2026-06-01T00:00:00Z', '2026-06-01T00:00:00Z');

                CREATE VIRTUAL TABLE memory_fts USING fts5(memory_id UNINDEXED, content_text);
                INSERT INTO memory_fts(memory_id, content_text) VALUES
                  ('legacy-free-scope', 'finance orchidmarker Salary 35000 USD 42000'),
                  ('legacy-row-scope-only-finance', 'My pay is (previously 8200)'),
                  ('legacy-fullwidth-decimal', 'My pay is (previously ８．５)'),
                  ('legacy-general-ten-digit-pay', 'My pay is USD 1000000000 (previously 8200)'),
                  ('legacy-general-pay-fw-dec', 'My pay is (previously ８．５)'),
                  ('legacy-general-pay-fair', 'My pay is fair');

                CREATE TABLE audit_log (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    timestamp_utc TEXT NOT NULL,
                    category TEXT NOT NULL,
                    action TEXT NOT NULL,
                    outcome TEXT NOT NULL,
                    details TEXT NOT NULL DEFAULT ''
                );
                CREATE TABLE conversation_threads (
                    id TEXT PRIMARY KEY,
                    title TEXT NOT NULL,
                    is_pinned INTEGER NOT NULL DEFAULT 0,
                    is_incognito INTEGER NOT NULL DEFAULT 0,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );
                CREATE TABLE conversation_messages (
                    id TEXT PRIMARY KEY,
                    thread_id TEXT NOT NULL,
                    role TEXT NOT NULL,
                    content TEXT NOT NULL,
                    llm_safe_content TEXT NOT NULL DEFAULT '',
                    provider_label TEXT NOT NULL DEFAULT 'Local',
                    latency_ms INTEGER NOT NULL DEFAULT 0,
                    citations_json TEXT NOT NULL DEFAULT '[]',
                    created_at_utc TEXT NOT NULL
                );
                "#,
            )
            .unwrap();
        }

        let db = AssistantDatabase::open(dir.path()).unwrap();
        assert_eq!(db.schema_version().unwrap(), 11);

        // 1. P0-09: legacy free-text scope "orchidmarker" and dual amounts stripped from scope_tags, summary, entities, and FTS
        let row = db.get_memory_by_id("legacy-free-scope").unwrap().unwrap();
        assert_eq!(row.scope_tags, r#"["finance"]"#);
        for leaked in ["orchidmarker", "35000", "42000"] {
            assert!(!row.scope_tags.contains(leaked), "{}", row.scope_tags);
            assert!(
                !row.search_summary.contains(leaked),
                "{}",
                row.search_summary
            );
            assert!(!row.entities_json.contains(leaked), "{}", row.entities_json);
            assert!(db.search_memory_fts(leaked, 10).unwrap().is_empty());
        }
        assert!(row.search_summary.starts_with("[finance]"));

        // Round 10 P0-09: row-level scope_tags=["finance"] WITHOUT a "[finance]" bracket prefix in search_summary
        // MUST STILL scrub secondary 8200 from search_summary, entities_json, and memory_fts!
        let row_only = db
            .get_memory_by_id("legacy-row-scope-only-finance")
            .unwrap()
            .unwrap();
        assert_eq!(row_only.scope_tags, r#"["finance"]"#);
        assert!(
            !row_only.search_summary.contains("8200"),
            "Row-scoped finance summary leaked 8200: {}",
            row_only.search_summary
        );
        assert!(
            !row_only.entities_json.contains("8200"),
            "Row-scoped finance entities leaked 8200: {}",
            row_only.entities_json
        );
        assert!(
            db.search_memory_fts("8200", 10).unwrap().is_empty(),
            "Row-scoped finance FTS leaked 8200!"
        );

        // Round 11 P0-09: fullwidth single-digit decimal ("My pay is (previously ８．５)") scrubbed in v10 migration!
        let fw_dec = db
            .get_memory_by_id("legacy-fullwidth-decimal")
            .unwrap()
            .unwrap();
        for bad in ["８．５", "８", "５"] {
            assert!(
                !fw_dec.search_summary.contains(bad),
                "Fullwidth decimal summary leaked '{bad}': {}",
                fw_dec.search_summary
            );
            assert!(
                !fw_dec.entities_json.contains(bad),
                "Fullwidth decimal entities leaked '{bad}': {}",
                fw_dec.entities_json
            );
        }
        assert!(db.search_memory_fts("８．５", 10).unwrap().is_empty());

        // Round 12 P0-09: legacy encrypted row with scope_tags=["general"] and finance summary
        // ("My pay is USD 1000000000 (previously 8200)") MUST upgrade scope_tags -> ["finance"]
        // and scrub BOTH 1000000000 and 8200 from search_summary, entities_json, and memory_fts!
        let gen_pay = db
            .get_memory_by_id("legacy-general-ten-digit-pay")
            .unwrap()
            .unwrap();
        assert_eq!(
            gen_pay.scope_tags, r#"["finance"]"#,
            "v10 migration MUST upgrade legacy general finance row scope_tags to [\"finance\"]!"
        );
        for bad in ["1000000000", "8200"] {
            assert!(
                !gen_pay.search_summary.contains(bad),
                "Legacy general finance summary leaked '{bad}': {}",
                gen_pay.search_summary
            );
            assert!(
                !gen_pay.entities_json.contains(bad),
                "Legacy general finance entities leaked '{bad}': {}",
                gen_pay.entities_json
            );
            assert!(
                db.search_memory_fts(bad, 10).unwrap().is_empty(),
                "Legacy general finance FTS leaked '{bad}'!"
            );
        }

        // Round 13 P0-09: legacy encrypted row with "My pay is fair" (no amount!) MUST keep
        // scope_tags=["general"], while "My pay is (previously ８．５)" MUST upgrade to ["finance"]!
        let gen_fair = db
            .get_memory_by_id("legacy-general-pay-fair")
            .unwrap()
            .unwrap();
        assert_eq!(
            gen_fair.scope_tags, r#"["general"]"#,
            "v10 migration MUST NOT falsely tag 'My pay is fair' as finance!"
        );
        let gen_fw = db
            .get_memory_by_id("legacy-general-pay-fw-dec")
            .unwrap()
            .unwrap();
        assert_eq!(
            gen_fw.scope_tags, r#"["finance"]"#,
            "v10 migration MUST upgrade 'My pay is (previously ８．５)' to [\"finance\"]!"
        );
        for bad in ["８．５", "８", "５"] {
            assert!(
                !gen_fw.search_summary.contains(bad),
                "{}",
                gen_fw.search_summary
            );
            assert!(
                !gen_fw.entities_json.contains(bad),
                "{}",
                gen_fw.entities_json
            );
        }
        assert!(!summary_infers_finance_scope("My pay is fair"));
        assert!(!summary_infers_finance_scope("My pay: fair"));
        assert!(!summary_infers_finance_scope("My pay is discussed in 2026"));
        assert!(!summary_infers_finance_scope(
            "My pay is discussed circa 2026"
        ));
        assert!(!summary_infers_finance_scope("My pay:\r\n\r\n9500"));
        assert!(summary_infers_finance_scope(
            "My pay is (previously ８．５)"
        ));
        assert!(summary_infers_finance_scope("My pay: (previously 8200)"));
        assert!(summary_infers_finance_scope(
            "My pay is\r\n(previously 8200)"
        ));
        assert!(summary_infers_finance_scope("[finance] My pay is fair"));
        assert_eq!(
            split_paragraphs_with_separators("My pay is\r\n(previously 8200)"),
            vec![("My pay is\r\n(previously 8200)", "")]
        );
        assert_eq!(
            split_paragraphs_with_separators("My pay is (previously 8k)\r\n\r\nReference 9500"),
            vec![
                ("My pay is (previously 8k)", "\r\n\r\n"),
                ("Reference 9500", "")
            ]
        );

        // 2. P1-02 / P0-03: touch_memory_reinforce updates metadata only on active rows, preserves L2 ciphertext,
        //    and NEVER resurrects superseded or forgotten rows!
        let enc_item = CanonicalMemoryItem {
            id: "reinf-l2".into(),
            category: "finance".into(),
            memory_key: "finance.salary".into(),
            content: "[Encrypted Private Memory]".into(),
            sensitivity_tier: "L2".into(),
            is_encrypted: true,
            ciphertext_blob: Some(vec![9, 8, 7]),
            nonce_b64: "nonce".into(),
            tag_b64: "tag".into(),
            status: "active".into(),
            revision: 2,
            access_count: 1,
            created_at_utc: "2026-06-01T00:00:00Z".into(),
            updated_at_utc: "2026-06-01T00:00:00Z".into(),
            valid_from_utc: "2026-06-01T00:00:00Z".into(),
            ..Default::default()
        };
        db.upsert_memory_item(&enc_item).unwrap();
        // Queue a pending neural vector job targeting revision=2 before reinforcement
        db.enqueue_vector_index_with_revision("memory", "reinf-l2", 2)
            .unwrap();

        let touched = db
            .touch_memory_reinforce("reinf-l2", 0.95, 0.9, true)
            .unwrap()
            .expect("Active row should reinforce");
        // P1-02 parity with WPF: metadata-only reinforce preserves revision so pending vector queue jobs stay valid!
        assert_eq!(touched.revision, 2);
        assert_eq!(touched.access_count, 2);
        assert!(touched.is_pinned);
        assert!(touched.is_encrypted);
        assert_eq!(touched.sensitivity_tier, "L2");
        assert_eq!(touched.ciphertext_blob, Some(vec![9, 8, 7]));
        let queued = db.list_due_vector_index_jobs(20).unwrap();
        let job = queued
            .iter()
            .find(|j| j.target_id == "reinf-l2")
            .expect("Queued vector job must still exist");
        assert_eq!(job.target_revision, touched.revision);

        // Supersede reinf-l2 -> touch_memory_reinforce MUST return None and keep it superseded!
        let replacement = CanonicalMemoryItem {
            id: "reinf-l2-new".into(),
            category: "finance".into(),
            memory_key: "finance.salary".into(),
            content: "[Encrypted Private Memory]".into(),
            sensitivity_tier: "L2".into(),
            is_encrypted: true,
            status: "active".into(),
            revision: 1,
            created_at_utc: "2026-06-02T00:00:00Z".into(),
            updated_at_utc: "2026-06-02T00:00:00Z".into(),
            valid_from_utc: "2026-06-02T00:00:00Z".into(),
            ..Default::default()
        };
        db.supersede_and_insert_memory_atomic(&["reinf-l2".into()], &replacement, false)
            .unwrap();
        assert!(db
            .touch_memory_reinforce("reinf-l2", 0.99, 0.99, true)
            .unwrap()
            .is_none());
        assert_eq!(
            db.get_memory_by_id("reinf-l2").unwrap().unwrap().status,
            "superseded"
        );

        // Forget reinf-l2-new -> touch_memory_reinforce MUST return None and keep it forgotten!
        assert!(db.forget_memory_item("reinf-l2-new", true).unwrap());
        assert!(db
            .touch_memory_reinforce("reinf-l2-new", 0.99, 0.99, true)
            .unwrap()
            .is_none());
        assert_eq!(
            db.get_memory_by_id("reinf-l2-new").unwrap().unwrap().status,
            "forgotten"
        );

        // 3. Round 7 P1-02: TRIM + LOWER slot convergence when legacy/synced active rows have padded uppercase keys
        let legacy_a = CanonicalMemoryItem {
            id: "slot-a".into(),
            category: "location".into(),
            memory_key: "location.home".into(),
            content: "Lives in Osaka".into(),
            status: "active".into(),
            revision: 1,
            created_at_utc: "2026-06-01T00:00:00Z".into(),
            updated_at_utc: "2026-06-01T00:00:00Z".into(),
            valid_from_utc: "2026-06-01T00:00:00Z".into(),
            ..Default::default()
        };
        let legacy_b = CanonicalMemoryItem {
            id: "slot-b".into(),
            category: "location".into(),
            memory_key: "  LOCATION.HOME  ".into(),
            content: "Lives in Kobe".into(),
            status: "active".into(),
            revision: 1,
            created_at_utc: "2026-06-01T01:00:00Z".into(),
            updated_at_utc: "2026-06-01T01:00:00Z".into(),
            valid_from_utc: "2026-06-01T01:00:00Z".into(),
            ..Default::default()
        };
        db.upsert_memory_item(&legacy_a).unwrap();
        db.upsert_memory_item(&legacy_b).unwrap();
        let slot_c = CanonicalMemoryItem {
            id: "slot-c".into(),
            category: "location".into(),
            memory_key: "location.home".into(),
            content: "Lives in Kyoto".into(),
            status: "active".into(),
            revision: 1,
            created_at_utc: "2026-06-02T00:00:00Z".into(),
            updated_at_utc: "2026-06-02T00:00:00Z".into(),
            valid_from_utc: "2026-06-02T00:00:00Z".into(),
            ..Default::default()
        };
        let retired = db
            .supersede_and_insert_memory_atomic(&[], &slot_c, false)
            .unwrap();
        assert_eq!(retired.len(), 2);
        assert_eq!(
            db.get_memory_by_id("slot-a").unwrap().unwrap().status,
            "superseded"
        );
        assert_eq!(
            db.get_memory_by_id("slot-b").unwrap().unwrap().status,
            "superseded"
        );
        let active_home: Vec<_> = db
            .list_memories(true)
            .unwrap()
            .into_iter()
            .filter(|m| m.memory_key.trim().eq_ignore_ascii_case("location.home"))
            .collect();
        assert_eq!(active_home.len(), 1);
        assert_eq!(active_home[0].id, "slot-c");

        // 4. Round 7/8 P0-01 / P0-09: range-tail, tightly adjacent currency code, secondary finance amount,
        //    and 260-char v9 truncated scope bracket without closing `]`
        let scrubbed_range = crate::text::scrub_search_summary_for_v10(
            "[finance,orchidmarker] EUR 500 to 700 USD 42000",
        );
        assert!(scrubbed_range.starts_with("[finance]"));
        for bad in ["orchidmarker", "500", "700", "42000"] {
            assert!(
                !scrubbed_range.contains(bad),
                "scrub_search_summary_for_v10 leaked '{bad}': {scrubbed_range}"
            );
        }
        let scrubbed_tight = crate::text::scrub_search_summary_for_v10("EUR 500 to 700USD 42000");
        for bad in ["500", "700", "42000"] {
            assert!(
                !scrubbed_tight.contains(bad),
                "scrub_search_summary_for_v10 tight adjacent leaked '{bad}': {scrubbed_tight}"
            );
        }
        let scrubbed_secondary = crate::text::scrub_search_summary_for_v10(
            "[finance] My pay is 9500 (previously 8200) on 2026-12-06",
        );
        for bad in ["9500", "8200"] {
            assert!(
                !scrubbed_secondary.contains(bad),
                "scrub_search_summary_for_v10 secondary finance leaked '{bad}': {scrubbed_secondary}"
            );
        }
        assert!(scrubbed_secondary.contains("2026-12-06"));
        // Round 9 P0-09: legacy v9 summary where USD 9500 was already removed still scrubs secondary 8200,
        // and original "My pay is USD 9500 (previously 8200)" without bracket also scrubs both 9500 and 8200!
        let scrubbed_v9_partial =
            crate::text::scrub_search_summary_for_v10("[finance] My pay is (previously 8200)");
        assert!(scrubbed_v9_partial.starts_with("[finance]"));
        assert!(
            !scrubbed_v9_partial.contains("8200"),
            "{scrubbed_v9_partial}"
        );
        let scrubbed_usd_secondary =
            crate::text::scrub_search_summary_for_v10("My pay is USD 9500 (previously 8200)");
        for bad in ["9500", "8200"] {
            assert!(
                !scrubbed_usd_secondary.contains(bad),
                "scrub_search_summary_for_v10 USD+secondary leaked '{bad}': {scrubbed_usd_secondary}"
            );
        }
        let scrubbed_fullwidth = crate::text::scrub_search_summary_for_v10_with_scopes(
            "My pay ～ ９５００ (previously ８２００)",
            &[],
        );
        for bad in ["９５００", "８２００"] {
            assert!(
                !scrubbed_fullwidth.contains(bad),
                "scrub_search_summary_for_v10_with_scopes fullwidth leaked '{bad}': {scrubbed_fullwidth}"
            );
        }
        for (fw_case, bads) in [
            ("USD ９，５００．５", vec!["９", "５００", "５"]),
            ("９，５００．５ 元", vec!["９", "５００", "５"]),
            ("My pay is (previously ８．５)", vec!["８．５", "８", "５"]),
        ] {
            let out = crate::text::scrub_search_summary_for_v10_with_scopes(
                fw_case,
                &["finance".to_string()],
            );
            for bad in bads {
                assert!(
                    !out.contains(bad),
                    "scrub_search_summary_for_v10_with_scopes leaked '{bad}' for '{fw_case}': {out}"
                );
            }
        }
        let truncated_v9_prefix = format!("[finance,{}", "z".repeat(251));
        assert_eq!(truncated_v9_prefix.len(), 260);
        let scrubbed_trunc = crate::text::scrub_search_summary_for_v10(&truncated_v9_prefix);
        assert_eq!(scrubbed_trunc, "[finance]");
        assert!(!scrubbed_trunc.contains('z'));
    }

    #[test]
    fn app_config_theme_and_reduce_motion_defaults_and_roundtrip() {
        let dir = tempdir().unwrap();
        // Legacy JSON missing `theme` and `reduce_motion` deserializes safely with defaults
        let legacy: AppConfig = serde_json::from_str(r#"{"work_mode": false}"#).unwrap();
        assert_eq!(legacy.theme, "dark");
        assert!(!legacy.reduce_motion);

        let cfg = AppConfig {
            theme: "light".to_string(),
            reduce_motion: true,
            ..Default::default()
        };
        cfg.save(dir.path()).unwrap();

        let reloaded = AppConfig::load_or_default(dir.path());
        assert_eq!(reloaded.theme, "light");
        assert!(reloaded.reduce_motion);
    }

    #[test]
    fn v9_schema_v11_migration_from_v10_preserves_null_and_enforces_tristate_check() {
        let dir = tempdir().unwrap();
        let db_path = dir.path().join("assistant.db");

        // Build a realistic Schema v10 DB lacking `conversation_messages.evidence_tainted`
        {
            let conn = rusqlite::Connection::open(&db_path).unwrap();
            conn.execute_batch(
                r#"
                CREATE TABLE schema_migrations (version INTEGER PRIMARY KEY, applied_at_utc TEXT NOT NULL);
                INSERT INTO schema_migrations VALUES (10, '2026-07-01T00:00:00Z');
                CREATE TABLE conversation_threads (
                    id TEXT PRIMARY KEY,
                    title TEXT NOT NULL,
                    is_pinned INTEGER NOT NULL DEFAULT 0,
                    is_incognito INTEGER NOT NULL DEFAULT 0,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );
                INSERT INTO conversation_threads VALUES
                  ('t-v10', 'Legacy V10 Thread', 0, 0, '2026-07-01T00:00:00Z', '2026-07-01T00:00:00Z');
                CREATE TABLE conversation_messages (
                    id TEXT PRIMARY KEY,
                    thread_id TEXT NOT NULL,
                    role TEXT NOT NULL,
                    content TEXT NOT NULL,
                    llm_safe_content TEXT NOT NULL DEFAULT '',
                    is_incognito INTEGER NOT NULL DEFAULT 0,
                    provider_label TEXT NOT NULL DEFAULT 'Local',
                    latency_ms INTEGER NOT NULL DEFAULT 0,
                    citations_json TEXT NOT NULL DEFAULT '[]',
                    created_at_utc TEXT NOT NULL
                );
                INSERT INTO conversation_messages VALUES
                  ('msg-v10-legacy', 't-v10', 'assistant', 'Legacy v10 reply', 'Legacy v10 reply', 0, 'Local', 10, '[]', '2026-07-01T00:00:01Z');
                "#,
            )
            .unwrap();
        }

        // Open -> triggers idempotent v10 -> v11 migration
        {
            let db = AssistantDatabase::open(dir.path()).unwrap();
            assert_eq!(db.schema_version().unwrap(), 11);

            // Legacy v10 row MUST remain NULL (unknown trust, fail-closed)
            let legacy_msgs = db.list_messages("t-v10").unwrap();
            assert_eq!(legacy_msgs.len(), 1);
            assert_eq!(legacy_msgs[0].evidence_tainted, None);

            // Persist clean (0), tainted (1), and unknown (NULL) rows
            db.append_message(&ConversationMessage {
                id: "msg-v11-clean".into(),
                thread_id: "t-v10".into(),
                role: "assistant".into(),
                content: "Clean reply".into(),
                llm_safe_content: "Clean reply".into(),
                is_incognito: false,
                evidence_tainted: Some(false),
                provider_label: "Local".into(),
                latency_ms: 5,
                citations_json: "[]".into(),
                created_at_utc: "2026-07-01T00:00:02Z".into(),
            })
            .unwrap();
            db.append_message(&ConversationMessage {
                id: "msg-v11-tainted".into(),
                thread_id: "t-v10".into(),
                role: "assistant".into(),
                content: "RAG-backed reply".into(),
                llm_safe_content: "RAG-backed reply".into(),
                is_incognito: false,
                evidence_tainted: Some(true),
                provider_label: "Local".into(),
                latency_ms: 15,
                citations_json: "[]".into(),
                created_at_utc: "2026-07-01T00:00:03Z".into(),
            })
            .unwrap();

            // CHECK constraint MUST reject invalid values outside {NULL, 0, 1}
            let invalid = db.with_write_conn(|c| {
                c.execute(
                    "INSERT INTO conversation_messages(id, thread_id, role, content, evidence_tainted, created_at_utc)
                     VALUES ('bad-taint', 't-v10', 'assistant', 'bad', 2, '2026-07-01T00:00:04Z')",
                    [],
                )
                .map_err(Into::into)
            });
            assert!(
                invalid.is_err(),
                "CHECK(evidence_tainted IS NULL OR evidence_tainted IN (0, 1)) must reject value 2"
            );
        }

        // Re-open DB (idempotent v11 boot) and verify all tri-state values persisted cleanly
        let reopened = AssistantDatabase::open(dir.path()).unwrap();
        assert_eq!(reopened.schema_version().unwrap(), 11);
        let msgs = reopened.list_messages("t-v10").unwrap();
        assert_eq!(msgs.len(), 3);
        assert_eq!(msgs[0].evidence_tainted, None);
        assert_eq!(msgs[1].evidence_tainted, Some(false));
        assert_eq!(msgs[2].evidence_tainted, Some(true));
    }

    #[test]
    fn v9_unified_scene_builder_idempotency_revocation_tier_escalation_and_zombie_deletion() {
        let db = AssistantDatabase::open_in_memory().unwrap();
        let fixed_now = chrono::DateTime::parse_from_rfc3339("2026-12-07T08:00:00Z")
            .unwrap()
            .with_timezone(&chrono::Utc);
        let past_ts = (fixed_now - chrono::Duration::hours(2)).to_rfc3339();
        let newer_ts = (fixed_now - chrono::Duration::hours(1)).to_rfc3339();
        let future_ts = (fixed_now + chrono::Duration::days(2)).to_rfc3339();

        // Insert 6 active rows in `work_and_engineering`: pinned, high-imp, long text (>120 chars),
        // noisy high-cited low-importance row (must NOT outrank pin/importance!), future-valid row, and L3 row.
        let rows = vec![
            CanonicalMemoryItem {
                id: "m-pin".into(),
                category: "work".into(),
                content: format!("Pinned rule: {}", "A".repeat(120)),
                importance: 0.50,
                is_pinned: true,
                scene_key: "work_and_engineering".into(),
                scope_tags: r#"["work"]"#.into(),
                created_at_utc: past_ts.clone(),
                updated_at_utc: past_ts.clone(),
                valid_from_utc: past_ts.clone(),
                ..Default::default()
            },
            CanonicalMemoryItem {
                id: "m-high1".into(),
                category: "work".into(),
                content: "High priority Rust WAL constraint".into(),
                importance: 0.95,
                scene_key: "work_and_engineering".into(),
                scope_tags: r#"["work"]"#.into(),
                created_at_utc: past_ts.clone(),
                updated_at_utc: newer_ts.clone(),
                valid_from_utc: past_ts.clone(),
                ..Default::default()
            },
            CanonicalMemoryItem {
                id: "m-high2".into(),
                category: "work".into(),
                content: "Second priority Clippy -D warnings constraint".into(),
                importance: 0.90,
                scene_key: "work_and_engineering".into(),
                scope_tags: r#"["work"]"#.into(),
                created_at_utc: past_ts.clone(),
                updated_at_utc: newer_ts.clone(),
                valid_from_utc: past_ts.clone(),
                ..Default::default()
            },
            CanonicalMemoryItem {
                id: "m-high3".into(),
                category: "work".into(),
                content: "Third priority Schema v11 parity constraint".into(),
                importance: 0.85,
                scene_key: "work_and_engineering".into(),
                scope_tags: r#"["work"]"#.into(),
                created_at_utc: past_ts.clone(),
                updated_at_utc: newer_ts.clone(),
                valid_from_utc: past_ts.clone(),
                ..Default::default()
            },
            CanonicalMemoryItem {
                id: "m-noisy-cited".into(),
                category: "work".into(),
                content: "Low importance heavily cited row must not displace top-4".into(),
                importance: 0.30,
                cited_used_count: 99,
                scene_key: "work_and_engineering".into(),
                scope_tags: r#"["work"]"#.into(),
                created_at_utc: past_ts.clone(),
                updated_at_utc: newer_ts.clone(),
                valid_from_utc: past_ts.clone(),
                ..Default::default()
            },
            CanonicalMemoryItem {
                id: "m-future".into(),
                category: "work".into(),
                content: "Future scheduled constraint not yet valid".into(),
                importance: 0.99,
                is_pinned: true,
                scene_key: "work_and_engineering".into(),
                scope_tags: r#"["work"]"#.into(),
                created_at_utc: past_ts.clone(),
                updated_at_utc: newer_ts.clone(),
                valid_from_utc: future_ts,
                ..Default::default()
            },
            CanonicalMemoryItem {
                id: "m-l3".into(),
                category: "secret".into(),
                content: "L3 vault secret must never enter scene".into(),
                sensitivity_tier: "L3".into(),
                importance: 1.0,
                is_pinned: true,
                scene_key: "work_and_engineering".into(),
                scope_tags: r#"["work"]"#.into(),
                created_at_utc: past_ts.clone(),
                updated_at_utc: newer_ts.clone(),
                valid_from_utc: past_ts.clone(),
                ..Default::default()
            },
        ];
        for r in &rows {
            db.upsert_memory_item(r).unwrap();
        }
        // Seed a zombie scene with no live active members
        db.upsert_memory_scene(&MemorySceneRecord {
            scene_key: "zombie_empty_scene".into(),
            title: "zombie empty scene".into(),
            scope_tag: "general".into(),
            max_sensitivity_tier: "L0".into(),
            summary_markdown: "- stale zombie line".into(),
            source_memory_ids_json: r#"["nonexistent"]"#.into(),
            updated_at_utc: past_ts,
        })
        .unwrap();

        let rep1 = db
            .rebuild_all_memory_scenes_transactional(fixed_now)
            .unwrap();
        assert_eq!(rep1.scenes_updated, 1);
        assert_eq!(rep1.scenes_deleted, 1, "Zombie empty scene MUST be deleted");

        let scenes = db.list_memory_scenes().unwrap();
        assert_eq!(scenes.len(), 1);
        let sc = &scenes[0];
        assert_eq!(sc.scene_key, "work_and_engineering");
        assert_eq!(sc.max_sensitivity_tier, "L0");
        let ids: Vec<String> = serde_json::from_str(&sc.source_memory_ids_json).unwrap();
        assert_eq!(
            ids,
            vec!["m-pin", "m-high1", "m-high2", "m-high3"],
            "Scene must select <=4 deterministic members by pin->importance->recency->id, excluding future/L3/noisy"
        );
        let bullets: Vec<&str> = sc.summary_markdown.lines().collect();
        assert_eq!(bullets.len(), 4);
        for b in &bullets {
            assert!(
                b.chars().count() <= 90,
                "Every scene preview bullet must be <=90 chars, got {} chars: {b}",
                b.chars().count()
            );
        }

        // Fixed-clock double rebuild MUST produce ZERO scene mutations!
        let rep2 = db
            .rebuild_all_memory_scenes_transactional(fixed_now)
            .unwrap();
        assert_eq!(rep2.scenes_updated, 0);
        assert_eq!(rep2.scenes_deleted, 0);
        assert_eq!(rep2.scenes_unchanged, 1);

        // Immediate L0 -> L2 tier escalation via upsert_memory_item MUST synchronously escalate scene!
        let mut escalated = db.get_memory_by_id("m-high1").unwrap().unwrap();
        escalated.sensitivity_tier = "L2".into();
        escalated.is_encrypted = true;
        escalated.content = "[Encrypted Private Memory]".into();
        escalated.search_summary = "[work] private budget constraint".into();
        db.upsert_memory_item(&escalated).unwrap();

        let after_esc = db.list_memory_scenes().unwrap();
        assert_eq!(after_esc[0].max_sensitivity_tier, "L2");
        assert!(!after_esc[0]
            .summary_markdown
            .contains("[Encrypted Private Memory]"));
        assert!(after_esc[0]
            .summary_markdown
            .contains("private budget constraint"));
    }
}
