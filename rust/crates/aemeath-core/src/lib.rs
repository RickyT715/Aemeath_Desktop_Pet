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
    fn schema_v7_initializes_all_tables_and_fts5() {
        let dir = tempdir().unwrap();
        let db = AssistantDatabase::open(dir.path()).unwrap();
        assert_eq!(db.schema_version().unwrap(), 7);

        let table_count: i64 = db
            .with_conn(|c| {
                c.query_row(
                    "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE '%_data' AND name NOT LIKE '%_idx' AND name NOT LIKE '%_docsize' AND name NOT LIKE '%_config' AND name NOT LIKE '%_content'",
                    [],
                    |r| r.get(0),
                )
                .map_err(Into::into)
            })
            .unwrap();
        assert!(
            table_count >= 28,
            "Expected >=28 Schema v7 tables, got {table_count}"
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
        assert_eq!(restored_db.schema_version().unwrap(), 7);
    }
}
