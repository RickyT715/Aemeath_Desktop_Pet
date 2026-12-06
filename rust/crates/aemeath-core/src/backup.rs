use crate::db::AssistantDatabase;
use anyhow::{bail, Result};
use chrono::Utc;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct BackupManifest {
    pub schema_version: u32,
    pub created_at_utc: String,
    pub files: BTreeMap<String, String>, // relative path -> SHA-256 hex
}

/// Portable directory/bundle backup service (WAL hot backup of `assistant.db` + sanitized `config.json` + `notes/*.md` + SHA-256 manifest).
/// Strictly excludes `secrets.vault` (DPAPI secrets) and blocks path traversal on restore.
pub struct DataBackupService;

impl DataBackupService {
    pub fn export_backup(
        db: &AssistantDatabase,
        data_dir: &Path,
        target_dir: &Path,
    ) -> Result<BackupManifest> {
        std::fs::create_dir_all(target_dir)?;
        let mut files = BTreeMap::new();

        // 1. WAL hot backup of assistant.db
        let db_dest = target_dir.join("assistant.db");
        db.hot_backup_to(&db_dest)?;
        files.insert("assistant.db".to_string(), sha256_file(&db_dest)?);

        // 2. Non-secret config.json (never secrets.vault!)
        let cfg_src = data_dir.join("config.json");
        if cfg_src.is_file() {
            let cfg_dest = target_dir.join("config.json");
            std::fs::copy(&cfg_src, &cfg_dest)?;
            files.insert("config.json".to_string(), sha256_file(&cfg_dest)?);
        }

        // 3. Scratch notes (*.md)
        let notes_src = data_dir.join("notes");
        if notes_src.is_dir() {
            let notes_dest = target_dir.join("notes");
            std::fs::create_dir_all(&notes_dest)?;
            for entry in std::fs::read_dir(&notes_src)? {
                let entry = entry?;
                let path = entry.path();
                if path.is_file() && path.extension().and_then(|e| e.to_str()) == Some("md") {
                    if let Some(name) = path.file_name().and_then(|n| n.to_str()) {
                        let dest = notes_dest.join(name);
                        std::fs::copy(&path, &dest)?;
                        files.insert(format!("notes/{name}"), sha256_file(&dest)?);
                    }
                }
            }
        }

        let manifest = BackupManifest {
            schema_version: db.schema_version().unwrap_or(10) as u32,
            created_at_utc: Utc::now().to_rfc3339(),
            files,
        };
        let manifest_json = serde_json::to_string_pretty(&manifest)?;
        std::fs::write(target_dir.join("manifest.json"), manifest_json)?;
        Ok(manifest)
    }

    pub fn verify_and_restore(backup_dir: &Path, restore_data_dir: &Path) -> Result<usize> {
        let manifest_raw = std::fs::read_to_string(backup_dir.join("manifest.json"))?;
        let manifest: BackupManifest = serde_json::from_str(&manifest_raw)?;
        std::fs::create_dir_all(restore_data_dir)?;

        let mut restored = 0;
        for (rel, expected_hash) in &manifest.files {
            // Path traversal / Zip-Slip guard
            if rel.contains("..")
                || rel.starts_with('/')
                || rel.starts_with('\\')
                || rel.contains(':')
            {
                bail!("Unsafe backup path rejected: {rel}");
            }
            if rel.eq_ignore_ascii_case("secrets.vault") {
                bail!("Refusing to restore raw secrets.vault from portable backup");
            }
            let src = backup_dir.join(rel);
            let actual_hash = sha256_file(&src)?;
            if !actual_hash.eq_ignore_ascii_case(expected_hash) {
                bail!("Checksum mismatch for {rel}: expected {expected_hash}, got {actual_hash}");
            }
            let dest: PathBuf = restore_data_dir.join(rel);
            if let Some(parent) = dest.parent() {
                std::fs::create_dir_all(parent)?;
            }
            std::fs::copy(&src, &dest)?;
            restored += 1;
        }
        Ok(restored)
    }
}

fn sha256_file(path: &Path) -> Result<String> {
    let bytes = std::fs::read(path)?;
    Ok(hex::encode(Sha256::digest(&bytes)))
}
