use crate::models::*;
use crate::paths::compute_normalized_content_hash;
use anyhow::Result;
use chrono::{DateTime, Duration, Utc};
use rusqlite::{params, Connection, OpenFlags, OptionalExtension, TransactionBehavior};
use std::collections::HashSet;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicI64, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};

const READ_POOL_SIZE: usize = 4;

/// Canonical host-authoritative SQLite store (`assistant.db`) in WAL mode (Schema v11).
/// Uses a serialized Writer connection + 4-connection WAL ReadPool (on disk) with `PRAGMA mmap_size=0`,
/// `PRAGMA secure_delete=ON` on every connection, and `PRAGMA data_version` cache freshness.
/// Byte-for-byte schema-compatible with C# `AssistantDatabase.cs` and Python `aemeath_agent`.
pub struct AssistantDatabase {
    db_path: PathBuf,
    write_conn: Arc<Mutex<Connection>>,
    read_pool: Vec<Arc<Mutex<Connection>>>,
    next_reader: AtomicUsize,
    is_memory: bool,
    memory_write_epoch: AtomicI64,
}

impl AssistantDatabase {
    pub fn open(data_dir: &Path) -> Result<Self> {
        std::fs::create_dir_all(data_dir)?;
        let db_path = data_dir.join("assistant.db");

        // Writer-first WAL initialization before opening read pool connections
        let mut writer = Self::open_write_connection(&db_path)?;
        Self::initialize_schema_on_conn(&mut writer)?;
        let write_conn = Arc::new(Mutex::new(writer));

        let mut read_pool = Vec::with_capacity(READ_POOL_SIZE);
        for _ in 0..READ_POOL_SIZE {
            let reader = Self::open_read_connection(&db_path)?;
            read_pool.push(Arc::new(Mutex::new(reader)));
        }

        Ok(Self {
            db_path,
            write_conn,
            read_pool,
            next_reader: AtomicUsize::new(0),
            is_memory: false,
            memory_write_epoch: AtomicI64::new(0),
        })
    }

    pub fn open_in_memory() -> Result<Self> {
        let mut conn = Connection::open_in_memory()?;
        conn.execute_batch(
            "PRAGMA secure_delete=ON;
             PRAGMA synchronous=NORMAL;
             PRAGMA foreign_keys=ON;
             PRAGMA busy_timeout=5000;
             PRAGMA mmap_size=0;",
        )?;
        Self::initialize_schema_on_conn(&mut conn)?;
        let shared = Arc::new(Mutex::new(conn));
        Ok(Self {
            db_path: PathBuf::from(":memory:"),
            write_conn: Arc::clone(&shared),
            read_pool: vec![shared],
            next_reader: AtomicUsize::new(0),
            is_memory: true,
            memory_write_epoch: AtomicI64::new(0),
        })
    }

    pub fn db_path(&self) -> &Path {
        &self.db_path
    }

    pub fn read_pool_size(&self) -> usize {
        self.read_pool.len()
    }

    fn open_write_connection(path: &Path) -> Result<Connection> {
        let conn = Connection::open(path)?;
        conn.execute_batch(
            "PRAGMA secure_delete=ON;
             PRAGMA journal_mode=WAL;
             PRAGMA synchronous=NORMAL;
             PRAGMA foreign_keys=ON;
             PRAGMA busy_timeout=5000;
             PRAGMA mmap_size=0;",
        )?;
        Ok(conn)
    }

    fn open_read_connection(path: &Path) -> Result<Connection> {
        let flags = OpenFlags::SQLITE_OPEN_READ_WRITE
            | OpenFlags::SQLITE_OPEN_CREATE
            | OpenFlags::SQLITE_OPEN_NO_MUTEX;
        let conn = Connection::open_with_flags(path, flags)?;
        conn.execute_batch(
            "PRAGMA secure_delete=ON;
             PRAGMA query_only=ON;
             PRAGMA foreign_keys=ON;
             PRAGMA busy_timeout=5000;
             PRAGMA mmap_size=0;",
        )?;
        Ok(conn)
    }

    /// Executes `PRAGMA wal_checkpoint(TRUNCATE)` on disk-backed WAL databases to shrink and purge
    /// stale WAL frames immediately after sensitive erasures (A3 online erasure contract).
    pub fn wal_checkpoint_truncate(&self) -> Result<()> {
        if self.is_memory {
            return Ok(());
        }
        self.with_write_conn(|guard| {
            guard.execute_batch("PRAGMA wal_checkpoint(TRUNCATE);")?;
            Ok(())
        })
    }

    /// Executes a read-only closure on one of the WAL read-pool connections (or shared `:memory:` connection).
    pub fn with_read_conn<T>(&self, f: impl FnOnce(&Connection) -> Result<T>) -> Result<T> {
        let len = self.read_pool.len();
        let start = self.next_reader.fetch_add(1, Ordering::Relaxed) % len;
        for offset in 0..len {
            let slot = &self.read_pool[(start + offset) % len];
            if let Ok(guard) = slot.try_lock() {
                return f(&guard);
            }
        }
        let guard = self.read_pool[start].lock().unwrap();
        f(&guard)
    }

    /// Executes a write closure on the serialized WAL writer connection.
    pub fn with_write_conn<T>(&self, f: impl FnOnce(&mut Connection) -> Result<T>) -> Result<T> {
        let mut guard = self.write_conn.lock().unwrap();
        let res = f(&mut guard);
        if self.is_memory && res.is_ok() {
            self.memory_write_epoch.fetch_add(1, Ordering::Release);
        }
        res
    }

    /// Executes a closure against the serialized writer connection (compatible with both reads and writes).
    pub fn with_conn<T>(&self, f: impl FnOnce(&Connection) -> Result<T>) -> Result<T> {
        let guard = self.write_conn.lock().unwrap();
        let res = f(&guard);
        if self.is_memory && res.is_ok() {
            self.memory_write_epoch.fetch_add(1, Ordering::Release);
        }
        res
    }

    /// Returns SQLite `PRAGMA data_version` from a consistent WAL reader connection for cache invalidation.
    /// Monotonically advances whenever the writer connection or any external process commits a change.
    pub fn data_version(&self) -> Result<i64> {
        let guard = self.read_pool[0].lock().unwrap();
        let dv: i64 = guard.query_row("PRAGMA data_version", [], |r| r.get(0))?;
        if self.is_memory {
            Ok(dv + self.memory_write_epoch.load(Ordering::Acquire))
        } else {
            Ok(dv)
        }
    }

    /// Hot-copies the live WAL database to `dest_path` using SQLite's online backup API.
    pub fn hot_backup_to(&self, dest_path: &Path) -> Result<()> {
        if let Some(parent) = dest_path.parent() {
            std::fs::create_dir_all(parent)?;
        }
        let guard = self.write_conn.lock().unwrap();
        let mut dest = Connection::open(dest_path)?;
        let backup = rusqlite::backup::Backup::new(&guard, &mut dest)?;
        backup.run_to_completion(128, std::time::Duration::from_millis(5), None)?;
        Ok(())
    }

    fn initialize_schema_on_conn(conn: &mut Connection) -> Result<()> {
        let now = Utc::now().to_rfc3339();
        let tx = conn.transaction()?;

        tx.execute_batch(
            r#"
            CREATE TABLE IF NOT EXISTS schema_migrations (
                version INTEGER PRIMARY KEY,
                applied_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS reminders (
                id TEXT PRIMARY KEY,
                title TEXT NOT NULL,
                notes TEXT NOT NULL DEFAULT '',
                due_at_utc TEXT NOT NULL,
                recurrence TEXT NOT NULL DEFAULT '',
                status TEXT NOT NULL DEFAULT 'pending',
                snoozed_until_utc TEXT NULL,
                source TEXT NOT NULL DEFAULT 'manual',
                created_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_reminders_due ON reminders(status, due_at_utc);

            CREATE TABLE IF NOT EXISTS memory_items (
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
            CREATE INDEX IF NOT EXISTS idx_memory_status ON memory_items(status, category);

            CREATE TABLE IF NOT EXISTS assistant_tasks (
                id TEXT PRIMARY KEY,
                title TEXT NOT NULL,
                capability_id TEXT NOT NULL,
                risk_class TEXT NOT NULL,
                state TEXT NOT NULL,
                idempotency_key TEXT NOT NULL UNIQUE,
                preview_text TEXT NOT NULL DEFAULT '',
                payload_json TEXT NOT NULL DEFAULT '{}',
                result_summary TEXT NOT NULL DEFAULT '',
                error_message TEXT NOT NULL DEFAULT '',
                created_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_tasks_state ON assistant_tasks(state, updated_at_utc);

            CREATE TABLE IF NOT EXISTS approval_decisions (
                id TEXT PRIMARY KEY,
                task_id TEXT NOT NULL,
                decision TEXT NOT NULL,
                edited_payload_json TEXT NULL,
                decided_at_utc TEXT NOT NULL,
                FOREIGN KEY(task_id) REFERENCES assistant_tasks(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS execution_receipts (
                id TEXT PRIMARY KEY,
                task_id TEXT NOT NULL,
                capability_id TEXT NOT NULL,
                summary TEXT NOT NULL,
                affected_resource TEXT NOT NULL DEFAULT '',
                undo_payload_json TEXT NOT NULL DEFAULT '',
                can_undo INTEGER NOT NULL DEFAULT 0,
                undone_at_utc TEXT NULL,
                executed_at_utc TEXT NOT NULL,
                FOREIGN KEY(task_id) REFERENCES assistant_tasks(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS scratch_notes (
                note_id TEXT PRIMARY KEY,
                slug TEXT NOT NULL UNIQUE,
                title TEXT NOT NULL,
                relative_path TEXT NOT NULL,
                current_version INTEGER NOT NULL DEFAULT 0,
                updated_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS scratch_note_versions (
                id TEXT PRIMARY KEY,
                note_id TEXT NOT NULL,
                version INTEGER NOT NULL,
                content TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                FOREIGN KEY(note_id) REFERENCES scratch_notes(note_id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS audit_log (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                timestamp_utc TEXT NOT NULL,
                category TEXT NOT NULL,
                action TEXT NOT NULL,
                outcome TEXT NOT NULL,
                details TEXT NOT NULL DEFAULT ''
            );

            CREATE TABLE IF NOT EXISTS knowledge_roots (
                id TEXT PRIMARY KEY,
                folder_path TEXT NOT NULL UNIQUE,
                display_name TEXT NOT NULL,
                added_at_utc TEXT NOT NULL,
                last_indexed_utc TEXT NOT NULL,
                doc_count INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS knowledge_documents (
                id TEXT PRIMARY KEY,
                root_id TEXT NOT NULL,
                relative_path TEXT NOT NULL,
                full_path TEXT NOT NULL UNIQUE,
                content_hash TEXT NOT NULL,
                line_count INTEGER NOT NULL DEFAULT 0,
                indexed_at_utc TEXT NOT NULL,
                FOREIGN KEY(root_id) REFERENCES knowledge_roots(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_kb_docs_root ON knowledge_documents(root_id);

            CREATE TABLE IF NOT EXISTS knowledge_chunks (
                id TEXT PRIMARY KEY,
                doc_id TEXT NOT NULL,
                start_line INTEGER NOT NULL,
                end_line INTEGER NOT NULL,
                content TEXT NOT NULL,
                redacted_count INTEGER NOT NULL DEFAULT 0,
                section_breadcrumb TEXT NOT NULL DEFAULT '',
                FOREIGN KEY(doc_id) REFERENCES knowledge_documents(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_kb_chunks_doc ON knowledge_chunks(doc_id);

            CREATE VIRTUAL TABLE IF NOT EXISTS knowledge_chunks_fts USING fts5(
                chunk_id UNINDEXED,
                content
            );

            CREATE TABLE IF NOT EXISTS connector_sources (
                id TEXT PRIMARY KEY,
                kind TEXT NOT NULL,
                source_path TEXT NOT NULL UNIQUE,
                display_name TEXT NOT NULL,
                enabled INTEGER NOT NULL DEFAULT 1,
                last_synced_utc TEXT NOT NULL,
                item_count INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS connector_items (
                id TEXT PRIMARY KEY,
                source_id TEXT NOT NULL,
                external_uid TEXT NOT NULL,
                kind TEXT NOT NULL,
                title TEXT NOT NULL,
                sender TEXT NOT NULL DEFAULT '',
                location TEXT NOT NULL DEFAULT '',
                timestamp_utc TEXT NOT NULL,
                preview_text TEXT NOT NULL DEFAULT '',
                redacted_count INTEGER NOT NULL DEFAULT 0,
                updated_at_utc TEXT NOT NULL,
                UNIQUE(source_id, external_uid),
                FOREIGN KEY(source_id) REFERENCES connector_sources(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_connector_items_kind_time ON connector_items(kind, timestamp_utc);

            CREATE TABLE IF NOT EXISTS conversation_threads (
                id TEXT PRIMARY KEY,
                title TEXT NOT NULL,
                is_pinned INTEGER NOT NULL DEFAULT 0,
                is_incognito INTEGER NOT NULL DEFAULT 0,
                created_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_conv_threads_updated ON conversation_threads(is_pinned DESC, updated_at_utc DESC);

            CREATE TABLE IF NOT EXISTS conversation_messages (
                id TEXT PRIMARY KEY,
                thread_id TEXT NOT NULL,
                role TEXT NOT NULL,
                content TEXT NOT NULL,
                llm_safe_content TEXT NOT NULL DEFAULT '',
                is_incognito INTEGER NOT NULL DEFAULT 0,
                evidence_tainted INTEGER NULL CHECK (evidence_tainted IS NULL OR evidence_tainted IN (0, 1)),
                provider_label TEXT NOT NULL DEFAULT 'Local',
                latency_ms INTEGER NOT NULL DEFAULT 0,
                citations_json TEXT NOT NULL DEFAULT '[]',
                created_at_utc TEXT NOT NULL,
                FOREIGN KEY(thread_id) REFERENCES conversation_threads(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_conv_msgs_thread ON conversation_messages(thread_id, created_at_utc ASC);

            CREATE TABLE IF NOT EXISTS mcp_tool_pins (
                server_id TEXT NOT NULL,
                tool_name TEXT NOT NULL,
                schema_sha256 TEXT NOT NULL,
                policy_mode TEXT NOT NULL DEFAULT 'ask',
                pinned_at_utc TEXT NOT NULL,
                PRIMARY KEY(server_id, tool_name)
            );

            CREATE TABLE IF NOT EXISTS automation_rules (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                trigger_kind TEXT NOT NULL,
                schedule_expr TEXT NOT NULL,
                target_path TEXT NOT NULL DEFAULT '',
                action_kind TEXT NOT NULL,
                action_payload TEXT NOT NULL DEFAULT '',
                enabled INTEGER NOT NULL DEFAULT 1,
                last_run_utc TEXT NULL,
                created_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS knowledge_chunk_vectors (
                chunk_id TEXT NOT NULL,
                model TEXT NOT NULL,
                dimensions INTEGER NOT NULL,
                vector_blob BLOB NOT NULL,
                quantization TEXT NOT NULL DEFAULT 'f32',
                scale REAL NOT NULL DEFAULT 1.0,
                PRIMARY KEY(chunk_id, model),
                FOREIGN KEY(chunk_id) REFERENCES knowledge_chunks(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS memory_links (
                id TEXT PRIMARY KEY,
                source_memory_id TEXT NOT NULL,
                target_memory_id TEXT NOT NULL,
                relation_type TEXT NOT NULL DEFAULT 'related_entity',
                weight REAL NOT NULL DEFAULT 0.5,
                created_at_utc TEXT NOT NULL,
                UNIQUE(source_memory_id, target_memory_id, relation_type),
                FOREIGN KEY(source_memory_id) REFERENCES memory_items(id) ON DELETE CASCADE,
                FOREIGN KEY(target_memory_id) REFERENCES memory_items(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_memory_links_src ON memory_links(source_memory_id);
            CREATE INDEX IF NOT EXISTS idx_memory_links_dst ON memory_links(target_memory_id);

            CREATE TABLE IF NOT EXISTS thread_compactions (
                thread_id TEXT PRIMARY KEY,
                compacted_up_to_message_id TEXT NOT NULL DEFAULT '',
                summary_json TEXT NOT NULL DEFAULT '{}',
                summary_markdown TEXT NOT NULL DEFAULT '',
                original_token_estimate INTEGER NOT NULL DEFAULT 0,
                compacted_token_estimate INTEGER NOT NULL DEFAULT 0,
                compaction_count INTEGER NOT NULL DEFAULT 0,
                updated_at_utc TEXT NOT NULL,
                FOREIGN KEY(thread_id) REFERENCES conversation_threads(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS llm_usage_ledger (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                created_at_utc TEXT NOT NULL,
                provider TEXT NOT NULL,
                model TEXT NOT NULL,
                operation TEXT NOT NULL DEFAULT 'chat',
                prompt_tokens INTEGER NOT NULL DEFAULT 0,
                completion_tokens INTEGER NOT NULL DEFAULT 0,
                cached_tokens INTEGER NOT NULL DEFAULT 0,
                latency_ms INTEGER NOT NULL DEFAULT 0,
                estimated_cost_usd REAL NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_llm_usage_created ON llm_usage_ledger(created_at_utc DESC);

            CREATE TABLE IF NOT EXISTS activity_sessions (
                id TEXT PRIMARY KEY,
                started_at_utc TEXT NOT NULL,
                ended_at_utc TEXT NOT NULL,
                process_name TEXT NOT NULL,
                window_title TEXT NOT NULL DEFAULT '',
                category TEXT NOT NULL DEFAULT 'other',
                duration_seconds REAL NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_activity_sessions_time ON activity_sessions(ended_at_utc DESC);
            "#,
        )?;

        // Ensure v7 & v8 tables exist before running additive PRAGMA table_info column checks
        tx.execute_batch(
            r#"
            CREATE VIRTUAL TABLE IF NOT EXISTS memory_fts
            USING fts5(memory_id UNINDEXED, content_text);

            CREATE TABLE IF NOT EXISTS memory_vectors (
                memory_id TEXT NOT NULL,
                model TEXT NOT NULL,
                dimensions INTEGER NOT NULL,
                vector_blob BLOB NOT NULL,
                quantization TEXT NOT NULL DEFAULT 'sq8',
                scale REAL NOT NULL DEFAULT 1.0,
                PRIMARY KEY(memory_id, model),
                FOREIGN KEY(memory_id) REFERENCES memory_items(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS pending_memory_proposals (
                id TEXT PRIMARY KEY,
                proposed_content TEXT NOT NULL,
                category TEXT NOT NULL DEFAULT 'preference',
                memory_type TEXT NOT NULL DEFAULT 'belief',
                memory_key TEXT NOT NULL DEFAULT '',
                sensitivity_tier TEXT NOT NULL DEFAULT 'L2',
                scope_tags TEXT NOT NULL DEFAULT '["general"]',
                scene_key TEXT NOT NULL DEFAULT 'personal_private',
                confidence REAL NOT NULL DEFAULT 0.72,
                evidence_quote TEXT NOT NULL DEFAULT '',
                is_encrypted INTEGER NOT NULL DEFAULT 0,
                ciphertext_blob BLOB NULL,
                nonce_b64 TEXT NOT NULL DEFAULT '',
                tag_b64 TEXT NOT NULL DEFAULT '',
                status TEXT NOT NULL DEFAULT 'pending',
                created_at_utc TEXT NOT NULL,
                resolved_at_utc TEXT NULL,
                proposal_kind TEXT NOT NULL DEFAULT 'sensitive_l2',
                conflicting_memory_id TEXT NOT NULL DEFAULT '',
                aad_version INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS knowledge_vault (
                id TEXT PRIMARY KEY,
                title TEXT NOT NULL,
                category TEXT NOT NULL DEFAULT 'private_note',
                ciphertext_blob BLOB NOT NULL,
                nonce_b64 TEXT NOT NULL,
                tag_b64 TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL,
                aad_version INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS memory_scenes (
                scene_key TEXT PRIMARY KEY,
                title TEXT NOT NULL,
                scope_tag TEXT NOT NULL DEFAULT 'general',
                max_sensitivity_tier TEXT NOT NULL DEFAULT 'L0',
                summary_markdown TEXT NOT NULL DEFAULT '',
                source_memory_ids_json TEXT NOT NULL DEFAULT '[]',
                updated_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS migration_markers (
                key TEXT PRIMARY KEY,
                completed_at_utc TEXT NOT NULL,
                details TEXT NOT NULL DEFAULT ''
            );

            CREATE TABLE IF NOT EXISTS vector_index_queue (
                id TEXT PRIMARY KEY,
                target_kind TEXT NOT NULL,
                target_id TEXT NOT NULL,
                attempts INTEGER NOT NULL DEFAULT 0,
                next_retry_utc TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                target_revision INTEGER NOT NULL DEFAULT 0,
                UNIQUE(target_kind, target_id)
            );

            CREATE TABLE IF NOT EXISTS memory_foresights (
                id TEXT PRIMARY KEY,
                memory_id TEXT NULL,
                trigger_cue TEXT NOT NULL DEFAULT '',
                expires_at_utc TEXT NULL,
                status TEXT NOT NULL DEFAULT 'active',
                created_at_utc TEXT NOT NULL,
                FOREIGN KEY(memory_id) REFERENCES memory_items(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS sync_peer_cursors (
                device_id TEXT PRIMARY KEY,
                last_seq INTEGER NOT NULL DEFAULT 0,
                updated_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS pending_sidecar_deletes (
                memory_id TEXT PRIMARY KEY,
                content_hash TEXT NOT NULL DEFAULT '',
                queued_at_utc TEXT NOT NULL,
                attempts INTEGER NOT NULL DEFAULT 0,
                last_error TEXT NOT NULL DEFAULT ''
            );
            "#,
        )?;

        // Run additive column migrations batched per-table (upgrades pre-v9 V7/V8 DBs seamlessly)
        let current_ver: i32 = tx
            .query_row(
                "SELECT COALESCE(MAX(version), 0) FROM schema_migrations",
                [],
                |r| r.get(0),
            )
            .unwrap_or(0);
        if current_ver < 9 {
            let table_migrations: &[(&str, &[(&str, &str)])] = &[
                (
                    "memory_items",
                    &[
                        ("valid_from_utc", "TEXT NOT NULL DEFAULT ''"),
                        ("valid_until_utc", "TEXT NULL"),
                        ("superseded_by_id", "TEXT NOT NULL DEFAULT ''"),
                        ("memory_type", "TEXT NOT NULL DEFAULT 'semantic'"),
                        ("importance", "REAL NOT NULL DEFAULT 0.65"),
                        ("access_count", "INTEGER NOT NULL DEFAULT 0"),
                        ("last_accessed_utc", "TEXT NULL"),
                        ("entities_json", "TEXT NOT NULL DEFAULT '[]'"),
                        ("sensitivity_tier", "TEXT NOT NULL DEFAULT 'L0'"),
                        ("scope_tags", "TEXT NOT NULL DEFAULT '[\"general\"]'"),
                        ("scene_key", "TEXT NOT NULL DEFAULT ''"),
                        ("is_encrypted", "INTEGER NOT NULL DEFAULT 0"),
                        ("ciphertext_blob", "BLOB NULL"),
                        ("nonce_b64", "TEXT NOT NULL DEFAULT ''"),
                        ("tag_b64", "TEXT NOT NULL DEFAULT ''"),
                        ("search_summary", "TEXT NOT NULL DEFAULT ''"),
                        ("evidence_quote", "TEXT NOT NULL DEFAULT ''"),
                        ("content_hash", "TEXT NOT NULL DEFAULT ''"),
                        ("ttl_days", "INTEGER NULL"),
                        ("aad_version", "INTEGER NOT NULL DEFAULT 0"),
                        ("stability_days", "REAL NOT NULL DEFAULT 14.0"),
                        ("cited_used_count", "INTEGER NOT NULL DEFAULT 0"),
                        ("is_pinned", "INTEGER NOT NULL DEFAULT 0"),
                        ("polarity", "INTEGER NOT NULL DEFAULT 1"),
                        ("speaker_source", "TEXT NOT NULL DEFAULT 'user'"),
                        ("invalidated_at_utc", "TEXT NULL"),
                        ("last_cited_utc", "TEXT NOT NULL DEFAULT ''"),
                    ],
                ),
                (
                    "pending_memory_proposals",
                    &[
                        ("proposal_kind", "TEXT NOT NULL DEFAULT 'sensitive_l2'"),
                        ("conflicting_memory_id", "TEXT NOT NULL DEFAULT ''"),
                        ("aad_version", "INTEGER NOT NULL DEFAULT 0"),
                    ],
                ),
                (
                    "knowledge_vault",
                    &[("aad_version", "INTEGER NOT NULL DEFAULT 0")],
                ),
                (
                    "conversation_threads",
                    &[("is_incognito", "INTEGER NOT NULL DEFAULT 0")],
                ),
                (
                    "conversation_messages",
                    &[("llm_safe_content", "TEXT NOT NULL DEFAULT ''")],
                ),
                (
                    "knowledge_chunks",
                    &[("section_breadcrumb", "TEXT NOT NULL DEFAULT ''")],
                ),
                (
                    "knowledge_chunk_vectors",
                    &[
                        ("quantization", "TEXT NOT NULL DEFAULT 'f32'"),
                        ("scale", "REAL NOT NULL DEFAULT 1.0"),
                    ],
                ),
                (
                    "vector_index_queue",
                    &[("target_revision", "INTEGER NOT NULL DEFAULT 0")],
                ),
            ];
            for &(table, cols) in table_migrations {
                ensure_table_columns_exist(&tx, table, cols)?;
            }
        }

        // Additive Schema v10 migration (v9 -> v10):
        // - conversation_messages.is_incognito stamped permanently at write time + backfill from incognito threads
        // - (a) recompute entities_json for every is_encrypted=1 row strictly from search_summary
        // - (b) scrub legacy plaintext audit_log.details for memory actions to memory_id/tier-only text
        // - clean/stamp legacy vector_index_queue rows with target_revision <= 0
        if current_ver < 10 {
            ensure_table_columns_exist(
                &tx,
                "conversation_messages",
                &[("is_incognito", "INTEGER NOT NULL DEFAULT 0")],
            )?;

            tx.execute(
                "UPDATE conversation_messages
                 SET is_incognito = 1
                 WHERE is_incognito = 0
                   AND thread_id IN (SELECT id FROM conversation_threads WHERE is_incognito != 0)",
                [],
            )?;

            // (a) Re-scrub search_summary (including legacy free-text bracketed scope prefixes),
            // canonical-filter scope_tags, recompute entities_json strictly from the scrubbed
            // search_summary, and refresh memory_fts for every encrypted row!
            {
                let mut enc_stmt = tx.prepare(
                    "SELECT id, COALESCE(memory_key, ''), COALESCE(category, ''), COALESCE(search_summary, ''), COALESCE(status, ''), COALESCE(sensitivity_tier, 'L0'), COALESCE(scope_tags, '[\"general\"]')
                     FROM memory_items
                     WHERE is_encrypted != 0",
                )?;
                let enc_rows = enc_stmt
                    .query_map([], |r| {
                        Ok((
                            r.get::<_, String>(0)?,
                            r.get::<_, String>(1)?,
                            r.get::<_, String>(2)?,
                            r.get::<_, String>(3)?,
                            r.get::<_, String>(4)?,
                            r.get::<_, String>(5)?,
                            r.get::<_, String>(6)?,
                        ))
                    })?
                    .collect::<std::result::Result<Vec<_>, _>>()?;
                drop(enc_stmt);

                let mut upd_ent = tx.prepare(
                    "UPDATE memory_items SET search_summary = ?1, entities_json = ?2, scope_tags = ?3 WHERE id = ?4",
                )?;
                let mut del_fts = tx.prepare("DELETE FROM memory_fts WHERE memory_id = ?1")?;
                let mut ins_fts =
                    tx.prepare("INSERT INTO memory_fts(memory_id, content_text) VALUES (?1, ?2)")?;
                for (id, memory_key, category, raw_summary, status, tier, raw_scopes) in enc_rows {
                    let mut canonical_scopes = crate::text::parse_canonical_scope_tags(&raw_scopes);
                    if category.trim().eq_ignore_ascii_case("finance")
                        || crate::text::summary_infers_finance_scope(&raw_summary)
                    {
                        canonical_scopes = crate::text::merge_canonical_scopes(
                            &canonical_scopes,
                            &["finance".to_string()],
                        );
                    }
                    let canonical_scopes_json = serde_json::to_string(&canonical_scopes)?;
                    let scrubbed_summary = crate::text::scrub_search_summary_for_v10_with_scopes(
                        &raw_summary,
                        &canonical_scopes,
                    );
                    let entities = if scrubbed_summary.trim().is_empty() {
                        Vec::new()
                    } else {
                        crate::text::extract_entities(&scrubbed_summary)
                    };
                    let json = serde_json::to_string(&entities)?;
                    upd_ent.execute(params![scrubbed_summary, json, canonical_scopes_json, id])?;
                    del_fts.execute(params![id])?;
                    if status == "active"
                        && MemorySensitivityTier::parse(&tier)
                            != MemorySensitivityTier::L3VaultSecret
                    {
                        let fts_source = format!("{memory_key} {category} {scrubbed_summary}");
                        let expanded = expand_cjk_for_fts(&fts_source);
                        if !expanded.trim().is_empty() {
                            ins_fts.execute(params![id, expanded])?;
                        }
                    }
                }
            }

            // (b) Scrub legacy plaintext audit_log.details for memory actions
            {
                let mut audit_stmt = tx.prepare(
                    "SELECT id, COALESCE(details, '') FROM audit_log WHERE LOWER(category) LIKE 'memory%'",
                )?;
                let audit_rows = audit_stmt
                    .query_map([], |r| Ok((r.get::<_, i64>(0)?, r.get::<_, String>(1)?)))?
                    .collect::<std::result::Result<Vec<_>, _>>()?;
                drop(audit_stmt);

                let mut upd_audit =
                    tx.prepare("UPDATE audit_log SET details = ?1 WHERE id = ?2")?;
                for (id, details) in audit_rows {
                    let scrubbed = crate::text::scrub_memory_audit_details(&details);
                    if scrubbed != details {
                        upd_audit.execute(params![scrubbed, id])?;
                    }
                }
            }

            // Stamp or prune any legacy target_revision <= 0 memory queue jobs (excluding inactive & L3!)
            tx.execute(
                "DELETE FROM vector_index_queue
                 WHERE target_kind = 'memory'
                   AND target_revision <= 0
                   AND target_id NOT IN (
                       SELECT id FROM memory_items
                       WHERE status = 'active' AND sensitivity_tier != 'L3'
                   )",
                [],
            )?;
            tx.execute(
                "UPDATE vector_index_queue
                 SET target_revision = COALESCE(
                     (SELECT MAX(revision, 1) FROM memory_items
                      WHERE id = vector_index_queue.target_id
                        AND status = 'active'
                        AND sensitivity_tier != 'L3'),
                     1
                 )
                 WHERE target_kind = 'memory' AND target_revision <= 0",
                [],
            )?;
        }

        // Additive Schema v11 migration (v10 -> v11):
        // - Host-local tri-state `conversation_messages.evidence_tainted` (NULL=unknown/legacy/synced,
        //   0=locally attested clean, 1=tainted by untrusted evidence). Zero new tables, zero Wire v2 changes.
        if current_ver < 11 {
            ensure_table_columns_exist(
                &tx,
                "conversation_messages",
                &[(
                    "evidence_tainted",
                    "INTEGER NULL CHECK (evidence_tainted IS NULL OR evidence_tainted IN (0, 1))",
                )],
            )?;
        }

        tx.execute_batch(
            r#"
            CREATE INDEX IF NOT EXISTS idx_kb_vec_model ON knowledge_chunk_vectors(model);
            CREATE INDEX IF NOT EXISTS idx_memory_status_updated ON memory_items(status, updated_at_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_receipts_task ON execution_receipts(task_id, executed_at_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_approvals_task ON approval_decisions(task_id);
            CREATE INDEX IF NOT EXISTS idx_note_vers ON scratch_note_versions(note_id, version DESC);
            CREATE INDEX IF NOT EXISTS idx_mem_vec_model ON memory_vectors(model);
            CREATE INDEX IF NOT EXISTS idx_memory_items_tier ON memory_items(sensitivity_tier, status);
            CREATE INDEX IF NOT EXISTS idx_memory_items_hash ON memory_items(content_hash);
            CREATE INDEX IF NOT EXISTS idx_pending_proposals_status ON pending_memory_proposals(status, created_at_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_vec_queue_retry ON vector_index_queue(next_retry_utc ASC);
            CREATE INDEX IF NOT EXISTS idx_foresights_status ON memory_foresights(status, expires_at_utc);
            "#,
        )?;

        for v in 1..=11 {
            tx.execute(
                "INSERT OR IGNORE INTO schema_migrations(version, applied_at_utc) VALUES (?1, ?2)",
                params![v, now],
            )?;
        }

        tx.commit()?;
        Ok(())
    }

    pub fn schema_version(&self) -> Result<i32> {
        self.with_read_conn(|guard| {
            let v: i32 = guard.query_row(
                "SELECT COALESCE(MAX(version), 0) FROM schema_migrations",
                [],
                |r| r.get(0),
            )?;
            Ok(v)
        })
    }

    // =========================================================================
    // Reminders
    // =========================================================================

    pub fn upsert_reminder(&self, r: &Reminder) -> Result<()> {
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO reminders (id, title, notes, due_at_utc, recurrence, status, snoozed_until_utc, source, created_at_utc, updated_at_utc)
                 VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)
                 ON CONFLICT(id) DO UPDATE SET
                   title=excluded.title, notes=excluded.notes, due_at_utc=excluded.due_at_utc,
                   recurrence=excluded.recurrence, status=excluded.status,
                   snoozed_until_utc=excluded.snoozed_until_utc, source=excluded.source,
                   updated_at_utc=excluded.updated_at_utc",
                params![
                    r.id, r.title, r.notes, r.due_at_utc, r.recurrence, r.status,
                    r.snoozed_until_utc, r.source, r.created_at_utc, r.updated_at_utc
                ],
            )?;
            Ok(())
        })
    }

    pub fn list_reminders(&self, include_completed: bool) -> Result<Vec<Reminder>> {
        self.with_read_conn(|guard| {
            let sql = if include_completed {
                "SELECT id, title, notes, due_at_utc, recurrence, status, snoozed_until_utc, source, created_at_utc, updated_at_utc
                 FROM reminders ORDER BY due_at_utc ASC"
            } else {
                "SELECT id, title, notes, due_at_utc, recurrence, status, snoozed_until_utc, source, created_at_utc, updated_at_utc
                 FROM reminders WHERE status != 'completed' AND status != 'deleted' ORDER BY due_at_utc ASC"
            };
            let mut stmt = guard.prepare(sql)?;
            let rows = stmt.query_map([], |row| {
                Ok(Reminder {
                    id: row.get(0)?,
                    title: row.get(1)?,
                    notes: row.get(2)?,
                    due_at_utc: row.get(3)?,
                    recurrence: row.get(4)?,
                    status: row.get(5)?,
                    snoozed_until_utc: row.get(6)?,
                    source: row.get(7)?,
                    created_at_utc: row.get(8)?,
                    updated_at_utc: row.get(9)?,
                })
            })?;
            Ok(rows.filter_map(Result::ok).collect())
        })
    }

    pub fn update_reminder_status(
        &self,
        id: &str,
        status: &str,
        snoozed_until: Option<&str>,
    ) -> Result<bool> {
        let now = Utc::now().to_rfc3339();
        self.with_write_conn(|guard| {
            let changed = guard.execute(
                "UPDATE reminders SET status=?1, snoozed_until_utc=?2, updated_at_utc=?3 WHERE id=?4",
                params![status, snoozed_until, now, id],
            )?;
            Ok(changed > 0)
        })
    }

    pub fn delete_reminder(&self, id: &str) -> Result<bool> {
        self.with_write_conn(|guard| {
            let changed = guard.execute("DELETE FROM reminders WHERE id=?1", params![id])?;
            Ok(changed > 0)
        })
    }

    // =========================================================================
    // V9 Canonical Memory Items + FTS5 + Vectors + Proposals + Vault + Scenes + Foresights + Outbox
    // =========================================================================

    pub fn upsert_memory_item(&self, item: &CanonicalMemoryItem) -> Result<()> {
        self.with_write_conn(|guard| {
            let tx = guard.transaction()?;
            let _ = upsert_memory_item_in_tx(&tx, item)?;
            tx.commit()?;
            Ok(())
        })
    }

    /// P1-02 / P0-03: Atomically reinforces metadata (`access_count`, `confidence`, `importance`,
    /// `is_pinned`, `updated_at_utc`) ONLY while `status = 'active'`.
    /// Deliberately preserves `revision` (matching WPF `TouchMemoryReinforce`) so pending
    /// `vector_index_queue` tasks for the same semantic content are not dropped as revision-mismatched,
    /// and never writes `status`, `content`, `sensitivity_tier`, `is_encrypted`, or ciphertext.
    pub fn touch_memory_reinforce(
        &self,
        id: &str,
        confidence: f64,
        importance: f64,
        pin: bool,
    ) -> Result<Option<CanonicalMemoryItem>> {
        let now = Utc::now().to_rfc3339();
        let conf = confidence.clamp(0.0, 1.0);
        let imp = importance.clamp(0.0, 1.0);
        self.with_write_conn(|guard| {
            let tx = guard.transaction_with_behavior(TransactionBehavior::Immediate)?;
            let changed = tx.execute(
                "UPDATE memory_items
                 SET access_count = access_count + 1,
                     confidence = MAX(confidence, ?2),
                     importance = MAX(importance, ?3),
                     is_pinned = CASE WHEN ?4 != 0 THEN 1 ELSE is_pinned END,
                     updated_at_utc = ?5
                 WHERE id = ?1 AND status = 'active'",
                params![id, conf, imp, i32::from(pin), now],
            )?;
            if changed == 0 {
                return Ok(None);
            }
            let updated = tx
                .query_row(
                    &format!("SELECT {MEMORY_COLS} FROM memory_items WHERE id = ?1"),
                    params![id],
                    map_memory_row,
                )
                .optional()?;
            tx.commit()?;
            Ok(updated)
        })
    }

    /// Atomically selects/verifies active predecessor rows INSIDE an `IMMEDIATE` SQLite write
    /// transaction, retires them as `superseded` (setting `invalidated_at_utc` + bumping `revision`,
    /// wiping their FTS5, vectors, and queued vector jobs), inserts the new memory item + FTS5,
    /// writes `supersedes` graph edges, and optionally enqueues `vector_index_queue` with
    /// `target_revision` — ALL inside ONE transaction.
    ///
    /// - When `supersede_ids` is non-empty, EVERY specified predecessor MUST still be `status='active'`;
    ///   if any retire `UPDATE` affects 0 rows, the transaction aborts and NO row is inserted!
    /// - When `new_item.memory_key` is non-empty, any remaining active row in the same canonical slot
    ///   is selected INSIDE the transaction and retired atomically (aborting on 0 rows affected) so
    ///   concurrent double-supersedes NEVER leave two active rows in the same slot.
    pub fn supersede_and_insert_memory_atomic(
        &self,
        supersede_ids: &[String],
        new_item: &CanonicalMemoryItem,
        enqueue_vector_job: bool,
    ) -> Result<Vec<String>> {
        let now = Utc::now().to_rfc3339();
        self.with_write_conn(|guard| {
            let tx = guard.transaction_with_behavior(TransactionBehavior::Immediate)?;
            let mut retired_ids = Vec::new();
            let mut target_ids: Vec<String> = supersede_ids.to_vec();

            // Select active same-slot predecessors INSIDE the write transaction (TRIM + LOWER parity with WPF)
            if !new_item.memory_key.trim().is_empty() {
                let mut slot_stmt = tx.prepare(
                    "SELECT id FROM memory_items
                     WHERE status = 'active'
                       AND LOWER(TRIM(memory_key)) = LOWER(TRIM(?1))
                       AND id != ?2",
                )?;
                let slot_ids: Vec<String> = slot_stmt
                    .query_map(params![new_item.memory_key, new_item.id], |r| {
                        r.get::<_, String>(0)
                    })?
                    .filter_map(Result::ok)
                    .collect();
                drop(slot_stmt);
                for sid in slot_ids {
                    if !target_ids.iter().any(|x| x == &sid) {
                        target_ids.push(sid);
                    }
                }
            }

            for old_id in &target_ids {
                let changed = tx.execute(
                    "UPDATE memory_items
                     SET status='superseded',
                         valid_until_utc=?1,
                         invalidated_at_utc=?1,
                         superseded_by_id=?2,
                         updated_at_utc=?1,
                         revision=revision+1
                     WHERE id=?3 AND status='active'",
                    params![now, new_item.id, old_id],
                )?;
                if changed == 0 {
                    anyhow::bail!(
                        "Atomic supersede aborted: predecessor '{old_id}' is no longer active (0 rows retired)"
                    );
                }
                tx.execute("DELETE FROM memory_fts WHERE memory_id=?1", params![old_id])?;
                tx.execute(
                    "DELETE FROM memory_vectors WHERE memory_id=?1",
                    params![old_id],
                )?;
                tx.execute(
                    "DELETE FROM vector_index_queue WHERE target_kind='memory' AND target_id=?1",
                    params![old_id],
                )?;
                retired_ids.push(old_id.clone());
            }

            let _ = upsert_memory_item_in_tx(&tx, new_item)?;

            for old_id in &retired_ids {
                tx.execute(
                    "INSERT INTO memory_links(id, source_memory_id, target_memory_id, relation_type, weight, created_at_utc)
                     VALUES (?1, ?2, ?3, 'supersedes', 0.9, ?4)
                     ON CONFLICT(source_memory_id, target_memory_id, relation_type) DO UPDATE SET weight=excluded.weight",
                    params![uuid::Uuid::new_v4().to_string(), new_item.id, old_id, now],
                )?;
            }

            if !retired_ids.is_empty() {
                let mut scenes_to_refresh: HashSet<String> = HashSet::new();
                {
                    let mut sc_stmt =
                        tx.prepare("SELECT scene_key, source_memory_ids_json FROM memory_scenes")?;
                    let sc_rows = sc_stmt
                        .query_map([], |r| Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?)))?;
                    for (sc_key, ids_json) in sc_rows.flatten() {
                        let parsed = serde_json::from_str::<Vec<String>>(&ids_json).ok();
                        let references_retired = retired_ids.iter().any(|rid| {
                            parsed
                                .as_ref()
                                .map(|ids| ids.iter().any(|id| id == rid))
                                .unwrap_or_else(|| ids_json.contains(rid.as_str()))
                        });
                        if references_retired {
                            scenes_to_refresh.insert(sc_key);
                        }
                    }
                }
                for sc_key in scenes_to_refresh {
                    let _ = rebuild_scene_in_tx(&tx, &sc_key, &now)?;
                }
            }

            if enqueue_vector_job
                && new_item.status == "active"
                && MemorySensitivityTier::parse(&new_item.sensitivity_tier)
                    != MemorySensitivityTier::L3VaultSecret
            {
                let stamped_rev = new_item.revision.max(1);
                tx.execute(
                    "INSERT INTO vector_index_queue(id, target_kind, target_id, attempts, next_retry_utc, created_at_utc, target_revision)
                     VALUES (?1, 'memory', ?2, 0, ?3, ?3, ?4)
                     ON CONFLICT(target_kind, target_id) DO UPDATE SET
                       target_revision = MAX(vector_index_queue.target_revision, excluded.target_revision),
                       next_retry_utc = excluded.next_retry_utc",
                    params![uuid::Uuid::new_v4().to_string(), new_item.id, now, stamped_rev],
                )?;
            }

            tx.commit()?;
            Ok(retired_ids)
        })
    }

    pub fn get_memory_by_id(&self, id: &str) -> Result<Option<CanonicalMemoryItem>> {
        self.with_read_conn(|guard| {
            let item = guard
                .query_row(
                    &format!("SELECT {MEMORY_COLS} FROM memory_items WHERE id = ?1"),
                    params![id],
                    map_memory_row,
                )
                .optional()?;
            Ok(item)
        })
    }

    /// Lists memories. When `active_only == true`, returns ONLY active, non-superseded,
    /// non-expired memories within their validity window (`valid_from_utc` / `valid_until_utc`).
    pub fn list_memories(&self, active_only: bool) -> Result<Vec<CanonicalMemoryItem>> {
        let now = Utc::now();
        self.with_read_conn(|guard| {
            let sql = if active_only {
                format!("SELECT {MEMORY_COLS} FROM memory_items WHERE status = 'active' ORDER BY updated_at_utc DESC")
            } else {
                format!("SELECT {MEMORY_COLS} FROM memory_items ORDER BY updated_at_utc DESC")
            };
            let mut stmt = guard.prepare(&sql)?;
            let rows = stmt.query_map([], map_memory_row)?;
            let items: Vec<CanonicalMemoryItem> = rows.filter_map(Result::ok).collect();
            if active_only {
                Ok(items
                    .into_iter()
                    .filter(|m| is_memory_currently_valid(m, now))
                    .collect())
            } else {
                Ok(items)
            }
        })
    }

    /// Lists all rows with `status = 'active'` including expired ones (for AutoDream TTL archival).
    pub fn list_active_memories_including_expired(&self) -> Result<Vec<CanonicalMemoryItem>> {
        self.with_read_conn(|guard| {
            let sql = format!(
                "SELECT {MEMORY_COLS} FROM memory_items WHERE status = 'active' ORDER BY updated_at_utc DESC"
            );
            let mut stmt = guard.prepare(&sql)?;
            let rows = stmt.query_map([], map_memory_row)?;
            Ok(rows.filter_map(Result::ok).collect())
        })
    }

    /// Zero-residue cryptographic erasure forget (A3 contract):
    /// - Wipes `memory_key`, `content`, `search_summary`, `evidence_quote`, `entities_json`,
    ///   `ciphertext_blob`, `nonce_b64`, `tag_b64`, `scene_key`, `scope_tags`
    /// - Retains ONLY SHA-256 `content_hash` tombstone when `prevent_relearn == true`
    /// - Scrubs associated `pending_memory_proposals` ciphertext & preview metadata
    /// - Deletes associated `memory_foresights`, `memory_fts`, `memory_vectors`, `memory_links`, `vector_index_queue`
    /// - Synchronously rebuilds (or removes) every affected `memory_scenes` row in the same transaction
    /// - Executes `PRAGMA wal_checkpoint(TRUNCATE)` after commit on disk-backed WAL DBs
    pub fn forget_memory_item(&self, id: &str, prevent_relearn: bool) -> Result<bool> {
        let now = Utc::now().to_rfc3339();
        let erased = self.with_write_conn(|guard| {
            let tx = guard.transaction()?;
            let ok = forget_memory_item_in_tx(&tx, id, prevent_relearn, &now)?;
            tx.commit()?;
            Ok(ok)
        })?;

        if erased {
            let _ = self.wal_checkpoint_truncate();
        }
        Ok(erased)
    }

    /// Inserts a standalone prevent-relearn cryptographic hash tombstone (e.g., when rejecting an L2 proposal).
    pub fn record_relearn_block_tombstone(&self, plaintext: &str, category: &str) -> Result<()> {
        let hash = compute_normalized_content_hash(plaintext);
        if hash.is_empty() {
            return Ok(());
        }
        let now = Utc::now().to_rfc3339();
        let item = CanonicalMemoryItem {
            id: format!("tombstone-{}", &hash[..16]),
            category: category.to_string(),
            content: String::new(),
            status: "forgotten".to_string(),
            prevent_relearn: true,
            is_encrypted: true,
            sensitivity_tier: "L2".to_string(),
            content_hash: hash,
            created_at_utc: now.clone(),
            updated_at_utc: now.clone(),
            valid_from_utc: now,
            ..Default::default()
        };
        self.upsert_memory_item(&item)
    }

    pub fn is_content_blocked_by_tombstone(&self, content: &str) -> Result<bool> {
        let normalized = content.trim().to_lowercase();
        if normalized.is_empty() {
            return Ok(false);
        }
        let hash = compute_normalized_content_hash(&normalized);
        self.with_read_conn(|guard| {
            let count: i64 = guard.query_row(
                "SELECT COUNT(*) FROM memory_items
                 WHERE status = 'forgotten' AND prevent_relearn = 1
                   AND ((content != '' AND LOWER(TRIM(content)) = ?1) OR (content_hash != '' AND content_hash = ?2))",
                params![normalized, hash],
                |r| r.get(0),
            )?;
            Ok(count > 0)
        })
    }

    pub fn search_memory_fts(&self, query: &str, limit: usize) -> Result<Vec<(String, f64)>> {
        let fts_query = build_fts5_or_query(query);
        if fts_query.is_empty() {
            return Ok(Vec::new());
        }
        let now = Utc::now();
        self.with_read_conn(|guard| {
            let mut stmt = guard.prepare(
                "SELECT f.memory_id, bm25(memory_fts) AS rank, m.expires_at_utc, m.ttl_days,
                        m.created_at_utc, m.is_pinned, m.valid_from_utc, m.valid_until_utc,
                        m.superseded_by_id
                 FROM memory_fts f
                 JOIN memory_items m ON m.id = f.memory_id
                 WHERE memory_fts MATCH ?1 AND m.status = 'active' AND m.sensitivity_tier != 'L3'
                   AND TRIM(m.superseded_by_id) = ''
                 ORDER BY rank ASC
                 LIMIT ?2",
            )?;
            let rows = stmt.query_map(
                params![fts_query, (limit.saturating_mul(2).max(limit)) as i64],
                |r| {
                    Ok((
                        r.get::<_, String>(0)?,
                        r.get::<_, f64>(1)?,
                        r.get::<_, Option<String>>(2)?,
                        r.get::<_, Option<i32>>(3)?,
                        r.get::<_, String>(4)?,
                        r.get::<_, i32>(5)? != 0,
                        r.get::<_, String>(6)?,
                        r.get::<_, Option<String>>(7)?,
                        r.get::<_, String>(8)?,
                    ))
                },
            )?;
            let mut out = Vec::new();
            for row in rows.flatten() {
                if is_raw_memory_currently_valid(
                    row.2.as_deref(),
                    row.3,
                    &row.4,
                    row.5,
                    &row.6,
                    row.7.as_deref(),
                    &row.8,
                    now,
                ) {
                    out.push((row.0, row.1));
                    if out.len() >= limit {
                        break;
                    }
                }
            }
            Ok(out)
        })
    }

    /// Passive recall access touch: increments `access_count` & `last_accessed_utc` WITHOUT inflating FSRS `stability_days`.
    pub fn touch_memory_access(&self, ids: &[String]) -> Result<()> {
        if ids.is_empty() {
            return Ok(());
        }
        let now = Utc::now().to_rfc3339();
        self.with_write_conn(|guard| {
            let tx = guard.transaction()?;
            {
                let mut stmt = tx.prepare(
                    "UPDATE memory_items SET access_count = access_count + 1, last_accessed_utc = ?1 WHERE id = ?2",
                )?;
                for id in ids {
                    stmt.execute(params![now, id])?;
                }
            }
            tx.commit()?;
            Ok(())
        })
    }

    /// Explicit citation feedback: increments `cited_used_count` and increases FSRS `stability_days`
    /// ONLY when spaced (`>= 1.0` days since `last_cited_utc` or `created_at_utc`, immune to passive recall touches!).
    pub fn record_memory_cited(&self, id: &str, now: DateTime<Utc>) -> Result<Option<f64>> {
        let now_iso = now.to_rfc3339();
        self.with_write_conn(|guard| {
            let row: Option<(f64, i32, String, String)> = guard
                .query_row(
                    "SELECT stability_days, cited_used_count, last_cited_utc, created_at_utc
                     FROM memory_items WHERE id = ?1",
                    params![id],
                    |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
                )
                .optional()?;
            let Some((stability, cited, last_cited, created)) = row else {
                return Ok(None);
            };
            let prev_ts = (!last_cited.trim().is_empty())
                .then_some(last_cited.as_str())
                .and_then(|s| DateTime::parse_from_rfc3339(s).ok())
                .or_else(|| DateTime::parse_from_rfc3339(&created).ok())
                .map(|dt| dt.with_timezone(&Utc))
                .unwrap_or(now);
            let elapsed_days = ((now - prev_ts).num_seconds().max(0) as f64) / 86_400.0;
            let base_stability = stability.max(1.0);
            let new_stability = if elapsed_days >= 1.0 {
                // C# / Rust unified FSRS growth capped at 365 days
                (base_stability * (1.0 + 0.55 * base_stability.powf(-0.15))).clamp(1.0, 365.0)
            } else {
                base_stability
            };

            guard.execute(
                "UPDATE memory_items
                 SET cited_used_count = ?1,
                     stability_days = ?2,
                     last_cited_utc = ?3,
                     last_accessed_utc = ?3,
                     updated_at_utc = ?3
                 WHERE id = ?4",
                params![cited + 1, new_stability, now_iso, id],
            )?;
            Ok(Some(new_stability))
        })
    }

    pub fn set_memory_pinned(&self, id: &str, pinned: bool) -> Result<bool> {
        let now = Utc::now().to_rfc3339();
        self.with_write_conn(|guard| {
            let changed = guard.execute(
                "UPDATE memory_items SET is_pinned = ?1, updated_at_utc = ?2 WHERE id = ?3",
                params![i32::from(pinned), now, id],
            )?;
            Ok(changed > 0)
        })
    }

    pub fn upsert_memory_vectors(&self, records: &[MemoryVectorRecord]) -> Result<()> {
        if records.is_empty() {
            return Ok(());
        }
        self.with_write_conn(|guard| {
            let tx = guard.transaction_with_behavior(TransactionBehavior::Immediate)?;
            {
                let mut stmt = tx.prepare(
                    "INSERT INTO memory_vectors(memory_id, model, dimensions, vector_blob, quantization, scale)
                     SELECT ?1, ?2, ?3, ?4, ?5, ?6
                     WHERE EXISTS (
                         SELECT 1 FROM memory_items
                         WHERE id = ?1 AND status = 'active' AND sensitivity_tier != 'L3'
                     )
                     ON CONFLICT(memory_id, model) DO UPDATE SET
                       dimensions=excluded.dimensions,
                       vector_blob=excluded.vector_blob,
                       quantization=excluded.quantization,
                       scale=excluded.scale",
                )?;
                for rec in records {
                    stmt.execute(params![
                        rec.memory_id,
                        rec.model,
                        rec.dimensions,
                        rec.vector_blob,
                        rec.quantization,
                        rec.scale as f64
                    ])?;
                }
            }
            tx.commit()?;
            Ok(())
        })
    }

    /// Transactionally batch-writes memory vectors ONLY for rows that are STILL `status = 'active'`,
    /// non-L3, and match their snapshotted `expected_revision` (`> 0`). Used by full vector rebuilds
    /// so a concurrent `forget` or supersede can NEVER have its vectors resurrected!
    pub fn upsert_memory_vectors_if_revision_matches(
        &self,
        records: &[(MemoryVectorRecord, i32)],
    ) -> Result<usize> {
        if records.is_empty() {
            return Ok(0);
        }
        self.with_write_conn(|guard| {
            let tx = guard.transaction_with_behavior(TransactionBehavior::Immediate)?;
            let mut written = 0usize;
            {
                let mut check_stmt = tx.prepare(
                    "SELECT status, revision, sensitivity_tier FROM memory_items WHERE id = ?1",
                )?;
                let mut upsert_stmt = tx.prepare(
                    "INSERT INTO memory_vectors(memory_id, model, dimensions, vector_blob, quantization, scale)
                     VALUES (?1, ?2, ?3, ?4, ?5, ?6)
                     ON CONFLICT(memory_id, model) DO UPDATE SET
                       dimensions=excluded.dimensions,
                       vector_blob=excluded.vector_blob,
                       quantization=excluded.quantization,
                       scale=excluded.scale",
                )?;
                for (rec, expected_rev) in records {
                    if *expected_rev <= 0 {
                        continue;
                    }
                    let state: Option<(String, i32, String)> = check_stmt
                        .query_row(params![rec.memory_id], |r| {
                            Ok((r.get(0)?, r.get(1)?, r.get(2)?))
                        })
                        .optional()?;
                    let valid = matches!(
                        state,
                        Some((status, rev, tier))
                            if status == "active"
                                && rev == *expected_rev
                                && MemorySensitivityTier::parse(&tier)
                                    != MemorySensitivityTier::L3VaultSecret
                    );
                    if valid {
                        upsert_stmt.execute(params![
                            rec.memory_id,
                            rec.model,
                            rec.dimensions,
                            rec.vector_blob,
                            rec.quantization,
                            rec.scale as f64
                        ])?;
                        written += 1;
                    }
                }
            }
            tx.commit()?;
            Ok(written)
        })
    }

    /// Transactionally writes a memory vector ONLY if the target memory is still `status = 'active'`,
    /// non-L3, and strictly matches `target_revision` (`target_revision > 0`; `0` is NEVER a wildcard!).
    /// When `complete_queue_job` is true, deletes ONLY the matching `(target_kind='memory', target_id, target_revision)`
    /// queue row so a newer revision's job is never erased by a stale worker.
    pub fn upsert_memory_vector_if_revision_matches(
        &self,
        rec: &MemoryVectorRecord,
        target_revision: i32,
        complete_queue_job: bool,
    ) -> Result<bool> {
        self.with_write_conn(|guard| {
            let tx = guard.transaction_with_behavior(TransactionBehavior::Immediate)?;
            let state: Option<(String, i32, String)> = tx
                .query_row(
                    "SELECT status, revision, sensitivity_tier FROM memory_items WHERE id = ?1",
                    params![rec.memory_id],
                    |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
                )
                .optional()?;

            let valid = match state {
                Some((status, rev, tier)) => {
                    status == "active"
                        && MemorySensitivityTier::parse(&tier)
                            != MemorySensitivityTier::L3VaultSecret
                        && target_revision > 0
                        && rev == target_revision
                }
                None => false,
            };

            if valid {
                tx.execute(
                    "INSERT INTO memory_vectors(memory_id, model, dimensions, vector_blob, quantization, scale)
                     VALUES (?1, ?2, ?3, ?4, ?5, ?6)
                     ON CONFLICT(memory_id, model) DO UPDATE SET
                       dimensions=excluded.dimensions,
                       vector_blob=excluded.vector_blob,
                       quantization=excluded.quantization,
                       scale=excluded.scale",
                    params![
                        rec.memory_id,
                        rec.model,
                        rec.dimensions,
                        rec.vector_blob,
                        rec.quantization,
                        rec.scale as f64
                    ],
                )?;
            }

            if complete_queue_job {
                tx.execute(
                    "DELETE FROM vector_index_queue
                     WHERE target_kind = 'memory'
                       AND target_id = ?1
                       AND target_revision = ?2",
                    params![rec.memory_id, target_revision],
                )?;
            }

            tx.commit()?;
            Ok(valid)
        })
    }

    pub fn list_memory_vectors_by_model(&self, model: &str) -> Result<Vec<MemoryVectorRecord>> {
        let now = Utc::now();
        self.with_read_conn(|guard| {
            let mut stmt = guard.prepare(
                "SELECT v.memory_id, v.model, v.dimensions, v.vector_blob, v.quantization, v.scale,
                        m.expires_at_utc, m.ttl_days, m.created_at_utc, m.is_pinned,
                        m.valid_from_utc, m.valid_until_utc, m.superseded_by_id
                 FROM memory_vectors v
                 JOIN memory_items m ON m.id = v.memory_id
                 WHERE v.model = ?1 AND m.status = 'active' AND m.sensitivity_tier != 'L3'
                   AND TRIM(m.superseded_by_id) = ''",
            )?;
            let rows = stmt.query_map(params![model], |r| {
                Ok((
                    MemoryVectorRecord {
                        memory_id: r.get(0)?,
                        model: r.get(1)?,
                        dimensions: r.get(2)?,
                        vector_blob: r.get(3)?,
                        quantization: r.get(4)?,
                        scale: r.get::<_, f64>(5)? as f32,
                    },
                    r.get::<_, Option<String>>(6)?,
                    r.get::<_, Option<i32>>(7)?,
                    r.get::<_, String>(8)?,
                    r.get::<_, i32>(9)? != 0,
                    r.get::<_, String>(10)?,
                    r.get::<_, Option<String>>(11)?,
                    r.get::<_, String>(12)?,
                ))
            })?;
            Ok(rows
                .flatten()
                .filter(
                    |(_, exp, ttl, created, pinned, valid_from, valid_until, sup)| {
                        is_raw_memory_currently_valid(
                            exp.as_deref(),
                            *ttl,
                            created,
                            *pinned,
                            valid_from,
                            valid_until.as_deref(),
                            sup,
                            now,
                        )
                    },
                )
                .map(|(rec, _, _, _, _, _, _, _)| rec)
                .collect())
        })
    }

    pub fn delete_memory_vectors(&self, memory_id: &str) -> Result<()> {
        self.with_write_conn(|guard| {
            guard.execute(
                "DELETE FROM memory_vectors WHERE memory_id=?1",
                params![memory_id],
            )?;
            Ok(())
        })
    }

    pub fn count_memory_vectors(&self) -> Result<usize> {
        self.with_read_conn(|guard| {
            let count: i64 =
                guard.query_row("SELECT COUNT(*) FROM memory_vectors", [], |r| r.get(0))?;
            Ok(count as usize)
        })
    }

    // Pending Memory Proposals (Option A + Conflict Review)
    pub fn insert_pending_proposal(&self, p: &PendingMemoryProposal) -> Result<()> {
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT OR REPLACE INTO pending_memory_proposals (
                    id, proposed_content, category, memory_type, memory_key, sensitivity_tier,
                    scope_tags, scene_key, confidence, evidence_quote, is_encrypted,
                    ciphertext_blob, nonce_b64, tag_b64, status, created_at_utc, resolved_at_utc,
                    proposal_kind, conflicting_memory_id, aad_version
                 ) VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9,?10,?11,?12,?13,?14,?15,?16,?17,?18,?19,?20)",
                params![
                    p.id,
                    p.proposed_content,
                    p.category,
                    p.memory_type,
                    p.memory_key,
                    p.sensitivity_tier,
                    p.scope_tags,
                    p.scene_key,
                    p.confidence,
                    p.evidence_quote,
                    i32::from(p.is_encrypted),
                    p.ciphertext_blob,
                    p.nonce_b64,
                    p.tag_b64,
                    p.status,
                    p.created_at_utc,
                    p.resolved_at_utc,
                    p.proposal_kind,
                    p.conflicting_memory_id,
                    p.aad_version
                ],
            )?;
            Ok(())
        })
    }

    pub fn list_pending_proposals(&self, pending_only: bool) -> Result<Vec<PendingMemoryProposal>> {
        self.with_read_conn(|guard| {
            let sql = if pending_only {
                "SELECT id, proposed_content, category, memory_type, memory_key, sensitivity_tier,
                        scope_tags, scene_key, confidence, evidence_quote, is_encrypted,
                        ciphertext_blob, nonce_b64, tag_b64, status, created_at_utc, resolved_at_utc,
                        proposal_kind, conflicting_memory_id, aad_version
                 FROM pending_memory_proposals WHERE status='pending' ORDER BY created_at_utc DESC"
            } else {
                "SELECT id, proposed_content, category, memory_type, memory_key, sensitivity_tier,
                        scope_tags, scene_key, confidence, evidence_quote, is_encrypted,
                        ciphertext_blob, nonce_b64, tag_b64, status, created_at_utc, resolved_at_utc,
                        proposal_kind, conflicting_memory_id, aad_version
                 FROM pending_memory_proposals ORDER BY created_at_utc DESC"
            };
            let mut stmt = guard.prepare(sql)?;
            let rows = stmt.query_map([], |r| {
                Ok(PendingMemoryProposal {
                    id: r.get(0)?,
                    proposed_content: r.get(1)?,
                    category: r.get(2)?,
                    memory_type: r.get(3)?,
                    memory_key: r.get(4)?,
                    sensitivity_tier: r.get(5)?,
                    scope_tags: r.get(6)?,
                    scene_key: r.get(7)?,
                    confidence: r.get(8)?,
                    evidence_quote: r.get(9)?,
                    is_encrypted: r.get::<_, i32>(10)? != 0,
                    ciphertext_blob: r.get(11)?,
                    nonce_b64: r.get(12)?,
                    tag_b64: r.get(13)?,
                    status: r.get(14)?,
                    created_at_utc: r.get(15)?,
                    resolved_at_utc: r.get(16)?,
                    proposal_kind: r.get(17)?,
                    conflicting_memory_id: r.get(18)?,
                    aad_version: r.get(19)?,
                })
            })?;
            Ok(rows.filter_map(Result::ok).collect())
        })
    }

    /// Resolves a pending proposal (`approved` or `rejected`) and immediately scrubs ciphertext,
    /// nonces, tags, and previews (A3 zero-residue contract: no redundant L2 copies survive after approval!).
    pub fn resolve_pending_proposal(&self, id: &str, status: &str) -> Result<bool> {
        let now = Utc::now().to_rfc3339();
        let scrub = status != "pending";
        self.with_write_conn(|guard| {
            let changed = if scrub {
                guard.execute(
                    "UPDATE pending_memory_proposals
                     SET status=?1,
                         resolved_at_utc=?2,
                         proposed_content='',
                         evidence_quote='',
                         ciphertext_blob=NULL,
                         nonce_b64='',
                         tag_b64=''
                     WHERE id=?3",
                    params![status, now, id],
                )?
            } else {
                guard.execute(
                    "UPDATE pending_memory_proposals SET status=?1, resolved_at_utc=?2 WHERE id=?3",
                    params![status, now, id],
                )?
            };
            Ok(changed > 0)
        })
    }

    // L3 Knowledge Vault
    pub fn upsert_vault_entry(&self, e: &KnowledgeVaultEntry) -> Result<()> {
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO knowledge_vault(id, title, category, ciphertext_blob, nonce_b64, tag_b64, created_at_utc, updated_at_utc, aad_version)
                 VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9)
                 ON CONFLICT(id) DO UPDATE SET
                   title=excluded.title, category=excluded.category, ciphertext_blob=excluded.ciphertext_blob,
                   nonce_b64=excluded.nonce_b64, tag_b64=excluded.tag_b64, updated_at_utc=excluded.updated_at_utc,
                   aad_version=excluded.aad_version",
                params![e.id, e.title, e.category, e.ciphertext_blob, e.nonce_b64, e.tag_b64, e.created_at_utc, e.updated_at_utc, e.aad_version],
            )?;
            Ok(())
        })
    }

    pub fn list_vault_entries(&self) -> Result<Vec<KnowledgeVaultEntry>> {
        self.with_read_conn(|guard| {
            let mut stmt = guard.prepare(
                "SELECT id, title, category, ciphertext_blob, nonce_b64, tag_b64, created_at_utc, updated_at_utc, aad_version
                 FROM knowledge_vault ORDER BY updated_at_utc DESC",
            )?;
            let rows = stmt.query_map([], |r| {
                Ok(KnowledgeVaultEntry {
                    id: r.get(0)?,
                    title: r.get(1)?,
                    category: r.get(2)?,
                    ciphertext_blob: r.get(3)?,
                    nonce_b64: r.get(4)?,
                    tag_b64: r.get(5)?,
                    created_at_utc: r.get(6)?,
                    updated_at_utc: r.get(7)?,
                    aad_version: r.get(8)?,
                })
            })?;
            Ok(rows.filter_map(Result::ok).collect())
        })
    }

    pub fn delete_vault_entry(&self, id: &str) -> Result<bool> {
        self.with_write_conn(|guard| {
            Ok(guard.execute("DELETE FROM knowledge_vault WHERE id=?1", params![id])? > 0)
        })
    }

    // Memory Scenes, Links, Foresights, Vector Index Queue & Migration Markers
    pub fn upsert_memory_scene(&self, s: &MemorySceneRecord) -> Result<()> {
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO memory_scenes(scene_key, title, scope_tag, max_sensitivity_tier, summary_markdown, source_memory_ids_json, updated_at_utc)
                 VALUES (?1,?2,?3,?4,?5,?6,?7)
                 ON CONFLICT(scene_key) DO UPDATE SET
                   title=excluded.title, scope_tag=excluded.scope_tag, max_sensitivity_tier=excluded.max_sensitivity_tier,
                   summary_markdown=excluded.summary_markdown, source_memory_ids_json=excluded.source_memory_ids_json,
                   updated_at_utc=excluded.updated_at_utc",
                params![s.scene_key, s.title, s.scope_tag, s.max_sensitivity_tier, s.summary_markdown, s.source_memory_ids_json, s.updated_at_utc],
            )?;
            Ok(())
        })
    }

    pub fn list_memory_scenes(&self) -> Result<Vec<MemorySceneRecord>> {
        self.with_read_conn(|guard| {
            let mut stmt = guard.prepare(
                "SELECT scene_key, title, scope_tag, max_sensitivity_tier, summary_markdown, source_memory_ids_json, updated_at_utc
                 FROM memory_scenes ORDER BY updated_at_utc DESC",
            )?;
            let rows = stmt.query_map([], |r| {
                Ok(MemorySceneRecord {
                    scene_key: r.get(0)?,
                    title: r.get(1)?,
                    scope_tag: r.get(2)?,
                    max_sensitivity_tier: r.get(3)?,
                    summary_markdown: r.get(4)?,
                    source_memory_ids_json: r.get(5)?,
                    updated_at_utc: r.get(6)?,
                })
            })?;
            Ok(rows.filter_map(Result::ok).collect())
        })
    }

    pub fn delete_memory_scene(&self, scene_key: &str) -> Result<bool> {
        self.with_write_conn(|guard| {
            Ok(guard.execute(
                "DELETE FROM memory_scenes WHERE scene_key=?1",
                params![scene_key],
            )? > 0)
        })
    }

    /// Unified V9 transactional `memory_scenes` rebuild (shared with `forget_memory_item`):
    /// - Re-validates live `status='active'`, expiry, validity window, supersession, and non-L3 INSIDE
    ///   one `BEGIN IMMEDIATE` SQLite transaction
    /// - Builds `<=4` deduplicated deterministic members (`is_pinned -> importance -> recency -> id`)
    ///   with compact scrubbed preview (`<=4` bullets × `<=90` chars; L2 uses `search_summary` only)
    /// - Deletes disappeared/empty scenes (zero zombie scenes)
    /// - Skips identical writes (100% fixed-clock idempotent)
    pub fn rebuild_all_memory_scenes_transactional(
        &self,
        now: DateTime<Utc>,
    ) -> Result<SceneRebuildReport> {
        let now_iso = now.to_rfc3339();
        self.with_write_conn(|guard| {
            let tx = guard.transaction_with_behavior(TransactionBehavior::Immediate)?;
            let mut scene_keys: HashSet<String> = HashSet::new();
            {
                let mut stmt = tx.prepare("SELECT scene_key FROM memory_scenes")?;
                let rows = stmt.query_map([], |r| r.get::<_, String>(0))?;
                for key in rows.flatten() {
                    if !key.trim().is_empty() {
                        scene_keys.insert(key);
                    }
                }
            }
            {
                let mut stmt = tx.prepare(
                    "SELECT DISTINCT CASE WHEN TRIM(scene_key) = '' THEN 'general_profile' ELSE TRIM(scene_key) END
                     FROM memory_items
                     WHERE status = 'active' AND sensitivity_tier != 'L3' AND TRIM(superseded_by_id) = ''",
                )?;
                let rows = stmt.query_map([], |r| r.get::<_, String>(0))?;
                for key in rows.flatten() {
                    scene_keys.insert(key);
                }
            }
            let mut sorted_keys: Vec<String> = scene_keys.into_iter().collect();
            sorted_keys.sort();

            let mut report = SceneRebuildReport::default();
            for key in sorted_keys {
                match rebuild_scene_in_tx(&tx, &key, &now_iso)? {
                    SceneWriteOutcome::Updated => report.scenes_updated += 1,
                    SceneWriteOutcome::Deleted => report.scenes_deleted += 1,
                    SceneWriteOutcome::Unchanged => report.scenes_unchanged += 1,
                }
            }
            tx.commit()?;
            Ok(report)
        })
    }

    pub fn upsert_memory_link(&self, l: &MemoryLink) -> Result<()> {
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO memory_links(id, source_memory_id, target_memory_id, relation_type, weight, created_at_utc)
                 VALUES (?1,?2,?3,?4,?5,?6)
                 ON CONFLICT(source_memory_id, target_memory_id, relation_type) DO UPDATE SET weight=excluded.weight",
                params![l.id, l.source_memory_id, l.target_memory_id, l.relation_type, l.weight, l.created_at_utc],
            )?;
            Ok(())
        })
    }

    /// Inserts a `memory_links` edge only when an identical `(source, target, relation_type)`
    /// (or reverse edge for undirected `related_entity`) does not already exist; returns `true` if inserted.
    pub fn insert_memory_link_if_new(&self, l: &MemoryLink) -> Result<bool> {
        let (src, dst) =
            if l.relation_type == "related_entity" && l.source_memory_id > l.target_memory_id {
                (l.target_memory_id.as_str(), l.source_memory_id.as_str())
            } else {
                (l.source_memory_id.as_str(), l.target_memory_id.as_str())
            };
        self.with_write_conn(|guard| {
            let exists: bool = guard
                .query_row(
                    "SELECT 1 FROM memory_links
                     WHERE relation_type = ?1
                       AND ((source_memory_id = ?2 AND target_memory_id = ?3)
                         OR (?1 = 'related_entity' AND source_memory_id = ?3 AND target_memory_id = ?2))
                     LIMIT 1",
                    params![l.relation_type, src, dst],
                    |_| Ok(true),
                )
                .optional()?
                .unwrap_or(false);
            if exists {
                return Ok(false);
            }
            let changed = guard.execute(
                "INSERT OR IGNORE INTO memory_links(id, source_memory_id, target_memory_id, relation_type, weight, created_at_utc)
                 VALUES (?1,?2,?3,?4,?5,?6)",
                params![l.id, src, dst, l.relation_type, l.weight, l.created_at_utc],
            )?;
            Ok(changed > 0)
        })
    }

    pub fn list_linked_memory_ids(&self, memory_id: &str) -> Result<Vec<(String, f64)>> {
        self.with_read_conn(|guard| {
            let mut stmt = guard.prepare(
                "SELECT CASE WHEN ml.source_memory_id=?1 THEN ml.target_memory_id ELSE ml.source_memory_id END AS other_id, ml.weight
                 FROM memory_links ml
                 JOIN memory_items m_src ON m_src.id = ml.source_memory_id
                 JOIN memory_items m_dst ON m_dst.id = ml.target_memory_id
                 WHERE (ml.source_memory_id=?1 OR ml.target_memory_id=?1)
                   AND ml.relation_type = 'related_entity'
                   AND m_src.status = 'active' AND TRIM(m_src.superseded_by_id) = ''
                   AND m_src.sensitivity_tier IN ('L0', 'L1')
                   AND m_dst.status = 'active' AND TRIM(m_dst.superseded_by_id) = ''
                   AND m_dst.sensitivity_tier IN ('L0', 'L1')
                 ORDER BY ml.weight DESC LIMIT 10",
            )?;
            let rows = stmt.query_map(params![memory_id], |r| {
                Ok((r.get::<_, String>(0)?, r.get::<_, f64>(1)?))
            })?;
            Ok(rows.filter_map(Result::ok).collect())
        })
    }

    /// V9 Hardened 1-hop associative neighbors: requires explicit `relation_type = 'related_entity'`
    /// and live active, non-superseded, non-L2/L3 endpoints on BOTH sides (never traverses L2/L3 nodes),
    /// paired with each neighbor's live associative degree for inverse-degree hub damping.
    pub fn list_semantic_links_with_degree(
        &self,
        memory_id: &str,
    ) -> Result<Vec<(String, f64, usize)>> {
        self.with_read_conn(|guard| {
            let mut stmt = guard.prepare(
                "SELECT other_id, weight,
                        (SELECT COUNT(*) FROM memory_links ml2
                         JOIN memory_items ms2 ON ms2.id = ml2.source_memory_id
                         JOIN memory_items md2 ON md2.id = ml2.target_memory_id
                         WHERE (ml2.source_memory_id = other_id OR ml2.target_memory_id = other_id)
                           AND ml2.relation_type = 'related_entity'
                           AND ms2.status = 'active' AND TRIM(ms2.superseded_by_id) = ''
                           AND ms2.sensitivity_tier IN ('L0', 'L1')
                           AND md2.status = 'active' AND TRIM(md2.superseded_by_id) = ''
                           AND md2.sensitivity_tier IN ('L0', 'L1')) AS degree
                 FROM (
                     SELECT CASE WHEN ml.source_memory_id=?1 THEN ml.target_memory_id ELSE ml.source_memory_id END AS other_id, ml.weight
                     FROM memory_links ml
                     JOIN memory_items m_src ON m_src.id = ml.source_memory_id
                     JOIN memory_items m_dst ON m_dst.id = ml.target_memory_id
                     WHERE (ml.source_memory_id=?1 OR ml.target_memory_id=?1)
                       AND ml.relation_type = 'related_entity'
                       AND m_src.status = 'active' AND TRIM(m_src.superseded_by_id) = ''
                       AND m_src.sensitivity_tier IN ('L0', 'L1')
                       AND m_dst.status = 'active' AND TRIM(m_dst.superseded_by_id) = ''
                       AND m_dst.sensitivity_tier IN ('L0', 'L1')
                     ORDER BY ml.weight DESC LIMIT 16
                 )",
            )?;
            let rows = stmt.query_map(params![memory_id], |r| {
                Ok((
                    r.get::<_, String>(0)?,
                    r.get::<_, f64>(1)?,
                    r.get::<_, i64>(2)?.max(1) as usize,
                ))
            })?;
            Ok(rows.filter_map(Result::ok).collect())
        })
    }

    pub fn upsert_memory_foresight(&self, f: &MemoryForesight) -> Result<()> {
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO memory_foresights(id, memory_id, trigger_cue, expires_at_utc, status, created_at_utc)
                 VALUES (?1,?2,?3,?4,?5,?6)
                 ON CONFLICT(id) DO UPDATE SET
                   memory_id=excluded.memory_id, trigger_cue=excluded.trigger_cue,
                   expires_at_utc=excluded.expires_at_utc, status=excluded.status",
                params![f.id, f.memory_id, f.trigger_cue, f.expires_at_utc, f.status, f.created_at_utc],
            )?;
            Ok(())
        })
    }

    pub fn list_memory_foresights(&self, memory_id: Option<&str>) -> Result<Vec<MemoryForesight>> {
        self.with_read_conn(|guard| {
            if let Some(mid) = memory_id {
                let mut stmt = guard.prepare(
                    "SELECT id, memory_id, trigger_cue, expires_at_utc, status, created_at_utc
                     FROM memory_foresights WHERE memory_id=?1 ORDER BY created_at_utc DESC",
                )?;
                let rows = stmt.query_map(params![mid], |r| {
                    Ok(MemoryForesight {
                        id: r.get(0)?,
                        memory_id: r.get(1)?,
                        trigger_cue: r.get(2)?,
                        expires_at_utc: r.get(3)?,
                        status: r.get(4)?,
                        created_at_utc: r.get(5)?,
                    })
                })?;
                Ok(rows.filter_map(Result::ok).collect())
            } else {
                let mut stmt = guard.prepare(
                    "SELECT id, memory_id, trigger_cue, expires_at_utc, status, created_at_utc
                     FROM memory_foresights WHERE status='active' ORDER BY created_at_utc DESC",
                )?;
                let rows = stmt.query_map([], |r| {
                    Ok(MemoryForesight {
                        id: r.get(0)?,
                        memory_id: r.get(1)?,
                        trigger_cue: r.get(2)?,
                        expires_at_utc: r.get(3)?,
                        status: r.get(4)?,
                        created_at_utc: r.get(5)?,
                    })
                })?;
                Ok(rows.filter_map(Result::ok).collect())
            }
        })
    }

    /// Enqueues a vector index job, stamping the target memory's current active `revision`
    /// atomically at enqueue time (`target_revision` is NEVER left as wildcard `0`).
    pub fn enqueue_vector_index(&self, target_kind: &str, target_id: &str) -> Result<()> {
        self.enqueue_vector_index_with_revision(target_kind, target_id, 0)
    }

    pub fn enqueue_vector_index_with_revision(
        &self,
        target_kind: &str,
        target_id: &str,
        target_revision: i32,
    ) -> Result<()> {
        let now = Utc::now().to_rfc3339();
        let id = uuid::Uuid::new_v4().to_string();
        self.with_write_conn(|guard| {
            let tx = guard.transaction_with_behavior(TransactionBehavior::Immediate)?;
            let effective_revision = if target_kind == "memory" {
                let current_rev: Option<i32> = tx
                    .query_row(
                        "SELECT revision FROM memory_items WHERE id = ?1 AND status = 'active' AND sensitivity_tier != 'L3'",
                        params![target_id],
                        |r| r.get(0),
                    )
                    .optional()?;
                let Some(rev) = current_rev else {
                    return Ok(());
                };
                if target_revision <= 0 {
                    rev.max(1)
                } else if rev == target_revision {
                    target_revision
                } else {
                    // Explicit target_revision does not match current active revision -> skip stale enqueue
                    return Ok(());
                }
            } else {
                target_revision
            };
            tx.execute(
                "INSERT INTO vector_index_queue(id, target_kind, target_id, attempts, next_retry_utc, created_at_utc, target_revision)
                 VALUES (?1, ?2, ?3, 0, ?4, ?4, ?5)
                 ON CONFLICT(target_kind, target_id) DO UPDATE SET
                   target_revision = MAX(vector_index_queue.target_revision, excluded.target_revision),
                   next_retry_utc = excluded.next_retry_utc",
                params![id, target_kind, target_id, now, effective_revision],
            )?;
            tx.commit()?;
            Ok(())
        })
    }

    pub fn list_due_vector_index_jobs(&self, limit: usize) -> Result<Vec<VectorIndexQueueItem>> {
        let now = Utc::now().to_rfc3339();
        self.with_read_conn(|guard| {
            let mut stmt = guard.prepare(
                "SELECT id, target_kind, target_id, attempts, next_retry_utc, created_at_utc, target_revision
                 FROM vector_index_queue
                 WHERE next_retry_utc <= ?1
                 ORDER BY next_retry_utc ASC LIMIT ?2",
            )?;
            let rows = stmt.query_map(params![now, limit as i64], |r| {
                Ok(VectorIndexQueueItem {
                    id: r.get(0)?,
                    target_kind: r.get(1)?,
                    target_id: r.get(2)?,
                    attempts: r.get(3)?,
                    next_retry_utc: r.get(4)?,
                    created_at_utc: r.get(5)?,
                    target_revision: r.get(6)?,
                })
            })?;
            Ok(rows.filter_map(Result::ok).collect())
        })
    }

    // =========================================================================
    // V9 Sync Peer Cursors & Pending Sidecar Deletes
    // =========================================================================

    pub fn get_sync_peer_cursor(&self, device_id: &str) -> Result<i64> {
        self.with_read_conn(|guard| {
            let seq: Option<i64> = guard
                .query_row(
                    "SELECT last_seq FROM sync_peer_cursors WHERE device_id = ?1",
                    params![device_id],
                    |r| r.get(0),
                )
                .optional()?;
            Ok(seq.unwrap_or(0))
        })
    }

    pub fn set_sync_peer_cursor(&self, device_id: &str, last_seq: i64) -> Result<()> {
        let now = Utc::now().to_rfc3339();
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO sync_peer_cursors(device_id, last_seq, updated_at_utc)
                 VALUES (?1, ?2, ?3)
                 ON CONFLICT(device_id) DO UPDATE SET
                   last_seq = MAX(sync_peer_cursors.last_seq, excluded.last_seq),
                   updated_at_utc = excluded.updated_at_utc",
                params![device_id, last_seq, now],
            )?;
            Ok(())
        })
    }

    /// Monotonically increments and persists the local export sequence number under `self:<device_id>`.
    pub fn next_local_sync_seq(&self, device_id: &str) -> Result<i64> {
        let key = format!("self:{device_id}");
        let now = Utc::now().to_rfc3339();
        self.with_write_conn(|guard| {
            let tx = guard.transaction()?;
            let current: i64 = tx
                .query_row(
                    "SELECT last_seq FROM sync_peer_cursors WHERE device_id = ?1",
                    params![key],
                    |r| r.get(0),
                )
                .optional()?
                .unwrap_or(0);
            let next = current + 1;
            tx.execute(
                "INSERT INTO sync_peer_cursors(device_id, last_seq, updated_at_utc)
                 VALUES (?1, ?2, ?3)
                 ON CONFLICT(device_id) DO UPDATE SET
                   last_seq = excluded.last_seq,
                   updated_at_utc = excluded.updated_at_utc",
                params![key, next, now],
            )?;
            tx.commit()?;
            Ok(next)
        })
    }

    pub fn enqueue_pending_sidecar_delete(
        &self,
        memory_id: &str,
        content_hash: &str,
        last_error: &str,
    ) -> Result<()> {
        let now = Utc::now().to_rfc3339();
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO pending_sidecar_deletes(memory_id, content_hash, queued_at_utc, attempts, last_error)
                 VALUES (?1, ?2, ?3, 1, ?4)
                 ON CONFLICT(memory_id) DO UPDATE SET
                   content_hash = excluded.content_hash,
                   attempts = pending_sidecar_deletes.attempts + 1,
                   last_error = excluded.last_error",
                params![memory_id, content_hash, now, last_error],
            )?;
            Ok(())
        })
    }

    pub fn list_pending_sidecar_deletes(&self, limit: usize) -> Result<Vec<PendingSidecarDelete>> {
        self.with_read_conn(|guard| {
            let mut stmt = guard.prepare(
                "SELECT memory_id, content_hash, queued_at_utc, attempts, last_error
                 FROM pending_sidecar_deletes
                 ORDER BY queued_at_utc ASC LIMIT ?1",
            )?;
            let rows = stmt.query_map(params![limit as i64], |r| {
                Ok(PendingSidecarDelete {
                    memory_id: r.get(0)?,
                    content_hash: r.get(1)?,
                    queued_at_utc: r.get(2)?,
                    attempts: r.get(3)?,
                    last_error: r.get(4)?,
                })
            })?;
            Ok(rows.filter_map(Result::ok).collect())
        })
    }

    pub fn complete_pending_sidecar_delete(&self, memory_id: &str) -> Result<bool> {
        self.with_write_conn(|guard| {
            Ok(guard.execute(
                "DELETE FROM pending_sidecar_deletes WHERE memory_id = ?1",
                params![memory_id],
            )? > 0)
        })
    }

    pub fn complete_vector_index_job(
        &self,
        target_kind: &str,
        target_id: &str,
        target_revision: i32,
    ) -> Result<bool> {
        self.with_write_conn(|guard| {
            let changed = guard.execute(
                "DELETE FROM vector_index_queue
                 WHERE target_kind = ?1 AND target_id = ?2 AND target_revision = ?3",
                params![target_kind, target_id, target_revision],
            )?;
            Ok(changed > 0)
        })
    }

    pub fn fail_vector_index_job(
        &self,
        id: &str,
        max_attempts: i32,
        retry_delay_secs: i64,
    ) -> Result<bool> {
        let next_retry = (Utc::now() + Duration::seconds(retry_delay_secs.max(1))).to_rfc3339();
        self.with_write_conn(|guard| {
            let attempts: Option<i32> = guard
                .query_row(
                    "SELECT attempts FROM vector_index_queue WHERE id=?1",
                    params![id],
                    |r| r.get(0),
                )
                .optional()?;
            let Some(cur) = attempts else {
                return Ok(false);
            };
            if cur + 1 >= max_attempts {
                guard.execute("DELETE FROM vector_index_queue WHERE id=?1", params![id])?;
                Ok(false)
            } else {
                guard.execute(
                    "UPDATE vector_index_queue SET attempts=?1, next_retry_utc=?2 WHERE id=?3",
                    params![cur + 1, next_retry, id],
                )?;
                Ok(true)
            }
        })
    }

    pub fn fail_vector_index_job_for_revision(
        &self,
        id: &str,
        target_revision: i32,
        max_attempts: i32,
        retry_delay_secs: i64,
    ) -> Result<bool> {
        let next_retry = (Utc::now() + Duration::seconds(retry_delay_secs.max(1))).to_rfc3339();
        self.with_write_conn(|guard| {
            let attempts: Option<i32> = guard
                .query_row(
                    "SELECT attempts FROM vector_index_queue WHERE id=?1 AND target_revision=?2",
                    params![id, target_revision],
                    |r| r.get(0),
                )
                .optional()?;
            let Some(cur) = attempts else {
                return Ok(false);
            };
            if cur + 1 >= max_attempts {
                guard.execute(
                    "DELETE FROM vector_index_queue WHERE id=?1 AND target_revision=?2",
                    params![id, target_revision],
                )?;
                Ok(false)
            } else {
                guard.execute(
                    "UPDATE vector_index_queue SET attempts=?1, next_retry_utc=?2 WHERE id=?3 AND target_revision=?4",
                    params![cur + 1, next_retry, id, target_revision],
                )?;
                Ok(true)
            }
        })
    }

    pub fn has_migration_marker(&self, key: &str) -> Result<bool> {
        self.with_read_conn(|guard| {
            let count: i64 = guard.query_row(
                "SELECT COUNT(*) FROM migration_markers WHERE key=?1",
                params![key],
                |r| r.get(0),
            )?;
            Ok(count > 0)
        })
    }

    pub fn record_migration_marker(&self, key: &str, details: &str) -> Result<()> {
        let now = Utc::now().to_rfc3339();
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT OR REPLACE INTO migration_markers(key, completed_at_utc, details) VALUES (?1, ?2, ?3)",
                params![key, now, details],
            )?;
            Ok(())
        })
    }

    // =========================================================================
    // Tasks, Approvals, Receipts & Scratch Notes
    // =========================================================================

    pub fn upsert_task(&self, t: &AssistantTask) -> Result<()> {
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO assistant_tasks(id, title, capability_id, risk_class, state, idempotency_key, preview_text, payload_json, result_summary, error_message, created_at_utc, updated_at_utc)
                 VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9,?10,?11,?12)
                 ON CONFLICT(id) DO UPDATE SET
                   state=excluded.state, payload_json=excluded.payload_json,
                   result_summary=excluded.result_summary, error_message=excluded.error_message,
                   updated_at_utc=excluded.updated_at_utc",
                params![
                    t.id, t.title, t.capability_id, t.risk_class, t.state, t.idempotency_key,
                    t.preview_text, t.payload_json, t.result_summary, t.error_message,
                    t.created_at_utc, t.updated_at_utc
                ],
            )?;
            Ok(())
        })
    }

    pub fn get_task_by_idempotency(&self, key: &str) -> Result<Option<AssistantTask>> {
        self.with_read_conn(|guard| {
            guard
                .query_row(
                    "SELECT id, title, capability_id, risk_class, state, idempotency_key, preview_text, payload_json, result_summary, error_message, created_at_utc, updated_at_utc
                     FROM assistant_tasks WHERE idempotency_key=?1",
                    params![key],
                    map_task_row,
                )
                .optional()
                .map_err(Into::into)
        })
    }

    pub fn get_task_by_id(&self, id: &str) -> Result<Option<AssistantTask>> {
        self.with_read_conn(|guard| {
            guard
                .query_row(
                    "SELECT id, title, capability_id, risk_class, state, idempotency_key, preview_text, payload_json, result_summary, error_message, created_at_utc, updated_at_utc
                     FROM assistant_tasks WHERE id=?1",
                    params![id],
                    map_task_row,
                )
                .optional()
                .map_err(Into::into)
        })
    }

    /// Atomically claims a pending task (`state IN ('pending_approval', 'pending', 'approved')`)
    /// by transitioning it to `state = 'executing'` inside a single SQLite write transaction.
    /// Returns `Ok(Some(task))` ONLY for the single winning caller; any concurrent or repeated
    /// approval sees `changed == 0` and receives `Ok(None)`, preventing duplicate side effects!
    pub fn claim_task_for_execution(
        &self,
        task_id: &str,
        edited_payload: Option<&str>,
    ) -> Result<Option<AssistantTask>> {
        let now = Utc::now().to_rfc3339();
        self.with_write_conn(|guard| {
            let tx = guard.transaction()?;
            let changed = tx.execute(
                "UPDATE assistant_tasks
                 SET state = 'executing',
                     payload_json = COALESCE(?2, payload_json),
                     updated_at_utc = ?3
                 WHERE id = ?1 AND state IN ('pending_approval', 'pending', 'approved')",
                params![task_id, edited_payload, now],
            )?;
            if changed == 0 {
                return Ok(None);
            }
            tx.execute(
                "INSERT INTO approval_decisions(id, task_id, decision, edited_payload_json, decided_at_utc)
                 VALUES (?1, ?2, 'approved', ?3, ?4)",
                params![uuid::Uuid::new_v4().to_string(), task_id, edited_payload, now],
            )?;
            let claimed = tx.query_row(
                "SELECT id, title, capability_id, risk_class, state, idempotency_key, preview_text, payload_json, result_summary, error_message, created_at_utc, updated_at_utc
                 FROM assistant_tasks WHERE id=?1",
                params![task_id],
                map_task_row,
            )?;
            tx.commit()?;
            Ok(Some(claimed))
        })
    }

    /// Atomically commits a peer cross-device sync envelope (memories, tombstones, reminders,
    /// non-incognito threads/messages) together with the peer's monotonic `sync_peer_cursors`
    /// entry in ONE `BEGIN IMMEDIATE` SQLite transaction.
    ///
    /// Enforces in-transaction tombstone supremacy (by ID and `content_hash`), LWW freshness,
    /// and monotonic revision calculation against LIVE `memory_items` rows so a concurrent
    /// local forget or edit can never be resurrected or regressed by a stale sync plan.
    #[allow(clippy::too_many_arguments)]
    pub fn apply_sync_import_atomic(
        &self,
        peer_device_id: &str,
        peer_seq: i64,
        require_authenticated_seq: bool,
        memories_to_upsert: &[CanonicalMemoryItem],
        forget_ids: &[(String, bool, String)],
        reminders_to_upsert: &[Reminder],
        threads_to_upsert: &[ConversationThread],
        messages_to_upsert: &[ConversationMessage],
    ) -> Result<SyncImportCommitResult> {
        let peer_device_id = peer_device_id.trim();
        if peer_device_id.is_empty() {
            anyhow::bail!("Rejected sync import with empty peer_device_id");
        }
        let now = Utc::now().to_rfc3339();
        let mut had_forget = false;
        let commit_result = self.with_write_conn(|guard| {
            let tx = guard.transaction_with_behavior(TransactionBehavior::Immediate)?;

            let last_seq: i64 = tx
                .query_row(
                    "SELECT last_seq FROM sync_peer_cursors WHERE device_id = ?1",
                    params![peer_device_id],
                    |r| r.get(0),
                )
                .optional()?
                .unwrap_or(0);
            if peer_seq < 0
                || (require_authenticated_seq && peer_seq < 1)
                || (last_seq > 0 && peer_seq <= last_seq)
            {
                anyhow::bail!(
                    "Replayed/downgraded sync envelope rejected for '{peer_device_id}': seq {peer_seq} (last_seq={last_seq}, e2ee_strict={require_authenticated_seq})"
                );
            }

            let mut applied_tombstones = 0usize;
            for (id, prevent_relearn, incoming_hash) in forget_ids {
                if forget_memory_item_in_tx_with_hash(
                    &tx,
                    id,
                    *prevent_relearn,
                    incoming_hash,
                    &now,
                )? {
                    had_forget = true;
                    applied_tombstones += 1;
                }
            }

            let mut applied_memories = Vec::new();
            let mut skipped_tombstoned_memories = 0usize;

            for item in memories_to_upsert {
                // In-tx defense-in-depth: never accept L3 Vault secrets through sync (including tombstones).
                let incoming_tier = MemorySensitivityTier::parse(&item.sensitivity_tier);
                if incoming_tier == MemorySensitivityTier::L3VaultSecret {
                    continue;
                }

                let live: Option<LiveMemoryRow> = tx
                    .query_row(
                        "SELECT status, prevent_relearn, revision, content, is_encrypted, content_hash, search_summary, updated_at_utc, sensitivity_tier
                         FROM memory_items WHERE id = ?1",
                        params![item.id],
                        |r| {
                            Ok(LiveMemoryRow {
                                status: r.get(0)?,
                                prevent_relearn: r.get::<_, i32>(1)? != 0,
                                revision: r.get(2)?,
                                content: r.get(3)?,
                                is_encrypted: r.get::<_, i32>(4)? != 0,
                                content_hash: r.get(5)?,
                                search_summary: r.get(6)?,
                                updated_at_utc: r.get(7)?,
                                sensitivity_tier: r.get(8)?,
                            })
                        },
                    )
                    .optional()?;

                let is_incoming_tombstone =
                    item.status.eq_ignore_ascii_case("forgotten") || item.prevent_relearn;
                if is_incoming_tombstone {
                    if let Some(live_row) = live {
                        let effective_prevent = live_row.prevent_relearn || item.prevent_relearn;
                        if !live_row.status.eq_ignore_ascii_case("forgotten") {
                            if forget_memory_item_in_tx_with_hash(
                                &tx,
                                &item.id,
                                effective_prevent,
                                &item.content_hash,
                                &now,
                            )? {
                                had_forget = true;
                                applied_tombstones += 1;
                            }
                        } else if effective_prevent
                            && (!live_row.prevent_relearn
                                || (live_row.content_hash.trim().is_empty()
                                    && !item.content_hash.trim().is_empty()))
                        {
                            let effective_hash = if !live_row.content_hash.trim().is_empty() {
                                live_row.content_hash.trim()
                            } else {
                                item.content_hash.trim()
                            };
                            tx.execute(
                                "UPDATE memory_items
                                 SET prevent_relearn = 1,
                                     content_hash = CASE WHEN content_hash = '' THEN ?2 ELSE content_hash END,
                                     updated_at_utc = ?3,
                                     revision = revision + 1
                                 WHERE id = ?1",
                                params![item.id, effective_hash, now],
                            )?;
                            tx.execute(
                                "INSERT INTO pending_sidecar_deletes(memory_id, content_hash, queued_at_utc, attempts, last_error)
                                 VALUES (?1, ?2, ?3, 0, '')
                                 ON CONFLICT(memory_id) DO UPDATE SET
                                   content_hash = CASE WHEN excluded.content_hash != '' THEN excluded.content_hash ELSE pending_sidecar_deletes.content_hash END,
                                   queued_at_utc = excluded.queued_at_utc",
                                params![item.id, effective_hash, now],
                            )?;
                            had_forget = true;
                            applied_tombstones += 1;
                        }
                    } else {
                        let sidecar_hash = item.content_hash.trim().to_string();
                        let mut tomb = item.clone();
                        tomb.status = "forgotten".to_string();
                        tomb.revision = tomb.revision.max(1);
                        if !tomb.prevent_relearn {
                            tomb.content_hash.clear();
                        }
                        if upsert_memory_item_in_tx(&tx, &tomb)? {
                            tx.execute(
                                "INSERT INTO pending_sidecar_deletes(memory_id, content_hash, queued_at_utc, attempts, last_error)
                                 VALUES (?1, ?2, ?3, 0, '')
                                 ON CONFLICT(memory_id) DO UPDATE SET
                                   content_hash = CASE WHEN excluded.content_hash != '' THEN excluded.content_hash ELSE pending_sidecar_deletes.content_hash END,
                                   queued_at_utc = excluded.queued_at_utc",
                                params![tomb.id, sidecar_hash, now],
                            )?;
                            had_forget = true;
                            applied_tombstones += 1;
                        }
                    }
                    continue;
                }

                // In-tx Tombstone Supremacy #1: never resurrect a live forgotten/prevent_relearn row by ID.
                if let Some(ref live_row) = live {
                    if live_row.status.eq_ignore_ascii_case("forgotten") || live_row.prevent_relearn {
                        skipped_tombstoned_memories += 1;
                        continue;
                    }
                }

                // In-tx Tombstone Supremacy #2: never resurrect content blocked by any live prevent_relearn tombstone.
                let effective_hash = if !item.content_hash.trim().is_empty() {
                    item.content_hash.trim().to_string()
                } else if !item.is_encrypted {
                    compute_normalized_content_hash(&item.content)
                } else {
                    String::new()
                };
                if !effective_hash.is_empty() {
                    let blocked_by_hash: bool = tx
                        .query_row(
                            "SELECT 1 FROM memory_items
                             WHERE status = 'forgotten' AND prevent_relearn = 1
                               AND LOWER(content_hash) = LOWER(?1)
                             LIMIT 1",
                            params![effective_hash],
                            |_| Ok(true),
                        )
                        .optional()?
                        .unwrap_or(false);
                    if blocked_by_hash {
                        skipped_tombstoned_memories += 1;
                        continue;
                    }
                }

                // In-tx LWW freshness & monotonic revision against LIVE row.
                let incoming_rev = item.revision.max(1);
                let (changed, effective_rev) = if let Some(ref live_row) = live {
                    if !is_remote_memory_newer_in_tx(
                        &item.updated_at_utc,
                        incoming_rev,
                        &live_row.updated_at_utc,
                        live_row.revision,
                    ) {
                        continue;
                    }
                    let live_tier = MemorySensitivityTier::parse(&live_row.sensitivity_tier);
                    let changed = !live_row.status.eq_ignore_ascii_case(&item.status)
                        || live_tier != incoming_tier
                        || !live_row.content_hash.eq_ignore_ascii_case(&effective_hash)
                        || (!live_row.is_encrypted
                            && !item.is_encrypted
                            && live_row.content != item.content)
                        || (live_row.is_encrypted != item.is_encrypted)
                        || (!item.search_summary.is_empty()
                            && live_row.search_summary != item.search_summary);
                    let base_rev = live_row.revision.max(incoming_rev);
                    let rev = if changed { base_rev + 1 } else { base_rev };
                    (changed, rev)
                } else {
                    (true, incoming_rev)
                };

                let mut effective = item.clone();
                effective.revision = effective_rev;
                if effective.content_hash.trim().is_empty() && !effective_hash.is_empty() {
                    effective.content_hash = effective_hash;
                }

                if changed || !effective.status.eq_ignore_ascii_case("active") {
                    tx.execute(
                        "DELETE FROM memory_vectors WHERE memory_id = ?1",
                        params![effective.id],
                    )?;
                }
                if !effective.status.eq_ignore_ascii_case("active") {
                    tx.execute(
                        "DELETE FROM vector_index_queue
                         WHERE target_kind = 'memory' AND target_id = ?1",
                        params![effective.id],
                    )?;
                } else {
                    tx.execute(
                        "DELETE FROM vector_index_queue
                         WHERE target_kind = 'memory' AND target_id = ?1 AND target_revision < ?2",
                        params![effective.id, effective.revision],
                    )?;
                }

                if upsert_memory_item_in_tx(&tx, &effective)? {
                    applied_memories.push(effective);
                }
            }

            for r in reminders_to_upsert {
                tx.execute(
                    "INSERT INTO reminders (id, title, notes, due_at_utc, recurrence, status, snoozed_until_utc, source, created_at_utc, updated_at_utc)
                     VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)
                     ON CONFLICT(id) DO UPDATE SET
                       title=excluded.title, notes=excluded.notes, due_at_utc=excluded.due_at_utc,
                       recurrence=excluded.recurrence, status=excluded.status,
                       snoozed_until_utc=excluded.snoozed_until_utc, source=excluded.source,
                       updated_at_utc=excluded.updated_at_utc",
                    params![
                        r.id, r.title, r.notes, r.due_at_utc, r.recurrence, r.status,
                        r.snoozed_until_utc, r.source, r.created_at_utc, r.updated_at_utc
                    ],
                )?;
            }

            for t in threads_to_upsert {
                if t.is_incognito {
                    continue;
                }
                let local_incog: bool = tx
                    .query_row(
                        "SELECT is_incognito FROM conversation_threads WHERE id = ?1",
                        params![t.id],
                        |r| Ok(r.get::<_, i32>(0)? != 0),
                    )
                    .optional()?
                    .unwrap_or(false);
                if local_incog {
                    continue;
                }
                tx.execute(
                    "INSERT INTO conversation_threads(id, title, is_pinned, is_incognito, created_at_utc, updated_at_utc)
                     VALUES (?1, ?2, ?3, 0, ?4, ?5)
                     ON CONFLICT(id) DO UPDATE SET
                       title = excluded.title,
                       is_pinned = excluded.is_pinned,
                       updated_at_utc = excluded.updated_at_utc
                     WHERE conversation_threads.is_incognito = 0",
                    params![t.id, t.title, i32::from(t.is_pinned), t.created_at_utc, t.updated_at_utc],
                )?;
            }

            let mut msg_inserted = 0usize;
            for m in messages_to_upsert {
                if m.is_incognito {
                    continue;
                }
                let thread_incog: Option<bool> = tx
                    .query_row(
                        "SELECT is_incognito FROM conversation_threads WHERE id = ?1",
                        params![m.thread_id],
                        |r| Ok(r.get::<_, i32>(0)? != 0),
                    )
                    .optional()?;
                if thread_incog == Some(true) {
                    continue;
                }
                if thread_incog.is_none() {
                    tx.execute(
                        "INSERT OR IGNORE INTO conversation_threads(id, title, is_pinned, is_incognito, created_at_utc, updated_at_utc)
                         VALUES (?1, 'Conversation', 0, 0, ?2, ?2)",
                        params![m.thread_id, m.created_at_utc],
                    )?;
                }
                let changed = tx.execute(
                    "INSERT OR IGNORE INTO conversation_messages(
                         id, thread_id, role, content, llm_safe_content, is_incognito, evidence_tainted,
                         provider_label, latency_ms, citations_json, created_at_utc
                     ) VALUES (?1, ?2, ?3, ?4, ?5, 0, NULL, ?6, ?7, ?8, ?9)",
                    params![
                        m.id,
                        m.thread_id,
                        m.role,
                        m.content,
                        m.llm_safe_content,
                        m.provider_label,
                        m.latency_ms,
                        m.citations_json,
                        m.created_at_utc
                    ],
                )?;
                if changed > 0 {
                    msg_inserted += 1;
                }
            }

            if peer_seq > 0 {
                tx.execute(
                    "INSERT INTO sync_peer_cursors(device_id, last_seq, updated_at_utc)
                     VALUES (?1, ?2, ?3)
                     ON CONFLICT(device_id) DO UPDATE SET
                       last_seq = MAX(sync_peer_cursors.last_seq, excluded.last_seq),
                       updated_at_utc = excluded.updated_at_utc",
                    params![peer_device_id, peer_seq, now],
                )?;
            }

            tx.commit()?;
            Ok(SyncImportCommitResult {
                applied_memories,
                applied_tombstones,
                skipped_tombstoned_memories,
                inserted_messages: msg_inserted,
            })
        })?;

        if had_forget {
            let _ = self.wal_checkpoint_truncate();
        }
        Ok(commit_result)
    }

    pub fn list_tasks(&self, state_filter: Option<&str>) -> Result<Vec<AssistantTask>> {
        self.with_read_conn(|guard| {
            if let Some(st) = state_filter {
                let mut stmt = guard.prepare(
                    "SELECT id, title, capability_id, risk_class, state, idempotency_key, preview_text, payload_json, result_summary, error_message, created_at_utc, updated_at_utc
                     FROM assistant_tasks WHERE state=?1 ORDER BY updated_at_utc DESC LIMIT 100",
                )?;
                let rows = stmt.query_map(params![st], map_task_row)?;
                Ok(rows.filter_map(Result::ok).collect())
            } else {
                let mut stmt = guard.prepare(
                    "SELECT id, title, capability_id, risk_class, state, idempotency_key, preview_text, payload_json, result_summary, error_message, created_at_utc, updated_at_utc
                     FROM assistant_tasks ORDER BY updated_at_utc DESC LIMIT 100",
                )?;
                let rows = stmt.query_map([], map_task_row)?;
                Ok(rows.filter_map(Result::ok).collect())
            }
        })
    }

    pub fn record_approval_decision(
        &self,
        task_id: &str,
        decision: &str,
        edited_payload: Option<&str>,
    ) -> Result<()> {
        let id = uuid::Uuid::new_v4().to_string();
        let now = Utc::now().to_rfc3339();
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO approval_decisions(id, task_id, decision, edited_payload_json, decided_at_utc)
                 VALUES (?1,?2,?3,?4,?5)",
                params![id, task_id, decision, edited_payload, now],
            )?;
            Ok(())
        })
    }

    pub fn insert_receipt(&self, r: &ExecutionReceipt) -> Result<()> {
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO execution_receipts(id, task_id, capability_id, summary, affected_resource, undo_payload_json, can_undo, undone_at_utc, executed_at_utc)
                 VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9)",
                params![
                    r.id, r.task_id, r.capability_id, r.summary, r.affected_resource,
                    r.undo_payload_json, i32::from(r.can_undo), r.undone_at_utc, r.executed_at_utc
                ],
            )?;
            Ok(())
        })
    }

    pub fn list_receipts(&self, limit: usize) -> Result<Vec<ExecutionReceipt>> {
        self.with_read_conn(|guard| {
            let mut stmt = guard.prepare(
                "SELECT id, task_id, capability_id, summary, affected_resource, undo_payload_json, can_undo, undone_at_utc, executed_at_utc
                 FROM execution_receipts ORDER BY executed_at_utc DESC LIMIT ?1",
            )?;
            let rows = stmt.query_map(params![limit as i64], |r| {
                Ok(ExecutionReceipt {
                    id: r.get(0)?,
                    task_id: r.get(1)?,
                    capability_id: r.get(2)?,
                    summary: r.get(3)?,
                    affected_resource: r.get(4)?,
                    undo_payload_json: r.get(5)?,
                    can_undo: r.get::<_, i32>(6)? != 0,
                    undone_at_utc: r.get(7)?,
                    executed_at_utc: r.get(8)?,
                })
            })?;
            Ok(rows.filter_map(Result::ok).collect())
        })
    }

    pub fn mark_receipt_undone(&self, receipt_id: &str) -> Result<bool> {
        let now = Utc::now().to_rfc3339();
        self.with_write_conn(|guard| {
            Ok(guard.execute(
                "UPDATE execution_receipts SET can_undo=0, undone_at_utc=?1 WHERE id=?2",
                params![now, receipt_id],
            )? > 0)
        })
    }

    pub fn upsert_scratch_note(&self, note: &ScratchNote, content: &str) -> Result<i32> {
        let now = Utc::now().to_rfc3339();
        self.with_write_conn(|guard| {
            let tx = guard.transaction()?;
            let existing_ver: Option<(String, i32)> = tx
                .query_row(
                    "SELECT note_id, current_version FROM scratch_notes WHERE slug=?1",
                    params![note.slug],
                    |r| Ok((r.get(0)?, r.get(1)?)),
                )
                .optional()?;
            let (note_id, next_ver) = match existing_ver {
                Some((eid, ver)) => {
                    let nv = ver + 1;
                    tx.execute(
                        "UPDATE scratch_notes SET title=?1, relative_path=?2, current_version=?3, updated_at_utc=?4 WHERE note_id=?5",
                        params![note.title, note.relative_path, nv, now, eid],
                    )?;
                    (eid, nv)
                }
                None => {
                    tx.execute(
                        "INSERT INTO scratch_notes(note_id, slug, title, relative_path, current_version, updated_at_utc)
                         VALUES (?1,?2,?3,?4,1,?5)",
                        params![note.note_id, note.slug, note.title, note.relative_path, now],
                    )?;
                    (note.note_id.clone(), 1)
                }
            };
            tx.execute(
                "INSERT INTO scratch_note_versions(id, note_id, version, content, created_at_utc) VALUES (?1,?2,?3,?4,?5)",
                params![uuid::Uuid::new_v4().to_string(), note_id, next_ver, content, now],
            )?;
            tx.commit()?;
            Ok(next_ver)
        })
    }

    pub fn list_scratch_notes(&self) -> Result<Vec<ScratchNote>> {
        self.with_read_conn(|guard| {
            let mut stmt = guard.prepare(
                "SELECT note_id, slug, title, relative_path, current_version, updated_at_utc
                 FROM scratch_notes ORDER BY updated_at_utc DESC",
            )?;
            let rows = stmt.query_map([], |r| {
                Ok(ScratchNote {
                    note_id: r.get(0)?,
                    slug: r.get(1)?,
                    title: r.get(2)?,
                    relative_path: r.get(3)?,
                    current_version: r.get(4)?,
                    updated_at_utc: r.get(5)?,
                })
            })?;
            Ok(rows.filter_map(Result::ok).collect())
        })
    }

    // =========================================================================
    // Conversations & Compactions
    // =========================================================================

    pub fn upsert_thread(&self, t: &ConversationThread) -> Result<()> {
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO conversation_threads(id, title, is_pinned, is_incognito, created_at_utc, updated_at_utc)
                 VALUES (?1,?2,?3,?4,?5,?6)
                 ON CONFLICT(id) DO UPDATE SET title=excluded.title, is_pinned=excluded.is_pinned, is_incognito=excluded.is_incognito, updated_at_utc=excluded.updated_at_utc",
                params![t.id, t.title, i32::from(t.is_pinned), i32::from(t.is_incognito), t.created_at_utc, t.updated_at_utc],
            )?;
            Ok(())
        })
    }

    pub fn get_thread(&self, id: &str) -> Result<Option<ConversationThread>> {
        self.with_read_conn(|guard| {
            guard
                .query_row(
                    "SELECT id, title, is_pinned, is_incognito, created_at_utc, updated_at_utc
                     FROM conversation_threads WHERE id=?1",
                    params![id],
                    |r| {
                        Ok(ConversationThread {
                            id: r.get(0)?,
                            title: r.get(1)?,
                            is_pinned: r.get::<_, i32>(2)? != 0,
                            is_incognito: r.get::<_, i32>(3)? != 0,
                            created_at_utc: r.get(4)?,
                            updated_at_utc: r.get(5)?,
                        })
                    },
                )
                .optional()
                .map_err(Into::into)
        })
    }

    pub fn set_thread_incognito(&self, thread_id: &str, is_incognito: bool) -> Result<()> {
        let now = Utc::now().to_rfc3339();
        self.with_write_conn(|guard| {
            let tx = guard.transaction()?;
            tx.execute(
                "INSERT OR IGNORE INTO conversation_threads(id, title, is_pinned, is_incognito, created_at_utc, updated_at_utc)
                 VALUES (?1, 'Conversation', 0, ?2, ?3, ?3)",
                params![thread_id, i32::from(is_incognito), now],
            )?;
            tx.execute(
                "UPDATE conversation_threads SET is_incognito=?1, updated_at_utc=?2 WHERE id=?3",
                params![i32::from(is_incognito), now, thread_id],
            )?;
            tx.commit()?;
            Ok(())
        })
    }

    pub fn list_threads(&self) -> Result<Vec<ConversationThread>> {
        self.with_read_conn(|guard| {
            let mut stmt = guard.prepare(
                "SELECT id, title, is_pinned, is_incognito, created_at_utc, updated_at_utc
                 FROM conversation_threads ORDER BY is_pinned DESC, updated_at_utc DESC",
            )?;
            let rows = stmt.query_map([], |r| {
                Ok(ConversationThread {
                    id: r.get(0)?,
                    title: r.get(1)?,
                    is_pinned: r.get::<_, i32>(2)? != 0,
                    is_incognito: r.get::<_, i32>(3)? != 0,
                    created_at_utc: r.get(4)?,
                    updated_at_utc: r.get(5)?,
                })
            })?;
            Ok(rows.filter_map(Result::ok).collect())
        })
    }

    pub fn delete_thread(&self, id: &str) -> Result<bool> {
        self.with_write_conn(|guard| {
            Ok(guard.execute("DELETE FROM conversation_threads WHERE id=?1", params![id])? > 0)
        })
    }

    pub fn append_message(&self, m: &ConversationMessage) -> Result<()> {
        self.with_write_conn(|guard| {
            let tx = guard.transaction_with_behavior(TransactionBehavior::Immediate)?;
            tx.execute(
                "INSERT OR IGNORE INTO conversation_threads(id, title, is_pinned, is_incognito, created_at_utc, updated_at_utc)
                 VALUES (?1, 'Conversation', 0, 0, ?2, ?2)",
                params![m.thread_id, m.created_at_utc],
            )?;
            let thread_is_incognito: bool = tx
                .query_row(
                    "SELECT is_incognito FROM conversation_threads WHERE id = ?1",
                    params![m.thread_id],
                    |r| Ok(r.get::<_, i32>(0)? != 0),
                )
                .optional()?
                .unwrap_or(false);
            let stamped_incognito = m.is_incognito || thread_is_incognito;
            let tainted_int: Option<i32> = m.evidence_tainted.map(i32::from);
            tx.execute(
                "INSERT INTO conversation_messages(
                     id, thread_id, role, content, llm_safe_content, is_incognito, evidence_tainted,
                     provider_label, latency_ms, citations_json, created_at_utc
                 ) VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9,?10,?11)",
                params![
                    m.id,
                    m.thread_id,
                    m.role,
                    m.content,
                    m.llm_safe_content,
                    i32::from(stamped_incognito),
                    tainted_int,
                    m.provider_label,
                    m.latency_ms,
                    m.citations_json,
                    m.created_at_utc
                ],
            )?;
            tx.execute(
                "UPDATE conversation_threads SET updated_at_utc=?1 WHERE id=?2",
                params![m.created_at_utc, m.thread_id],
            )?;
            tx.commit()?;
            Ok(())
        })
    }

    pub fn list_messages(&self, thread_id: &str) -> Result<Vec<ConversationMessage>> {
        self.with_read_conn(|guard| {
            let mut stmt = guard.prepare(
                "SELECT id, thread_id, role, content, llm_safe_content, is_incognito, evidence_tainted, provider_label, latency_ms, citations_json, created_at_utc
                 FROM conversation_messages WHERE thread_id=?1 ORDER BY created_at_utc ASC",
            )?;
            let rows = stmt.query_map(params![thread_id], |r| {
                Ok(ConversationMessage {
                    id: r.get(0)?,
                    thread_id: r.get(1)?,
                    role: r.get(2)?,
                    content: r.get(3)?,
                    llm_safe_content: r.get(4)?,
                    is_incognito: r.get::<_, i32>(5)? != 0,
                    evidence_tainted: r.get::<_, Option<i32>>(6)?.map(|v| v != 0),
                    provider_label: r.get(7)?,
                    latency_ms: r.get(8)?,
                    citations_json: r.get(9)?,
                    created_at_utc: r.get(10)?,
                })
            })?;
            Ok(rows.filter_map(Result::ok).collect())
        })
    }

    pub fn upsert_thread_compaction(&self, c: &ThreadCompaction) -> Result<()> {
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO thread_compactions(thread_id, compacted_up_to_message_id, summary_json, summary_markdown, original_token_estimate, compacted_token_estimate, compaction_count, updated_at_utc)
                 VALUES (?1,?2,?3,?4,?5,?6,?7,?8)
                 ON CONFLICT(thread_id) DO UPDATE SET
                   compacted_up_to_message_id=excluded.compacted_up_to_message_id,
                   summary_json=excluded.summary_json,
                   summary_markdown=excluded.summary_markdown,
                   original_token_estimate=excluded.original_token_estimate,
                   compacted_token_estimate=excluded.compacted_token_estimate,
                   compaction_count=excluded.compaction_count,
                   updated_at_utc=excluded.updated_at_utc",
                params![
                    c.thread_id, c.compacted_up_to_message_id, c.summary_json, c.summary_markdown,
                    c.original_token_estimate, c.compacted_token_estimate, c.compaction_count, c.updated_at_utc
                ],
            )?;
            Ok(())
        })
    }

    pub fn get_thread_compaction(&self, thread_id: &str) -> Result<Option<ThreadCompaction>> {
        self.with_read_conn(|guard| {
            guard
                .query_row(
                    "SELECT thread_id, compacted_up_to_message_id, summary_json, summary_markdown, original_token_estimate, compacted_token_estimate, compaction_count, updated_at_utc
                     FROM thread_compactions WHERE thread_id=?1",
                    params![thread_id],
                    |r| {
                        Ok(ThreadCompaction {
                            thread_id: r.get(0)?,
                            compacted_up_to_message_id: r.get(1)?,
                            summary_json: r.get(2)?,
                            summary_markdown: r.get(3)?,
                            original_token_estimate: r.get(4)?,
                            compacted_token_estimate: r.get(5)?,
                            compaction_count: r.get(6)?,
                            updated_at_utc: r.get(7)?,
                        })
                    },
                )
                .optional()
                .map_err(Into::into)
        })
    }

    // =========================================================================
    // Knowledge Base, Connectors, MCP Pins, Automations, Activity, Usage, Audit
    // =========================================================================

    pub fn upsert_connector_source(&self, s: &ConnectorSource) -> Result<()> {
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO connector_sources(id, kind, source_path, display_name, enabled, last_synced_utc, item_count)
                 VALUES (?1,?2,?3,?4,?5,?6,?7)
                 ON CONFLICT(source_path) DO UPDATE SET
                   display_name=excluded.display_name, enabled=excluded.enabled,
                   last_synced_utc=excluded.last_synced_utc, item_count=excluded.item_count",
                params![s.id, s.kind, s.source_path, s.display_name, i32::from(s.enabled), s.last_synced_utc, s.item_count],
            )?;
            Ok(())
        })
    }

    pub fn get_connector_source_by_path(
        &self,
        source_path: &str,
    ) -> Result<Option<ConnectorSource>> {
        self.with_read_conn(|guard| {
            guard
                .query_row(
                    "SELECT id, kind, source_path, display_name, enabled, last_synced_utc, item_count
                     FROM connector_sources WHERE source_path=?1",
                    params![source_path],
                    |r| {
                        Ok(ConnectorSource {
                            id: r.get(0)?,
                            kind: r.get(1)?,
                            source_path: r.get(2)?,
                            display_name: r.get(3)?,
                            enabled: r.get::<_, i32>(4)? != 0,
                            last_synced_utc: r.get(5)?,
                            item_count: r.get(6)?,
                        })
                    },
                )
                .optional()
                .map_err(Into::into)
        })
    }

    pub fn list_connector_sources(&self) -> Result<Vec<ConnectorSource>> {
        self.with_read_conn(|guard| {
            let mut stmt = guard.prepare(
                "SELECT id, kind, source_path, display_name, enabled, last_synced_utc, item_count
                 FROM connector_sources ORDER BY last_synced_utc DESC, display_name ASC",
            )?;
            let rows = stmt.query_map([], |r| {
                Ok(ConnectorSource {
                    id: r.get(0)?,
                    kind: r.get(1)?,
                    source_path: r.get(2)?,
                    display_name: r.get(3)?,
                    enabled: r.get::<_, i32>(4)? != 0,
                    last_synced_utc: r.get(5)?,
                    item_count: r.get(6)?,
                })
            })?;
            Ok(rows.filter_map(Result::ok).collect())
        })
    }

    pub fn delete_connector_source(&self, id: &str) -> Result<bool> {
        self.with_write_conn(|guard| {
            let tx = guard.transaction()?;
            tx.execute(
                "DELETE FROM connector_items WHERE source_id=?1",
                params![id],
            )?;
            let deleted = tx.execute("DELETE FROM connector_sources WHERE id=?1", params![id])?;
            tx.commit()?;
            Ok(deleted > 0)
        })
    }

    pub fn upsert_connector_item(&self, item: &ConnectorItem) -> Result<()> {
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO connector_items(id, source_id, external_uid, kind, title, sender, location, timestamp_utc, preview_text, redacted_count, updated_at_utc)
                 VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9,?10,?11)
                 ON CONFLICT(source_id, external_uid) DO UPDATE SET
                   title=excluded.title, sender=excluded.sender, location=excluded.location,
                   timestamp_utc=excluded.timestamp_utc, preview_text=excluded.preview_text,
                   redacted_count=excluded.redacted_count, updated_at_utc=excluded.updated_at_utc",
                params![
                    item.id, item.source_id, item.external_uid, item.kind, item.title, item.sender,
                    item.location, item.timestamp_utc, item.preview_text, item.redacted_count, item.updated_at_utc
                ],
            )?;
            Ok(())
        })
    }

    pub fn list_connector_items(
        &self,
        kind_filter: Option<&str>,
        limit: usize,
    ) -> Result<Vec<ConnectorItem>> {
        self.with_read_conn(|guard| {
            if let Some(kind) = kind_filter {
                let mut stmt = guard.prepare(
                    "SELECT id, source_id, external_uid, kind, title, sender, location, timestamp_utc, preview_text, redacted_count, updated_at_utc
                     FROM connector_items WHERE kind=?1 ORDER BY timestamp_utc DESC LIMIT ?2",
                )?;
                let rows = stmt.query_map(params![kind, limit as i64], map_connector_item)?;
                Ok(rows.filter_map(Result::ok).collect())
            } else {
                let mut stmt = guard.prepare(
                    "SELECT id, source_id, external_uid, kind, title, sender, location, timestamp_utc, preview_text, redacted_count, updated_at_utc
                     FROM connector_items ORDER BY timestamp_utc DESC LIMIT ?1",
                )?;
                let rows = stmt.query_map(params![limit as i64], map_connector_item)?;
                Ok(rows.filter_map(Result::ok).collect())
            }
        })
    }

    pub fn upsert_mcp_tool_pin(&self, pin: &McpToolPin) -> Result<()> {
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO mcp_tool_pins(server_id, tool_name, schema_sha256, policy_mode, pinned_at_utc)
                 VALUES (?1,?2,?3,?4,?5)
                 ON CONFLICT(server_id, tool_name) DO UPDATE SET
                   schema_sha256=excluded.schema_sha256, policy_mode=excluded.policy_mode, pinned_at_utc=excluded.pinned_at_utc",
                params![pin.server_id, pin.tool_name, pin.schema_sha256, pin.policy_mode, pin.pinned_at_utc],
            )?;
            Ok(())
        })
    }

    pub fn get_mcp_tool_pin(&self, server_id: &str, tool_name: &str) -> Result<Option<McpToolPin>> {
        self.with_read_conn(|guard| {
            guard
                .query_row(
                    "SELECT server_id, tool_name, schema_sha256, policy_mode, pinned_at_utc
                     FROM mcp_tool_pins WHERE server_id=?1 AND tool_name=?2",
                    params![server_id, tool_name],
                    |r| {
                        Ok(McpToolPin {
                            server_id: r.get(0)?,
                            tool_name: r.get(1)?,
                            schema_sha256: r.get(2)?,
                            policy_mode: r.get(3)?,
                            pinned_at_utc: r.get(4)?,
                        })
                    },
                )
                .optional()
                .map_err(Into::into)
        })
    }

    pub fn upsert_automation_rule(&self, rule: &AutomationRule) -> Result<()> {
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO automation_rules(id, name, trigger_kind, schedule_expr, target_path, action_kind, action_payload, enabled, last_run_utc, created_at_utc)
                 VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9,?10)
                 ON CONFLICT(id) DO UPDATE SET
                   name=excluded.name, trigger_kind=excluded.trigger_kind, schedule_expr=excluded.schedule_expr,
                   target_path=excluded.target_path, action_kind=excluded.action_kind,
                   action_payload=excluded.action_payload, enabled=excluded.enabled, last_run_utc=excluded.last_run_utc",
                params![
                    rule.id, rule.name, rule.trigger_kind, rule.schedule_expr, rule.target_path,
                    rule.action_kind, rule.action_payload, i32::from(rule.enabled), rule.last_run_utc, rule.created_at_utc
                ],
            )?;
            Ok(())
        })
    }

    pub fn list_automation_rules(&self) -> Result<Vec<AutomationRule>> {
        self.with_read_conn(|guard| {
            let mut stmt = guard.prepare(
                "SELECT id, name, trigger_kind, schedule_expr, target_path, action_kind, action_payload, enabled, last_run_utc, created_at_utc
                 FROM automation_rules ORDER BY created_at_utc DESC",
            )?;
            let rows = stmt.query_map([], |r| {
                Ok(AutomationRule {
                    id: r.get(0)?,
                    name: r.get(1)?,
                    trigger_kind: r.get(2)?,
                    schedule_expr: r.get(3)?,
                    target_path: r.get(4)?,
                    action_kind: r.get(5)?,
                    action_payload: r.get(6)?,
                    enabled: r.get::<_, i32>(7)? != 0,
                    last_run_utc: r.get(8)?,
                    created_at_utc: r.get(9)?,
                })
            })?;
            Ok(rows.filter_map(Result::ok).collect())
        })
    }

    pub fn upsert_activity_session(&self, s: &ActivitySession) -> Result<()> {
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO activity_sessions(id, started_at_utc, ended_at_utc, process_name, window_title, category, duration_seconds)
                 VALUES (?1,?2,?3,?4,?5,?6,?7)
                 ON CONFLICT(id) DO UPDATE SET
                   ended_at_utc=excluded.ended_at_utc, window_title=excluded.window_title,
                   category=excluded.category, duration_seconds=excluded.duration_seconds",
                params![s.id, s.started_at_utc, s.ended_at_utc, s.process_name, s.window_title, s.category, s.duration_seconds],
            )?;
            Ok(())
        })
    }

    pub fn list_recent_activity_sessions(&self, limit: usize) -> Result<Vec<ActivitySession>> {
        self.with_read_conn(|guard| {
            let mut stmt = guard.prepare(
                "SELECT id, started_at_utc, ended_at_utc, process_name, window_title, category, duration_seconds
                 FROM activity_sessions ORDER BY ended_at_utc DESC LIMIT ?1",
            )?;
            let rows = stmt.query_map(params![limit as i64], |r| {
                Ok(ActivitySession {
                    id: r.get(0)?,
                    started_at_utc: r.get(1)?,
                    ended_at_utc: r.get(2)?,
                    process_name: r.get(3)?,
                    window_title: r.get(4)?,
                    category: r.get(5)?,
                    duration_seconds: r.get(6)?,
                })
            })?;
            Ok(rows.filter_map(Result::ok).collect())
        })
    }

    #[allow(clippy::too_many_arguments)]
    pub fn record_llm_usage(
        &self,
        provider: &str,
        model: &str,
        operation: &str,
        prompt_tokens: i64,
        completion_tokens: i64,
        cached_tokens: i64,
        latency_ms: i64,
        estimated_cost_usd: f64,
    ) -> Result<()> {
        let now = Utc::now().to_rfc3339();
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO llm_usage_ledger(created_at_utc, provider, model, operation, prompt_tokens, completion_tokens, cached_tokens, latency_ms, estimated_cost_usd)
                 VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9)",
                params![now, provider, model, operation, prompt_tokens, completion_tokens, cached_tokens, latency_ms, estimated_cost_usd],
            )?;
            Ok(())
        })
    }

    pub fn append_audit_log(
        &self,
        category: &str,
        action: &str,
        outcome: &str,
        details: &str,
    ) -> Result<()> {
        let now = Utc::now().to_rfc3339();
        self.with_write_conn(|guard| {
            guard.execute(
                "INSERT INTO audit_log(timestamp_utc, category, action, outcome, details) VALUES (?1,?2,?3,?4,?5)",
                params![now, category, action, outcome, details],
            )?;
            Ok(())
        })
    }

    pub fn list_audit_logs(&self, limit: usize) -> Result<Vec<AuditLogEntry>> {
        self.with_read_conn(|guard| {
            let mut stmt = guard.prepare(
                "SELECT id, timestamp_utc, category, action, outcome, details
                 FROM audit_log ORDER BY id DESC LIMIT ?1",
            )?;
            let rows = stmt.query_map(params![limit as i64], |r| {
                Ok(AuditLogEntry {
                    id: r.get(0)?,
                    timestamp_utc: r.get(1)?,
                    category: r.get(2)?,
                    action: r.get(3)?,
                    outcome: r.get(4)?,
                    details: r.get(5)?,
                })
            })?;
            Ok(rows.filter_map(Result::ok).collect())
        })
    }

    pub fn prune_audit_logs(&self, keep_latest: usize) -> Result<usize> {
        self.with_write_conn(|guard| {
            let deleted = guard.execute(
                "DELETE FROM audit_log WHERE id NOT IN (SELECT id FROM audit_log ORDER BY id DESC LIMIT ?1)",
                params![keep_latest as i64],
            )?;
            Ok(deleted)
        })
    }
}

/// Returns `true` if a memory item has expired via explicit `expires_at_utc` or non-pinned `ttl_days`.
pub fn is_memory_expired(item: &CanonicalMemoryItem, now: DateTime<Utc>) -> bool {
    is_raw_memory_expired(
        item.expires_at_utc.as_deref(),
        item.ttl_days,
        &item.created_at_utc,
        item.is_pinned,
        now,
    )
}

/// Returns `true` when a memory item is currently live & eligible for recall/scenes:
/// `status == "active"`, not superseded (`superseded_by_id` empty), not expired,
/// and within `[valid_from_utc, valid_until_utc)`.
pub fn is_memory_currently_valid(item: &CanonicalMemoryItem, now: DateTime<Utc>) -> bool {
    if item.status != "active" {
        return false;
    }
    is_raw_memory_currently_valid(
        item.expires_at_utc.as_deref(),
        item.ttl_days,
        &item.created_at_utc,
        item.is_pinned,
        &item.valid_from_utc,
        item.valid_until_utc.as_deref(),
        &item.superseded_by_id,
        now,
    )
}

#[allow(clippy::too_many_arguments)]
fn is_raw_memory_currently_valid(
    expires_at_utc: Option<&str>,
    ttl_days: Option<i32>,
    created_at_utc: &str,
    is_pinned: bool,
    valid_from_utc: &str,
    valid_until_utc: Option<&str>,
    superseded_by_id: &str,
    now: DateTime<Utc>,
) -> bool {
    if !superseded_by_id.trim().is_empty() {
        return false;
    }
    if is_raw_memory_expired(expires_at_utc, ttl_days, created_at_utc, is_pinned, now) {
        return false;
    }
    if let Some(vf) = parse_utc_in_tx(valid_from_utc) {
        if vf > now + Duration::seconds(1) {
            return false;
        }
    }
    if let Some(vu_raw) = valid_until_utc.filter(|s| !s.trim().is_empty()) {
        if let Some(vu) = parse_utc_in_tx(vu_raw) {
            if vu <= now {
                return false;
            }
        }
    }
    true
}

/// Summary of unified transactional `memory_scenes` rebuild.
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub struct SceneRebuildReport {
    pub scenes_updated: usize,
    pub scenes_deleted: usize,
    pub scenes_unchanged: usize,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum SceneWriteOutcome {
    Updated,
    Deleted,
    Unchanged,
}

fn is_raw_memory_expired(
    expires_at_utc: Option<&str>,
    ttl_days: Option<i32>,
    created_at_utc: &str,
    is_pinned: bool,
    now: DateTime<Utc>,
) -> bool {
    let expired_explicit = expires_at_utc
        .filter(|s| !s.trim().is_empty())
        .and_then(|s| DateTime::parse_from_rfc3339(s).ok())
        .map(|dt| dt.with_timezone(&Utc) <= now)
        .unwrap_or(false);
    if expired_explicit {
        return true;
    }
    if !is_pinned {
        let expired_ttl = ttl_days
            .and_then(|days| {
                DateTime::parse_from_rfc3339(created_at_utc)
                    .ok()
                    .map(|c| c.with_timezone(&Utc) + Duration::days(days as i64) <= now)
            })
            .unwrap_or(false);
        if expired_ttl {
            return true;
        }
    }
    false
}

/// Outcome of an atomic cross-device sync envelope commit.
#[derive(Debug, Default, Clone)]
pub struct SyncImportCommitResult {
    /// Non-tombstone memories actually upserted in-transaction (with their final committed `revision`).
    pub applied_memories: Vec<CanonicalMemoryItem>,
    /// Tombstones actually committed (newly forgotten, newly inserted, or upgraded weak->strong) in-transaction.
    pub applied_tombstones: usize,
    /// Non-tombstone memories skipped in-transaction because a live tombstone existed by ID or `content_hash`.
    pub skipped_tombstoned_memories: usize,
    /// Number of newly inserted conversation messages.
    pub inserted_messages: usize,
}

struct LiveMemoryRow {
    status: String,
    prevent_relearn: bool,
    revision: i32,
    content: String,
    is_encrypted: bool,
    content_hash: String,
    search_summary: String,
    updated_at_utc: String,
    sensitivity_tier: String,
}

fn parse_utc_in_tx(ts: &str) -> Option<DateTime<Utc>> {
    DateTime::parse_from_rfc3339(ts.trim())
        .ok()
        .map(|d| d.with_timezone(&Utc))
}

fn is_remote_memory_newer_in_tx(
    remote_ts: &str,
    remote_rev: i32,
    local_ts: &str,
    local_rev: i32,
) -> bool {
    match (parse_utc_in_tx(remote_ts), parse_utc_in_tx(local_ts)) {
        (Some(r), Some(l)) => r > l || (r == l && remote_rev > local_rev),
        _ => remote_ts > local_ts || (remote_ts == local_ts && remote_rev > local_rev),
    }
}

fn upsert_memory_item_in_tx(
    tx: &rusqlite::Transaction<'_>,
    item: &CanonicalMemoryItem,
) -> Result<bool> {
    let rows_changed = tx.execute(
        "INSERT INTO memory_items (
            id, category, memory_key, content, confidence, provenance, revision, status,
            prevent_relearn, expires_at_utc, created_at_utc, updated_at_utc,
            valid_from_utc, valid_until_utc, superseded_by_id, memory_type, importance,
            access_count, last_accessed_utc, entities_json,
            sensitivity_tier, scope_tags, scene_key, is_encrypted, ciphertext_blob,
            nonce_b64, tag_b64, search_summary, evidence_quote, content_hash, ttl_days,
            aad_version, stability_days, cited_used_count, is_pinned, polarity,
            speaker_source, invalidated_at_utc, last_cited_utc
         ) VALUES (
            ?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8,
            ?9, ?10, ?11, ?12,
            ?13, ?14, ?15, ?16, ?17,
            ?18, ?19, ?20,
            ?21, ?22, ?23, ?24, ?25,
            ?26, ?27, ?28, ?29, ?30, ?31,
            ?32, ?33, ?34, ?35, ?36,
            ?37, ?38, ?39
         )
         ON CONFLICT(id) DO UPDATE SET
            category=excluded.category, memory_key=excluded.memory_key, content=excluded.content,
            confidence=excluded.confidence, provenance=excluded.provenance, revision=excluded.revision,
            status=excluded.status, prevent_relearn=excluded.prevent_relearn,
            expires_at_utc=excluded.expires_at_utc, updated_at_utc=excluded.updated_at_utc,
            valid_from_utc=excluded.valid_from_utc, valid_until_utc=excluded.valid_until_utc,
            superseded_by_id=excluded.superseded_by_id, memory_type=excluded.memory_type,
            importance=excluded.importance, access_count=excluded.access_count,
            last_accessed_utc=excluded.last_accessed_utc, entities_json=excluded.entities_json,
            sensitivity_tier=excluded.sensitivity_tier, scope_tags=excluded.scope_tags,
            scene_key=excluded.scene_key, is_encrypted=excluded.is_encrypted,
            ciphertext_blob=excluded.ciphertext_blob, nonce_b64=excluded.nonce_b64,
            tag_b64=excluded.tag_b64, search_summary=excluded.search_summary,
            evidence_quote=excluded.evidence_quote, content_hash=excluded.content_hash,
            ttl_days=excluded.ttl_days, aad_version=excluded.aad_version,
            stability_days=excluded.stability_days, cited_used_count=excluded.cited_used_count,
            is_pinned=excluded.is_pinned, polarity=excluded.polarity,
            speaker_source=excluded.speaker_source, invalidated_at_utc=excluded.invalidated_at_utc,
            last_cited_utc=excluded.last_cited_utc
         WHERE memory_items.status != 'forgotten' OR excluded.status = 'forgotten'",
        params![
            item.id,
            item.category,
            item.memory_key,
            item.content,
            item.confidence,
            item.provenance,
            item.revision,
            item.status,
            i32::from(item.prevent_relearn),
            item.expires_at_utc,
            item.created_at_utc,
            item.updated_at_utc,
            item.valid_from_utc,
            item.valid_until_utc,
            item.superseded_by_id,
            item.memory_type,
            item.importance,
            item.access_count,
            item.last_accessed_utc,
            item.entities_json,
            item.sensitivity_tier,
            item.scope_tags,
            item.scene_key,
            i32::from(item.is_encrypted),
            item.ciphertext_blob,
            item.nonce_b64,
            item.tag_b64,
            item.search_summary,
            item.evidence_quote,
            item.content_hash,
            item.ttl_days,
            item.aad_version,
            item.stability_days.max(1.0),
            item.cited_used_count,
            i32::from(item.is_pinned),
            item.polarity,
            item.speaker_source,
            item.invalidated_at_utc,
            item.last_cited_utc
        ],
    )?;
    if rows_changed == 0 {
        return Ok(false);
    }

    // Sync FTS5: active non-L3 only; L2 indexes ONLY scrubbed search_summary
    tx.execute(
        "DELETE FROM memory_fts WHERE memory_id = ?1",
        params![item.id],
    )?;
    if item.status == "active"
        && MemorySensitivityTier::parse(&item.sensitivity_tier)
            != MemorySensitivityTier::L3VaultSecret
    {
        let fts_source = if item.is_encrypted {
            format!(
                "{} {} {}",
                item.memory_key, item.category, item.search_summary
            )
        } else {
            format!("{} {} {}", item.memory_key, item.category, item.content)
        };
        let expanded = expand_cjk_for_fts(&fts_source);
        if !expanded.trim().is_empty() {
            tx.execute(
                "INSERT INTO memory_fts(memory_id, content_text) VALUES (?1, ?2)",
                params![item.id, expanded],
            )?;
        }
    }

    // V9 Immediate Scene Revocation/Escalation Sync: if any existing scene references this row
    // (e.g. L0->L2 tier escalation, L3 isolation, archival, supersession, or scene move),
    // synchronously rebuild affected scene(s) inside this transaction via the shared builder!
    let mut scenes_to_refresh: HashSet<String> = HashSet::new();
    {
        let mut sc_stmt =
            tx.prepare("SELECT scene_key, source_memory_ids_json FROM memory_scenes")?;
        let sc_rows =
            sc_stmt.query_map([], |r| Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?)))?;
        for (sc_key, ids_json) in sc_rows.flatten() {
            if serde_json::from_str::<Vec<String>>(&ids_json)
                .map(|ids| ids.iter().any(|id| id == &item.id))
                .unwrap_or_else(|_| ids_json.contains(&item.id))
            {
                scenes_to_refresh.insert(sc_key);
            }
        }
    }
    if !scenes_to_refresh.is_empty() {
        let now_iso = Utc::now().to_rfc3339();
        for sc_key in scenes_to_refresh {
            let _ = rebuild_scene_in_tx(tx, &sc_key, &now_iso)?;
        }
    }
    Ok(true)
}

fn forget_memory_item_in_tx(
    tx: &rusqlite::Transaction<'_>,
    id: &str,
    prevent_relearn: bool,
    now: &str,
) -> Result<bool> {
    forget_memory_item_in_tx_with_hash(tx, id, prevent_relearn, "", now)
}

fn forget_memory_item_in_tx_with_hash(
    tx: &rusqlite::Transaction<'_>,
    id: &str,
    prevent_relearn: bool,
    incoming_hash: &str,
    now: &str,
) -> Result<bool> {
    #[allow(clippy::type_complexity)]
    let existing: Option<(String, bool, String, String, String, String, String, bool)> = tx
        .query_row(
            "SELECT content, is_encrypted, content_hash, scene_key, memory_key, sensitivity_tier, status, prevent_relearn
             FROM memory_items WHERE id=?1",
            params![id],
            |r| {
                Ok((
                    r.get(0)?,
                    r.get::<_, i32>(1)? != 0,
                    r.get(2)?,
                    r.get(3)?,
                    r.get(4)?,
                    r.get(5)?,
                    r.get(6)?,
                    r.get::<_, i32>(7)? != 0,
                ))
            },
        )
        .optional()?;

    let Some((
        old_content,
        old_encrypted,
        old_hash,
        old_scene_key,
        old_memory_key,
        old_tier,
        old_status,
        old_prevent_relearn,
    )) = existing
    else {
        return Ok(false);
    };

    // Monotonic tombstone strength: never downgrade a live `prevent_relearn = 1` tombstone
    // back to `0` or clear its existing non-empty `content_hash`.
    let effective_prevent_relearn = old_prevent_relearn || prevent_relearn;
    let incoming_hash = incoming_hash.trim();

    let delete_hash = if !old_hash.trim().is_empty() {
        old_hash.trim().to_string()
    } else if !incoming_hash.is_empty() {
        incoming_hash.to_string()
    } else if !old_encrypted && !old_content.trim().is_empty() {
        compute_normalized_content_hash(&old_content)
    } else {
        String::new()
    };

    let final_hash = if effective_prevent_relearn {
        delete_hash.clone()
    } else {
        String::new()
    };

    if old_status.eq_ignore_ascii_case("forgotten") {
        let needs_upgrade = effective_prevent_relearn
            && (!old_prevent_relearn || (old_hash.trim().is_empty() && !final_hash.is_empty()));
        if needs_upgrade {
            tx.execute(
                "UPDATE memory_items
                 SET prevent_relearn = 1,
                     content_hash = CASE WHEN content_hash = '' THEN ?1 ELSE content_hash END,
                     updated_at_utc = ?2,
                     revision = revision + 1
                 WHERE id = ?3",
                params![final_hash, now, id],
            )?;
            tx.execute(
                "INSERT INTO pending_sidecar_deletes(memory_id, content_hash, queued_at_utc, attempts, last_error)
                 VALUES (?1, ?2, ?3, 0, '')
                 ON CONFLICT(memory_id) DO UPDATE SET
                   content_hash = CASE WHEN excluded.content_hash != '' THEN excluded.content_hash ELSE pending_sidecar_deletes.content_hash END,
                   queued_at_utc = excluded.queued_at_utc",
                params![id, final_hash, now],
            )?;
            return Ok(true);
        }
        return Ok(false);
    }

    let mut affected_scenes: HashSet<String> = HashSet::new();
    let norm_old_scene = if old_scene_key.trim().is_empty() {
        "general_profile".to_string()
    } else {
        old_scene_key.trim().to_string()
    };
    affected_scenes.insert(norm_old_scene);
    {
        let mut scene_stmt =
            tx.prepare("SELECT scene_key, source_memory_ids_json FROM memory_scenes")?;
        let rows =
            scene_stmt.query_map([], |r| Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?)))?;
        for row in rows.flatten() {
            if serde_json::from_str::<Vec<String>>(&row.1)
                .map(|ids| ids.iter().any(|mid| mid == id))
                .unwrap_or_else(|_| row.1.contains(id))
            {
                affected_scenes.insert(row.0);
            }
        }
    }

    let changed = tx.execute(
        "UPDATE memory_items
         SET status='forgotten',
             prevent_relearn=?1,
             memory_key='',
             content='',
             ciphertext_blob=NULL,
             nonce_b64='',
             tag_b64='',
             search_summary='',
             evidence_quote='',
             entities_json='[]',
             scene_key='',
             scope_tags='[]',
             content_hash=?2,
             invalidated_at_utc=?3,
             updated_at_utc=?3,
             revision=revision+1
         WHERE id=?4",
        params![i32::from(effective_prevent_relearn), final_hash, now, id],
    )?;

    // P0-10 Exact Forget: scrub ONLY proposals explicitly linked by conflicting_memory_id,
    // exact canonical memory_key, or exact unencrypted plaintext content (NEVER match lossy
    // redacted `search_summary` previews, which could cross-wipe unrelated encrypted proposals!).
    tx.execute(
        "UPDATE pending_memory_proposals
         SET status = CASE WHEN status = 'pending' THEN 'rejected' ELSE status END,
             resolved_at_utc = COALESCE(resolved_at_utc, ?1),
             proposed_content = '',
             evidence_quote = '',
             ciphertext_blob = NULL,
             nonce_b64 = '',
             tag_b64 = '',
             memory_key = '',
             scene_key = '',
             scope_tags = '[]'
         WHERE conflicting_memory_id = ?2
            OR (?3 != '' AND memory_key = ?3)
            OR (?4 != '' AND is_encrypted = 0 AND proposed_content = ?4)",
        params![
            now,
            id,
            old_memory_key,
            if old_encrypted {
                ""
            } else {
                old_content.as_str()
            }
        ],
    )?;

    tx.execute(
        "DELETE FROM memory_foresights WHERE memory_id=?1",
        params![id],
    )?;
    tx.execute("DELETE FROM memory_fts WHERE memory_id=?1", params![id])?;
    tx.execute("DELETE FROM memory_vectors WHERE memory_id=?1", params![id])?;
    tx.execute(
        "DELETE FROM memory_links WHERE source_memory_id=?1 OR target_memory_id=?1",
        params![id],
    )?;
    tx.execute(
        "DELETE FROM vector_index_queue WHERE target_kind='memory' AND target_id=?1",
        params![id],
    )?;

    // P1 Zero-Residue: durably enqueue Sidecar/remote delete retry INSIDE the forget transaction
    // BEFORE any network call so a mid-flight crash never loses propagation!
    if changed > 0 {
        tx.execute(
            "INSERT INTO pending_sidecar_deletes(memory_id, content_hash, queued_at_utc, attempts, last_error)
             VALUES (?1, ?2, ?3, 0, '')
             ON CONFLICT(memory_id) DO UPDATE SET
               content_hash = excluded.content_hash,
               queued_at_utc = excluded.queued_at_utc",
            params![id, delete_hash, now],
        )?;
        let tier_code = MemorySensitivityTier::parse(&old_tier).code();
        tx.execute(
            "INSERT INTO audit_log(timestamp_utc, category, action, outcome, details)
             VALUES (?1, 'memory', 'forget', 'completed', ?2)",
            params![now, format!("memory_id={id} tier={tier_code}")],
        )?;
    }

    for scene_key in affected_scenes {
        let _ = rebuild_scene_in_tx(tx, &scene_key, now)?;
    }
    Ok(changed > 0)
}

/// Unified bounded deterministic `memory_scenes` builder (shared between `forget_memory_item`
/// and scheduled `MemoryConsolidationService::run_consolidation`):
/// - Re-validates live `status='active'`, non-L3, non-superseded, expiry, and `[valid_from, valid_until)`
///   strictly inside the active SQLite transaction
/// - Selects `<= 4` deduplicated members ordered by `(is_pinned DESC, importance DESC, updated_at_utc DESC, id ASC)`
/// - Emits compact scrubbed local preview (`<= 4` bullets × `<= 90` chars; L2 uses scrubbed `search_summary` only)
/// - Deletes disappeared/empty scenes
/// - Skips identical writes (100% fixed-clock idempotent)
fn rebuild_scene_in_tx(
    tx: &rusqlite::Transaction<'_>,
    scene_key: &str,
    now: &str,
) -> Result<SceneWriteOutcome> {
    const MAX_SCENE_MEMBERS: usize = 4;
    const MAX_BULLET_CHARS: usize = 90;

    let norm_scene = if scene_key.trim().is_empty() {
        "general_profile"
    } else {
        scene_key.trim()
    };
    let now_dt = DateTime::parse_from_rfc3339(now)
        .map(|dt| dt.with_timezone(&Utc))
        .unwrap_or_else(|_| Utc::now());

    struct SceneCandidate {
        id: String,
        content: String,
        search_summary: String,
        is_encrypted: bool,
        sensitivity_tier: String,
        scope_tags: String,
        importance: f64,
        updated_at_utc: String,
        is_pinned: bool,
    }

    let mut stmt = tx.prepare(
        "SELECT id, content, search_summary, is_encrypted, sensitivity_tier, scope_tags,
                expires_at_utc, ttl_days, created_at_utc, is_pinned, importance, updated_at_utc,
                valid_from_utc, valid_until_utc, superseded_by_id
         FROM memory_items
         WHERE status = 'active'
           AND sensitivity_tier != 'L3'
           AND TRIM(superseded_by_id) = ''
           AND (CASE WHEN TRIM(scene_key) = '' THEN 'general_profile' ELSE TRIM(scene_key) END) = ?1",
    )?;
    let mut candidates: Vec<SceneCandidate> = stmt
        .query_map(params![norm_scene], |r| {
            Ok((
                SceneCandidate {
                    id: r.get(0)?,
                    content: r.get(1)?,
                    search_summary: r.get(2)?,
                    is_encrypted: r.get::<_, i32>(3)? != 0,
                    sensitivity_tier: r.get(4)?,
                    scope_tags: r.get(5)?,
                    importance: r.get(10)?,
                    updated_at_utc: r.get(11)?,
                    is_pinned: r.get::<_, i32>(9)? != 0,
                },
                r.get::<_, Option<String>>(6)?,
                r.get::<_, Option<i32>>(7)?,
                r.get::<_, String>(8)?,
                r.get::<_, String>(12)?,
                r.get::<_, Option<String>>(13)?,
                r.get::<_, String>(14)?,
            ))
        })?
        .flatten()
        .filter(|(c, exp, ttl, created, vf, vu, sup)| {
            MemorySensitivityTier::parse(&c.sensitivity_tier)
                != MemorySensitivityTier::L3VaultSecret
                && is_raw_memory_currently_valid(
                    exp.as_deref(),
                    *ttl,
                    created,
                    c.is_pinned,
                    vf,
                    vu.as_deref(),
                    sup,
                    now_dt,
                )
        })
        .map(|(c, _, _, _, _, _, _)| c)
        .collect();
    drop(stmt);

    // Deterministic V9 sort: pin -> importance -> recency -> id (NO noisy cited_used_count sort!)
    candidates.sort_by(|a, b| {
        b.is_pinned
            .cmp(&a.is_pinned)
            .then_with(|| b.importance.total_cmp(&a.importance))
            .then_with(|| {
                let ta = parse_utc_in_tx(&a.updated_at_utc);
                let tb = parse_utc_in_tx(&b.updated_at_utc);
                match (ta, tb) {
                    (Some(da), Some(db)) => db.cmp(&da),
                    _ => b.updated_at_utc.cmp(&a.updated_at_utc),
                }
            })
            .then_with(|| a.id.cmp(&b.id))
    });

    let mut seen_ids: HashSet<String> = HashSet::new();
    let mut selected: Vec<SceneCandidate> = Vec::with_capacity(MAX_SCENE_MEMBERS);
    for c in candidates {
        if selected.len() >= MAX_SCENE_MEMBERS {
            break;
        }
        if seen_ids.insert(c.id.clone()) {
            selected.push(c);
        }
    }

    if selected.is_empty() {
        let deleted = tx.execute(
            "DELETE FROM memory_scenes WHERE scene_key = ?1",
            params![norm_scene],
        )?;
        return Ok(if deleted > 0 {
            SceneWriteOutcome::Deleted
        } else {
            SceneWriteOutcome::Unchanged
        });
    }

    let mut max_tier = MemorySensitivityTier::L0General;
    let mut bullets: Vec<String> = Vec::with_capacity(MAX_SCENE_MEMBERS);
    let mut ids: Vec<String> = Vec::with_capacity(MAX_SCENE_MEMBERS);
    let mut primary_scope: Option<String> = None;

    for m in &selected {
        let tier = MemorySensitivityTier::parse(&m.sensitivity_tier);
        if tier > max_tier {
            max_tier = tier;
        }
        let scopes = crate::text::parse_canonical_scope_tags(&m.scope_tags);
        if primary_scope.is_none() {
            if let Some(specific) = scopes.iter().find(|s| s.as_str() != "general") {
                primary_scope = Some(specific.clone());
            }
        }
        let raw_preview = if m.is_encrypted || tier >= MemorySensitivityTier::L2SensitivePrivate {
            crate::text::scrub_search_summary_for_v10_with_scopes(&m.search_summary, &scopes)
        } else {
            m.content.clone()
        };
        let single_line = raw_preview.split_whitespace().collect::<Vec<_>>().join(" ");
        if !single_line.is_empty() && bullets.len() < MAX_SCENE_MEMBERS {
            let max_body = MAX_BULLET_CHARS.saturating_sub(2);
            let clipped: String = if single_line.chars().count() > max_body {
                let head: String = single_line
                    .chars()
                    .take(max_body.saturating_sub(3))
                    .collect();
                format!("{}...", head.trim_end())
            } else {
                single_line
            };
            bullets.push(format!("- {clipped}"));
        }
        ids.push(m.id.clone());
    }

    let scope_tag = primary_scope.unwrap_or_else(|| "general".to_string());
    let title = norm_scene.replace('_', " ");
    let summary_markdown = bullets.join("\n");
    let source_ids_json = serde_json::to_string(&ids)?;

    // Fixed-clock idempotency: skip identical writes completely!
    let existing: Option<(String, String, String, String, String)> = tx
        .query_row(
            "SELECT title, scope_tag, max_sensitivity_tier, summary_markdown, source_memory_ids_json
             FROM memory_scenes WHERE scene_key = ?1",
            params![norm_scene],
            |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?, r.get(4)?)),
        )
        .optional()?;
    if let Some((et, es, em, emd, eids)) = existing {
        if et == title
            && es == scope_tag
            && em == max_tier.code()
            && emd == summary_markdown
            && eids == source_ids_json
        {
            return Ok(SceneWriteOutcome::Unchanged);
        }
    }

    tx.execute(
        "INSERT INTO memory_scenes(scene_key, title, scope_tag, max_sensitivity_tier, summary_markdown, source_memory_ids_json, updated_at_utc)
         VALUES (?1,?2,?3,?4,?5,?6,?7)
         ON CONFLICT(scene_key) DO UPDATE SET
           title=excluded.title, scope_tag=excluded.scope_tag, max_sensitivity_tier=excluded.max_sensitivity_tier,
           summary_markdown=excluded.summary_markdown, source_memory_ids_json=excluded.source_memory_ids_json,
           updated_at_utc=excluded.updated_at_utc",
        params![
            norm_scene,
            title,
            scope_tag,
            max_tier.code(),
            summary_markdown,
            source_ids_json,
            now
        ],
    )?;
    Ok(SceneWriteOutcome::Updated)
}

const MEMORY_COLS: &str =
    "id, category, memory_key, content, confidence, provenance, revision, status,
    prevent_relearn, expires_at_utc, created_at_utc, updated_at_utc,
    valid_from_utc, valid_until_utc, superseded_by_id, memory_type, importance,
    access_count, last_accessed_utc, entities_json,
    sensitivity_tier, scope_tags, scene_key, is_encrypted, ciphertext_blob,
    nonce_b64, tag_b64, search_summary, evidence_quote, content_hash, ttl_days,
    aad_version, stability_days, cited_used_count, is_pinned, polarity,
    speaker_source, invalidated_at_utc, last_cited_utc";

fn map_memory_row(r: &rusqlite::Row<'_>) -> rusqlite::Result<CanonicalMemoryItem> {
    Ok(CanonicalMemoryItem {
        id: r.get(0)?,
        category: r.get(1)?,
        memory_key: r.get(2)?,
        content: r.get(3)?,
        confidence: r.get(4)?,
        provenance: r.get(5)?,
        revision: r.get(6)?,
        status: r.get(7)?,
        prevent_relearn: r.get::<_, i32>(8)? != 0,
        expires_at_utc: r.get(9)?,
        created_at_utc: r.get(10)?,
        updated_at_utc: r.get(11)?,
        valid_from_utc: r.get(12)?,
        valid_until_utc: r.get(13)?,
        superseded_by_id: r.get(14)?,
        memory_type: r.get(15)?,
        importance: r.get(16)?,
        access_count: r.get(17)?,
        last_accessed_utc: r.get(18)?,
        entities_json: r.get(19)?,
        sensitivity_tier: r.get(20)?,
        scope_tags: r.get(21)?,
        scene_key: r.get(22)?,
        is_encrypted: r.get::<_, i32>(23)? != 0,
        ciphertext_blob: r.get(24)?,
        nonce_b64: r.get(25)?,
        tag_b64: r.get(26)?,
        search_summary: r.get(27)?,
        evidence_quote: r.get(28)?,
        content_hash: r.get(29)?,
        ttl_days: r.get(30)?,
        aad_version: r.get(31)?,
        stability_days: r.get(32)?,
        cited_used_count: r.get(33)?,
        is_pinned: r.get::<_, i32>(34)? != 0,
        polarity: r.get(35)?,
        speaker_source: r.get(36)?,
        invalidated_at_utc: r.get(37)?,
        last_cited_utc: r.get(38)?,
    })
}

fn map_task_row(r: &rusqlite::Row<'_>) -> rusqlite::Result<AssistantTask> {
    Ok(AssistantTask {
        id: r.get(0)?,
        title: r.get(1)?,
        capability_id: r.get(2)?,
        risk_class: r.get(3)?,
        state: r.get(4)?,
        idempotency_key: r.get(5)?,
        preview_text: r.get(6)?,
        payload_json: r.get(7)?,
        result_summary: r.get(8)?,
        error_message: r.get(9)?,
        created_at_utc: r.get(10)?,
        updated_at_utc: r.get(11)?,
    })
}

fn map_connector_item(r: &rusqlite::Row<'_>) -> rusqlite::Result<ConnectorItem> {
    Ok(ConnectorItem {
        id: r.get(0)?,
        source_id: r.get(1)?,
        external_uid: r.get(2)?,
        kind: r.get(3)?,
        title: r.get(4)?,
        sender: r.get(5)?,
        location: r.get(6)?,
        timestamp_utc: r.get(7)?,
        preview_text: r.get(8)?,
        redacted_count: r.get(9)?,
        updated_at_utc: r.get(10)?,
    })
}

fn ensure_table_columns_exist(conn: &Connection, table: &str, cols: &[(&str, &str)]) -> Result<()> {
    let mut stmt = conn.prepare(&format!("PRAGMA table_info({table})"))?;
    let existing: Vec<String> = stmt
        .query_map([], |r| r.get::<_, String>(1))?
        .filter_map(Result::ok)
        .collect();
    for &(col, col_def) in cols {
        if !existing.iter().any(|c| c.eq_ignore_ascii_case(col)) {
            conn.execute(
                &format!("ALTER TABLE {table} ADD COLUMN {col} {col_def}"),
                [],
            )?;
        }
    }
    Ok(())
}

/// Expands CJK runs into overlapping bigrams so SQLite FTS5 unicode61 tokenizer supports Chinese substrings.
pub fn expand_cjk_for_fts(text: &str) -> String {
    let mut out = String::with_capacity(text.len() * 2);
    out.push_str(text);
    let chars: Vec<char> = text.chars().collect();
    let mut extra = String::new();
    for i in 0..chars.len() {
        if is_cjk(chars[i]) && i + 1 < chars.len() && is_cjk(chars[i + 1]) {
            extra.push(' ');
            extra.push(chars[i]);
            extra.push(chars[i + 1]);
        }
    }
    if !extra.is_empty() {
        out.push_str(&extra);
    }
    out
}

/// Converts a user search query into a safe FTS5 OR expression with CJK bigrams and quoted terms.
pub fn build_fts5_or_query(query: &str) -> String {
    let mut tokens = Vec::new();
    let mut ascii_buf = String::new();
    let chars: Vec<char> = query.chars().collect();
    for i in 0..chars.len() {
        let ch = chars[i];
        if is_cjk(ch) {
            if ascii_buf.len() >= 2 {
                tokens.push(std::mem::take(&mut ascii_buf));
            } else {
                ascii_buf.clear();
            }
            if i + 1 < chars.len() && is_cjk(chars[i + 1]) {
                let mut bg = String::with_capacity(8);
                bg.push(ch);
                bg.push(chars[i + 1]);
                tokens.push(bg);
            } else {
                tokens.push(ch.to_string());
            }
        } else if ch.is_alphanumeric() {
            ascii_buf.push(ch.to_ascii_lowercase());
        } else if ascii_buf.len() >= 2 {
            tokens.push(std::mem::take(&mut ascii_buf));
        } else {
            ascii_buf.clear();
        }
    }
    if ascii_buf.len() >= 2 {
        tokens.push(ascii_buf);
    }
    tokens.sort();
    tokens.dedup();
    tokens.truncate(16);
    tokens
        .into_iter()
        .map(|t| format!("\"{}\"", t.replace('"', "")))
        .collect::<Vec<_>>()
        .join(" OR ")
}

#[inline]
pub fn is_cjk(ch: char) -> bool {
    ('\u{4E00}'..='\u{9FFF}').contains(&ch) || ('\u{3400}'..='\u{4DBF}').contains(&ch)
}
