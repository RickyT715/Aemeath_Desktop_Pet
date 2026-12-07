use crate::manager::CanonicalMemoryManager;
use crate::privacy::{
    ContextualIntegrityGate, PrivacySensitivityClassifier, ReversiblePseudonymizer,
};
use aemeath_core::{
    atomic_write_bytes, compute_normalized_content_hash, CanonicalMemoryItem, ConversationMessage,
    ConversationThread, EgressDecisionKind, MemoryEgressDestination, MemorySensitivityTier,
    Reminder,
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
    #[serde(default)]
    threads: Vec<SyncThreadRecord>,
    #[serde(default)]
    messages: Vec<SyncMessageRecord>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct SyncMemoryRecord {
    id: String,
    #[serde(default, deserialize_with = "de_null_string")]
    category: String,
    #[serde(default, alias = "memory_key", deserialize_with = "de_null_string")]
    memory_key: String,
    #[serde(
        default,
        alias = "plaintextContent",
        alias = "plaintext_content",
        deserialize_with = "de_null_string"
    )]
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
    #[serde(default, alias = "scene_key", deserialize_with = "de_null_string")]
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
    #[serde(default, alias = "content_hash", deserialize_with = "de_null_string")]
    content_hash: String,
    #[serde(default, alias = "created_at_utc", deserialize_with = "de_null_string")]
    created_at_utc: String,
    #[serde(default, alias = "updated_at_utc", deserialize_with = "de_null_string")]
    updated_at_utc: String,
    #[serde(default, alias = "valid_from_utc", deserialize_with = "de_null_string")]
    valid_from_utc: String,
    #[serde(default, alias = "valid_until_utc")]
    valid_until_utc: Option<String>,
    #[serde(
        default,
        alias = "superseded_by_id",
        deserialize_with = "de_null_string"
    )]
    superseded_by_id: String,
    #[serde(default = "default_revision")]
    revision: i32,
    #[serde(default, alias = "is_pinned")]
    is_pinned: bool,
    #[serde(default = "default_polarity")]
    polarity: i32,
    #[serde(default, alias = "ttl_days")]
    ttl_days: Option<i32>,
    #[serde(default, alias = "access_count")]
    access_count: i32,
    #[serde(default, alias = "last_accessed_utc")]
    last_accessed_utc: Option<String>,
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
    #[serde(default = "default_provenance", deserialize_with = "de_null_string")]
    provenance: String,
    #[serde(default, alias = "search_summary", deserialize_with = "de_null_string")]
    search_summary: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct SyncReminderRecord {
    id: String,
    #[serde(default, deserialize_with = "de_null_string")]
    title: String,
    #[serde(default, deserialize_with = "de_null_string")]
    notes: String,
    #[serde(alias = "due_at_utc", deserialize_with = "de_null_string")]
    due_at_utc: String,
    #[serde(default, deserialize_with = "de_null_string")]
    recurrence: String,
    #[serde(default = "default_pending")]
    status: String,
    #[serde(default, alias = "snoozed_until_utc")]
    snoozed_until_utc: Option<String>,
    #[serde(default, deserialize_with = "de_null_string")]
    source: String,
    #[serde(default, alias = "created_at_utc", deserialize_with = "de_null_string")]
    created_at_utc: String,
    #[serde(default, alias = "updated_at_utc", deserialize_with = "de_null_string")]
    updated_at_utc: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct SyncThreadRecord {
    id: String,
    #[serde(default, deserialize_with = "de_null_string")]
    title: String,
    #[serde(default, alias = "is_pinned")]
    is_pinned: bool,
    #[serde(default, alias = "is_incognito")]
    is_incognito: bool,
    #[serde(default, alias = "created_at_utc", deserialize_with = "de_null_string")]
    created_at_utc: String,
    #[serde(default, alias = "updated_at_utc", deserialize_with = "de_null_string")]
    updated_at_utc: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct SyncMessageRecord {
    id: String,
    #[serde(default, alias = "thread_id", deserialize_with = "de_null_string")]
    thread_id: String,
    #[serde(default, deserialize_with = "de_null_string")]
    role: String,
    #[serde(default, deserialize_with = "de_null_string")]
    content: String,
    #[serde(
        default,
        alias = "llm_safe_content",
        deserialize_with = "de_null_string"
    )]
    llm_safe_content: String,
    #[serde(default, alias = "is_incognito")]
    is_incognito: bool,
    #[serde(default, alias = "provider_label", deserialize_with = "de_null_string")]
    provider_label: String,
    #[serde(default, alias = "latency_ms")]
    latency_ms: i64,
    #[serde(
        default = "default_citations",
        alias = "citations_json",
        deserialize_with = "de_null_string"
    )]
    citations_json: String,
    #[serde(default, alias = "created_at_utc", deserialize_with = "de_null_string")]
    created_at_utc: String,
}

impl From<Reminder> for SyncReminderRecord {
    fn from(r: Reminder) -> Self {
        let now_fb = Utc::now().to_rfc3339();
        let updated = ensure_rfc3339(&r.updated_at_utc, &now_fb);
        let created = ensure_rfc3339(&r.created_at_utc, &updated);
        let due = ensure_rfc3339(&r.due_at_utc, &updated);
        Self {
            id: r.id,
            title: r.title,
            notes: r.notes,
            due_at_utc: due,
            recurrence: r.recurrence,
            status: r.status,
            snoozed_until_utc: normalize_opt_ts(r.snoozed_until_utc),
            source: r.source,
            created_at_utc: created,
            updated_at_utc: updated,
        }
    }
}

impl From<SyncReminderRecord> for Reminder {
    fn from(r: SyncReminderRecord) -> Self {
        let now_fb = Utc::now().to_rfc3339();
        let updated = ensure_rfc3339(&r.updated_at_utc, &now_fb);
        let created = ensure_rfc3339(&r.created_at_utc, &updated);
        let due = ensure_rfc3339(&r.due_at_utc, &updated);
        Self {
            id: r.id,
            title: r.title,
            notes: r.notes,
            due_at_utc: due,
            recurrence: r.recurrence,
            status: r.status,
            snoozed_until_utc: normalize_opt_ts(r.snoozed_until_utc),
            source: r.source,
            created_at_utc: created,
            updated_at_utc: updated,
        }
    }
}

impl From<ConversationThread> for SyncThreadRecord {
    fn from(t: ConversationThread) -> Self {
        let now_fb = Utc::now().to_rfc3339();
        let updated = ensure_rfc3339(&t.updated_at_utc, &now_fb);
        let created = ensure_rfc3339(&t.created_at_utc, &updated);
        Self {
            id: t.id,
            title: t.title,
            is_pinned: t.is_pinned,
            is_incognito: t.is_incognito,
            created_at_utc: created,
            updated_at_utc: updated,
        }
    }
}

impl From<ConversationMessage> for SyncMessageRecord {
    fn from(m: ConversationMessage) -> Self {
        let now_fb = Utc::now().to_rfc3339();
        let created = ensure_rfc3339(&m.created_at_utc, &now_fb);
        Self {
            id: m.id,
            thread_id: m.thread_id,
            role: m.role,
            content: m.content,
            llm_safe_content: m.llm_safe_content,
            is_incognito: m.is_incognito,
            provider_label: m.provider_label,
            latency_ms: m.latency_ms,
            citations_json: if m.citations_json.trim().is_empty() {
                "[]".to_string()
            } else {
                m.citations_json
            },
            created_at_utc: created,
        }
    }
}

fn de_null_string<'de, D>(deserializer: D) -> std::result::Result<String, D::Error>
where
    D: serde::Deserializer<'de>,
{
    Ok(Option::<String>::deserialize(deserializer)?.unwrap_or_default())
}

fn ensure_rfc3339(raw: &str, fallback: &str) -> String {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        fallback.to_string()
    } else {
        trimmed.to_string()
    }
}

fn default_polarity() -> i32 {
    1
}
fn default_provenance() -> String {
    "cross_device_sync".to_string()
}
fn default_citations() -> String {
    "[]".to_string()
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
    pub exported_threads: usize,
    pub exported_messages: usize,
    pub imported_memories: usize,
    pub imported_tombstones: usize,
    pub imported_reminders: usize,
    pub imported_threads: usize,
    pub imported_messages: usize,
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
        let device_id = device_id.trim();
        if device_id.is_empty() {
            bail!("Cross-device sync requires a non-empty device_id");
        }
        let devices_dir = sync_folder.join("devices");
        std::fs::create_dir_all(&devices_dir)?;

        let mut report = SyncReport::default();
        // Preserve raw passphrase bytes (including leading/trailing whitespace) for PBKDF2 parity with C#
        let active_pass = passphrase.filter(|p| !p.trim().is_empty());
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
            if env.device_id.trim().is_empty() {
                report.rejected_invalid_envelopes += 1;
                let _ = self.memory.db().append_audit_log(
                    "sync",
                    "reject_empty_device_id",
                    "blocked",
                    "Rejected peer sync envelope with empty deviceId",
                );
                continue;
            }
            if env.device_id.trim() == device_id {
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

            // Replay / downgrade check via persisted sync_peer_cursors + P0-07 E2EE first-packet rule:
            // When local E2EE is enabled, reject ANY envelope with `envelopeAadVersion < 1` OR `seq < 1`
            // REGARDLESS of `last_seq` (first packet included!) so legacy seq=0 / unauthenticated-header
            // packets are never accepted and never leave the cursor stuck at 0.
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
            if encrypt_e2ee && (env.envelope_aad_version < ENVELOPE_AAD_VERSION_V1 || env.seq < 1) {
                report.rejected_invalid_envelopes += 1;
                let _ = self.memory.db().append_audit_log(
                    "sync",
                    "reject_unauthenticated_e2ee_envelope",
                    "blocked",
                    &format!(
                        "Rejected E2EE envelope from '{}' failing first-packet auth rule (seq={}, envelope_aad_version={}, last_seq={})",
                        env.device_id, env.seq, env.envelope_aad_version, last_seq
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
        let now_export_fb = Utc::now().to_rfc3339();
        let all_memories = self.memory.db().list_memories(false)?;
        let mut export_memories = Vec::new();
        for item in &all_memories {
            let tier = MemorySensitivityTier::parse(&item.sensitivity_tier);
            if tier == MemorySensitivityTier::L3VaultSecret {
                continue; // L3 NEVER leaves local device in any status
            }

            let updated_ts = ensure_rfc3339(&item.updated_at_utc, &now_export_fb);
            let created_ts = ensure_rfc3339(&item.created_at_utc, &updated_ts);
            let valid_from_ts = ensure_rfc3339(&item.valid_from_utc, &created_ts);

            // Forgotten tombstones: minimal identity ONLY (zero plaintext, zero scene/scope/key/superseded metadata)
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
                    created_at_utc: created_ts,
                    updated_at_utc: updated_ts,
                    valid_from_utc: valid_from_ts,
                    valid_until_utc: normalize_opt_ts(item.valid_until_utc.clone()),
                    superseded_by_id: String::new(),
                    revision: item.revision,
                    is_pinned: false,
                    polarity: 1,
                    ttl_days: None,
                    access_count: 0,
                    last_accessed_utc: None,
                    cited_used_count: 0,
                    speaker_source: "user".to_string(),
                    invalidated_at_utc: normalize_opt_ts(item.invalidated_at_utc.clone()),
                    expires_at_utc: None,
                    stability_days: 14.0,
                    last_cited_utc: None,
                    provenance: "tombstone".to_string(),
                    search_summary: String::new(),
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
                created_at_utc: created_ts,
                updated_at_utc: updated_ts,
                valid_from_utc: valid_from_ts,
                valid_until_utc: normalize_opt_ts(item.valid_until_utc.clone()),
                superseded_by_id: item.superseded_by_id.clone(),
                revision: item.revision,
                is_pinned: item.is_pinned,
                polarity: item.polarity,
                ttl_days: item.ttl_days,
                access_count: item.access_count,
                last_accessed_utc: normalize_opt_ts(item.last_accessed_utc.clone()),
                cited_used_count: item.cited_used_count,
                speaker_source: item.speaker_source.clone(),
                invalidated_at_utc: normalize_opt_ts(item.invalidated_at_utc.clone()),
                expires_at_utc: normalize_opt_ts(item.expires_at_utc.clone()),
                stability_days: item.stability_days,
                last_cited_utc: normalize_opt_ts(Some(item.last_cited_utc.clone())),
                provenance: item.provenance.clone(),
                search_summary: if encrypt_e2ee {
                    item.search_summary.clone()
                } else {
                    String::new()
                },
            });
        }

        // P0-06 Reminder Gate: Plain sync exports reminders ONLY when classified as L0;
        // E2EE exports all non-L3 reminders.
        let reminders: Vec<SyncReminderRecord> = self
            .memory
            .db()
            .list_reminders(true)?
            .into_iter()
            .filter(|r| reminder_allowed_for_sync(&r.title, &r.notes, encrypt_e2ee))
            .map(SyncReminderRecord::from)
            .collect();

        // P0-06 / Sync P1: Threads + Messages are exported ONLY under E2EE, strictly excluding
        // any incognito thread AND any message permanently stamped `is_incognito = 1`.
        let mut export_threads: Vec<SyncThreadRecord> = Vec::new();
        let mut export_messages: Vec<SyncMessageRecord> = Vec::new();
        if encrypt_e2ee {
            let non_incog_threads: Vec<ConversationThread> = self
                .memory
                .db()
                .list_threads()?
                .into_iter()
                .filter(|t| !t.is_incognito)
                .take(100)
                .collect();
            for t in non_incog_threads {
                let msgs: Vec<ConversationMessage> = self
                    .memory
                    .db()
                    .list_messages(&t.id)?
                    .into_iter()
                    // V9: Exclude incognito messages AND tainted messages (`evidence_tainted == 1`) from Wire v2 export
                    // while exporting locally clean (`0`) and legacy (`NULL`) eligible non-incognito rows normally.
                    .filter(|m| !m.is_incognito && m.evidence_tainted != Some(true))
                    .collect();
                let start = msgs.len().saturating_sub(200);
                for m in msgs.into_iter().skip(start) {
                    export_messages.push(SyncMessageRecord::from(m));
                }
                export_threads.push(SyncThreadRecord::from(t));
            }
        }

        report.exported_memories = export_memories.len();
        report.exported_reminders = reminders.len();
        report.exported_threads = export_threads.len();
        report.exported_messages = export_messages.len();

        let payload_json_str = serde_json::to_string(&SyncPayload {
            memories: export_memories,
            reminders,
            threads: export_threads,
            messages: export_messages,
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
            .filter(|m| m.prevent_relearn && !m.content_hash.trim().is_empty())
            .map(|m| m.content_hash.to_lowercase())
            .collect();

        let mut memories_to_upsert: Vec<CanonicalMemoryItem> = Vec::new();
        let mut forget_ids: Vec<(String, bool, String)> = Vec::new();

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
                        forget_ids.push((
                            local.id.clone(),
                            m.prevent_relearn,
                            m.content_hash.trim().to_string(),
                        ));
                        if m.prevent_relearn && !m.content_hash.trim().is_empty() {
                            local_tombstone_hashes.insert(m.content_hash.to_lowercase());
                        }
                    } else if m.prevent_relearn
                        && (!local.prevent_relearn
                            || (local.content_hash.trim().is_empty()
                                && !m.content_hash.trim().is_empty()))
                    {
                        let mut upgrade = local.clone();
                        upgrade.status = "forgotten".to_string();
                        upgrade.prevent_relearn = true;
                        if upgrade.content_hash.trim().is_empty() {
                            upgrade.content_hash = m.content_hash.clone();
                        }
                        if !upgrade.content_hash.trim().is_empty() {
                            local_tombstone_hashes.insert(upgrade.content_hash.to_lowercase());
                        }
                        memories_to_upsert.push(upgrade);
                    }
                } else {
                    let created_ts = if !m.created_at_utc.trim().is_empty() {
                        m.created_at_utc.trim().to_string()
                    } else {
                        m.updated_at_utc.clone()
                    };
                    let valid_from_ts = if !m.valid_from_utc.trim().is_empty() {
                        m.valid_from_utc.trim().to_string()
                    } else {
                        created_ts.clone()
                    };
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
                        created_at_utc: created_ts,
                        updated_at_utc: m.updated_at_utc.clone(),
                        valid_from_utc: valid_from_ts,
                        valid_until_utc: normalize_opt_ts(m.valid_until_utc),
                        superseded_by_id: String::new(),
                        revision: m.revision.max(1),
                        invalidated_at_utc: normalize_opt_ts(m.invalidated_at_utc)
                            .or(Some(m.updated_at_utc)),
                        ..Default::default()
                    };
                    let mut local_shadow = tomb.clone();
                    if !local_shadow.prevent_relearn {
                        local_shadow.content_hash.clear();
                    }
                    if tomb.prevent_relearn && !tomb.content_hash.trim().is_empty() {
                        local_tombstone_hashes.insert(tomb.content_hash.to_lowercase());
                    }
                    local_by_id.insert(local_shadow.id.clone(), local_shadow);
                    memories_to_upsert.push(tomb);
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

            let existing_local = local_by_id.get(&m.id);
            let created_at_utc = if !m.created_at_utc.trim().is_empty() {
                m.created_at_utc.trim().to_string()
            } else if let Some(local) = existing_local {
                if !local.created_at_utc.trim().is_empty() {
                    local.created_at_utc.clone()
                } else {
                    m.updated_at_utc.clone()
                }
            } else {
                m.updated_at_utc.clone()
            };
            let valid_from_utc = if !m.valid_from_utc.trim().is_empty() {
                m.valid_from_utc.trim().to_string()
            } else if let Some(local) = existing_local {
                if !local.valid_from_utc.trim().is_empty() {
                    local.valid_from_utc.clone()
                } else {
                    created_at_utc.clone()
                }
            } else {
                created_at_utc.clone()
            };

            // P1-04: pass raw incoming revision into `apply_sync_import_atomic`, which enforces
            // tombstone supremacy, LWW freshness, and monotonic revision against LIVE rows inside
            // the `BEGIN IMMEDIATE` transaction (never regressing revision or resurrecting tombstones).
            let incoming_rev = m.revision.max(1);

            let mut scopes = PrivacySensitivityClassifier::parse_scope_tags(&m.scope_tags_json);
            if effective_tier == MemorySensitivityTier::L2SensitivePrivate {
                scopes = aemeath_core::merge_canonical_scopes(&scopes, &classified.scopes);
                if aemeath_core::summary_infers_finance_scope(&m.search_summary) {
                    scopes =
                        aemeath_core::merge_canonical_scopes(&scopes, &["finance".to_string()]);
                }
            }
            let entities = if effective_tier == MemorySensitivityTier::L2SensitivePrivate {
                Vec::new()
            } else {
                crate::manager::extract_entities(&m.content)
            };
            let mut item = CanonicalMemoryItem {
                id: m.id.clone(),
                category: m.category,
                memory_key: m.memory_key,
                content: m.content.clone(),
                confidence: m.confidence,
                provenance: if m.provenance.trim().is_empty() {
                    "cross_device_sync".to_string()
                } else {
                    m.provenance
                },
                revision: incoming_rev,
                status: m.status,
                prevent_relearn: m.prevent_relearn,
                expires_at_utc: normalize_opt_ts(m.expires_at_utc),
                created_at_utc,
                updated_at_utc: m.updated_at_utc,
                valid_from_utc,
                valid_until_utc: normalize_opt_ts(m.valid_until_utc),
                superseded_by_id: m.superseded_by_id,
                memory_type: m.memory_type,
                importance: m.importance,
                access_count: m.access_count.max(0),
                last_accessed_utc: normalize_opt_ts(m.last_accessed_utc),
                entities_json: serde_json::to_string(&entities)?,
                sensitivity_tier: effective_tier.code().to_string(),
                scope_tags: serde_json::to_string(&scopes)?,
                scene_key: m.scene_key,
                search_summary: if m.search_summary.trim().is_empty() {
                    String::new()
                } else {
                    aemeath_core::scrub_search_summary_for_v10_with_scopes(
                        &m.search_summary,
                        &scopes,
                    )
                },
                content_hash: computed_hash,
                ttl_days: m.ttl_days,
                stability_days: m.stability_days.max(1.0),
                cited_used_count: m.cited_used_count.max(0),
                is_pinned: m.is_pinned,
                polarity: if m.polarity == 0 { 1 } else { m.polarity },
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
                let summary = if m.content.trim().is_empty()
                    || m.content.trim() == "[Encrypted Private Memory]"
                {
                    item.search_summary.clone()
                } else {
                    ReversiblePseudonymizer::build_safe_search_summary(&m.content, &scopes)
                };
                item = self
                    .memory
                    .crypto()
                    .prepare_for_encrypted_storage(&item, &summary)?;
            }

            local_by_id.insert(item.id.clone(), item.clone());
            memories_to_upsert.push(item);
        }

        // Reminders LWW merge (parsed UTC timestamp comparison -> idempotent; plain sync admits L0 only!)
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
            if !reminder_allowed_for_sync(&rem_rec.title, &rem_rec.notes, envelope_encrypted) {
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

        // Threads + Messages merge (E2EE ONLY; strictly exclude incognito threads and `is_incognito=1` messages!)
        let mut threads_to_upsert: Vec<ConversationThread> = Vec::new();
        let mut messages_to_upsert: Vec<ConversationMessage> = Vec::new();
        if envelope_encrypted {
            let mut local_threads: HashMap<String, ConversationThread> = db
                .list_threads()?
                .into_iter()
                .map(|t| (t.id.clone(), t))
                .collect();
            let mut incognito_thread_ids: HashSet<String> = local_threads
                .values()
                .filter(|t| t.is_incognito)
                .map(|t| t.id.clone())
                .collect();

            for remote in peer.threads {
                if remote.id.trim().is_empty() {
                    continue;
                }
                if remote.is_incognito {
                    incognito_thread_ids.insert(remote.id);
                    continue;
                }
                if incognito_thread_ids.contains(&remote.id) {
                    continue;
                }
                let local = local_threads.get(&remote.id);
                let should_apply = match local {
                    None => true,
                    Some(existing) => {
                        is_remote_time_newer(&remote.updated_at_utc, &existing.updated_at_utc)
                    }
                };
                if should_apply {
                    let created_at_utc = if !remote.created_at_utc.trim().is_empty() {
                        remote.created_at_utc.trim().to_string()
                    } else if let Some(existing) = local {
                        existing.created_at_utc.clone()
                    } else {
                        remote.updated_at_utc.clone()
                    };
                    let thread = ConversationThread {
                        id: remote.id.clone(),
                        title: if remote.title.trim().is_empty() {
                            "Conversation".to_string()
                        } else {
                            remote.title
                        },
                        is_pinned: remote.is_pinned,
                        is_incognito: false,
                        created_at_utc,
                        updated_at_utc: remote.updated_at_utc,
                    };
                    local_threads.insert(thread.id.clone(), thread.clone());
                    threads_to_upsert.push(thread);
                    report.imported_threads += 1;
                }
            }

            for remote_msg in peer.messages {
                if remote_msg.id.trim().is_empty() || remote_msg.thread_id.trim().is_empty() {
                    continue;
                }
                if remote_msg.is_incognito || incognito_thread_ids.contains(&remote_msg.thread_id) {
                    continue;
                }
                let now_fb = Utc::now().to_rfc3339();
                messages_to_upsert.push(ConversationMessage {
                    id: remote_msg.id,
                    thread_id: remote_msg.thread_id,
                    role: if remote_msg.role.trim().is_empty() {
                        "assistant".to_string()
                    } else {
                        remote_msg.role
                    },
                    content: remote_msg.content,
                    llm_safe_content: remote_msg.llm_safe_content,
                    is_incognito: false,
                    // V9 Fail-Closed: ALL Wire v2 imported peer messages receive NULL (unknown trust)
                    evidence_tainted: None,
                    provider_label: if remote_msg.provider_label.trim().is_empty() {
                        "Local".to_string()
                    } else {
                        remote_msg.provider_label
                    },
                    latency_ms: remote_msg.latency_ms,
                    citations_json: if remote_msg.citations_json.trim().is_empty() {
                        "[]".to_string()
                    } else {
                        remote_msg.citations_json
                    },
                    created_at_utc: ensure_rfc3339(&remote_msg.created_at_utc, &now_fb),
                });
            }
        }

        // Commit ALL peer updates + sync_peer_cursors atomically in ONE SQLite transaction!
        let commit = db.apply_sync_import_atomic(
            peer_device_id,
            peer_seq,
            envelope_encrypted,
            &memories_to_upsert,
            &forget_ids,
            &reminders_to_upsert,
            &threads_to_upsert,
            &messages_to_upsert,
        )?;
        report.imported_memories += commit.applied_memories.len();
        report.imported_tombstones += commit.applied_tombstones;
        report.imported_messages += commit.inserted_messages;

        for item in &commit.applied_memories {
            if item.status.eq_ignore_ascii_case("active") {
                let _ = self.memory.vectors().index_memory_sync(item);
            }
        }

        Ok(())
    }
}

fn reminder_allowed_for_sync(title: &str, notes: &str, encrypt_e2ee: bool) -> bool {
    let combined = format!("{title} {notes}");
    let tier = PrivacySensitivityClassifier::classify(&combined, "schedule").tier;
    if tier == MemorySensitivityTier::L3VaultSecret {
        return false;
    }
    if !encrypt_e2ee {
        return tier == MemorySensitivityTier::L0General;
    }
    true
}

fn decrypt_envelope_payload(env: &SyncEnvelope, passphrase: &str) -> Result<Vec<u8>> {
    // P0-07 First-Packet Defense-in-Depth: NEVER decrypt an E2EE envelope with empty deviceId,
    // unauthenticated AAD, or seq < 1!
    if env.device_id.trim().is_empty() {
        bail!("Rejected E2EE envelope with empty deviceId");
    }
    if env.envelope_aad_version < ENVELOPE_AAD_VERSION_V1 {
        bail!(
            "Rejected E2EE envelope with unauthenticated envelopeAadVersion={}",
            env.envelope_aad_version
        );
    }
    if env.seq < 1 {
        bail!("Rejected E2EE envelope with invalid seq={}", env.seq);
    }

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

    let aad = build_envelope_aad(&env.device_id, env.schema_version, env.seq, env.encrypted);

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
