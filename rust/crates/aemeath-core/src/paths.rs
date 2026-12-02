use sha2::{Digest, Sha256};
use std::path::{Path, PathBuf};

/// Resolves the canonical local data directory (`AEMEATH_DATA_DIR` -> `%LOCALAPPDATA%\AemeathDesktopPet` -> `~/.aemeath`).
pub fn resolve_data_directory(explicit: Option<&Path>) -> PathBuf {
    if let Some(dir) = explicit {
        return dir.to_path_buf();
    }
    if let Ok(env_dir) = std::env::var("AEMEATH_DATA_DIR") {
        let trimmed = env_dir.trim();
        if !trimmed.is_empty() {
            return PathBuf::from(trimmed);
        }
    }
    if let Ok(local_app_data) = std::env::var("LOCALAPPDATA") {
        let trimmed = local_app_data.trim();
        if !trimmed.is_empty() {
            return PathBuf::from(trimmed).join("AemeathDesktopPet");
        }
    }
    if let Ok(home) = std::env::var("USERPROFILE").or_else(|_| std::env::var("HOME")) {
        return PathBuf::from(home).join(".aemeath");
    }
    std::env::temp_dir().join("AemeathDesktopPet")
}

/// Computes the exact single-instance mutex name compatible with C# `DataRootPaths`:
/// `Local\AemeathDesktopPet_{SHA256(UPPER(FullPath))[..16]}`.
pub fn single_instance_mutex_name(data_dir: &Path) -> String {
    let full = std::fs::canonicalize(data_dir).unwrap_or_else(|_| data_dir.to_path_buf());
    let normalized = full
        .to_string_lossy()
        .trim_start_matches(r"\\?\")
        .to_uppercase();
    let hash = Sha256::digest(normalized.as_bytes());
    let hex_hash = hex::encode(hash);
    format!("Local\\AemeathDesktopPet_{}", &hex_hash[..16])
}

/// Resolves the repository or runtime sprite directory containing `Aemeath/*.gif` and `Seal/seal.gif`.
pub fn resolve_sprites_directory() -> Option<PathBuf> {
    let mut candidates = Vec::new();
    if let Ok(exe) = std::env::current_exe() {
        if let Some(dir) = exe.parent() {
            candidates.push(dir.join("Resources").join("Sprites"));
            candidates.push(dir.join("Sprites"));
            // Walk up to find repo root when running from `rust/target/...`
            for ancestor in dir.ancestors().take(6) {
                candidates.push(
                    ancestor
                        .join("src")
                        .join("AemeathDesktopPet")
                        .join("Resources")
                        .join("Sprites"),
                );
            }
        }
    }
    if let Ok(cwd) = std::env::current_dir() {
        candidates.push(
            cwd.join("src")
                .join("AemeathDesktopPet")
                .join("Resources")
                .join("Sprites"),
        );
        if let Some(parent) = cwd.parent() {
            candidates.push(
                parent
                    .join("src")
                    .join("AemeathDesktopPet")
                    .join("Resources")
                    .join("Sprites"),
            );
        }
    }
    candidates.into_iter().find(|p| p.is_dir())
}

/// Atomically writes bytes to `path` via a sibling `.tmp` file and rename/replace.
pub fn atomic_write_bytes(path: &Path, data: &[u8]) -> std::io::Result<()> {
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent)?;
    }
    let tmp_name = format!(
        "{}.{}.tmp",
        path.file_name().and_then(|s| s.to_str()).unwrap_or("file"),
        uuid::Uuid::new_v4().simple()
    );
    let tmp_path = path.with_file_name(tmp_name);
    std::fs::write(&tmp_path, data)?;
    if let Err(err) = std::fs::rename(&tmp_path, path) {
        // On Windows `rename` can fail if destination exists and is locked briefly; fallback replace
        let _ = std::fs::copy(&tmp_path, path);
        let _ = std::fs::remove_file(&tmp_path);
        if !path.exists() {
            return Err(err);
        }
    }
    Ok(())
}

/// Computes normalized SHA-256 hex digest matching C# `MemoryCryptoService.ComputeNormalizedContentHash`.
pub fn compute_normalized_content_hash(text: &str) -> String {
    let normalized = text.trim().to_lowercase();
    if normalized.is_empty() {
        return String::new();
    }
    let digest = Sha256::digest(normalized.as_bytes());
    hex::encode(digest)
}
