use crate::manager::CanonicalMemoryManager;
use crate::privacy::{
    ContextualIntegrityGate, PrivacySensitivityClassifier, ReversiblePseudonymizer,
};
use aemeath_core::{
    atomic_write_bytes, compute_normalized_content_hash, CanonicalMemoryItem, EgressDecisionKind,
    MemoryEgressDestination, MemorySensitivityTier, Reminder,
};
use aes_gcm::aead::{AeadInPlace, KeyInit};
use aes_gcm::{Aes256Gcm, Nonce, Tag};
use anyhow::{anyhow, bail, Result};
use base64::engine::general_purpose::STANDARD as B64;
use base64::Engine;
use chrono::{DateTime, Utc};
use hmac::Hmac;
use pbkdf2::pbkdf2;
use rand::RngCore;
use serde::{Deserialize, Serialize};
use sha2::Sha256;
use std::collections::{HashMap, HashSet};
use std::path::Path;
use std::sync::Arc;

const PBKDF2_ITERATIONS: u32 = 100_000;
const SYNC_SCHEMA_VERSION_V2: u32 = 2;
const ENVELOPE_AAD_VERSION_V1: i32 = 1;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct SyncEnvelope {
    #[serde(default = "default_sync_version", alias = "version")]
    schema_version: u32,
    #[serde(alias = "device_id")]
    device_id: String,
    #[serde(default, alias = "device_name")]
    device_name: String,
    #[serde(default, alias = "exported_at_utc")]
    exported_at_utc: String,
    #[serde(default)]
    seq: i64,
    #[serde(default, alias = "envelope_aad_version")]
    envelope_aad_version: i32,
    encrypted: bool,
    #[serde(default, alias = "payload_json")]
    payload_json: String,
    #[serde(default, alias = "salt_b64", alias = "saltB64")]
    salt_base64: String,
    #[serde(default, alias = "nonce_b64", alias = "nonceB64")]
    nonce_base64: String,
    #[serde(default, alias = "payload_b64", alias = "payloadB64")]
    ciphertext_base64: String,
    #[serde(default, alias = "tag_b64", alias = "tagB64")]
    tag_base64: String,
}

fn default_sync_version() -> u32 {
    SYNC_SCHEMA_VERSION_V2
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct SyncPayload {
    #[serde(default)]
    memories: Vec<SyncMemoryRecord>,
    #[serde(default)]
    reminders: Vec<SyncReminderRecord>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct SyncMemoryRecord {
    id: String,
    #[serde(default)]
    category: String,
    #[serde(default, alias = "memory_key")]
    memory_key: String,
    #[serde(default, alias = "plaintextContent", alias = "plaintext_content")]
    content: String,
    #[serde(default = "default_tier", alias = "sensitivity_tier")]
    sensitivity_tier: String,
    #[serde(
        default = "default_scopes",
        alias = "scopeTags",
        alias = "scope_tags",
        alias = "scope_tags_json"
    )]
    scope_tags_json: String,
    #[serde(default, alias = "scene_key")]
    scene_key: String,
    #[serde(default = "default_mem_type", alias = "memory_type")]
    memory_type: String,
    #[serde(default = "default_conf")]
    confidence: f64,
    #[serde(default = "default_imp")]
    importance: f64,
    #[serde(default = "default_status")]
    status: String,
    #[serde(default, alias = "prevent_relearn")]
    prevent_relearn: bool,
    #[serde(default, alias = "content_hash")]
    content_hash: String,
    #[serde(default, alias = "updated_at_utc")]
    updated_at_utc: String,
    #[serde(default = "default_revision")]
    revision: i32,
    #[serde(default, alias = "is_pinned")]
    is_pinned: bool,
    #[serde(default, alias = "cited_used_count")]
    cited_used_count: i32,
    #[serde(default = "default_speaker", alias = "speaker_source")]
    speaker_source: String,
    #[serde(default, alias = "invalidated_at_utc")]
    invalidated_at_utc: Option<String>,
    #[serde(default, alias = "expires_at_utc")]
    expires_at_utc: Option<String>,
    #[serde(default = "default_stability", alias = "stability_days")]
    stability_days: f64,
    #[serde(default, alias = "last_cited_utc")]
    last_cited_utc: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct SyncReminderRecord {
    id: String,
    title: String,
    #[serde(default)]
    notes: String,
    #[serde(alias = "due_at_utc")]
    due_at_utc: String,
    #[serde(default)]
    recurrence: String,
    #[serde(default = "default_pending")]
    status: String,
    #[serde(default, alias = "snoozed_until_utc")]
    snoozed_until_utc: Option<String>,
    #[serde(default)]
    source: String,
    #[serde(default, alias = "created_at_utc")]
    created_at_utc: String,
    #[serde(default, alias = "updated_at_utc")]
    updated_at_utc: String,
}

impl From<Reminder> for SyncReminderRecord {
    fn from(r: Reminder) -> Self {
        Self {
            id: r.id,
            title: r.title,
            notes: r.notes,
            due_at_utc: r.due_at_utc,
            recurrence: r.recurrence,
            status: r.status,
            snoozed_until_utc: normalize_opt_ts(r.snoozed_until_utc),
            source: r.source,
            created_at_utc: r.created_at_utc,
            updated_at_utc: r.updated_at_utc,
        }
    }
}

impl From<SyncReminderRecord> for Reminder {
    fn from(r: SyncReminderRecord) -> Self {
        Self {
            id: r.id,
            title: r.title,
            notes: r.notes,
            due_at_utc: r.due_at_utc,
            recurrence: r.recurrence,
            status: r.status,
            snoozed_until_utc: normalize_opt_ts(r.snoozed_until_utc),
            source: r.source,
            created_at_utc: r.created_at_utc,
            updated_at_utc: r.updated_at_utc,
        }
    }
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
fn default_revision() -> i32 {
    1
}
fn default_speaker() -> String {
    "user".to_string()
}
fn default_stability() -> f64 {
    14.0
}
fn default_pending() -> String {
    "pending".to_string()
}

fn normalize_opt_ts(opt: Option<String>) -> Option<String> {
    opt.and_then(|s| {
        let trimmed = s.trim();
        if trimmed.is_empty() {
            None
        } else {
            Some(trimmed.to_string())
        }
    })
}

fn parse_utc(raw: &str) -> Option<DateTime<Utc>> {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return None;
    }
    DateTime::parse_from_rfc3339(trimmed)
        .ok()
        .map(|dt| dt.with_timezone(&Utc))
}

fn is_remote_memory_newer(
    remote_ts: &str,
    remote_rev: i32,
    local_ts: &str,
    local_rev: i32,
) -> bool {
    match (parse_utc(remote_ts), parse_utc(local_ts)) {
        (Some(r), Some(l)) => r > l || (r == l && remote_rev > local_rev),
        _ => remote_ts > local_ts || (remote_ts == local_ts && remote_rev > local_rev),
    }
}

fn is_remote_time_newer(remote_ts: &str, local_ts: &str) -> bool {
    match (parse_utc(remote_ts), parse_utc(local_ts)) {
        (Some(r), Some(l)) => r > l,
        _ => remote_ts > local_ts,
    }
}

/// Builds the canonical Sync Envelope Wire Format v2 AES-256-GCM Header AAD.
/// Byte-for-byte identical to C# `CrossDeviceSyncService`:
/// `"{deviceId}|{schemaVersion}|{seq}|{encrypted}"`
pub fn build_envelope_aad(
    device_id: &str,
    schema_version: u32,
    seq: i64,
    encrypted: bool,
) -> Vec<u8> {
    format!(
        "{device_id}|{schema_version}|{seq}|{}",
        if encrypted { "true" } else { "false" }
    )
    .into_bytes()
}

#[derive(Debug, Clone, Default)]
pub struct SyncReport {
    pub exported_memories: usize,
    pub exported_reminders: usize,
    pub imported_memories: usize,
    pub imported_tombstones: usize,
    pub imported_reminders: usize,
    pub rejected_unencrypted_l2: usize,
    pub rejected_unencrypted_envelopes: usize,
    pub rejected_replayed_envelopes: usize,
    pub rejected_invalid_envelopes: usize,
}

/// Vendor-neutral Cross-Device Sync over any shared folder (OneDrive / iCloud / Syncthing / NAS).
/// - Wire Format v2 (`camelCase`, `schemaVersion=2`, `payloadJson` / `*Base64`, bidirectional C# <-> Rust interop)
/// - PBKDF2-HMAC-SHA256 (100k iters) + AES-256-GCM E2EE with Header AAD (`deviceId|schemaVersion|seq|encrypted`)
/// - Monotonic per-device `seq` persisted in `sync_peer_cursors` preventing replay/downgrade
/// - Strict E2EE receiving policy (A2): when passphrase is configured, rejects ALL unencrypted peer envelopes
/// - Plain sync (no passphrase): exports ONLY L0 across all statuses + minimal forgotten tombstones (NEVER L1/L2!)
/// - Tombstone-Wins merge & idempotent UTC timestamp/revision comparison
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
        self.sync_now_with_name(sync_folder, device_id, device_id, passphrase)
    }

    pub fn sync_now_with_name(
        &self,
        sync_folder: &Path,
        device_id: &str,
        device_name: &str,
        passphrase: Option<&str>,
    ) -> Result<SyncReport> {
        let devices_dir = sync_folder.join("devices");
        std::fs::create_dir_all(&devices_dir)?;

        let mut report = SyncReport::default();
        let active_pass = passphrase.map(str::trim).filter(|p| !p.is_empty());
        let encrypt_e2ee = active_pass.is_some();
        let destination = if encrypt_e2ee {
            MemoryEgressDestination::CrossDeviceSyncEncrypted
        } else {
            MemoryEgressDestination::CrossDeviceSyncPlain
        };
        let my_file = devices_dir.join(format!("{device_id}.jsonl"));

        // 1. Pull & merge peer device snapshots FIRST so our export reflects merged state
        for entry in std::fs::read_dir(&devices_dir)? {
            let entry = entry?;
            let path = entry.path();
            if path == my_file || !path.is_file() {
                continue;
            }
            if path.extension().and_then(|e| e.to_str()) != Some("jsonl") {
                continue;
            }
            let Ok(raw) = std::fs::read_to_string(&path) else {
                report.rejected_invalid_envelopes += 1;
                continue;
            };
            let Some(last_line) = raw.lines().rev().find(|l| !l.trim().is_empty()) else {
                continue;
            };
            let env: SyncEnvelope = match serde_json::from_str(last_line) {
                Ok(v) => v,
                Err(_) => {
                    report.rejected_invalid_envelopes += 1;
                    continue;
                }
            };
            if env.device_id.trim().is_empty() || env.device_id == device_id {
                continue;
            }

            // A2 Strict E2EE Receiving Policy: when local passphrase is configured,
            // REJECT any unencrypted peer envelope completely (zero memories, tombstones, or reminders!)
            if encrypt_e2ee && !env.encrypted {
                report.rejected_unencrypted_envelopes += 1;
                let _ = self.memory.db().append_audit_log(
                    "sync",
                    "reject_unencrypted_envelope",
                    "blocked",
                    &format!(
                        "Rejected unencrypted peer envelope from '{}' while E2EE passphrase is active",
                        env.device_id
                    ),
                );
                continue;
            }

            // Replay / downgrade check via persisted sync_peer_cursors:
            // Always consult last_seq so a peer that has already synced Wire v2 (seq >= 1)
            // CANNOT be downgraded/replayed with an older V1 envelope (seq == 0, aad_version == 0).
            let last_seq = self.memory.db().get_sync_peer_cursor(&env.device_id)?;
            if env.seq < 0 || (last_seq > 0 && env.seq <= last_seq) {
                report.rejected_replayed_envelopes += 1;
                let _ = self.memory.db().append_audit_log(
                    "sync",
                    "reject_replay_envelope",
                    "blocked",
                    &format!(
                        "Rejected replayed/downgraded sync envelope from '{}' (seq={} <= last_seq={})",
                        env.device_id, env.seq, last_seq
                    ),
                );
                continue;
            }
            if encrypt_e2ee && last_seq > 0 && env.envelope_aad_version < 1 {
                report.rejected_invalid_envelopes += 1;
                let _ = self.memory.db().append_audit_log(
                    "sync",
                    "reject_downgraded_aad_envelope",
                    "blocked",
                    &format!(
                        "Rejected downgraded E2EE envelope from '{}' (envelope_aad_version={} after last_seq={})",
                        env.device_id, env.envelope_aad_version, last_seq
                    ),
                );
                continue;
            }

            let payload_bytes = if env.encrypted {
                let Some(pass) = active_pass else {
                    bail!("Encrypted peer sync file requires matching sync passphrase");
                };
                match decrypt_envelope_payload(&env, pass) {
                    Ok(bytes) => bytes,
                    Err(err) => {
                        report.rejected_invalid_envelopes += 1;
                        let _ = self.memory.db().append_audit_log(
                            "sync",
                            "reject_invalid_e2ee_envelope",
                            "blocked",
                            &format!(
                                "Rejected tampered/malformed E2EE envelope from '{}': {}",
                                env.device_id, err
                            ),
                        );
                        continue;
                    }
                }
            } else if !env.payload_json.trim().is_empty() {
                env.payload_json.into_bytes()
            } else if !env.ciphertext_base64.trim().is_empty() {
                match B64.decode(env.ciphertext_base64.trim()) {
                    Ok(bytes) => bytes,
                    Err(_) => {
                        report.rejected_invalid_envelopes += 1;
                        continue;
                    }
                }
            } else {
                report.rejected_invalid_envelopes += 1;
                continue;
            };

            let peer_payload: SyncPayload = match serde_json::from_slice(&payload_bytes) {
                Ok(p) => p,
                Err(_) => {
                    report.rejected_invalid_envelopes += 1;
                    continue;
                }
            };

            self.merge_peer_payload(
                &env.device_id,
                env.seq,
                peer_payload,
                env.encrypted,
                &mut report,
            )?;
        }

        // 2. Export local snapshot in Wire Format v2 (C#-compatible camelCase)
        let all_memories = self.memory.db().list_memories(false)?;
        let mut export_memories = Vec::new();
        for item in &all_memories {
            let tier = MemorySensitivityTier::parse(&item.sensitivity_tier);
            if tier == MemorySensitivityTier::L3VaultSecret {
                continue; // L3 NEVER leaves local device in any status
            }

            // Forgotten tombstones: minimal identity ONLY (zero plaintext, zero scene/scope/key metadata)
            if item.status.eq_ignore_ascii_case("forgotten") {
                export_memories.push(SyncMemoryRecord {
                    id: item.id.clone(),
                    category: item.category.clone(),
                    memory_key: String::new(),
                    content: String::new(),
                    sensitivity_tier: if encrypt_e2ee {
                        item.sensitivity_tier.clone()
                    } else {
                        "L0".to_string()
                    },
                    scope_tags_json: "[]".to_string(),
                    scene_key: String::new(),
                    memory_type: item.memory_type.clone(),
                    confidence: 0.0,
                    importance: 0.0,
                    status: "forgotten".to_string(),
                    prevent_relearn: item.prevent_relearn,
                    content_hash: item.content_hash.clone(),
                    updated_at_utc: item.updated_at_utc.clone(),
                    revision: item.revision,
                    is_pinned: false,
                    cited_used_count: 0,
                    speaker_source: "user".to_string(),
                    invalidated_at_utc: normalize_opt_ts(item.invalidated_at_utc.clone()),
                    expires_at_utc: None,
                    stability_days: 14.0,
                    last_cited_utc: None,
                });
                continue;
            }

            // P0-06 Fix: Gate ALL non-forgotten statuses (active, superseded, archived) BEFORE decrypting!
            // Plain sync (encrypted == false) strictly blocks L1 AND L2 in ALL statuses!
            let decision = ContextualIntegrityGate::evaluate(item, destination, None, false);
            if decision.kind == EgressDecisionKind::Block {
                continue;
            }

            let plaintext = if item.is_encrypted {
                let Some(plain) = self.memory.crypto().try_decrypt_memory(item) else {
                    continue; // Never export undecryptable/tampered ciphertext or disk placeholder
                };
                plain
            } else {
                item.content.clone()
            };

            // Defense-in-depth re-classification on plaintext before plain export
            if !encrypt_e2ee {
                let reclassified =
                    PrivacySensitivityClassifier::classify(&plaintext, &item.category);
                if reclassified.tier != MemorySensitivityTier::L0General {
                    continue;
                }
            }

            let content_hash = if item.content_hash.trim().is_empty() {
                compute_normalized_content_hash(&plaintext)
            } else {
                item.content_hash.clone()
            };

            export_memories.push(SyncMemoryRecord {
                id: item.id.clone(),
                category: item.category.clone(),
                memory_key: item.memory_key.clone(),
                content: plaintext,
                sensitivity_tier: item.sensitivity_tier.clone(),
                scope_tags_json: item.scope_tags.clone(),
                scene_key: item.scene_key.clone(),
                memory_type: item.memory_type.clone(),
                confidence: item.confidence,
                importance: item.importance,
                status: item.status.clone(),
                prevent_relearn: item.prevent_relearn,
                content_hash,
                updated_at_utc: item.updated_at_utc.clone(),
                revision: item.revision,
                is_pinned: item.is_pinned,
                cited_used_count: item.cited_used_count,
                speaker_source: item.speaker_source.clone(),
                invalidated_at_utc: normalize_opt_ts(item.invalidated_at_utc.clone()),
                expires_at_utc: normalize_opt_ts(item.expires_at_utc.clone()),
                stability_days: item.stability_days,
                last_cited_utc: normalize_opt_ts(Some(item.last_cited_utc.clone())),
            });
        }

        let reminders: Vec<SyncReminderRecord> = self
            .memory
            .db()
            .list_reminders(true)?
            .into_iter()
            .map(SyncReminderRecord::from)
            .collect();
        report.exported_memories = export_memories.len();
        report.exported_reminders = reminders.len();

        let payload_json_str = serde_json::to_string(&SyncPayload {
            memories: export_memories,
            reminders,
        })?;
        let seq = self.memory.db().next_local_sync_seq(device_id)?;
        let exported_at = Utc::now().to_rfc3339();

        let envelope = if let Some(pass) = active_pass {
            let mut salt = [0u8; 16];
            let mut nonce = [0u8; 12];
            rand::thread_rng().fill_bytes(&mut salt);
            rand::thread_rng().fill_bytes(&mut nonce);

            let key = derive_key(pass, &salt);
            let cipher = Aes256Gcm::new_from_slice(&key)
                .map_err(|e| anyhow!("E2EE cipher init failed: {e}"))?;
            let aad = build_envelope_aad(device_id, SYNC_SCHEMA_VERSION_V2, seq, true);
            let mut buf = payload_json_str.into_bytes();
            let tag = cipher
                .encrypt_in_place_detached(Nonce::from_slice(&nonce), &aad, &mut buf)
                .map_err(|e| anyhow!("E2EE encrypt failed: {e}"))?;

            SyncEnvelope {
                schema_version: SYNC_SCHEMA_VERSION_V2,
                device_id: device_id.to_string(),
                device_name: device_name.to_string(),
                exported_at_utc: exported_at,
                seq,
                envelope_aad_version: ENVELOPE_AAD_VERSION_V1,
                encrypted: true,
                payload_json: String::new(),
                salt_base64: B64.encode(salt),
                nonce_base64: B64.encode(nonce),
                ciphertext_base64: B64.encode(buf),
                tag_base64: B64.encode(tag),
            }
        } else {
            SyncEnvelope {
                schema_version: SYNC_SCHEMA_VERSION_V2,
                device_id: device_id.to_string(),
                device_name: device_name.to_string(),
                exported_at_utc: exported_at,
                seq,
                envelope_aad_version: ENVELOPE_AAD_VERSION_V1,
                encrypted: false,
                payload_json: payload_json_str,
                salt_base64: String::new(),
                nonce_base64: String::new(),
                ciphertext_base64: String::new(),
                tag_base64: String::new(),
            }
        };

        let line = format!("{}\n", serde_json::to_string(&envelope)?);
        atomic_write_bytes(&my_file, line.as_bytes())?;

        Ok(report)
    }

    fn merge_peer_payload(
        &self,
        peer_device_id: &str,
        peer_seq: i64,
        peer: SyncPayload,
        envelope_encrypted: bool,
        report: &mut SyncReport,
    ) -> Result<()> {
        let db = self.memory.db();
        let all_local = db.list_memories(false)?;
        let mut local_by_id: HashMap<String, CanonicalMemoryItem> = all_local
            .iter()
            .map(|m| (m.id.clone(), m.clone()))
            .collect();
        let mut local_tombstone_hashes: HashSet<String> = all_local
            .iter()
            .filter(|m| {
                (m.status.eq_ignore_ascii_case("forgotten") || m.prevent_relearn)
                    && !m.content_hash.trim().is_empty()
            })
            .map(|m| m.content_hash.to_lowercase())
            .collect();

        let mut memories_to_upsert: Vec<CanonicalMemoryItem> = Vec::new();
        let mut forget_ids: Vec<(String, bool)> = Vec::new();
        let mut active_imported_for_vectors: Vec<CanonicalMemoryItem> = Vec::new();

        for m in peer.memories {
            if m.id.trim().is_empty() {
                continue;
            }
            let declared_tier = MemorySensitivityTier::parse(&m.sensitivity_tier);
            if declared_tier == MemorySensitivityTier::L3VaultSecret {
                continue;
            }

            let is_remote_tombstone =
                m.status.eq_ignore_ascii_case("forgotten") || m.prevent_relearn;
            if is_remote_tombstone {
                if let Some(local) = local_by_id.get(&m.id) {
                    if !local.status.eq_ignore_ascii_case("forgotten") {
                        forget_ids.push((local.id.clone(), m.prevent_relearn));
                        if !m.content_hash.trim().is_empty() {
                            local_tombstone_hashes.insert(m.content_hash.to_lowercase());
                        }
                        report.imported_tombstones += 1;
                    }
                } else {
                    let tomb = CanonicalMemoryItem {
                        id: m.id.clone(),
                        category: m.category,
                        memory_key: String::new(),
                        content: String::new(),
                        status: "forgotten".to_string(),
                        prevent_relearn: m.prevent_relearn,
                        sensitivity_tier: m.sensitivity_tier,
                        scope_tags: "[]".to_string(),
                        scene_key: String::new(),
                        content_hash: m.content_hash.clone(),
                        updated_at_utc: m.updated_at_utc.clone(),
                        revision: m.revision.max(1),
                        invalidated_at_utc: normalize_opt_ts(m.invalidated_at_utc)
                            .or(Some(m.updated_at_utc)),
                        ..Default::default()
                    };
                    if !tomb.content_hash.trim().is_empty() {
                        local_tombstone_hashes.insert(tomb.content_hash.to_lowercase());
                    }
                    local_by_id.insert(tomb.id.clone(), tomb.clone());
                    memories_to_upsert.push(tomb);
                    report.imported_tombstones += 1;
                }
                continue;
            }

            // Re-classify incoming plaintext to catch spoofed tiers & enforce E2EE requirement for L2 (and L1 on plain)
            let classified = PrivacySensitivityClassifier::classify(&m.content, &m.category);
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
                        "Rejected L2 memory '{}' from unencrypted peer sync envelope",
                        m.id
                    ),
                );
                continue;
            }
            if !envelope_encrypted && effective_tier == MemorySensitivityTier::L1PersonalPreference
            {
                continue;
            }

            let computed_hash = if m.content_hash.trim().is_empty() {
                compute_normalized_content_hash(&m.content)
            } else {
                m.content_hash.clone()
            };
            if (!computed_hash.is_empty()
                && local_tombstone_hashes.contains(&computed_hash.to_lowercase()))
                || db.is_content_blocked_by_tombstone(&m.content)?
            {
                continue;
            }

            // Skip if local is already forgotten or newer/equal (UTC datetime + revision comparison -> idempotent!)
            if let Some(local) = local_by_id.get(&m.id) {
                if local.status.eq_ignore_ascii_case("forgotten") || local.prevent_relearn {
                    continue;
                }
                if !is_remote_memory_newer(
                    &m.updated_at_utc,
                    m.revision,
                    &local.updated_at_utc,
                    local.revision,
                ) {
                    continue;
                }
            }

            let scopes = PrivacySensitivityClassifier::parse_scope_tags(&m.scope_tags_json);
            let entities = crate::manager::extract_entities(&m.content);
            let mut item = CanonicalMemoryItem {
                id: m.id.clone(),
                category: m.category,
                memory_key: m.memory_key,
                content: m.content.clone(),
                confidence: m.confidence,
                provenance: "cross_device_sync".to_string(),
                revision: m.revision.max(1),
                status: m.status,
                prevent_relearn: m.prevent_relearn,
                expires_at_utc: normalize_opt_ts(m.expires_at_utc),
                created_at_utc: m.updated_at_utc.clone(),
                updated_at_utc: m.updated_at_utc.clone(),
                valid_from_utc: m.updated_at_utc,
                memory_type: m.memory_type,
                importance: m.importance,
                entities_json: serde_json::to_string(&entities)?,
                sensitivity_tier: effective_tier.code().to_string(),
                scope_tags: m.scope_tags_json,
                scene_key: m.scene_key,
                content_hash: computed_hash,
                stability_days: m.stability_days.max(1.0),
                cited_used_count: m.cited_used_count.max(0),
                is_pinned: m.is_pinned,
                speaker_source: if m.speaker_source.trim().is_empty() {
                    "user".to_string()
                } else {
                    m.speaker_source
                },
                invalidated_at_utc: normalize_opt_ts(m.invalidated_at_utc),
                last_cited_utc: m.last_cited_utc.unwrap_or_default(),
                ..Default::default()
            };

            // Re-encrypt L2 with THIS target device's local DPAPI-protected DEK (with V8 AAD + safe entities)!
            if effective_tier == MemorySensitivityTier::L2SensitivePrivate {
                let summary =
                    ReversiblePseudonymizer::build_safe_search_summary(&m.content, &scopes);
                item = self
                    .memory
                    .crypto()
                    .prepare_for_encrypted_storage(&item, &summary)?;
            }

            if item.status == "active" {
                active_imported_for_vectors.push(item.clone());
            }
            local_by_id.insert(item.id.clone(), item.clone());
            memories_to_upsert.push(item);
            report.imported_memories += 1;
        }

        // Reminders LWW merge (parsed UTC timestamp comparison -> idempotent!)
        let local_reminders: HashMap<String, Reminder> = db
            .list_reminders(true)?
            .into_iter()
            .map(|r| (r.id.clone(), r))
            .collect();
        let mut reminders_to_upsert: Vec<Reminder> = Vec::new();
        for rem_rec in peer.reminders {
            if rem_rec.id.trim().is_empty() {
                continue;
            }
            let rem: Reminder = rem_rec.into();
            let should_apply = match local_reminders.get(&rem.id) {
                None => true,
                Some(existing) => {
                    is_remote_time_newer(&rem.updated_at_utc, &existing.updated_at_utc)
                }
            };
            if should_apply {
                reminders_to_upsert.push(rem);
                report.imported_reminders += 1;
            }
        }

        // Commit ALL peer updates + sync_peer_cursors atomically in ONE SQLite transaction!
        db.apply_sync_import_atomic(
            peer_device_id,
            peer_seq,
            &memories_to_upsert,
            &forget_ids,
            &reminders_to_upsert,
        )?;

        for item in &active_imported_for_vectors {
            let _ = self.memory.vectors().index_memory_sync(item);
        }

        Ok(())
    }
}

fn decrypt_envelope_payload(env: &SyncEnvelope, passphrase: &str) -> Result<Vec<u8>> {
    let salt = B64
        .decode(env.salt_base64.trim())
        .map_err(|e| anyhow!("Invalid salt base64: {e}"))?;
    let nonce = B64
        .decode(env.nonce_base64.trim())
        .map_err(|e| anyhow!("Invalid nonce base64: {e}"))?;
    let tag = B64
        .decode(env.tag_base64.trim())
        .map_err(|e| anyhow!("Invalid tag base64: {e}"))?;
    let mut buf = B64
        .decode(env.ciphertext_base64.trim())
        .map_err(|e| anyhow!("Invalid ciphertext base64: {e}"))?;

    // Strict length validation BEFORE constructing Nonce / Tag slices (never panic on malformed peer files!)
    if salt.len() != 16 {
        bail!(
            "Invalid E2EE salt length: expected 16 bytes, got {}",
            salt.len()
        );
    }
    if nonce.len() != 12 {
        bail!(
            "Invalid E2EE nonce length: expected 12 bytes, got {}",
            nonce.len()
        );
    }
    if tag.len() != 16 {
        bail!(
            "Invalid E2EE tag length: expected 16 bytes, got {}",
            tag.len()
        );
    }

    let key = derive_key(passphrase, &salt);
    let cipher =
        Aes256Gcm::new_from_slice(&key).map_err(|e| anyhow!("E2EE decrypt init failed: {e}"))?;

    let aad = if env.envelope_aad_version >= ENVELOPE_AAD_VERSION_V1 {
        build_envelope_aad(&env.device_id, env.schema_version, env.seq, env.encrypted)
    } else {
        Vec::new()
    };

    cipher
        .decrypt_in_place_detached(
            Nonce::from_slice(&nonce),
            &aad,
            &mut buf,
            Tag::from_slice(&tag),
        )
        .map_err(|_| anyhow!("E2EE passphrase mismatch, tampered header AAD, or corrupted tag"))?;
    Ok(buf)
}

fn derive_key(passphrase: &str, salt: &[u8]) -> [u8; 32] {
    let mut key = [0u8; 32];
    let _ = pbkdf2::<Hmac<Sha256>>(passphrase.as_bytes(), salt, PBKDF2_ITERATIONS, &mut key);
    key
}
