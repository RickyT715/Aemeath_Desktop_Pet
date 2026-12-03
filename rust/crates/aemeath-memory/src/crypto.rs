use aemeath_core::{
    compute_normalized_content_hash, secret_keys, CanonicalMemoryItem, KnowledgeVaultEntry,
    PendingMemoryProposal, SecretStore,
};
use aes_gcm::aead::{AeadInPlace, KeyInit};
use aes_gcm::{Aes256Gcm, Nonce, Tag};
use anyhow::{anyhow, Result};
use base64::engine::general_purpose::STANDARD as B64;
use base64::Engine;
use chrono::Utc;
use rand::RngCore;
use std::sync::{Arc, Mutex};

pub const ENCRYPTED_DISK_PLACEHOLDER: &str = "[Encrypted Private Memory]";
pub const AAD_VERSION_LEGACY: i32 = 0;
pub const AAD_VERSION_V8: i32 = 1;

/// Authenticated AES-256-GCM field-level encryption engine for L2 Sensitive Private memories,
/// pending L2 proposals, and MIRIX-2.0 L3 Knowledge Vault entries.
/// Byte-for-byte compatible with C# `MemoryCryptoService.cs` (32B DEK in DPAPI `memory.dek_b64`,
/// 12B nonce, 16B detached authentication tag, and V8 immutable AAD `"{table}|{id}|v8"`).
pub struct MemoryCryptoService {
    secret_store: Arc<dyn SecretStore>,
    cached_key: Mutex<Option<[u8; 32]>>,
}

impl MemoryCryptoService {
    pub fn new(secret_store: Arc<dyn SecretStore>) -> Self {
        Self {
            secret_store,
            cached_key: Mutex::new(None),
        }
    }

    /// Builds immutable V8 AES-GCM Associated Authenticated Data (`"{table}|{id}|v8"`).
    /// Binds ciphertext to its owning table and primary key so row-swap tampering fails tag verification.
    pub fn build_aad(table: &str, id: &str) -> Vec<u8> {
        format!("{table}|{id}|v8").into_bytes()
    }

    pub fn get_or_create_key(&self) -> Result<[u8; 32]> {
        let mut guard = self.cached_key.lock().unwrap();
        if let Some(key) = *guard {
            return Ok(key);
        }

        if let Some(existing_b64) = self
            .secret_store
            .get_secret(secret_keys::MEMORY_DATA_ENCRYPTION_KEY)
        {
            if let Ok(bytes) = B64.decode(existing_b64.trim()) {
                if bytes.len() == 32 {
                    let mut key = [0u8; 32];
                    key.copy_from_slice(&bytes);
                    *guard = Some(key);
                    return Ok(key);
                }
            }
        }

        let mut key = [0u8; 32];
        rand::thread_rng().fill_bytes(&mut key);
        self.secret_store
            .set_secret(secret_keys::MEMORY_DATA_ENCRYPTION_KEY, &B64.encode(key));
        *guard = Some(key);
        Ok(key)
    }

    /// Encrypts UTF-8 plaintext with legacy empty AAD (`aad_version = 0`) into `(ciphertext_bytes, nonce_b64, tag_b64)`.
    pub fn encrypt(&self, plaintext: &str) -> Result<(Vec<u8>, String, String)> {
        self.encrypt_raw_aad(plaintext, b"")
    }

    /// Encrypts UTF-8 plaintext binding immutable V8 AAD `"{table}|{id}|v8"` (`aad_version = 1`).
    pub fn encrypt_with_aad(
        &self,
        plaintext: &str,
        table: &str,
        id: &str,
    ) -> Result<(Vec<u8>, String, String)> {
        let aad = Self::build_aad(table, id);
        self.encrypt_raw_aad(plaintext, &aad)
    }

    fn encrypt_raw_aad(&self, plaintext: &str, aad: &[u8]) -> Result<(Vec<u8>, String, String)> {
        let key = self.get_or_create_key()?;
        let cipher = Aes256Gcm::new_from_slice(&key)
            .map_err(|e| anyhow!("AES-256-GCM key init failed: {e}"))?;

        let mut nonce_bytes = [0u8; 12];
        rand::thread_rng().fill_bytes(&mut nonce_bytes);
        let nonce = Nonce::from_slice(&nonce_bytes);

        let mut buffer = plaintext.as_bytes().to_vec();
        let tag = cipher
            .encrypt_in_place_detached(nonce, aad, &mut buffer)
            .map_err(|e| anyhow!("AES-256-GCM encrypt failed: {e}"))?;

        Ok((buffer, B64.encode(nonce_bytes), B64.encode(tag)))
    }

    /// Decrypts detached `(ciphertext, nonce_b64, tag_b64)` using legacy empty AAD (`aad_version = 0`).
    pub fn decrypt(
        &self,
        ciphertext: Option<&[u8]>,
        nonce_b64: &str,
        tag_b64: &str,
    ) -> Option<String> {
        self.decrypt_raw_aad(ciphertext, nonce_b64, tag_b64, b"")
    }

    /// Decrypts detached ciphertext with versioned AAD:
    /// - `aad_version >= 1`: strictly requires `AAD = "{table}|{id}|v8"` (no fallback, blocks row-swap tampering).
    /// - `aad_version == 0`: backward-compatible V7 empty-AAD decryption.
    pub fn decrypt_with_aad(
        &self,
        ciphertext: Option<&[u8]>,
        nonce_b64: &str,
        tag_b64: &str,
        table: &str,
        id: &str,
        aad_version: i32,
    ) -> Option<String> {
        if aad_version >= AAD_VERSION_V8 {
            let aad = Self::build_aad(table, id);
            self.decrypt_raw_aad(ciphertext, nonce_b64, tag_b64, &aad)
        } else {
            self.decrypt_raw_aad(ciphertext, nonce_b64, tag_b64, b"")
        }
    }

    fn decrypt_raw_aad(
        &self,
        ciphertext: Option<&[u8]>,
        nonce_b64: &str,
        tag_b64: &str,
        aad: &[u8],
    ) -> Option<String> {
        let ct = ciphertext?;
        if nonce_b64.trim().is_empty() || tag_b64.trim().is_empty() {
            return None;
        }
        let key = self.get_or_create_key().ok()?;
        let nonce_bytes = B64.decode(nonce_b64.trim()).ok()?;
        let tag_bytes = B64.decode(tag_b64.trim()).ok()?;
        if nonce_bytes.len() != 12 || tag_bytes.len() != 16 {
            return None;
        }

        let cipher = Aes256Gcm::new_from_slice(&key).ok()?;
        let mut buffer = ct.to_vec();
        cipher
            .decrypt_in_place_detached(
                Nonce::from_slice(&nonce_bytes),
                aad,
                &mut buffer,
                Tag::from_slice(&tag_bytes),
            )
            .ok()?;

        String::from_utf8(buffer).ok()
    }

    pub fn prepare_for_encrypted_storage(
        &self,
        source: &CanonicalMemoryItem,
        safe_search_summary: &str,
    ) -> Result<CanonicalMemoryItem> {
        let plaintext = source.content.as_str();
        let (cipher, nonce_b64, tag_b64) =
            self.encrypt_with_aad(plaintext, "memory_items", &source.id)?;
        let content_hash = if source.content_hash.trim().is_empty() {
            compute_normalized_content_hash(plaintext)
        } else {
            source.content_hash.clone()
        };

        let safe_entities = crate::manager::extract_entities(safe_search_summary);
        let mut cloned = source.clone();
        cloned.content = ENCRYPTED_DISK_PLACEHOLDER.to_string();
        cloned.is_encrypted = true;
        cloned.ciphertext_blob = Some(cipher);
        cloned.nonce_b64 = nonce_b64;
        cloned.tag_b64 = tag_b64;
        cloned.aad_version = AAD_VERSION_V8;
        cloned.search_summary = safe_search_summary.to_string();
        cloned.entities_json =
            serde_json::to_string(&safe_entities).unwrap_or_else(|_| "[]".to_string());
        cloned.evidence_quote.clear();
        cloned.content_hash = content_hash;
        Ok(cloned)
    }

    /// Strictly attempts to decrypt an encrypted memory item (returns `None` on AAD/tag tamper failure).
    pub fn try_decrypt_memory(&self, item: &CanonicalMemoryItem) -> Option<String> {
        if !item.is_encrypted {
            return Some(item.content.clone());
        }
        self.decrypt_with_aad(
            item.ciphertext_blob.as_deref(),
            &item.nonce_b64,
            &item.tag_b64,
            "memory_items",
            &item.id,
            item.aad_version,
        )
    }

    pub fn resolve_plaintext_content(&self, item: &CanonicalMemoryItem) -> String {
        if !item.is_encrypted {
            return item.content.clone();
        }
        if let Some(plain) = self.try_decrypt_memory(item) {
            return plain;
        }
        if !item.search_summary.trim().is_empty() {
            item.search_summary.clone()
        } else {
            ENCRYPTED_DISK_PLACEHOLDER.to_string()
        }
    }

    pub fn encrypt_proposal_in_place(
        &self,
        proposal: &mut PendingMemoryProposal,
        masked_preview: &str,
    ) -> Result<()> {
        let (cipher, nonce_b64, tag_b64) = self.encrypt_with_aad(
            &proposal.proposed_content,
            "pending_memory_proposals",
            &proposal.id,
        )?;
        proposal.is_encrypted = true;
        proposal.ciphertext_blob = Some(cipher);
        proposal.nonce_b64 = nonce_b64;
        proposal.tag_b64 = tag_b64;
        proposal.aad_version = AAD_VERSION_V8;
        proposal.proposed_content = masked_preview.to_string();
        Ok(())
    }

    /// Strictly decrypts a pending proposal, returning `None` if encrypted AAD/tag verification fails.
    pub fn try_decrypt_proposal(&self, proposal: &PendingMemoryProposal) -> Option<String> {
        if !proposal.is_encrypted {
            return Some(proposal.proposed_content.clone());
        }
        self.decrypt_with_aad(
            proposal.ciphertext_blob.as_deref(),
            &proposal.nonce_b64,
            &proposal.tag_b64,
            "pending_memory_proposals",
            &proposal.id,
            proposal.aad_version,
        )
    }

    pub fn decrypt_proposal(&self, proposal: &PendingMemoryProposal) -> String {
        self.try_decrypt_proposal(proposal)
            .unwrap_or_else(|| proposal.proposed_content.clone())
    }

    pub fn create_vault_entry(
        &self,
        title: &str,
        category: &str,
        secret_body: &str,
    ) -> Result<KnowledgeVaultEntry> {
        let now = Utc::now().to_rfc3339();
        let id = uuid::Uuid::new_v4().to_string();
        let (cipher, nonce_b64, tag_b64) =
            self.encrypt_with_aad(secret_body, "knowledge_vault", &id)?;
        Ok(KnowledgeVaultEntry {
            id,
            title: title.to_string(),
            category: category.to_string(),
            ciphertext_blob: cipher,
            nonce_b64,
            tag_b64,
            created_at_utc: now.clone(),
            updated_at_utc: now,
            aad_version: AAD_VERSION_V8,
        })
    }

    pub fn decrypt_vault_entry(&self, entry: &KnowledgeVaultEntry) -> Option<String> {
        self.decrypt_with_aad(
            Some(&entry.ciphertext_blob),
            &entry.nonce_b64,
            &entry.tag_b64,
            "knowledge_vault",
            &entry.id,
            entry.aad_version,
        )
    }
}
