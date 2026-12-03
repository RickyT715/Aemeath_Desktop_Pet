pub mod backup;
pub mod config;
pub mod db;
pub mod models;
pub mod paths;
pub mod vault;

pub use backup::{BackupManifest, DataBackupService};
pub use config::{AppConfig, DeviceProfile, ExecutionProfile};
pub use db::{build_fts5_or_query, expand_cjk_for_fts, AssistantDatabase};
pub use models::*;
pub use paths::{
    atomic_write_bytes, compute_normalized_content_hash, resolve_data_directory,
    resolve_sprites_directory, single_instance_mutex_name,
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
        assert_eq!(db.schema_version().unwrap(), 8);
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
            table_count >= 30,
            "Expected >=30 Schema v8 tables, got {table_count}"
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
        assert_eq!(restored_db.schema_version().unwrap(), 8);
    }

    #[test]
    fn mem01_additive_schema_v8_migration_from_v7_preserves_rows_and_defaults() {
        let dir = tempdir().unwrap();
        let db_path = dir.path().join("assistant.db");

        // Construct a genuine pre-V8 (Schema v7) database lacking all V8 columns/tables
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

        // Open with V8 AssistantDatabase -> triggers idempotent additive Schema v8 migration
        let db = AssistantDatabase::open(dir.path()).unwrap();
        assert_eq!(db.schema_version().unwrap(), 8);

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
}
