use crate::manager::CanonicalMemoryManager;
use crate::privacy::{
    ContextualIntegrityGate, PrivacySensitivityClassifier, ReversiblePseudonymizer,
};
use aemeath_core::{
    atomic_write_bytes, CanonicalMemoryItem, EgressDecisionKind, MemoryEgressDestination,
    MemorySensitivityTier, Reminder,
};
use aes_gcm::aead::{AeadInPlace, KeyInit};
use aes_gcm::{Aes256Gcm, Nonce, Tag};
use anyhow::{anyhow, bail, Result};
use base64::engine::general_purpose::STANDARD as B64;
use base64::Engine;
use chrono::Utc;
use hmac::Hmac;
use pbkdf2::pbkdf2;
use rand::RngCore;
use serde::{Deserialize, Serialize};
use sha2::Sha256;
use std::path::Path;
use std::sync::Arc;

const PBKDF2_ITERATIONS: u32 = 100_000;

#[derive(Debug, Clone, Serialize, Deserialize)]
struct SyncEnvelope {
    #[serde(default = "default_sync_version", alias = "schemaVersion")]
    version: u32,
    #[serde(alias = "deviceId")]
    device_id: String,
    #[serde(default, alias = "exportedAtUtc")]
    exported_at_utc: String,
    encrypted: bool,
    #[serde(default, alias = "saltB64", alias = "saltBase64")]
    salt_b64: String,
    #[serde(default, alias = "nonceB64", alias = "nonceBase64")]
    nonce_b64: String,
    #[serde(default, alias = "tagB64", alias = "tagBase64")]
    tag_b64: String,
    #[serde(default, alias = "payloadB64", alias = "ciphertextBase64")]
    payload_b64: String,
    #[serde(
        default,
        alias = "payloadJson",
        skip_serializing_if = "String::is_empty"
    )]
    payload_json: String,
}

fn default_sync_version() -> u32 {
    8
}

#[derive(Debug, Clone, Serialize, Deserialize)]
struct SyncPayload {
    #[serde(default)]
    memories: Vec<SyncMemoryRecord>,
    #[serde(default)]
    reminders: Vec<Reminder>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
struct SyncMemoryRecord {
    id: String,
    category: String,
    #[serde(default, alias = "memoryKey")]
    memory_key: String,
    #[serde(default, alias = "plaintextContent", alias = "content")]
    plaintext_content: String,
    #[serde(default = "default_tier", alias = "sensitivityTier")]
    sensitivity_tier: String,
    #[serde(
        default = "default_scopes",
        alias = "scopeTags",
        alias = "scopeTagsJson"
    )]
    scope_tags: String,
    #[serde(default, alias = "sceneKey")]
    scene_key: String,
    #[serde(default = "default_mem_type", alias = "memoryType")]
    memory_type: String,
    #[serde(default = "default_conf")]
    confidence: f64,
    #[serde(default = "default_imp")]
    importance: f64,
    #[serde(default = "default_status")]
    status: String,
    #[serde(default, alias = "preventRelearn")]
    prevent_relearn: bool,
    #[serde(default, alias = "contentHash")]
    content_hash: String,
    #[serde(default, alias = "updatedAtUtc")]
    updated_at_utc: String,
}

fn default_tier() -> String {
    "L0".to_string()
}
fn default_scopes() -> String {
    r#"["general"]"#.to_string()
}
fn default_mem_type() -> String {
    "semantic".to_string()
}
fn default_conf() -> f64 {
    0.85
}
fn default_imp() -> f64 {
    0.65
}
fn default_status() -> String {
    "active".to_string()
}

#[derive(Debug, Clone, Default)]
pub struct SyncReport {
    pub exported_memories: usize,
    pub exported_reminders: usize,
    pub imported_memories: usize,
    pub imported_tombstones: usize,
    pub imported_reminders: usize,
    pub rejected_unencrypted_l2: usize,
}

/// Vendor-neutral Cross-Device Sync over any shared folder (OneDrive / iCloud / Syncthing / NAS).
/// - Per-device file `<sync_folder>/devices/<device_id>.jsonl` (zero SQLite lock contention)
/// - Optional PBKDF2-HMAC-SHA256 (100k iters) + AES-256-GCM E2EE
/// - Cross-device L2 decryption inside E2EE tunnel & automatic re-encryption with target device's local DPAPI DEK
/// - Tombstone-Wins merge for forgotten memories
/// - Strict L3 Knowledge Vault exclusion
pub struct CrossDeviceSyncService {
    memory: Arc<CanonicalMemoryManager>,
}

impl CrossDeviceSyncService {
    pub fn new(memory: Arc<CanonicalMemoryManager>) -> Self {
        Self { memory }
    }

    pub fn sync_now(
        &self,
        sync_folder: &Path,
        device_id: &str,
        passphrase: Option<&str>,
    ) -> Result<SyncReport> {
        let devices_dir = sync_folder.join("devices");
        std::fs::create_dir_all(&devices_dir)?;

        let mut report = SyncReport::default();
        let encrypt_e2ee = passphrase.map(|p| !p.trim().is_empty()).unwrap_or(false);
        let destination = if encrypt_e2ee {
            MemoryEgressDestination::CrossDeviceSyncEncrypted
        } else {
            MemoryEgressDestination::CrossDeviceSyncPlain
        };

        // 1. Export local snapshot
        let all_memories = self.memory.db().list_memories(false)?;
        let mut export_memories = Vec::new();
        for item in &all_memories {
            if MemorySensitivityTier::parse(&item.sensitivity_tier)
                == MemorySensitivityTier::L3VaultSecret
            {
                continue; // L3 NEVER syncs
            }
            if item.status == "active" {
                let decision = ContextualIntegrityGate::evaluate(item, destination, None, false);
                if decision.kind == EgressDecisionKind::Block {
                    continue; // Plain sync blocks L2!
                }
            }
            let plaintext = if item.status == "forgotten" {
                String::new()
            } else {
                self.memory.crypto().resolve_plaintext_content(item)
            };
            export_memories.push(SyncMemoryRecord {
                id: item.id.clone(),
                category: item.category.clone(),
                memory_key: item.memory_key.clone(),
                plaintext_content: plaintext,
                sensitivity_tier: item.sensitivity_tier.clone(),
                scope_tags: item.scope_tags.clone(),
                scene_key: item.scene_key.clone(),
                memory_type: item.memory_type.clone(),
                confidence: item.confidence,
                importance: item.importance,
                status: item.status.clone(),
                prevent_relearn: item.prevent_relearn,
                content_hash: item.content_hash.clone(),
                updated_at_utc: item.updated_at_utc.clone(),
            });
        }

        let reminders = self.memory.db().list_reminders(true)?;
        report.exported_memories = export_memories.len();
        report.exported_reminders = reminders.len();

        let payload_bytes = serde_json::to_vec(&SyncPayload {
            memories: export_memories,
            reminders,
        })?;

        let envelope = if let Some(pass) = passphrase.filter(|p| !p.trim().is_empty()) {
            let mut salt = [0u8; 16];
            let mut nonce = [0u8; 12];
            rand::thread_rng().fill_bytes(&mut salt);
            rand::thread_rng().fill_bytes(&mut nonce);

            let key = derive_key(pass, &salt);
            let cipher = Aes256Gcm::new_from_slice(&key)
                .map_err(|e| anyhow!("E2EE cipher init failed: {e}"))?;
            let mut buf = payload_bytes;
            let tag = cipher
                .encrypt_in_place_detached(Nonce::from_slice(&nonce), b"", &mut buf)
                .map_err(|e| anyhow!("E2EE encrypt failed: {e}"))?;

            SyncEnvelope {
                version: 8,
                device_id: device_id.to_string(),
                exported_at_utc: Utc::now().to_rfc3339(),
                encrypted: true,
                salt_b64: B64.encode(salt),
                nonce_b64: B64.encode(nonce),
                tag_b64: B64.encode(tag),
                payload_b64: B64.encode(buf),
                payload_json: String::new(),
            }
        } else {
            SyncEnvelope {
                version: 8,
                device_id: device_id.to_string(),
                exported_at_utc: Utc::now().to_rfc3339(),
                encrypted: false,
                salt_b64: String::new(),
                nonce_b64: String::new(),
                tag_b64: String::new(),
                payload_b64: B64.encode(payload_bytes),
                payload_json: String::new(),
            }
        };

        let my_file = devices_dir.join(format!("{device_id}.jsonl"));
        let line = format!("{}\n", serde_json::to_string(&envelope)?);
        atomic_write_bytes(&my_file, line.as_bytes())?;

        // 2. Import peer device snapshots
        for entry in std::fs::read_dir(&devices_dir)? {
            let entry = entry?;
            let path = entry.path();
            if path == my_file || !path.is_file() {
                continue;
            }
            if path.extension().and_then(|e| e.to_str()) != Some("jsonl") {
                continue;
            }
            let raw = std::fs::read_to_string(&path)?;
            for line in raw.lines().filter(|l| !l.trim().is_empty()) {
                let env: SyncEnvelope = match serde_json::from_str(line) {
                    Ok(v) => v,
                    Err(_) => continue,
                };
                if env.device_id == device_id {
                    continue;
                }
                let payload_bytes = if env.encrypted {
                    let Some(pass) = passphrase.filter(|p| !p.trim().is_empty()) else {
                        bail!("Encrypted peer sync file requires matching sync passphrase");
                    };
                    let salt = B64.decode(&env.salt_b64)?;
                    let nonce = B64.decode(&env.nonce_b64)?;
                    let tag = B64.decode(&env.tag_b64)?;
                    let mut buf = B64.decode(&env.payload_b64)?;
                    let key = derive_key(pass, &salt);
                    let cipher = Aes256Gcm::new_from_slice(&key)
                        .map_err(|e| anyhow!("E2EE decrypt init failed: {e}"))?;
                    cipher
                        .decrypt_in_place_detached(
                            Nonce::from_slice(&nonce),
                            b"",
                            &mut buf,
                            Tag::from_slice(&tag),
                        )
                        .map_err(|_| anyhow!("E2EE passphrase mismatch or tampered sync packet"))?;
                    buf
                } else if !env.payload_json.trim().is_empty() {
                    env.payload_json.into_bytes()
                } else {
                    B64.decode(&env.payload_b64)?
                };

                let peer_payload: SyncPayload = serde_json::from_slice(&payload_bytes)?;
                self.merge_peer_payload(peer_payload, env.encrypted, &mut report)?;
            }
        }

        Ok(report)
    }

    fn merge_peer_payload(
        &self,
        peer: SyncPayload,
        envelope_encrypted: bool,
        report: &mut SyncReport,
    ) -> Result<()> {
        let db = self.memory.db();
        for m in peer.memories {
            let declared_tier = MemorySensitivityTier::parse(&m.sensitivity_tier);
            if declared_tier == MemorySensitivityTier::L3VaultSecret {
                continue;
            }

            // Tombstone-Wins across devices! (Tombstones carry zero plaintext, only content_hash)
            if m.status == "forgotten" && m.prevent_relearn {
                if let Some(local) = db.get_memory_by_id(&m.id)? {
                    if local.status != "forgotten" {
                        db.forget_memory_item(&local.id, true)?;
                        report.imported_tombstones += 1;
                    }
                } else {
                    let tomb = CanonicalMemoryItem {
                        id: m.id,
                        category: m.category,
                        content: String::new(),
                        status: "forgotten".to_string(),
                        prevent_relearn: true,
                        sensitivity_tier: m.sensitivity_tier,
                        content_hash: m.content_hash,
                        updated_at_utc: m.updated_at_utc,
                        ..Default::default()
                    };
                    db.upsert_memory_item(&tomb)?;
                    report.imported_tombstones += 1;
                }
                continue;
            }

            // Re-classify incoming plaintext to catch spoofed tiers & enforce E2EE requirement for L2
            let classified =
                PrivacySensitivityClassifier::classify(&m.plaintext_content, &m.category);
            let effective_tier = declared_tier.max(classified.tier);
            if effective_tier == MemorySensitivityTier::L3VaultSecret {
                continue;
            }
            if !envelope_encrypted && effective_tier == MemorySensitivityTier::L2SensitivePrivate {
                report.rejected_unencrypted_l2 += 1;
                let _ = db.append_audit_log(
                    "sync",
                    "reject_unencrypted_l2",
                    "blocked",
                    &format!(
                        "Rejected active L2 memory '{}' from unencrypted peer sync envelope",
                        m.id
                    ),
                );
                continue;
            }

            if db.is_content_blocked_by_tombstone(&m.plaintext_content)? {
                continue;
            }

            // Skip if local is already forgotten or newer
            if let Some(local) = db.get_memory_by_id(&m.id)? {
                if local.status == "forgotten" && local.prevent_relearn {
                    continue;
                }
                if local.updated_at_utc >= m.updated_at_utc {
                    continue;
                }
            }

            let scopes = PrivacySensitivityClassifier::parse_scope_tags(&m.scope_tags);
            let mut item = CanonicalMemoryItem {
                id: m.id,
                category: m.category,
                memory_key: m.memory_key,
                content: m.plaintext_content.clone(),
                confidence: m.confidence,
                provenance: "cross_device_sync".to_string(),
                status: m.status,
                prevent_relearn: m.prevent_relearn,
                memory_type: m.memory_type,
                importance: m.importance,
                sensitivity_tier: effective_tier.code().to_string(),
                scope_tags: m.scope_tags,
                scene_key: m.scene_key,
                content_hash: m.content_hash,
                updated_at_utc: m.updated_at_utc,
                ..Default::default()
            };

            // Re-encrypt L2 with THIS target device's local DPAPI-protected DEK (with V8 AAD)!
            if effective_tier == MemorySensitivityTier::L2SensitivePrivate {
                let summary = ReversiblePseudonymizer::build_safe_search_summary(
                    &m.plaintext_content,
                    &scopes,
                );
                item = self
                    .memory
                    .crypto()
                    .prepare_for_encrypted_storage(&item, &summary)?;
            }

            db.upsert_memory_item(&item)?;
            self.memory.vectors().index_memory_sync(&item)?;
            report.imported_memories += 1;
        }

        // Reminders LWW merge
        let local_reminders: std::collections::HashMap<String, Reminder> = db
            .list_reminders(true)?
            .into_iter()
            .map(|r| (r.id.clone(), r))
            .collect();
        for rem in peer.reminders {
            let should_apply = match local_reminders.get(&rem.id) {
                None => true,
                Some(existing) => rem.updated_at_utc > existing.updated_at_utc,
            };
            if should_apply {
                db.upsert_reminder(&rem)?;
                report.imported_reminders += 1;
            }
        }

        Ok(())
    }
}

fn derive_key(passphrase: &str, salt: &[u8]) -> [u8; 32] {
    let mut key = [0u8; 32];
    let _ = pbkdf2::<Hmac<Sha256>>(passphrase.as_bytes(), salt, PBKDF2_ITERATIONS, &mut key);
    key
}
