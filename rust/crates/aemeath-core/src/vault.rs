use crate::paths::atomic_write_bytes;
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::Mutex;

/// Exact secret key constants compatible with C# `Services/SecretVaultService.cs`.
pub mod secret_keys {
    pub const ANTHROPIC_API_KEY: &str = "ai.anthropic_api_key";
    pub const GEMINI_API_KEY: &str = "ai.gemini_api_key";
    pub const VOICE_STT_API_KEY: &str = "voice.stt_api_key";
    pub const VISION_API_KEY: &str = "vision.api_key";
    pub const VISION_HYBRID_CLOUD_API_KEY: &str = "vision.hybrid_cloud_api_key";
    pub const TTS_ELEVENLABS_API_KEY: &str = "tts.elevenlabs_api_key";
    pub const TTS_FISHAUDIO_API_KEY: &str = "tts.fishaudio_api_key";
    pub const TTS_OPENAI_API_KEY: &str = "tts.openai_api_key";
    pub const BACKEND_TAVILY_API_KEY: &str = "backend.tavily_api_key";
    pub const BACKEND_OPENWEATHER_API_KEY: &str = "backend.openweather_api_key";
    pub const OPENAI_COMPAT_API_KEY: &str = "ai.openai_compat_api_key";
    pub const FEISHU_APP_SECRET: &str = "feishu.app_secret";
    pub const FEISHU_WEBHOOK_URL: &str = "feishu.webhook_url";
    pub const FEISHU_WEBHOOK_SIGN_SECRET: &str = "feishu.webhook_sign_secret";
    pub const SYNC_PASSPHRASE: &str = "sync.passphrase";
    pub const MEMORY_DATA_ENCRYPTION_KEY: &str = "memory.dek_b64";
}

/// Exact DPAPI entropy matching C# `DpapiSecretStore.Entropy` for byte-for-byte interoperability.
pub const DPAPI_ENTROPY: &[u8] = b"AemeathDesktopPet.SecretVault.v1";

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct VaultHealthStatus {
    pub is_healthy: bool,
    pub stored_key_count: usize,
    pub vault_path: String,
    pub last_error: Option<String>,
}

pub trait SecretStore: Send + Sync {
    fn get_secret(&self, key: &str) -> Option<String>;
    fn set_secret(&self, key: &str, value: &str);
    fn delete_secret(&self, key: &str);
    fn has_secret(&self, key: &str) -> bool {
        self.get_secret(key)
            .map(|v| !v.trim().is_empty())
            .unwrap_or(false)
    }
    fn list_keys(&self) -> Vec<String>;
    fn get_health(&self) -> VaultHealthStatus;
}

/// Pure in-memory secret store for deterministic unit tests and benchmarks.
#[derive(Default)]
pub struct InMemorySecretStore {
    secrets: Mutex<HashMap<String, String>>,
}

impl InMemorySecretStore {
    pub fn new() -> Self {
        Self::default()
    }
}

impl SecretStore for InMemorySecretStore {
    fn get_secret(&self, key: &str) -> Option<String> {
        if key.trim().is_empty() {
            return None;
        }
        self.secrets.lock().unwrap().get(key).cloned()
    }

    fn set_secret(&self, key: &str, value: &str) {
        if key.trim().is_empty() {
            return;
        }
        let mut map = self.secrets.lock().unwrap();
        if value.trim().is_empty() {
            map.remove(key);
        } else {
            map.insert(key.to_string(), value.to_string());
        }
    }

    fn delete_secret(&self, key: &str) {
        if !key.trim().is_empty() {
            self.secrets.lock().unwrap().remove(key);
        }
    }

    fn list_keys(&self) -> Vec<String> {
        let mut keys: Vec<String> = self.secrets.lock().unwrap().keys().cloned().collect();
        keys.sort();
        keys
    }

    fn get_health(&self) -> VaultHealthStatus {
        let count = self.secrets.lock().unwrap().len();
        VaultHealthStatus {
            is_healthy: true,
            stored_key_count: count,
            vault_path: "<memory>".to_string(),
            last_error: None,
        }
    }
}

/// Windows DPAPI (`CurrentUser`) encrypted secret store compatible with C# `secrets.vault`.
pub struct DpapiSecretStore {
    vault_path: PathBuf,
    state: Mutex<VaultState>,
}

#[derive(Default)]
struct VaultState {
    secrets: HashMap<String, String>,
    last_error: Option<String>,
}

impl DpapiSecretStore {
    pub fn open(data_dir: &Path) -> Self {
        let _ = std::fs::create_dir_all(data_dir);
        let vault_path = data_dir.join("secrets.vault");
        let store = Self {
            vault_path,
            state: Mutex::new(VaultState::default()),
        };
        store.load_from_disk();
        store
    }

    fn load_from_disk(&self) {
        if !self.vault_path.exists() {
            return;
        }
        let mut state = self.state.lock().unwrap();
        match std::fs::read(&self.vault_path) {
            Ok(bytes) if bytes.is_empty() => {}
            Ok(encrypted) => match dpapi_unprotect(&encrypted, DPAPI_ENTROPY) {
                Ok(plain) => match serde_json::from_slice::<HashMap<String, String>>(&plain) {
                    Ok(map) => {
                        state.secrets = map;
                        state.last_error = None;
                    }
                    Err(e) => {
                        state.secrets.clear();
                        state.last_error = Some(format!("Vault JSON error: {e}"));
                    }
                },
                Err(e) => {
                    state.secrets.clear();
                    state.last_error = Some(format!("DPAPI unprotect failed: {e}"));
                }
            },
            Err(e) => {
                state.last_error = Some(format!("Vault read error: {e}"));
            }
        }
    }

    fn save_locked(&self, state: &mut VaultState) {
        match serde_json::to_vec(&state.secrets) {
            Ok(plain) => match dpapi_protect(&plain, DPAPI_ENTROPY) {
                Ok(encrypted) => {
                    if let Err(e) = atomic_write_bytes(&self.vault_path, &encrypted) {
                        state.last_error = Some(format!("Vault write error: {e}"));
                    } else {
                        state.last_error = None;
                    }
                }
                Err(e) => {
                    state.last_error = Some(format!("DPAPI protect failed: {e}"));
                }
            },
            Err(e) => {
                state.last_error = Some(format!("Vault serialize error: {e}"));
            }
        }
    }
}

impl SecretStore for DpapiSecretStore {
    fn get_secret(&self, key: &str) -> Option<String> {
        if key.trim().is_empty() {
            return None;
        }
        self.state.lock().unwrap().secrets.get(key).cloned()
    }

    fn set_secret(&self, key: &str, value: &str) {
        if key.trim().is_empty() {
            return;
        }
        let mut state = self.state.lock().unwrap();
        if value.trim().is_empty() {
            if state.secrets.remove(key).is_some() {
                self.save_locked(&mut state);
            }
            return;
        }
        if state.secrets.get(key).map(|s| s.as_str()) == Some(value) {
            return;
        }
        state.secrets.insert(key.to_string(), value.to_string());
        self.save_locked(&mut state);
    }

    fn delete_secret(&self, key: &str) {
        if key.trim().is_empty() {
            return;
        }
        let mut state = self.state.lock().unwrap();
        if state.secrets.remove(key).is_some() {
            self.save_locked(&mut state);
        }
    }

    fn list_keys(&self) -> Vec<String> {
        let mut keys: Vec<String> = self.state.lock().unwrap().secrets.keys().cloned().collect();
        keys.sort();
        keys
    }

    fn get_health(&self) -> VaultHealthStatus {
        let state = self.state.lock().unwrap();
        VaultHealthStatus {
            is_healthy: state.last_error.is_none(),
            stored_key_count: state.secrets.len(),
            vault_path: self.vault_path.to_string_lossy().into_owned(),
            last_error: state.last_error.clone(),
        }
    }
}

#[cfg(windows)]
fn dpapi_protect(plaintext: &[u8], entropy: &[u8]) -> Result<Vec<u8>, String> {
    use windows::Win32::Foundation::{LocalFree, HLOCAL};
    use windows::Win32::Security::Cryptography::{CryptProtectData, CRYPT_INTEGER_BLOB};

    let data_in = CRYPT_INTEGER_BLOB {
        cbData: plaintext.len() as u32,
        pbData: plaintext.as_ptr() as *mut u8,
    };
    let entropy_blob = CRYPT_INTEGER_BLOB {
        cbData: entropy.len() as u32,
        pbData: entropy.as_ptr() as *mut u8,
    };
    let mut data_out = CRYPT_INTEGER_BLOB::default();

    unsafe {
        CryptProtectData(
            &data_in,
            None,
            Some(&entropy_blob),
            None,
            None,
            0, // CurrentUser scope (matches C# DataProtectionScope.CurrentUser)
            &mut data_out,
        )
        .map_err(|e| e.to_string())?;

        let slice = std::slice::from_raw_parts(data_out.pbData, data_out.cbData as usize);
        let result = slice.to_vec();
        let _ = LocalFree(HLOCAL(data_out.pbData as *mut std::ffi::c_void));
        Ok(result)
    }
}

#[cfg(windows)]
fn dpapi_unprotect(ciphertext: &[u8], entropy: &[u8]) -> Result<Vec<u8>, String> {
    use windows::Win32::Foundation::{LocalFree, HLOCAL};
    use windows::Win32::Security::Cryptography::{CryptUnprotectData, CRYPT_INTEGER_BLOB};

    let data_in = CRYPT_INTEGER_BLOB {
        cbData: ciphertext.len() as u32,
        pbData: ciphertext.as_ptr() as *mut u8,
    };
    let entropy_blob = CRYPT_INTEGER_BLOB {
        cbData: entropy.len() as u32,
        pbData: entropy.as_ptr() as *mut u8,
    };
    let mut data_out = CRYPT_INTEGER_BLOB::default();

    unsafe {
        CryptUnprotectData(
            &data_in,
            None,
            Some(&entropy_blob),
            None,
            None,
            0,
            &mut data_out,
        )
        .map_err(|e| e.to_string())?;

        let slice = std::slice::from_raw_parts(data_out.pbData, data_out.cbData as usize);
        let result = slice.to_vec();
        let _ = LocalFree(HLOCAL(data_out.pbData as *mut std::ffi::c_void));
        Ok(result)
    }
}

#[cfg(not(windows))]
fn dpapi_protect(plaintext: &[u8], _entropy: &[u8]) -> Result<Vec<u8>, String> {
    Ok(plaintext.to_vec())
}

#[cfg(not(windows))]
fn dpapi_unprotect(ciphertext: &[u8], _entropy: &[u8]) -> Result<Vec<u8>, String> {
    Ok(ciphertext.to_vec())
}
