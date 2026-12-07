using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AemeathDesktopPet.Models;
using Microsoft.Data.Sqlite;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Canonical host-authoritative SQLite store (assistant.db) in WAL mode.
/// Owns reminders, canonical memory items, durable tasks/approvals/receipts,
/// versioned scratch notes, and privacy/action audit logs.
/// </summary>
public sealed class AssistantDatabase : IDisposable
{
    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly object _writeLock = new();

    public string DatabasePath => _dbPath;

    public AssistantDatabase(string? dataDirectory = null)
    {
        var root = AppDataRoot.ResolveDataDirectory(dataDirectory);
        Directory.CreateDirectory(root);
        _dbPath = Path.Combine(root, "assistant.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true
        }.ToString();

        InitializeSchema();
    }

    public void CloseConnections()
    {
        lock (_writeLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            SqliteConnection.ClearPool(conn);
        }
    }

    public void Dispose()
    {
        CloseConnections();
    }

    private SqliteConnection OpenConnection(bool enableWalMode = false)
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = enableWalMode
            ? "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000; PRAGMA secure_delete=ON;"
            : "PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000; PRAGMA secure_delete=ON;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    public void EnsureWalMode()
    {
        lock (_writeLock)
        {
            using var _ = OpenConnection(enableWalMode: true);
        }
    }

    private void InitializeSchema()
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection(enableWalMode: true);
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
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
                    updated_at_utc TEXT NOT NULL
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

                INSERT OR IGNORE INTO schema_migrations(version, applied_at_utc)
                VALUES (1, @now);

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

                INSERT OR IGNORE INTO schema_migrations(version, applied_at_utc)
                VALUES (2, @now);

                -- Schema v3: Multi-thread conversations, MCP security pins, proactive automations, hybrid RAG vectors
                CREATE TABLE IF NOT EXISTS conversation_threads (
                    id TEXT PRIMARY KEY,
                    title TEXT NOT NULL,
                    is_pinned INTEGER NOT NULL DEFAULT 0,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_conv_threads_updated ON conversation_threads(is_pinned DESC, updated_at_utc DESC);

                CREATE TABLE IF NOT EXISTS conversation_messages (
                    id TEXT PRIMARY KEY,
                    thread_id TEXT NOT NULL,
                    role TEXT NOT NULL,
                    content TEXT NOT NULL,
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

                INSERT OR IGNORE INTO schema_migrations(version, applied_at_utc)
                VALUES (3, @now);

                -- Schema v4: Cognitive memory links, non-destructive thread compactions, LLM usage ledger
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

                INSERT OR IGNORE INTO schema_migrations(version, applied_at_utc)
                VALUES (4, @now);
                """;
            cmd.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
            cmd.ExecuteNonQuery();

            EnsureColumnExists(conn, tx, "memory_items", "valid_from_utc", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, tx, "memory_items", "valid_until_utc", "TEXT NULL");
            EnsureColumnExists(conn, tx, "memory_items", "superseded_by_id", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, tx, "memory_items", "memory_type", "TEXT NOT NULL DEFAULT 'semantic'");
            EnsureColumnExists(conn, tx, "memory_items", "importance", "REAL NOT NULL DEFAULT 0.65");
            EnsureColumnExists(conn, tx, "memory_items", "access_count", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, tx, "memory_items", "last_accessed_utc", "TEXT NULL");
            EnsureColumnExists(conn, tx, "memory_items", "entities_json", "TEXT NOT NULL DEFAULT '[]'");
            EnsureColumnExists(conn, tx, "knowledge_chunk_vectors", "quantization", "TEXT NOT NULL DEFAULT 'f32'");
            EnsureColumnExists(conn, tx, "knowledge_chunk_vectors", "scale", "REAL NOT NULL DEFAULT 1.0");

            // Schema v5: Composite vector PK (chunk_id, model) + performance indexes
            EnsureKnowledgeChunkVectorsCompositePk(conn, tx);
            using (var v5Cmd = conn.CreateCommand())
            {
                v5Cmd.Transaction = tx;
                v5Cmd.CommandText = """
                    CREATE INDEX IF NOT EXISTS idx_kb_vec_model ON knowledge_chunk_vectors(model);
                    CREATE INDEX IF NOT EXISTS idx_memory_status_updated ON memory_items(status, updated_at_utc DESC);
                    CREATE INDEX IF NOT EXISTS idx_receipts_task ON execution_receipts(task_id, executed_at_utc DESC);
                    CREATE INDEX IF NOT EXISTS idx_approvals_task ON approval_decisions(task_id);
                    CREATE INDEX IF NOT EXISTS idx_note_vers ON scratch_note_versions(note_id, version DESC);
                    INSERT OR IGNORE INTO schema_migrations(version, applied_at_utc)
                    VALUES (5, @now);
                    """;
                v5Cmd.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
                v5Cmd.ExecuteNonQuery();
            }

            // Schema v6: Built-in Activity Tracker plugin sessions
            using (var v6Cmd = conn.CreateCommand())
            {
                v6Cmd.Transaction = tx;
                v6Cmd.CommandText = """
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
                    INSERT OR IGNORE INTO schema_migrations(version, applied_at_utc)
                    VALUES (6, @now);
                    """;
                v6Cmd.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
                v6Cmd.ExecuteNonQuery();
            }

            // Schema v7: Unified Single-Track V7 Memory (4-tier Privacy, AES-256-GCM L2/L3,
            // Embedded Vector DB, FTS5, Option A Pending Proposals, L3 Knowledge Vault, MemScenes, Migration Markers)
            EnsureColumnExists(conn, tx, "memory_items", "sensitivity_tier", "TEXT NOT NULL DEFAULT 'L0'");
            EnsureColumnExists(conn, tx, "memory_items", "scope_tags", "TEXT NOT NULL DEFAULT '[\"general\"]'");
            EnsureColumnExists(conn, tx, "memory_items", "scene_key", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, tx, "memory_items", "is_encrypted", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, tx, "memory_items", "ciphertext_blob", "BLOB NULL");
            EnsureColumnExists(conn, tx, "memory_items", "nonce_b64", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, tx, "memory_items", "tag_b64", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, tx, "memory_items", "search_summary", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, tx, "memory_items", "evidence_quote", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, tx, "memory_items", "content_hash", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, tx, "memory_items", "ttl_days", "INTEGER NULL");

            using (var v7Cmd = conn.CreateCommand())
            {
                v7Cmd.Transaction = tx;
                v7Cmd.CommandText = """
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
                    CREATE INDEX IF NOT EXISTS idx_mem_vec_model ON memory_vectors(model);
                    CREATE INDEX IF NOT EXISTS idx_memory_items_tier ON memory_items(sensitivity_tier, status);
                    CREATE INDEX IF NOT EXISTS idx_memory_items_hash ON memory_items(content_hash);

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
                        resolved_at_utc TEXT NULL
                    );
                    CREATE INDEX IF NOT EXISTS idx_pending_proposals_status ON pending_memory_proposals(status, created_at_utc DESC);

                    CREATE TABLE IF NOT EXISTS knowledge_vault (
                        id TEXT PRIMARY KEY,
                        title TEXT NOT NULL,
                        category TEXT NOT NULL DEFAULT 'private_note',
                        ciphertext_blob BLOB NOT NULL,
                        nonce_b64 TEXT NOT NULL,
                        tag_b64 TEXT NOT NULL,
                        created_at_utc TEXT NOT NULL,
                        updated_at_utc TEXT NOT NULL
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

                    INSERT OR IGNORE INTO schema_migrations(version, applied_at_utc)
                    VALUES (7, @now);
                    """;
                v7Cmd.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
                v7Cmd.ExecuteNonQuery();
            }

            // Schema v8: AAD-bound AES-GCM, FSRS Stability & Pinning, Polarity & Speaker Source,
            // Unified Proposal Kinds, Incognito Threads, RAG v4 Heading Breadcrumbs,
            // Durable Vector Index Queue, and Prospective Memory Foresights.
            EnsureColumnExists(conn, tx, "memory_items", "aad_version", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, tx, "memory_items", "stability_days", "REAL NOT NULL DEFAULT 14.0");
            EnsureColumnExists(conn, tx, "memory_items", "cited_used_count", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, tx, "memory_items", "is_pinned", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, tx, "memory_items", "polarity", "INTEGER NOT NULL DEFAULT 1");
            EnsureColumnExists(conn, tx, "memory_items", "speaker_source", "TEXT NOT NULL DEFAULT 'user'");
            EnsureColumnExists(conn, tx, "memory_items", "invalidated_at_utc", "TEXT NULL");

            EnsureColumnExists(conn, tx, "pending_memory_proposals", "proposal_kind", "TEXT NOT NULL DEFAULT 'sensitive_l2'");
            EnsureColumnExists(conn, tx, "pending_memory_proposals", "conflicting_memory_id", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, tx, "pending_memory_proposals", "aad_version", "INTEGER NOT NULL DEFAULT 0");

            EnsureColumnExists(conn, tx, "knowledge_vault", "aad_version", "INTEGER NOT NULL DEFAULT 0");

            EnsureColumnExists(conn, tx, "conversation_threads", "is_incognito", "INTEGER NOT NULL DEFAULT 0");

            EnsureColumnExists(conn, tx, "knowledge_chunks", "section_breadcrumb", "TEXT NOT NULL DEFAULT ''");

            using (var v8Cmd = conn.CreateCommand())
            {
                v8Cmd.Transaction = tx;
                v8Cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS vector_index_queue (
                        id TEXT PRIMARY KEY,
                        target_kind TEXT NOT NULL,
                        target_id TEXT NOT NULL,
                        attempts INTEGER NOT NULL DEFAULT 0,
                        next_retry_utc TEXT NOT NULL,
                        created_at_utc TEXT NOT NULL,
                        UNIQUE(target_kind, target_id)
                    );
                    CREATE INDEX IF NOT EXISTS idx_vec_queue_retry ON vector_index_queue(next_retry_utc ASC);

                    CREATE TABLE IF NOT EXISTS memory_foresights (
                        id TEXT PRIMARY KEY,
                        memory_id TEXT NULL,
                        trigger_cue TEXT NOT NULL DEFAULT '',
                        expires_at_utc TEXT NULL,
                        status TEXT NOT NULL DEFAULT 'active',
                        created_at_utc TEXT NOT NULL,
                        FOREIGN KEY(memory_id) REFERENCES memory_items(id) ON DELETE CASCADE
                    );
                    CREATE INDEX IF NOT EXISTS idx_foresights_status ON memory_foresights(status, expires_at_utc);

                    INSERT OR IGNORE INTO schema_migrations(version, applied_at_utc)
                    VALUES (8, @now);
                    """;
                v8Cmd.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
                v8Cmd.ExecuteNonQuery();
            }

            // Schema v9: Option B Turn-2 safe history, FSRS last_cited_utc, Revision-guarded Vector Queue,
            // Replay-safe Sync Peer Cursors, and Durable Sidecar Delete Retry Queue.
            EnsureColumnExists(conn, tx, "conversation_messages", "llm_safe_content", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, tx, "memory_items", "last_cited_utc", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, tx, "vector_index_queue", "target_revision", "INTEGER NOT NULL DEFAULT 0");

            using (var v9Cmd = conn.CreateCommand())
            {
                v9Cmd.Transaction = tx;
                v9Cmd.CommandText = """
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

                    INSERT OR IGNORE INTO schema_migrations(version, applied_at_utc)
                    VALUES (9, @now);
                    """;
                v9Cmd.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
                v9Cmd.ExecuteNonQuery();
            }

            ApplySchemaV10(conn, tx);
            ApplySchemaV11(conn, tx);

            tx.Commit();
        }
    }

    public int GetSchemaVersion()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_migrations;";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static readonly Regex V10AuditIdRegex = new(
        @"(?:\b|^)(?:memory_id|id|oldId|proposal)=([A-Za-z0-9_\-]{1,64})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex V10AuditTierRegex = new(
        @"\btier=(L[0-3])\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// V8.1.1 Schema v10 (additive, shared byte-for-byte with the Rust edition):
    /// conversation_messages.is_incognito stamped at write time (never cleared on toggle-off).
    /// One-time v9->v10 upgrade steps: backfill is_incognito for messages of currently-incognito threads,
    /// recompute entities_json of encrypted rows strictly from search_summary, and scrub legacy
    /// plaintext memory audit details down to memory_id/tier tokens.
    /// </summary>
    private static void ApplySchemaV10(SqliteConnection conn, SqliteTransaction tx)
    {
        EnsureColumnExists(conn, tx, "conversation_messages", "is_incognito", "INTEGER NOT NULL DEFAULT 0");

        using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT COUNT(1) FROM schema_migrations WHERE version = 10;";
            if (Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) > 0)
                return;
        }

        using (var backfill = conn.CreateCommand())
        {
            backfill.Transaction = tx;
            backfill.CommandText = """
                UPDATE conversation_messages SET is_incognito = 1
                WHERE thread_id IN (SELECT id FROM conversation_threads WHERE COALESCE(is_incognito, 0) = 1);
                """;
            backfill.ExecuteNonQuery();
        }

        // V8.1.1 P0-09: For every encrypted row, re-scrub legacy search_summary with strengthened V8.1.1
        // redactor BEFORE recomputing entities_json, and synchronize memory_items + memory_fts!
        var encryptedUpdates = new List<(string Id, string CleanSummary, string EntitiesJson, string Category, string ScopeTags, string SceneKey, string Status, string Tier)>();
        using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = """
                SELECT id, COALESCE(search_summary, ''), COALESCE(category, ''),
                       COALESCE(scope_tags, '[]'), COALESCE(scene_key, ''),
                       COALESCE(status, 'active'), COALESCE(sensitivity_tier, 'L0')
                FROM memory_items
                WHERE is_encrypted = 1;
                """;
            using var reader = sel.ExecuteReader();
            while (reader.Read())
            {
                var rawSummary = reader.GetString(1);
                var rowCategory = reader.GetString(2);
                var parsedRowScopes = PrivacySensitivityClassifier.ParseScopeTags(reader.GetString(3));
                var mergedRowScopes = MergeLegacyEncryptedScopes(rawSummary, rowCategory, parsedRowScopes);
                var cleanSummary = RescrubLegacyEncryptedSummary(rawSummary, mergedRowScopes);
                var entitiesJson = string.IsNullOrWhiteSpace(cleanSummary)
                    ? "[]"
                    : JsonSerializer.Serialize(CanonicalMemoryManager.ExtractEntities(cleanSummary));
                encryptedUpdates.Add((
                    reader.GetString(0),
                    cleanSummary,
                    entitiesJson,
                    rowCategory,
                    PrivacySensitivityClassifier.SerializeScopeTags(mergedRowScopes),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(6)));
            }
        }
        foreach (var row in encryptedUpdates)
        {
            var sanitizedScopes = PrivacySensitivityClassifier.SerializeScopeTags(
                PrivacySensitivityClassifier.ParseScopeTags(row.ScopeTags));
            using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = "UPDATE memory_items SET search_summary = @sum, entities_json = @e, scope_tags = @scopes WHERE id = @id;";
                upd.Parameters.AddWithValue("@sum", row.CleanSummary);
                upd.Parameters.AddWithValue("@e", row.EntitiesJson);
                upd.Parameters.AddWithValue("@scopes", sanitizedScopes);
                upd.Parameters.AddWithValue("@id", row.Id);
                upd.ExecuteNonQuery();
            }

            using (var delFts = conn.CreateCommand())
            {
                delFts.Transaction = tx;
                delFts.CommandText = "DELETE FROM memory_fts WHERE memory_id = @id;";
                delFts.Parameters.AddWithValue("@id", row.Id);
                delFts.ExecuteNonQuery();
            }

            if (string.Equals(row.Status, "active", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(row.Tier, "L3", StringComparison.OrdinalIgnoreCase))
            {
                var rawIndexable = $"{row.Category} {sanitizedScopes} {row.CleanSummary}".Trim();
                if (!string.IsNullOrWhiteSpace(rawIndexable))
                {
                    using var insFts = conn.CreateCommand();
                    insFts.Transaction = tx;
                    insFts.CommandText = "INSERT INTO memory_fts(memory_id, content_text) VALUES(@id, @text);";
                    insFts.Parameters.AddWithValue("@id", row.Id);
                    insFts.Parameters.AddWithValue("@text", BuildFtsIndexableText(row.SceneKey, rawIndexable));
                    insFts.ExecuteNonQuery();
                }
            }
        }

        var auditUpdates = new List<(long Id, string Details)>();
        using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT id, COALESCE(details, '') FROM audit_log WHERE LOWER(category) LIKE 'memory%';";
            using var reader = sel.ExecuteReader();
            while (reader.Read())
            {
                var scrubbed = ScrubLegacyMemoryAuditDetails(reader.GetString(1));
                auditUpdates.Add((reader.GetInt64(0), scrubbed));
            }
        }
        foreach (var (id, details) in auditUpdates)
        {
            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE audit_log SET details = @d WHERE id = @id;";
            upd.Parameters.AddWithValue("@d", details);
            upd.Parameters.AddWithValue("@id", id);
            upd.ExecuteNonQuery();
        }

        // Stamp legacy target_revision <= 0 memory queue entries to current active revision (or purge if inactive/L3/orphan)
        using (var stampVecQ = conn.CreateCommand())
        {
            stampVecQ.Transaction = tx;
            stampVecQ.CommandText = """
                UPDATE vector_index_queue
                SET target_revision = COALESCE((
                    SELECT revision FROM memory_items
                    WHERE id = vector_index_queue.target_id
                      AND status = 'active'
                      AND COALESCE(sensitivity_tier, 'L0') != 'L3'
                ), 0)
                WHERE target_kind = 'memory' AND COALESCE(target_revision, 0) <= 0;

                DELETE FROM vector_index_queue
                WHERE target_kind = 'memory' AND COALESCE(target_revision, 0) <= 0;
                """;
            stampVecQ.ExecuteNonQuery();
        }

        using var mark = conn.CreateCommand();
        mark.Transaction = tx;
        mark.CommandText = "INSERT OR IGNORE INTO schema_migrations(version, applied_at_utc) VALUES (10, @now);";
        mark.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
        mark.ExecuteNonQuery();
    }

    /// <summary>
    /// V9 Schema v11 (strict Occam's Razor: 0 new tables, 1 nullable host-local column, shared byte-for-byte with Rust):
    /// conversation_messages.evidence_tainted INTEGER NULL CHECK (evidence_tainted IS NULL OR evidence_tainted IN (0, 1)).
    /// NULL = pre-v11 legacy or Wire v2 imported unknown trust (fail-closed); 0 = locally attested clean; 1 = tainted.
    /// </summary>
    private static void ApplySchemaV11(SqliteConnection conn, SqliteTransaction tx)
    {
        EnsureColumnExists(
            conn,
            tx,
            "conversation_messages",
            "evidence_tainted",
            "INTEGER NULL CHECK (evidence_tainted IS NULL OR evidence_tainted IN (0, 1))");

        using var mark = conn.CreateCommand();
        mark.Transaction = tx;
        mark.CommandText = "INSERT OR IGNORE INTO schema_migrations(version, applied_at_utc) VALUES (11, @now);";
        mark.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
        mark.ExecuteNonQuery();
    }

    private static readonly Regex V10PlaceholderStripRegex = new(
        @"\[(?:PERSON|ADDRESS|AMOUNT|CONTACT|ORG)_\d+\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex V10MultiSpaceRegex = new(
        @"\s{2,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex V10LeadingScopeBracketRegex = new(
        @"^(?:\s*\[(?<tags>[^\]\r\n]{1,1024})(?:\]|$)){1,8}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    internal static List<string> MergeLegacyEncryptedScopes(
        string rawSummary,
        string? category,
        IEnumerable<string>? existingScopes)
    {
        var bracketScopes = new List<string>();
        var text = (rawSummary ?? "").Trim();
        var leadingMatch = V10LeadingScopeBracketRegex.Match(text);
        if (leadingMatch.Success)
        {
            foreach (Capture cap in leadingMatch.Groups["tags"].Captures)
            {
                var rawTags = cap.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                foreach (var valid in PrivacySensitivityClassifier.FilterCanonicalScopes(rawTags))
                {
                    if (!bracketScopes.Contains(valid, StringComparer.OrdinalIgnoreCase))
                        bracketScopes.Add(valid);
                }
            }
            text = text[leadingMatch.Length..].TrimStart();
        }

        var inferred = PrivacySensitivityClassifier.InferScopes(text, category);
        var merged = PrivacySensitivityClassifier.UnionCanonicalScopes(existingScopes, bracketScopes);
        return PrivacySensitivityClassifier.UnionCanonicalScopes(merged, inferred);
    }

    internal static string RescrubLegacyEncryptedSummary(string rawSummary, IReadOnlyList<string>? knownScopes = null)
    {
        if (string.IsNullOrWhiteSpace(rawSummary))
            return "";
        var text = rawSummary.Trim();

        // V8.1.1 Round 6/9 P0-09: Strip and re-filter any leading bracketed scope-tag prefixes
        // (e.g. "[finance,orchidmarker] ...") through the canonical domain scope allowlist so
        // legacy free-text tags can never survive Schema v10 migration into search_summary or memory_fts.
        var preservedScopes = new List<string>();
        var leadingMatch = V10LeadingScopeBracketRegex.Match(text);
        if (leadingMatch.Success)
        {
            foreach (Capture cap in leadingMatch.Groups["tags"].Captures)
            {
                var rawTags = cap.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                foreach (var valid in PrivacySensitivityClassifier.FilterCanonicalScopes(rawTags))
                {
                    if (!preservedScopes.Contains(valid, StringComparer.OrdinalIgnoreCase))
                        preservedScopes.Add(valid);
                }
            }
            text = text[leadingMatch.Length..].TrimStart();
        }

        // V8.1.1 Round 9/11 P0-09: Detect finance context BEFORE generic phone redaction (so 10-digit
        // amounts like "My pay is USD 1000000000 (previously 8200)" keep finance context even on legacy
        // "[general]" rows), AND honor stripped "[finance]" prefix or sanitized `scope_tags`!
        var rawHasFinance = ReversiblePseudonymizer.HasFinanceKeywordContext(text);
        var isFinanceRow = rawHasFinance
            || preservedScopes.Contains("finance", StringComparer.OrdinalIgnoreCase)
            || (knownScopes?.Contains("finance", StringComparer.OrdinalIgnoreCase) == true);

        var (redacted, _) = ContextCaptureService.RedactSensitiveText(text);
        var scrubbed = ReversiblePseudonymizer.Pseudonymize(redacted, new PseudonymMap(), forceFinanceContext: isFinanceRow);
        scrubbed = V10PlaceholderStripRegex.Replace(scrubbed, " ");
        scrubbed = V10MultiSpaceRegex.Replace(scrubbed, " ").Trim();
        var scopePrefix = preservedScopes.Count > 0 ? $"[{string.Join(",", preservedScopes)}] " : "";
        var result = $"{scopePrefix}{scrubbed}".Trim();
        return result.Length > 260 ? result[..260] : result;
    }

    /// <summary>
    /// Shared v10 audit scrub rule: keep only `memory_id=&lt;id&gt;` and `tier=&lt;L0-L3&gt;`, else `[redacted]`.
    /// </summary>
    internal static string ScrubLegacyMemoryAuditDetails(string details)
    {
        var parts = new List<string>(2);
        var idMatch = V10AuditIdRegex.Match(details ?? "");
        if (idMatch.Success)
            parts.Add($"memory_id={idMatch.Groups[1].Value}");
        var tierMatch = V10AuditTierRegex.Match(details ?? "");
        if (tierMatch.Success)
            parts.Add($"tier={tierMatch.Groups[1].Value}");
        return parts.Count > 0 ? string.Join(" ", parts) : "[redacted]";
    }

    private static void EnsureKnowledgeChunkVectorsCompositePk(SqliteConnection conn, SqliteTransaction tx)
    {
        var pkColumns = 0;
        using (var info = conn.CreateCommand())
        {
            info.Transaction = tx;
            info.CommandText = "PRAGMA table_info(knowledge_chunk_vectors);";
            using var reader = info.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetInt32(5) > 0)
                    pkColumns++;
            }
        }

        if (pkColumns >= 2)
            return;

        using var migrate = conn.CreateCommand();
        migrate.Transaction = tx;
        migrate.CommandText = """
            CREATE TABLE knowledge_chunk_vectors_v5 (
                chunk_id TEXT NOT NULL,
                model TEXT NOT NULL,
                dimensions INTEGER NOT NULL,
                vector_blob BLOB NOT NULL,
                quantization TEXT NOT NULL DEFAULT 'f32',
                scale REAL NOT NULL DEFAULT 1.0,
                PRIMARY KEY(chunk_id, model),
                FOREIGN KEY(chunk_id) REFERENCES knowledge_chunks(id) ON DELETE CASCADE
            );
            INSERT OR REPLACE INTO knowledge_chunk_vectors_v5(chunk_id, model, dimensions, vector_blob, quantization, scale)
            SELECT chunk_id, model, dimensions, vector_blob, COALESCE(quantization, 'f32'), COALESCE(scale, 1.0)
            FROM knowledge_chunk_vectors;
            DROP TABLE knowledge_chunk_vectors;
            ALTER TABLE knowledge_chunk_vectors_v5 RENAME TO knowledge_chunk_vectors;
            """;
        migrate.ExecuteNonQuery();
    }

    private static void EnsureColumnExists(
        SqliteConnection conn,
        SqliteTransaction tx,
        string tableName,
        string columnName,
        string columnDefinition)
    {
        using var check = conn.CreateCommand();
        check.Transaction = tx;
        check.CommandText = $"PRAGMA table_info({tableName});";
        using var reader = check.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                return;
        }
        reader.Close();

        using var alter = conn.CreateCommand();
        alter.Transaction = tx;
        alter.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnDefinition};";
        alter.ExecuteNonQuery();
    }

    // --- Reminders ---

    public void UpsertReminder(ReminderItem item, bool preserveUpdatedAt = false)
    {
        lock (_writeLock)
        {
            if (!preserveUpdatedAt || item.UpdatedAtUtc == default)
                item.UpdatedAtUtc = DateTime.UtcNow;
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO reminders(id, title, notes, due_at_utc, recurrence, status, snoozed_until_utc, source, created_at_utc, updated_at_utc)
                VALUES(@id, @title, @notes, @due, @rec, @status, @snooze, @source, @created, @updated)
                ON CONFLICT(id) DO UPDATE SET
                    title = excluded.title,
                    notes = excluded.notes,
                    due_at_utc = excluded.due_at_utc,
                    recurrence = excluded.recurrence,
                    status = excluded.status,
                    snoozed_until_utc = excluded.snoozed_until_utc,
                    source = excluded.source,
                    updated_at_utc = excluded.updated_at_utc;
                """;
            cmd.Parameters.AddWithValue("@id", item.Id);
            cmd.Parameters.AddWithValue("@title", item.Title);
            cmd.Parameters.AddWithValue("@notes", item.Notes);
            cmd.Parameters.AddWithValue("@due", FormatIso(item.DueAtUtc));
            cmd.Parameters.AddWithValue("@rec", item.Recurrence);
            cmd.Parameters.AddWithValue("@status", item.Status);
            cmd.Parameters.AddWithValue("@snooze", item.SnoozedUntilUtc.HasValue ? FormatIso(item.SnoozedUntilUtc.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("@source", item.Source);
            cmd.Parameters.AddWithValue("@created", FormatIso(item.CreatedAtUtc));
            cmd.Parameters.AddWithValue("@updated", FormatIso(item.UpdatedAtUtc));
            cmd.ExecuteNonQuery();
        }
    }

    public List<ReminderItem> ListReminders(bool includeCompleted = false)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = includeCompleted
            ? "SELECT id, title, notes, due_at_utc, recurrence, status, snoozed_until_utc, source, created_at_utc, updated_at_utc FROM reminders ORDER BY due_at_utc ASC;"
            : "SELECT id, title, notes, due_at_utc, recurrence, status, snoozed_until_utc, source, created_at_utc, updated_at_utc FROM reminders WHERE status IN ('pending', 'snoozed') ORDER BY due_at_utc ASC;";
        var results = new List<ReminderItem>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new ReminderItem
            {
                Id = reader.GetString(0),
                Title = reader.GetString(1),
                Notes = reader.GetString(2),
                DueAtUtc = ParseIso(reader.GetString(3)),
                Recurrence = reader.GetString(4),
                Status = reader.GetString(5),
                SnoozedUntilUtc = reader.IsDBNull(6) ? null : ParseIso(reader.GetString(6)),
                Source = reader.GetString(7),
                CreatedAtUtc = ParseIso(reader.GetString(8)),
                UpdatedAtUtc = ParseIso(reader.GetString(9))
            });
        }
        return results;
    }

    public ReminderItem? GetReminder(string id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, title, notes, due_at_utc, recurrence, status, snoozed_until_utc, source, created_at_utc, updated_at_utc FROM reminders WHERE id = @id LIMIT 1;";
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        return new ReminderItem
        {
            Id = reader.GetString(0),
            Title = reader.GetString(1),
            Notes = reader.GetString(2),
            DueAtUtc = ParseIso(reader.GetString(3)),
            Recurrence = reader.GetString(4),
            Status = reader.GetString(5),
            SnoozedUntilUtc = reader.IsDBNull(6) ? null : ParseIso(reader.GetString(6)),
            Source = reader.GetString(7),
            CreatedAtUtc = ParseIso(reader.GetString(8)),
            UpdatedAtUtc = ParseIso(reader.GetString(9))
        };
    }

    public void UpsertRemindersBatch(IEnumerable<ReminderItem> items)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            foreach (var item in items)
            {
                item.UpdatedAtUtc = DateTime.UtcNow;
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO reminders(id, title, notes, due_at_utc, recurrence, status, snoozed_until_utc, source, created_at_utc, updated_at_utc)
                    VALUES(@id, @title, @notes, @due, @rec, @status, @snooze, @source, @created, @updated)
                    ON CONFLICT(id) DO UPDATE SET
                        title = excluded.title,
                        notes = excluded.notes,
                        due_at_utc = excluded.due_at_utc,
                        recurrence = excluded.recurrence,
                        status = excluded.status,
                        snoozed_until_utc = excluded.snoozed_until_utc,
                        source = excluded.source,
                        updated_at_utc = excluded.updated_at_utc;
                    """;
                cmd.Parameters.AddWithValue("@id", item.Id);
                cmd.Parameters.AddWithValue("@title", item.Title);
                cmd.Parameters.AddWithValue("@notes", item.Notes);
                cmd.Parameters.AddWithValue("@due", FormatIso(item.DueAtUtc));
                cmd.Parameters.AddWithValue("@rec", item.Recurrence);
                cmd.Parameters.AddWithValue("@status", item.Status);
                cmd.Parameters.AddWithValue("@snooze", item.SnoozedUntilUtc.HasValue ? FormatIso(item.SnoozedUntilUtc.Value) : DBNull.Value);
                cmd.Parameters.AddWithValue("@source", item.Source);
                cmd.Parameters.AddWithValue("@created", FormatIso(item.CreatedAtUtc));
                cmd.Parameters.AddWithValue("@updated", FormatIso(item.UpdatedAtUtc));
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public bool DeleteReminder(string id)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM reminders WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    // --- Canonical Memory ---

    public long UpsertMemoryItem(
        CanonicalMemoryItem item,
        bool preserveMetadata = false,
        bool invalidateVectors = false,
        bool enforceSyncLww = false,
        bool enforceMonotonicTier = false,
        bool autoSupersedeSameSlot = false)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            var rev = UpsertMemoryItemInTx(
                conn,
                tx,
                item,
                preserveMetadata,
                invalidateVectors,
                enforceSyncLww,
                enforceMonotonicTier,
                autoSupersedeSameSlot);
            tx.Commit();
            return rev;
        }
    }

    private static long UpsertMemoryItemInTx(
        SqliteConnection conn,
        SqliteTransaction tx,
        CanonicalMemoryItem item,
        bool preserveMetadata,
        bool invalidateVectors = false,
        bool enforceSyncLww = false,
        bool enforceMonotonicTier = false,
        bool autoSupersedeSameSlot = false)
    {
        if (!preserveMetadata || item.UpdatedAtUtc == default)
            item.UpdatedAtUtc = DateTime.UtcNow;
        if (string.IsNullOrWhiteSpace(item.ContentHash) && !item.IsEncrypted)
            item.ContentHash = MemoryCryptoService.ComputeNormalizedContentHash(item.Content);

        // V8.1.1 P0-03, P1-04 & Round 4: Inspect existing row atomically inside the write transaction so:
        // (1) semantic/privacy/status changes ALWAYS purge old vectors + stale queue rows in-tx;
        // (2) sync LWW freshness and monotonic revision checks run against LIVE committed state in-tx;
        // (3) concurrent edits can NEVER silently downgrade a live higher sensitivity tier in-tx!
        var hasPrev = false;
        long prevRevision = 0;
        var prevStatus = "active";
        var prevTier = "L0";
        var prevHash = "";
        var prevSceneKey = "";
        var prevPreventRelearn = false;
        var prevUpdatedUtc = DateTime.MinValue;
        var semanticChanged = false;
        using (var prevCmd = conn.CreateCommand())
        {
            prevCmd.Transaction = tx;
            prevCmd.CommandText = """
                SELECT content, search_summary, is_encrypted, sensitivity_tier, status, content_hash, revision, updated_at_utc, prevent_relearn, COALESCE(scene_key, '')
                FROM memory_items WHERE id = @id LIMIT 1;
                """;
            prevCmd.Parameters.AddWithValue("@id", item.Id);
            using var prevReader = prevCmd.ExecuteReader();
            if (prevReader.Read())
            {
                hasPrev = true;
                var prevContent = prevReader.IsDBNull(0) ? "" : prevReader.GetString(0);
                var prevSummary = prevReader.IsDBNull(1) ? "" : prevReader.GetString(1);
                var prevEnc = !prevReader.IsDBNull(2) && prevReader.GetInt32(2) == 1;
                prevTier = prevReader.IsDBNull(3) ? "L0" : prevReader.GetString(3);
                prevStatus = prevReader.IsDBNull(4) ? "active" : prevReader.GetString(4);
                prevHash = prevReader.IsDBNull(5) ? "" : prevReader.GetString(5);
                prevRevision = prevReader.IsDBNull(6) ? 0 : prevReader.GetInt64(6);
                prevUpdatedUtc = prevReader.IsDBNull(7) ? DateTime.MinValue : ParseIso(prevReader.GetString(7));
                prevPreventRelearn = !prevReader.IsDBNull(8) && prevReader.GetInt32(8) == 1;
                prevSceneKey = prevReader.IsDBNull(9) ? "" : prevReader.GetString(9);

                if (!string.Equals(prevContent, item.Content ?? "", StringComparison.Ordinal)
                    || !string.Equals(prevSummary, item.SearchSummary ?? "", StringComparison.Ordinal)
                    || prevEnc != item.IsEncrypted
                    || !string.Equals(prevTier, item.SensitivityTier ?? "L0", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(prevStatus, item.Status ?? "active", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(prevHash, item.ContentHash ?? "", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(prevSceneKey, item.SceneKey ?? "", StringComparison.OrdinalIgnoreCase))
                {
                    semanticChanged = true;
                }
            }
        }

        // V8.1.1 Round 3 & 4: In-tx tombstone supremacy — a forgotten / prevent_relearn row can NEVER be
        // resurrected by ID, and a forgotten incoming row can NEVER downgrade prevent_relearn (1->0) or wipe prevHash!
        var prevIsTombstone = hasPrev
            && (string.Equals(prevStatus, "forgotten", StringComparison.OrdinalIgnoreCase) || prevPreventRelearn);
        if (prevIsTombstone)
        {
            if (!string.Equals(item.Status, "forgotten", StringComparison.OrdinalIgnoreCase))
                return -1;

            var mergedPreventRelearn = item.PreventRelearn || prevPreventRelearn;
            var mergedHash = !string.IsNullOrWhiteSpace(prevHash) ? prevHash : (item.ContentHash ?? "");
            var upgraded = (mergedPreventRelearn && !prevPreventRelearn)
                           || (string.IsNullOrWhiteSpace(prevHash) && !string.IsNullOrWhiteSpace(mergedHash));
            if (!upgraded)
                return -1;

            item.PreventRelearn = mergedPreventRelearn;
            item.ContentHash = mergedHash;
        }

        // V8.1.1 Round 5 P0-09: Always enforce canonical domain scope allowlist before SQL/FTS persistence!
        item.ScopeTagsJson = PrivacySensitivityClassifier.SerializeScopeTags(
            PrivacySensitivityClassifier.ParseScopeTags(item.ScopeTagsJson));

        // V8.1.1 Round 4 P1-04: In-tx LWW timestamp/revision freshness check for sync imports
        // (never allow LWW to drop an incoming forgotten tombstone!)
        if (hasPrev && enforceSyncLww && !string.Equals(item.Status, "forgotten", StringComparison.OrdinalIgnoreCase))
        {
            var incomingUtc = CrossDeviceSyncService.NormalizeUtc(item.UpdatedAtUtc);
            var liveUtc = CrossDeviceSyncService.NormalizeUtc(prevUpdatedUtc);
            if (incomingUtc < liveUtc || (incomingUtc == liveUtc && item.Revision <= prevRevision))
                return -1;
        }

        // V8.1.1 Round 4 P0-03: In-tx monotonic sensitivity floor — never allow concurrent downgrade
        if (hasPrev && enforceMonotonicTier)
        {
            var liveTier = MemorySensitivityHelper.Parse(prevTier);
            var incomingTier = MemorySensitivityHelper.Parse(item.SensitivityTier);
            if (incomingTier < liveTier)
                return -1;
        }

        var shouldDeleteVectors = invalidateVectors
            || semanticChanged
            || item.Status != "active"
            || string.Equals(item.SensitivityTier, "L3", StringComparison.OrdinalIgnoreCase);

        // V8.1.1 Round 4: Check prevent_relearn tombstone by normalized content / SHA-256 content_hash
        // for ALL non-forgotten rows (active, archived, superseded — not only active)!
        if (!string.Equals(item.Status, "forgotten", StringComparison.OrdinalIgnoreCase))
        {
            using var checkCmd = conn.CreateCommand();
            checkCmd.Transaction = tx;
            if (item.IsEncrypted)
            {
                checkCmd.CommandText = """
                    SELECT COUNT(1) FROM memory_items
                    WHERE status = 'forgotten' AND prevent_relearn = 1
                      AND @hash != '' AND LOWER(content_hash) = LOWER(@hash);
                    """;
                checkCmd.Parameters.AddWithValue("@hash", item.ContentHash ?? "");
            }
            else
            {
                checkCmd.CommandText = """
                    SELECT COUNT(1) FROM memory_items
                    WHERE status = 'forgotten' AND prevent_relearn = 1
                      AND ((content != '' AND LOWER(TRIM(content)) = LOWER(TRIM(@content)))
                           OR (@hash != '' AND LOWER(content_hash) = LOWER(@hash)));
                    """;
                checkCmd.Parameters.AddWithValue("@content", item.Content);
                checkCmd.Parameters.AddWithValue("@hash", item.ContentHash ?? "");
            }

            var blocked = Convert.ToInt64(checkCmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
            if (blocked)
                return -1;
        }

        // Compute monotonic revision unless preserving remote peer revision during sync import.
        // V8.1.1 P1-04: Never decrease revision on metadata-only newer sync updates, and bump
        // strictly above prevRevision when overwriting semantic/privacy/status fields so in-flight
        // vector workers targeting the old revision abort cleanly!
        long nextRev;
        if (preserveMetadata && item.Revision > 0)
        {
            if (hasPrev)
            {
                nextRev = semanticChanged
                    ? Math.Max(prevRevision, item.Revision) + 1
                    : Math.Max(prevRevision, item.Revision);
            }
            else
            {
                nextRev = item.Revision;
            }
            item.Revision = nextRev;
        }
        else
        {
            using var revCmd = conn.CreateCommand();
            revCmd.Transaction = tx;
            revCmd.CommandText = "SELECT COALESCE(MAX(revision), 0) + 1 FROM memory_items;";
            nextRev = Convert.ToInt64(revCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            item.Revision = nextRev;
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO memory_items(
                id, category, memory_type, memory_key, content, confidence, importance,
                access_count, last_accessed_utc, entities_json, provenance, revision, status,
                prevent_relearn, expires_at_utc, valid_from_utc, valid_until_utc, superseded_by_id,
                sensitivity_tier, scope_tags, scene_key, is_encrypted, ciphertext_blob,
                nonce_b64, tag_b64, search_summary, evidence_quote, content_hash, ttl_days,
                aad_version, stability_days, cited_used_count, last_cited_utc, is_pinned, polarity, speaker_source, invalidated_at_utc,
                created_at_utc, updated_at_utc)
            VALUES(
                @id, @cat, @mtype, @key, @content, @conf, @imp,
                @acc, @lastAcc, @ents, @prov, @rev, @status,
                @prevent, @exp, @vfrom, @vuntil, @sup,
                @tier, @scopes, @scene, @enc, @cipher,
                @nonce, @tag, @summary, @quote, @hash, @ttl,
                @aadVer, @stabDays, @citedCnt, @lastCited, @pinned, @polarity, @speaker, @invAt,
                @created, @updated)
            ON CONFLICT(id) DO UPDATE SET
                category = excluded.category,
                memory_type = excluded.memory_type,
                memory_key = excluded.memory_key,
                content = excluded.content,
                confidence = excluded.confidence,
                importance = excluded.importance,
                access_count = excluded.access_count,
                last_accessed_utc = excluded.last_accessed_utc,
                entities_json = excluded.entities_json,
                provenance = excluded.provenance,
                revision = excluded.revision,
                status = excluded.status,
                prevent_relearn = excluded.prevent_relearn,
                expires_at_utc = excluded.expires_at_utc,
                valid_from_utc = excluded.valid_from_utc,
                valid_until_utc = excluded.valid_until_utc,
                superseded_by_id = excluded.superseded_by_id,
                sensitivity_tier = excluded.sensitivity_tier,
                scope_tags = excluded.scope_tags,
                scene_key = excluded.scene_key,
                is_encrypted = excluded.is_encrypted,
                ciphertext_blob = excluded.ciphertext_blob,
                nonce_b64 = excluded.nonce_b64,
                tag_b64 = excluded.tag_b64,
                search_summary = excluded.search_summary,
                evidence_quote = excluded.evidence_quote,
                content_hash = excluded.content_hash,
                ttl_days = excluded.ttl_days,
                aad_version = excluded.aad_version,
                stability_days = excluded.stability_days,
                cited_used_count = excluded.cited_used_count,
                last_cited_utc = excluded.last_cited_utc,
                is_pinned = excluded.is_pinned,
                polarity = excluded.polarity,
                speaker_source = excluded.speaker_source,
                invalidated_at_utc = excluded.invalidated_at_utc,
                updated_at_utc = excluded.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("@id", item.Id);
        cmd.Parameters.AddWithValue("@cat", item.Category);
        cmd.Parameters.AddWithValue("@mtype", string.IsNullOrWhiteSpace(item.MemoryType) ? "semantic" : item.MemoryType);
        cmd.Parameters.AddWithValue("@key", item.MemoryKey);
        cmd.Parameters.AddWithValue("@content", item.Content);
        cmd.Parameters.AddWithValue("@conf", item.Confidence);
        cmd.Parameters.AddWithValue("@imp", Math.Clamp(item.Importance, 0.05, 1.0));
        cmd.Parameters.AddWithValue("@acc", Math.Max(0, item.AccessCount));
        cmd.Parameters.AddWithValue("@lastAcc", item.LastAccessedUtc.HasValue ? FormatIso(item.LastAccessedUtc.Value) : DBNull.Value);
        cmd.Parameters.AddWithValue("@ents", string.IsNullOrWhiteSpace(item.EntitiesJson) ? "[]" : item.EntitiesJson);
        cmd.Parameters.AddWithValue("@prov", item.Provenance);
        cmd.Parameters.AddWithValue("@rev", item.Revision);
        cmd.Parameters.AddWithValue("@status", item.Status);
        cmd.Parameters.AddWithValue("@prevent", item.PreventRelearn ? 1 : 0);
        cmd.Parameters.AddWithValue("@exp", item.ExpiresAtUtc.HasValue ? FormatIso(item.ExpiresAtUtc.Value) : DBNull.Value);
        cmd.Parameters.AddWithValue("@vfrom", FormatIso(item.ValidFromUtc == default ? item.CreatedAtUtc : item.ValidFromUtc));
        cmd.Parameters.AddWithValue("@vuntil", item.ValidUntilUtc.HasValue ? FormatIso(item.ValidUntilUtc.Value) : DBNull.Value);
        cmd.Parameters.AddWithValue("@sup", item.SupersededById ?? "");
        cmd.Parameters.AddWithValue("@tier", string.IsNullOrWhiteSpace(item.SensitivityTier) ? "L0" : item.SensitivityTier.ToUpperInvariant());
        cmd.Parameters.AddWithValue("@scopes", string.IsNullOrWhiteSpace(item.ScopeTagsJson) ? "[\"general\"]" : item.ScopeTagsJson);
        cmd.Parameters.AddWithValue("@scene", item.SceneKey ?? "");
        cmd.Parameters.AddWithValue("@enc", item.IsEncrypted ? 1 : 0);
        cmd.Parameters.AddWithValue("@cipher", item.CiphertextBlob != null ? item.CiphertextBlob : DBNull.Value);
        cmd.Parameters.AddWithValue("@nonce", item.NonceB64 ?? "");
        cmd.Parameters.AddWithValue("@tag", item.TagB64 ?? "");
        cmd.Parameters.AddWithValue("@summary", item.SearchSummary ?? "");
        cmd.Parameters.AddWithValue("@quote", item.EvidenceQuote ?? "");
        cmd.Parameters.AddWithValue("@hash", item.ContentHash ?? "");
        cmd.Parameters.AddWithValue("@ttl", item.TtlDays.HasValue ? item.TtlDays.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@aadVer", item.AadVersion);
        cmd.Parameters.AddWithValue("@stabDays", item.StabilityDays > 0 ? item.StabilityDays : 14.0);
        cmd.Parameters.AddWithValue("@citedCnt", Math.Max(0, item.CitedUsedCount));
        cmd.Parameters.AddWithValue("@lastCited", item.LastCitedUtc.HasValue ? FormatIso(item.LastCitedUtc.Value) : "");
        cmd.Parameters.AddWithValue("@pinned", item.IsPinned ? 1 : 0);
        cmd.Parameters.AddWithValue("@polarity", item.Polarity < 0 ? -1 : 1);
        cmd.Parameters.AddWithValue("@speaker", string.IsNullOrWhiteSpace(item.SpeakerSource) ? "user" : item.SpeakerSource);
        cmd.Parameters.AddWithValue("@invAt", item.InvalidatedAtUtc.HasValue ? FormatIso(item.InvalidatedAtUtc.Value) : DBNull.Value);
        cmd.Parameters.AddWithValue("@created", FormatIso(item.CreatedAtUtc));
        cmd.Parameters.AddWithValue("@updated", FormatIso(item.UpdatedAtUtc));
        cmd.ExecuteNonQuery();

        // Synchronize memory_fts (CJK bigram expanded). NEVER index L3 secrets or non-active rows.
        using (var delFts = conn.CreateCommand())
        {
            delFts.Transaction = tx;
            delFts.CommandText = "DELETE FROM memory_fts WHERE memory_id = @id;";
            delFts.Parameters.AddWithValue("@id", item.Id);
            delFts.ExecuteNonQuery();
        }

        if (item.Status == "active" && !string.Equals(item.SensitivityTier, "L3", StringComparison.OrdinalIgnoreCase))
        {
            var rawIndexable = item.IsEncrypted
                ? $"{item.Category} {item.ScopeTagsJson} {item.SearchSummary}"
                : $"{item.Category} {item.MemoryKey} {item.ScopeTagsJson} {item.Content}";
            if (!string.IsNullOrWhiteSpace(rawIndexable))
            {
                using var insFts = conn.CreateCommand();
                insFts.Transaction = tx;
                insFts.CommandText = "INSERT INTO memory_fts(memory_id, content_text) VALUES(@id, @text);";
                insFts.Parameters.AddWithValue("@id", item.Id);
                insFts.Parameters.AddWithValue("@text", BuildFtsIndexableText(item.SceneKey ?? "", rawIndexable));
                insFts.ExecuteNonQuery();
            }
        }

        if (shouldDeleteVectors)
        {
            using var delVec = conn.CreateCommand();
            delVec.Transaction = tx;
            delVec.CommandText = "DELETE FROM memory_vectors WHERE memory_id = @id;";
            delVec.Parameters.AddWithValue("@id", item.Id);
            delVec.ExecuteNonQuery();

            using var delQueue = conn.CreateCommand();
            delQueue.Transaction = tx;
            delQueue.CommandText = """
                DELETE FROM vector_index_queue
                WHERE target_kind = 'memory' AND target_id = @id
                  AND (target_revision = 0 OR target_revision < @rev);
                """;
            delQueue.Parameters.AddWithValue("@id", item.Id);
            delQueue.Parameters.AddWithValue("@rev", nextRev);
            delQueue.ExecuteNonQuery();
        }

        // V8.1.1 Round 5 P1-02: Atomic in-tx slot supersession on evolve/remember active inserts —
        // guarantees two active rows can NEVER coexist for the same non-empty slot key even under first-time races!
        if (autoSupersedeSameSlot
            && !preserveMetadata
            && string.Equals(item.Status, "active", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(item.MemoryKey))
        {
            var rivalSlotIds = new List<string>();
            using (var slotSel = conn.CreateCommand())
            {
                slotSel.Transaction = tx;
                slotSel.CommandText = """
                    SELECT id FROM memory_items
                    WHERE status = 'active'
                      AND id != @id
                      AND LOWER(TRIM(memory_key)) = LOWER(TRIM(@key));
                    """;
                slotSel.Parameters.AddWithValue("@id", item.Id);
                slotSel.Parameters.AddWithValue("@key", item.MemoryKey);
                using var sr = slotSel.ExecuteReader();
                while (sr.Read())
                    rivalSlotIds.Add(sr.GetString(0));
            }

            if (rivalSlotIds.Count > 0)
            {
                var nowSlotIso = FormatIso(DateTime.UtcNow);
                foreach (var oldSlotId in rivalSlotIds)
                {
                    using (var ret = conn.CreateCommand())
                    {
                        ret.Transaction = tx;
                        ret.CommandText = """
                            UPDATE memory_items
                            SET status = 'superseded',
                                valid_until_utc = @now,
                                invalidated_at_utc = @now,
                                superseded_by_id = @newId,
                                updated_at_utc = @now
                            WHERE id = @oldId AND status = 'active';
                            """;
                        ret.Parameters.AddWithValue("@now", nowSlotIso);
                        ret.Parameters.AddWithValue("@newId", item.Id);
                        ret.Parameters.AddWithValue("@oldId", oldSlotId);
                        ret.ExecuteNonQuery();
                    }

                    foreach (var cleanSql in new[]
                             {
                                 "DELETE FROM memory_fts WHERE memory_id = @oldId;",
                                 "DELETE FROM memory_vectors WHERE memory_id = @oldId;",
                                 "DELETE FROM vector_index_queue WHERE target_kind = 'memory' AND target_id = @oldId;"
                             })
                    {
                        using var cleanCmd = conn.CreateCommand();
                        cleanCmd.Transaction = tx;
                        cleanCmd.CommandText = cleanSql;
                        cleanCmd.Parameters.AddWithValue("@oldId", oldSlotId);
                        cleanCmd.ExecuteNonQuery();
                    }

                    using var linkCmd = conn.CreateCommand();
                    linkCmd.Transaction = tx;
                    linkCmd.CommandText = """
                        INSERT INTO memory_links(id, source_memory_id, target_memory_id, relation_type, weight, created_at_utc)
                        VALUES(@lid, @src, @dst, 'supersedes', 1.0, @now);
                        """;
                    linkCmd.Parameters.AddWithValue("@lid", Guid.NewGuid().ToString("N")[..12]);
                    linkCmd.Parameters.AddWithValue("@src", item.Id);
                    linkCmd.Parameters.AddWithValue("@dst", oldSlotId);
                    linkCmd.Parameters.AddWithValue("@now", nowSlotIso);
                    linkCmd.ExecuteNonQuery();

                    RebuildAffectedMemoryScenesInTx(conn, tx, oldSlotId, "");
                }
            }
        }

        // V9 Package 3: Immediately synchronize affected memory_scenes inside the same transaction
        // whenever an existing memory escalates tier (e.g. L0->L2), changes status, edits content, or moves scenes!
        if (hasPrev && semanticChanged)
        {
            var rebuildKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(prevSceneKey))
                rebuildKeys.Add(prevSceneKey);
            if (!string.IsNullOrWhiteSpace(item.SceneKey))
                rebuildKeys.Add(item.SceneKey);
            if (rebuildKeys.Count == 0)
                rebuildKeys.Add("general_knowledge");

            foreach (var sk in rebuildKeys)
                RebuildAffectedMemoryScenesInTx(conn, tx, item.Id, sk);
        }

        return nextRev;
    }

    /// <summary>
    /// V8.1.1 Round 5 P0-03: Metadata-only reinforcement update that NEVER touches content,
    /// sensitivity_tier, is_encrypted, or ciphertext columns — eliminates concurrent L0->L2 downgrade races.
    /// </summary>
    public bool TouchMemoryReinforce(string id, double minImportance)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            var nowIso = FormatIso(DateTime.UtcNow);
            cmd.CommandText = """
                UPDATE memory_items
                SET importance = MAX(importance, @imp),
                    access_count = access_count + 1,
                    last_accessed_utc = @now,
                    updated_at_utc = @now
                WHERE id = @id AND status = 'active';
                """;
            cmd.Parameters.AddWithValue("@imp", Math.Clamp(minImportance, 0.05, 1.0));
            cmd.Parameters.AddWithValue("@now", nowIso);
            cmd.Parameters.AddWithValue("@id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    private const string MemorySelectColumns = """
        id, category, memory_key, content, confidence, provenance, revision, status,
        prevent_relearn, expires_at_utc, created_at_utc, updated_at_utc,
        valid_from_utc, valid_until_utc, superseded_by_id,
        memory_type, importance, access_count, last_accessed_utc, entities_json,
        sensitivity_tier, scope_tags, scene_key, is_encrypted, ciphertext_blob,
        nonce_b64, tag_b64, search_summary, evidence_quote, content_hash, ttl_days,
        aad_version, stability_days, cited_used_count, is_pinned, polarity, speaker_source, invalidated_at_utc,
        COALESCE(last_cited_utc, '')
        """;

    public List<CanonicalMemoryItem> ListMemoryItems(string? statusFilter = "active", string? query = null)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        var sql = $"SELECT {MemorySelectColumns} FROM memory_items WHERE 1=1";
        if (!string.IsNullOrWhiteSpace(statusFilter))
        {
            sql += " AND status = @status";
            cmd.Parameters.AddWithValue("@status", statusFilter);
        }
        if (!string.IsNullOrWhiteSpace(query))
        {
            sql += " AND (LOWER(content) LIKE @q OR LOWER(search_summary) LIKE @q OR LOWER(category) LIKE @q OR LOWER(memory_key) LIKE @q OR LOWER(entities_json) LIKE @q OR LOWER(scope_tags) LIKE @q OR LOWER(scene_key) LIKE @q)";
            cmd.Parameters.AddWithValue("@q", $"%{query.Trim().ToLowerInvariant()}%");
        }
        sql += " ORDER BY updated_at_utc DESC;";
        cmd.CommandText = sql;

        var list = new List<CanonicalMemoryItem>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadMemoryItem(reader));
        }
        return list;
    }

    private static CanonicalMemoryItem ReadMemoryItem(SqliteDataReader reader)
    {
        var created = ParseIso(reader.GetString(10));
        var validFromRaw = reader.IsDBNull(12) ? "" : reader.GetString(12);
        var stability = reader.IsDBNull(32) ? 14.0 : reader.GetDouble(32);
        return new CanonicalMemoryItem
        {
            Id = reader.GetString(0),
            Category = reader.GetString(1),
            MemoryKey = reader.GetString(2),
            Content = reader.GetString(3),
            Confidence = reader.GetDouble(4),
            Provenance = reader.GetString(5),
            Revision = reader.GetInt64(6),
            Status = reader.GetString(7),
            PreventRelearn = reader.GetInt32(8) == 1,
            ExpiresAtUtc = reader.IsDBNull(9) ? null : ParseIso(reader.GetString(9)),
            CreatedAtUtc = created,
            UpdatedAtUtc = ParseIso(reader.GetString(11)),
            ValidFromUtc = string.IsNullOrWhiteSpace(validFromRaw) ? created : ParseIso(validFromRaw),
            ValidUntilUtc = reader.IsDBNull(13) ? null : ParseIso(reader.GetString(13)),
            SupersededById = reader.IsDBNull(14) ? "" : reader.GetString(14),
            MemoryType = reader.IsDBNull(15) || string.IsNullOrWhiteSpace(reader.GetString(15)) ? "semantic" : reader.GetString(15),
            Importance = reader.IsDBNull(16) ? 0.65 : reader.GetDouble(16),
            AccessCount = reader.IsDBNull(17) ? 0 : reader.GetInt32(17),
            LastAccessedUtc = reader.IsDBNull(18) ? null : ParseIso(reader.GetString(18)),
            EntitiesJson = reader.IsDBNull(19) || string.IsNullOrWhiteSpace(reader.GetString(19)) ? "[]" : reader.GetString(19),
            SensitivityTier = reader.IsDBNull(20) || string.IsNullOrWhiteSpace(reader.GetString(20)) ? "L0" : reader.GetString(20),
            ScopeTagsJson = reader.IsDBNull(21) || string.IsNullOrWhiteSpace(reader.GetString(21)) ? "[\"general\"]" : reader.GetString(21),
            SceneKey = reader.IsDBNull(22) ? "" : reader.GetString(22),
            IsEncrypted = !reader.IsDBNull(23) && reader.GetInt32(23) == 1,
            CiphertextBlob = reader.IsDBNull(24) ? null : (byte[])reader.GetValue(24),
            NonceB64 = reader.IsDBNull(25) ? "" : reader.GetString(25),
            TagB64 = reader.IsDBNull(26) ? "" : reader.GetString(26),
            SearchSummary = reader.IsDBNull(27) ? "" : reader.GetString(27),
            EvidenceQuote = reader.IsDBNull(28) ? "" : reader.GetString(28),
            ContentHash = reader.IsDBNull(29) ? "" : reader.GetString(29),
            TtlDays = reader.IsDBNull(30) ? null : reader.GetInt32(30),
            AadVersion = reader.IsDBNull(31) ? 0 : reader.GetInt32(31),
            StabilityDays = stability > 0 ? stability : 14.0,
            CitedUsedCount = reader.IsDBNull(33) ? 0 : reader.GetInt32(33),
            IsPinned = !reader.IsDBNull(34) && reader.GetInt32(34) == 1,
            Polarity = reader.IsDBNull(35) ? 1 : (reader.GetInt32(35) < 0 ? -1 : 1),
            SpeakerSource = reader.IsDBNull(36) || string.IsNullOrWhiteSpace(reader.GetString(36)) ? "user" : reader.GetString(36),
            InvalidatedAtUtc = reader.IsDBNull(37) ? null : ParseIso(reader.GetString(37)),
            LastCitedUtc = reader.IsDBNull(38) || string.IsNullOrWhiteSpace(reader.GetString(38)) ? null : ParseIso(reader.GetString(38))
        };
    }

    public long ForgetMemoryItem(string id, bool preventRelearn)
        => ForgetMemoryItemWithDetails(id, preventRelearn).Revision;

    /// <summary>
    /// V8.1.1 Round 4 P1-03: Atomically forgets a memory and returns the EXACT committed
    /// (Revision, ContentHash, SensitivityTier, Found) read inside the forget write transaction
    /// so immediate Sidecar HTTP delete propagation uses the exact post-tx hash (never a stale pre-tx read).
    /// </summary>
    public (long Revision, string ContentHash, string SensitivityTier, bool Found) ForgetMemoryItemWithDetails(
        string id,
        bool preventRelearn = true)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            var result = ForgetMemoryItemInTx(conn, tx, id, preventRelearn);
            tx.Commit();

            // A3 Online Secure Erasure: truncate WAL after commit so deleted pages do not linger in WAL
            try
            {
                using var ckpt = conn.CreateCommand();
                ckpt.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                ckpt.ExecuteNonQuery();
            }
            catch
            {
                // Best-effort when a concurrent reader snapshot is active
            }

            return result;
        }
    }

    private static (long Revision, string ContentHash, string SensitivityTier, bool Found) ForgetMemoryItemInTx(
        SqliteConnection conn,
        SqliteTransaction tx,
        string id,
        bool preventRelearn,
        string? fallbackContentHash = null,
        bool insertIfMissing = false)
    {
        // Read existing scene_key, content, content_hash, memory_key, prevent_relearn, tier inside the tx
        // so we preserve strong tombstones, clean associated proposals, and return the committed hash.
        var found = false;
        var affectedSceneKey = "";
        var existingContent = "";
        var existingHash = "";
        var existingEncrypted = false;
        var existingMemoryKey = "";
        var existingPreventRelearn = false;
        var existingTier = "L0";
        using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = """
                SELECT scene_key, content, content_hash, is_encrypted, memory_key, prevent_relearn, sensitivity_tier
                FROM memory_items WHERE id = @id LIMIT 1;
                """;
            sel.Parameters.AddWithValue("@id", id);
            using var reader = sel.ExecuteReader();
            if (reader.Read())
            {
                found = true;
                affectedSceneKey = reader.IsDBNull(0) ? "" : reader.GetString(0);
                existingContent = reader.IsDBNull(1) ? "" : reader.GetString(1);
                existingHash = reader.IsDBNull(2) ? "" : reader.GetString(2);
                existingEncrypted = !reader.IsDBNull(3) && reader.GetInt32(3) == 1;
                existingMemoryKey = reader.IsDBNull(4) ? "" : reader.GetString(4);
                existingPreventRelearn = !reader.IsDBNull(5) && reader.GetInt32(5) == 1;
                existingTier = reader.IsDBNull(6) ? "L0" : reader.GetString(6);
            }
        }

        if (string.IsNullOrWhiteSpace(existingHash) && !existingEncrypted && !string.IsNullOrWhiteSpace(existingContent))
            existingHash = MemoryCryptoService.ComputeNormalizedContentHash(existingContent);
        if (string.IsNullOrWhiteSpace(existingHash) && !string.IsNullOrWhiteSpace(fallbackContentHash))
            existingHash = fallbackContentHash.Trim();

        // Preserve strong local prevent_relearn tombstone (never weaken an existing prevent_relearn=1 row)
        var effectivePreventRelearn = preventRelearn || existingPreventRelearn;

        if (!found && !insertIfMissing)
            return (-1, existingHash ?? "", existingTier, false);

        using var revCmd = conn.CreateCommand();
        revCmd.Transaction = tx;
        revCmd.CommandText = "SELECT COALESCE(MAX(revision), 0) + 1 FROM memory_items;";
        var nextRev = Convert.ToInt64(revCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        var nowIso = FormatIso(DateTime.UtcNow);

        // Always remove from FTS5, Vector DB, Foresights, Vector Queue & Links immediately on forget
        using (var delFts = conn.CreateCommand())
        {
            delFts.Transaction = tx;
            delFts.CommandText = "DELETE FROM memory_fts WHERE memory_id = @id;";
            delFts.Parameters.AddWithValue("@id", id);
            delFts.ExecuteNonQuery();
        }
        using (var delVec = conn.CreateCommand())
        {
            delVec.Transaction = tx;
            delVec.CommandText = "DELETE FROM memory_vectors WHERE memory_id = @id;";
            delVec.Parameters.AddWithValue("@id", id);
            delVec.ExecuteNonQuery();
        }
        using (var delForesights = conn.CreateCommand())
        {
            delForesights.Transaction = tx;
            delForesights.CommandText = "DELETE FROM memory_foresights WHERE memory_id = @id;";
            delForesights.Parameters.AddWithValue("@id", id);
            delForesights.ExecuteNonQuery();
        }
        using (var delQueue = conn.CreateCommand())
        {
            delQueue.Transaction = tx;
            delQueue.CommandText = "DELETE FROM vector_index_queue WHERE target_kind = 'memory' AND target_id = @id;";
            delQueue.Parameters.AddWithValue("@id", id);
            delQueue.ExecuteNonQuery();
        }
        using (var delLinks = conn.CreateCommand())
        {
            delLinks.Transaction = tx;
            delLinks.CommandText = "DELETE FROM memory_links WHERE source_memory_id = @id OR target_memory_id = @id;";
            delLinks.Parameters.AddWithValue("@id", id);
            delLinks.ExecuteNonQuery();
        }

        // A3 Logic Zero-Residue: wipe associated pending_memory_proposals ciphertext & content
        using (var wipeProps = conn.CreateCommand())
        {
            wipeProps.Transaction = tx;
            wipeProps.CommandText = """
                UPDATE pending_memory_proposals
                SET status = CASE WHEN status = 'pending' THEN 'rejected' ELSE status END,
                    resolved_at_utc = COALESCE(resolved_at_utc, @now),
                    proposed_content = '',
                    evidence_quote = '',
                    ciphertext_blob = NULL,
                    nonce_b64 = '',
                    tag_b64 = ''
                WHERE conflicting_memory_id = @id
                   OR (@mkey != '' AND LOWER(TRIM(memory_key)) = LOWER(TRIM(@mkey)))
                   OR (is_encrypted = 0 AND @content != '' AND LOWER(TRIM(proposed_content)) = LOWER(TRIM(@content)));
                """;
            wipeProps.Parameters.AddWithValue("@now", nowIso);
            wipeProps.Parameters.AddWithValue("@id", id);
            wipeProps.Parameters.AddWithValue("@mkey", existingMemoryKey);
            wipeProps.Parameters.AddWithValue("@content", existingEncrypted ? "" : existingContent);
            wipeProps.ExecuteNonQuery();
        }

        // V8.1.1 Round 6 P1-04: ALWAYS preserve a cryptographically erased `forgotten` tombstone row
        // for BOTH strong (prevent_relearn=1) and weak (prevent_relearn=0) forgets — never physically
        // DELETE a known row so an older active snapshot from another peer cannot resurrect that ID!
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            if (found)
            {
                cmd.CommandText = """
                    UPDATE memory_items
                    SET status = 'forgotten',
                        prevent_relearn = @prevent,
                        memory_key = '',
                        content = '',
                        search_summary = '',
                        evidence_quote = '',
                        entities_json = '[]',
                        scene_key = '',
                        scope_tags = '[]',
                        is_encrypted = 0,
                        ciphertext_blob = NULL,
                        nonce_b64 = '',
                        tag_b64 = '',
                        content_hash = @hash,
                        revision = @rev,
                        updated_at_utc = @now
                    WHERE id = @id;
                    """;
            }
            else
            {
                cmd.CommandText = """
                    INSERT INTO memory_items(
                        id, category, memory_type, memory_key, content, confidence, importance,
                        access_count, entities_json, provenance, revision, status, prevent_relearn,
                        sensitivity_tier, scope_tags, scene_key, is_encrypted, search_summary,
                        evidence_quote, content_hash, created_at_utc, updated_at_utc)
                    VALUES(
                        @id, 'fact', 'semantic', '', '', 0.0, 0.05,
                        0, '[]', 'sync', @rev, 'forgotten', @prevent,
                        'L0', '[]', '', 0, '',
                        '', @hash, @now, @now);
                    """;
            }
            // V8.1.1 Round 7 P1-04: Clear content_hash on weak forget (prevent_relearn=0) in memory_items
            // so different-ID re-learning is permitted while same-ID resurrection remains blocked; keep
            // existingHash for pending_sidecar_deletes below so Sidecar cleanup still has the exact hash!
            var persistedRowHash = effectivePreventRelearn ? existingHash : "";
            cmd.Parameters.AddWithValue("@prevent", effectivePreventRelearn ? 1 : 0);
            cmd.Parameters.AddWithValue("@hash", persistedRowHash);
            cmd.Parameters.AddWithValue("@rev", nextRev);
            cmd.Parameters.AddWithValue("@now", nowIso);
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
        }

        // V8.1.1 A3 Zero-Residue: durably enqueue Sidecar delete INSIDE the forget transaction
        // BEFORE any network call, so crash/exit mid-flight never loses sidecar cleanup!
        // The queue row is removed ONLY after a verified HTTP 2xx from Sidecar /memory/forget.
        using (var enqSidecar = conn.CreateCommand())
        {
            enqSidecar.Transaction = tx;
            enqSidecar.CommandText = """
                INSERT INTO pending_sidecar_deletes(memory_id, content_hash, queued_at_utc, attempts, last_error)
                VALUES(@mid, @hash, @now, 0, '')
                ON CONFLICT(memory_id) DO UPDATE SET
                    content_hash = CASE WHEN excluded.content_hash != '' THEN excluded.content_hash ELSE pending_sidecar_deletes.content_hash END,
                    queued_at_utc = excluded.queued_at_utc;
                """;
            enqSidecar.Parameters.AddWithValue("@mid", id);
            enqSidecar.Parameters.AddWithValue("@hash", existingHash ?? "");
            enqSidecar.Parameters.AddWithValue("@now", nowIso);
            enqSidecar.ExecuteNonQuery();
        }

        // V8.1.1 Round 5 P1-03: If existingHash was empty, return whatever non-empty hash the queue retained!
        var effectiveQueueHash = existingHash ?? "";
        if (string.IsNullOrWhiteSpace(effectiveQueueHash))
        {
            using var qHashCmd = conn.CreateCommand();
            qHashCmd.Transaction = tx;
            qHashCmd.CommandText = "SELECT content_hash FROM pending_sidecar_deletes WHERE memory_id = @mid LIMIT 1;";
            qHashCmd.Parameters.AddWithValue("@mid", id);
            var obj = qHashCmd.ExecuteScalar();
            if (obj != null && obj != DBNull.Value)
                effectiveQueueHash = Convert.ToString(obj, CultureInfo.InvariantCulture) ?? "";
        }

        // Synchronously rebuild any affected memory_scenes so zero trace persists after erasure
        RebuildAffectedMemoryScenesInTx(conn, tx, id, affectedSceneKey);
        return (nextRev, effectiveQueueHash, existingTier, found || insertIfMissing);
    }

    internal const int MaxSceneMembers = 4;
    internal const int MaxSceneBulletChars = 90;

    internal static string NormalizeSceneKey(string? sceneKey)
        => string.IsNullOrWhiteSpace(sceneKey) ? "general_knowledge" : sceneKey.Trim().ToLowerInvariant();

    internal static string FormatSceneTitle(string sceneKey) => NormalizeSceneKey(sceneKey) switch
    {
        "health_and_diet" => "Health & Dietary Constraints",
        "dining_preferences" => "Dining & Taste Preferences",
        "personal_finance" => "Personal Finance & Budget",
        "work_and_engineering" => "Work & Engineering Context",
        "daily_rhythm" => "Daily Rhythm & Schedule",
        "family_and_relationships" => "Family & Relationships",
        "home_and_location" => "Home & Location",
        "hobbies_and_interests" => "Hobbies & Interests",
        "user_profile" => "User Profile",
        _ => "General Knowledge"
    };

    /// <summary>
    /// V9 Package 3 live validity predicate shared by scene building, recall, and live scene member resolution.
    /// </summary>
    internal static bool IsMemoryEligibleAt(CanonicalMemoryItem item, DateTime nowUtc)
    {
        if (!string.Equals(item.Status, "active", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.Equals(item.SensitivityTier, "L3", StringComparison.OrdinalIgnoreCase))
            return false;
        if (item.ExpiresAtUtc.HasValue && item.ExpiresAtUtc.Value <= nowUtc)
            return false;
        if (item.ValidFromUtc > nowUtc.AddSeconds(5))
            return false;
        if (item.ValidUntilUtc.HasValue && item.ValidUntilUtc.Value <= nowUtc)
            return false;
        if (!string.IsNullOrWhiteSpace(item.SupersededById))
            return false;
        return true;
    }

    /// <summary>
    /// V9 Package 3 Unified Deterministic Scene Builder (used by BOTH scheduled consolidation AND
    /// forget/edit/supersede transactional rebuilds):
    /// - Re-validates live active, expiry, validity window, and supersession
    /// - Selects at most 4 deduplicated member IDs ordered deterministically by pin -> importance -> recency -> id
    /// - Emits compact scrubbed local preview (&lt;=4 bullets x &lt;=90 chars; L2 uses search_summary only, never L3)
    /// </summary>
    internal static MemorySceneRecord? BuildDeterministicMemoryScene(
        string sceneKey,
        IEnumerable<CanonicalMemoryItem> candidates,
        DateTime nowUtc)
    {
        var normalizedKey = NormalizeSceneKey(sceneKey);
        var dedupById = new Dictionary<string, CanonicalMemoryItem>(StringComparer.Ordinal);
        foreach (var item in candidates)
        {
            if (string.IsNullOrWhiteSpace(item.Id))
                continue;
            if (!IsMemoryEligibleAt(item, nowUtc))
                continue;
            if (!string.Equals(NormalizeSceneKey(item.SceneKey), normalizedKey, StringComparison.OrdinalIgnoreCase))
                continue;
            dedupById[item.Id] = item;
        }

        if (dedupById.Count == 0)
            return null;

        var members = dedupById.Values
            .OrderByDescending(m => m.IsPinned)
            .ThenByDescending(m => m.Importance)
            .ThenByDescending(m => m.UpdatedAtUtc)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .Take(MaxSceneMembers)
            .ToList();

        var maxTier = members
            .Select(m => MemorySensitivityHelper.Parse(m.SensitivityTier))
            .Max();

        var parsedTopScopes = PrivacySensitivityClassifier.ParseScopeTags(members[0].ScopeTagsJson);
        var primaryScope = parsedTopScopes.FirstOrDefault(s => !string.Equals(s, "general", StringComparison.OrdinalIgnoreCase))
            ?? parsedTopScopes.FirstOrDefault()
            ?? "general";

        var bullets = new List<string>(members.Count);
        foreach (var m in members)
        {
            var tier = MemorySensitivityHelper.Parse(m.SensitivityTier);
            var rawBullet = (m.IsEncrypted || tier >= MemorySensitivityTier.L2_SensitivePrivate)
                ? (string.IsNullOrWhiteSpace(m.SearchSummary) ? "[Private constraint]" : m.SearchSummary.Trim())
                : (m.Content ?? "").Trim();
            if (string.IsNullOrWhiteSpace(rawBullet))
                continue;
            bullets.Add(rawBullet.Length > MaxSceneBulletChars ? rawBullet[..MaxSceneBulletChars] + "..." : rawBullet);
        }

        return new MemorySceneRecord
        {
            SceneKey = normalizedKey,
            Title = FormatSceneTitle(normalizedKey),
            ScopeTag = primaryScope,
            MaxSensitivityTier = MemorySensitivityHelper.ToCode(maxTier),
            SummaryMarkdown = string.Join("; ", bullets),
            SourceMemoryIdsJson = JsonSerializer.Serialize(members.Select(m => m.Id).ToList()),
            UpdatedAtUtc = nowUtc
        };
    }

    internal static List<MemorySceneRecord> BuildDeterministicMemoryScenes(
        IEnumerable<CanonicalMemoryItem> candidates,
        DateTime nowUtc)
    {
        var grouped = candidates
            .Where(m => IsMemoryEligibleAt(m, nowUtc))
            .GroupBy(m => NormalizeSceneKey(m.SceneKey), StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.Ordinal);

        var scenes = new List<MemorySceneRecord>();
        foreach (var group in grouped)
        {
            var built = BuildDeterministicMemoryScene(group.Key, group, nowUtc);
            if (built != null)
                scenes.Add(built);
        }
        return scenes;
    }

    private static bool AreMemoryScenesSemanticallyEqual(MemorySceneRecord a, MemorySceneRecord b)
        => string.Equals(a.SceneKey, b.SceneKey, StringComparison.Ordinal)
           && string.Equals(a.Title, b.Title, StringComparison.Ordinal)
           && string.Equals(a.ScopeTag, b.ScopeTag, StringComparison.Ordinal)
           && string.Equals(a.MaxSensitivityTier, b.MaxSensitivityTier, StringComparison.Ordinal)
           && string.Equals(a.SummaryMarkdown, b.SummaryMarkdown, StringComparison.Ordinal)
           && string.Equals(a.SourceMemoryIdsJson, b.SourceMemoryIdsJson, StringComparison.Ordinal);

    private static Dictionary<string, MemorySceneRecord> ReadAllMemoryScenesInTx(SqliteConnection conn, SqliteTransaction tx)
    {
        var map = new Dictionary<string, MemorySceneRecord>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT scene_key, title, scope_tag, max_sensitivity_tier, summary_markdown, source_memory_ids_json, updated_at_utc
            FROM memory_scenes;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var rec = new MemorySceneRecord
            {
                SceneKey = reader.GetString(0),
                Title = reader.GetString(1),
                ScopeTag = reader.GetString(2),
                MaxSensitivityTier = reader.GetString(3),
                SummaryMarkdown = reader.GetString(4),
                SourceMemoryIdsJson = reader.GetString(5),
                UpdatedAtUtc = ParseIso(reader.GetString(6))
            };
            map[rec.SceneKey] = rec;
        }
        return map;
    }

    private static List<CanonicalMemoryItem> ReadActiveMemoryItemsInTx(
        SqliteConnection conn,
        SqliteTransaction tx,
        string? sceneKeyFilter = null)
    {
        var list = new List<CanonicalMemoryItem>();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        if (string.IsNullOrWhiteSpace(sceneKeyFilter))
        {
            cmd.CommandText = $"""
                SELECT {MemorySelectColumns}
                FROM memory_items
                WHERE status = 'active'
                  AND COALESCE(sensitivity_tier, 'L0') != 'L3';
                """;
        }
        else
        {
            cmd.CommandText = $"""
                SELECT {MemorySelectColumns}
                FROM memory_items
                WHERE status = 'active'
                  AND COALESCE(sensitivity_tier, 'L0') != 'L3'
                  AND LOWER(COALESCE(NULLIF(TRIM(scene_key), ''), 'general_knowledge')) = LOWER(@sk);
                """;
            cmd.Parameters.AddWithValue("@sk", NormalizeSceneKey(sceneKeyFilter));
        }

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(ReadMemoryItem(reader));
        return list;
    }

    private static void RebuildAffectedMemoryScenesInTx(
        SqliteConnection conn,
        SqliteTransaction tx,
        string changedMemoryId,
        string affectedSceneKey,
        DateTime? nowUtcOverride = null)
    {
        var sceneKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(affectedSceneKey))
            sceneKeys.Add(NormalizeSceneKey(affectedSceneKey));

        // Also catch any existing scene whose source_memory_ids_json references the changed/forgotten ID
        if (!string.IsNullOrWhiteSpace(changedMemoryId))
        {
            using var findScenes = conn.CreateCommand();
            findScenes.Transaction = tx;
            findScenes.CommandText = "SELECT scene_key FROM memory_scenes WHERE source_memory_ids_json LIKE @idLike;";
            findScenes.Parameters.AddWithValue("@idLike", $"%{changedMemoryId}%");
            using var reader = findScenes.ExecuteReader();
            while (reader.Read())
            {
                var k = reader.GetString(0);
                if (!string.IsNullOrWhiteSpace(k))
                    sceneKeys.Add(NormalizeSceneKey(k));
            }
        }

        if (sceneKeys.Count == 0)
            return;

        var nowUtc = nowUtcOverride ?? DateTime.UtcNow;
        var existingScenes = ReadAllMemoryScenesInTx(conn, tx);

        foreach (var sceneKey in sceneKeys)
        {
            // Only rebuild scenes that already exist (or would be updated/deleted), keeping writes minimal and idempotent
            var hasExisting = existingScenes.TryGetValue(sceneKey, out var existingScene);
            if (!hasExisting)
                continue;

            var liveCandidates = ReadActiveMemoryItemsInTx(conn, tx, sceneKey);
            var rebuilt = BuildDeterministicMemoryScene(sceneKey, liveCandidates, nowUtc);
            if (rebuilt == null)
            {
                using var delScene = conn.CreateCommand();
                delScene.Transaction = tx;
                delScene.CommandText = "DELETE FROM memory_scenes WHERE LOWER(scene_key) = LOWER(@sk);";
                delScene.Parameters.AddWithValue("@sk", sceneKey);
                delScene.ExecuteNonQuery();
                continue;
            }

            if (existingScene != null && AreMemoryScenesSemanticallyEqual(existingScene, rebuilt))
                continue;

            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE memory_scenes
                SET title = @title,
                    scope_tag = @scope,
                    max_sensitivity_tier = @tier,
                    summary_markdown = @summary,
                    source_memory_ids_json = @ids,
                    updated_at_utc = @now
                WHERE LOWER(scene_key) = LOWER(@sk);
                """;
            upd.Parameters.AddWithValue("@title", rebuilt.Title);
            upd.Parameters.AddWithValue("@scope", rebuilt.ScopeTag);
            upd.Parameters.AddWithValue("@tier", rebuilt.MaxSensitivityTier);
            upd.Parameters.AddWithValue("@summary", rebuilt.SummaryMarkdown);
            upd.Parameters.AddWithValue("@ids", rebuilt.SourceMemoryIdsJson);
            upd.Parameters.AddWithValue("@now", FormatIso(rebuilt.UpdatedAtUtc));
            upd.Parameters.AddWithValue("@sk", sceneKey);
            upd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// V9 Package 3: Unified transactional scene synchronization for AutoDream consolidation.
    /// Reads live active/valid memory_items inside ONE transaction, computes deterministic bounded scenes,
    /// deletes disappeared/empty scenes, and SKIPS identical writes (fixed-clock idempotent -> 0 mutations on re-run!).
    /// Returns the exact count of scenes created, modified, or deleted.
    /// </summary>
    public int SyncMemoryScenesTransactional(DateTime? nowUtcOverride = null)
    {
        var nowUtc = nowUtcOverride ?? DateTime.UtcNow;
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            var liveItems = ReadActiveMemoryItemsInTx(conn, tx);
            var desiredScenes = BuildDeterministicMemoryScenes(liveItems, nowUtc);
            var desiredByKey = desiredScenes.ToDictionary(s => s.SceneKey, StringComparer.OrdinalIgnoreCase);
            var existingByKey = ReadAllMemoryScenesInTx(conn, tx);

            var mutations = 0;

            // Delete disappeared / empty scenes
            foreach (var existingKey in existingByKey.Keys)
            {
                if (!desiredByKey.ContainsKey(existingKey))
                {
                    using var del = conn.CreateCommand();
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM memory_scenes WHERE scene_key = @sk;";
                    del.Parameters.AddWithValue("@sk", existingKey);
                    mutations += del.ExecuteNonQuery();
                }
            }

            // Upsert only scenes that are new or semantically changed (skip identical writes!)
            foreach (var desired in desiredScenes)
            {
                if (existingByKey.TryGetValue(desired.SceneKey, out var existing)
                    && AreMemoryScenesSemanticallyEqual(existing, desired))
                {
                    continue;
                }

                using var upsert = conn.CreateCommand();
                upsert.Transaction = tx;
                upsert.CommandText = """
                    INSERT INTO memory_scenes(scene_key, title, scope_tag, max_sensitivity_tier, summary_markdown, source_memory_ids_json, updated_at_utc)
                    VALUES(@key, @title, @scope, @tier, @summary, @ids, @updated)
                    ON CONFLICT(scene_key) DO UPDATE SET
                        title = excluded.title,
                        scope_tag = excluded.scope_tag,
                        max_sensitivity_tier = excluded.max_sensitivity_tier,
                        summary_markdown = excluded.summary_markdown,
                        source_memory_ids_json = excluded.source_memory_ids_json,
                        updated_at_utc = excluded.updated_at_utc;
                    """;
                upsert.Parameters.AddWithValue("@key", desired.SceneKey);
                upsert.Parameters.AddWithValue("@title", desired.Title);
                upsert.Parameters.AddWithValue("@scope", desired.ScopeTag);
                upsert.Parameters.AddWithValue("@tier", desired.MaxSensitivityTier);
                upsert.Parameters.AddWithValue("@summary", desired.SummaryMarkdown);
                upsert.Parameters.AddWithValue("@ids", desired.SourceMemoryIdsJson);
                upsert.Parameters.AddWithValue("@updated", FormatIso(desired.UpdatedAtUtc));
                upsert.ExecuteNonQuery();
                mutations++;
            }

            tx.Commit();
            return mutations;
        }
    }

    public long RecordContentHashTombstone(string contentHash, string category = "preference", string sensitivityTier = "L2")
    {
        if (string.IsNullOrWhiteSpace(contentHash))
            return 0;

        var tombstone = new CanonicalMemoryItem
        {
            Category = category,
            MemoryType = "belief",
            Content = MemoryCryptoService.EncryptedDiskPlaceholder,
            Confidence = 1.0,
            Importance = 0.1,
            Provenance = "tombstone",
            Status = "forgotten",
            PreventRelearn = true,
            SensitivityTier = sensitivityTier,
            IsEncrypted = true,
            ContentHash = contentHash.Trim().ToLowerInvariant()
        };
        return UpsertMemoryItem(tombstone);
    }

    public CanonicalMemoryItem? GetMemoryItem(string id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {MemorySelectColumns} FROM memory_items WHERE id = @id LIMIT 1;";
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        return ReadMemoryItem(reader);
    }

    public void RecordMemoryAccess(IEnumerable<string> memoryIds)
    {
        var ids = memoryIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
            return;
        lock (_writeLock)
        {
            var nowIso = FormatIso(DateTime.UtcNow);
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            foreach (var id in ids)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                // Passive recall records access telemetry only; NEVER inflates FSRS stability_days!
                cmd.CommandText = """
                    UPDATE memory_items
                    SET access_count = COALESCE(access_count, 0) + 1,
                        last_accessed_utc = @now
                    WHERE id = @id;
                    """;
                cmd.Parameters.AddWithValue("@now", nowIso);
                cmd.Parameters.AddWithValue("@id", id);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>
    /// V8 FSRS explicit citation reinforcement: increments cited_used_count and increases
    /// stability_days ONLY when elapsed spacing interval since prior touch is >= 1 day.
    /// </summary>
    public void RecordMemoryCitedUsage(IEnumerable<string> memoryIds, DateTime? nowUtcOverride = null)
    {
        var ids = memoryIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
            return;

        var nowUtc = (nowUtcOverride ?? DateTime.UtcNow).ToUniversalTime();
        var nowIso = FormatIso(nowUtc);

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            foreach (var id in ids)
            {
                double curStability = 14.0;
                DateTime? refTime = null;

                using (var sel = conn.CreateCommand())
                {
                    sel.Transaction = tx;
                    // V8.1 FSRS fix: compute spacing strictly from last_cited_utc (fallback created_at_utc),
                    // NEVER last_accessed_utc, so passive recall before citation never resets the interval!
                    sel.CommandText = "SELECT stability_days, COALESCE(last_cited_utc, ''), created_at_utc FROM memory_items WHERE id = @id LIMIT 1;";
                    sel.Parameters.AddWithValue("@id", id);
                    using var reader = sel.ExecuteReader();
                    if (!reader.Read())
                        continue;
                    curStability = reader.IsDBNull(0) ? 14.0 : Math.Max(1.0, reader.GetDouble(0));
                    if (!reader.IsDBNull(1) && !string.IsNullOrWhiteSpace(reader.GetString(1)))
                        refTime = ParseIso(reader.GetString(1));
                    else if (!reader.IsDBNull(2) && !string.IsNullOrWhiteSpace(reader.GetString(2)))
                        refTime = ParseIso(reader.GetString(2));
                }

                var elapsedDays = refTime.HasValue ? (nowUtc - refTime.Value).TotalDays : 1.0;
                var newStability = elapsedDays >= 1.0
                    ? Math.Min(365.0, curStability * (1.0 + (0.55 * Math.Pow(curStability, -0.15))))
                    : curStability;

                using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE memory_items
                    SET cited_used_count = COALESCE(cited_used_count, 0) + 1,
                        stability_days = @stab,
                        last_cited_utc = @now,
                        last_accessed_utc = @now,
                        updated_at_utc = @now
                    WHERE id = @id;
                    """;
                upd.Parameters.AddWithValue("@stab", newStability);
                upd.Parameters.AddWithValue("@now", nowIso);
                upd.Parameters.AddWithValue("@id", id);
                upd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public bool SetMemoryPinned(string id, bool isPinned)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE memory_items SET is_pinned = @pinned, updated_at_utc = @now WHERE id = @id;";
            cmd.Parameters.AddWithValue("@pinned", isPinned ? 1 : 0);
            cmd.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
            cmd.Parameters.AddWithValue("@id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public int CountActiveMemories()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM memory_items WHERE status = 'active';";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public int CountActiveNonL3Memories()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM memory_items WHERE status = 'active' AND UPPER(COALESCE(sensitivity_tier, 'L0')) != 'L3';";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public int CountPendingTasks()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM assistant_tasks WHERE state = 'WaitingApproval';";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public long GetLatestMemoryRevision()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(revision), 0) FROM memory_items;";
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // --- Durable Tasks, Approvals, and Execution Receipts ---

    public AssistantTaskRecord? FindTaskByIdempotencyKey(string idempotencyKey)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, title, capability_id, risk_class, state, idempotency_key, preview_text, payload_json, result_summary, error_message, created_at_utc, updated_at_utc
            FROM assistant_tasks WHERE idempotency_key = @key LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@key", idempotencyKey);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadTask(reader) : null;
    }

    public AssistantTaskRecord? GetTask(string taskId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, title, capability_id, risk_class, state, idempotency_key, preview_text, payload_json, result_summary, error_message, created_at_utc, updated_at_utc
            FROM assistant_tasks WHERE id = @id LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@id", taskId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadTask(reader) : null;
    }

    public void UpsertTask(AssistantTaskRecord task)
    {
        lock (_writeLock)
        {
            task.UpdatedAtUtc = DateTime.UtcNow;
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO assistant_tasks(id, title, capability_id, risk_class, state, idempotency_key, preview_text, payload_json, result_summary, error_message, created_at_utc, updated_at_utc)
                VALUES(@id, @title, @cap, @risk, @state, @idem, @preview, @payload, @summary, @err, @created, @updated)
                ON CONFLICT(id) DO UPDATE SET
                    title = excluded.title,
                    state = excluded.state,
                    preview_text = excluded.preview_text,
                    payload_json = excluded.payload_json,
                    result_summary = excluded.result_summary,
                    error_message = excluded.error_message,
                    updated_at_utc = excluded.updated_at_utc;
                """;
            cmd.Parameters.AddWithValue("@id", task.Id);
            cmd.Parameters.AddWithValue("@title", task.Title);
            cmd.Parameters.AddWithValue("@cap", task.CapabilityId);
            cmd.Parameters.AddWithValue("@risk", task.RiskClass.ToString());
            cmd.Parameters.AddWithValue("@state", task.State.ToString());
            cmd.Parameters.AddWithValue("@idem", task.IdempotencyKey);
            cmd.Parameters.AddWithValue("@preview", task.PreviewText);
            cmd.Parameters.AddWithValue("@payload", task.PayloadJson);
            cmd.Parameters.AddWithValue("@summary", task.ResultSummary);
            cmd.Parameters.AddWithValue("@err", task.ErrorMessage);
            cmd.Parameters.AddWithValue("@created", FormatIso(task.CreatedAtUtc));
            cmd.Parameters.AddWithValue("@updated", FormatIso(task.UpdatedAtUtc));
            cmd.ExecuteNonQuery();
        }
    }

    public List<AssistantTaskRecord> ListTasks(AssistantTaskState? stateFilter = null)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = stateFilter.HasValue
            ? "SELECT id, title, capability_id, risk_class, state, idempotency_key, preview_text, payload_json, result_summary, error_message, created_at_utc, updated_at_utc FROM assistant_tasks WHERE state = @state ORDER BY updated_at_utc DESC;"
            : "SELECT id, title, capability_id, risk_class, state, idempotency_key, preview_text, payload_json, result_summary, error_message, created_at_utc, updated_at_utc FROM assistant_tasks ORDER BY updated_at_utc DESC LIMIT 100;";
        if (stateFilter.HasValue)
            cmd.Parameters.AddWithValue("@state", stateFilter.Value.ToString());
        var list = new List<AssistantTaskRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(ReadTask(reader));
        return list;
    }

    public void InsertApprovalDecision(ApprovalDecisionRecord decision)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO approval_decisions(id, task_id, decision, edited_payload_json, decided_at_utc)
                VALUES(@id, @tid, @dec, @edited, @at);
                """;
            cmd.Parameters.AddWithValue("@id", decision.Id);
            cmd.Parameters.AddWithValue("@tid", decision.TaskId);
            cmd.Parameters.AddWithValue("@dec", decision.Decision);
            cmd.Parameters.AddWithValue("@edited", (object?)decision.EditedPayloadJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@at", FormatIso(decision.DecidedAtUtc));
            cmd.ExecuteNonQuery();
        }
    }

    public void UpsertReceipt(ExecutionReceiptRecord receipt)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO execution_receipts(id, task_id, capability_id, summary, affected_resource, undo_payload_json, can_undo, undone_at_utc, executed_at_utc)
                VALUES(@id, @tid, @cap, @summary, @res, @undo, @canUndo, @undone, @at)
                ON CONFLICT(id) DO UPDATE SET
                    summary = excluded.summary,
                    can_undo = excluded.can_undo,
                    undone_at_utc = excluded.undone_at_utc;
                """;
            cmd.Parameters.AddWithValue("@id", receipt.Id);
            cmd.Parameters.AddWithValue("@tid", receipt.TaskId);
            cmd.Parameters.AddWithValue("@cap", receipt.CapabilityId);
            cmd.Parameters.AddWithValue("@summary", receipt.Summary);
            cmd.Parameters.AddWithValue("@res", receipt.AffectedResource);
            cmd.Parameters.AddWithValue("@undo", receipt.UndoPayloadJson);
            cmd.Parameters.AddWithValue("@canUndo", receipt.CanUndo ? 1 : 0);
            cmd.Parameters.AddWithValue("@undone", receipt.UndoneAtUtc.HasValue ? FormatIso(receipt.UndoneAtUtc.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("@at", FormatIso(receipt.ExecutedAtUtc));
            cmd.ExecuteNonQuery();
        }
    }

    public ExecutionReceiptRecord? GetReceipt(string receiptId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, task_id, capability_id, summary, affected_resource, undo_payload_json, can_undo, undone_at_utc, executed_at_utc
            FROM execution_receipts WHERE id = @id LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@id", receiptId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadReceipt(reader) : null;
    }

    public ExecutionReceiptRecord? GetReceiptForTask(string taskId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, task_id, capability_id, summary, affected_resource, undo_payload_json, can_undo, undone_at_utc, executed_at_utc
            FROM execution_receipts WHERE task_id = @tid ORDER BY executed_at_utc DESC LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@tid", taskId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadReceipt(reader) : null;
    }

    public List<ExecutionReceiptRecord> ListReceipts(int limit = 50)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, task_id, capability_id, summary, affected_resource, undo_payload_json, can_undo, undone_at_utc, executed_at_utc
            FROM execution_receipts ORDER BY executed_at_utc DESC LIMIT @lim;
            """;
        cmd.Parameters.AddWithValue("@lim", limit);
        var list = new List<ExecutionReceiptRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(ReadReceipt(reader));
        return list;
    }

    // --- Scratch Notes & Versions ---

    public ScratchNoteRecord? GetScratchNoteBySlug(string slug)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT note_id, slug, title, relative_path, current_version, updated_at_utc FROM scratch_notes WHERE slug = @slug LIMIT 1;";
        cmd.Parameters.AddWithValue("@slug", slug);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        return new ScratchNoteRecord
        {
            NoteId = reader.GetString(0),
            Slug = reader.GetString(1),
            Title = reader.GetString(2),
            RelativePath = reader.GetString(3),
            CurrentVersion = reader.GetInt32(4),
            UpdatedAtUtc = ParseIso(reader.GetString(5))
        };
    }

    public void SaveScratchNoteVersion(ScratchNoteRecord note, string content)
    {
        lock (_writeLock)
        {
            note.UpdatedAtUtc = DateTime.UtcNow;
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            using var upsertNote = conn.CreateCommand();
            upsertNote.Transaction = tx;
            upsertNote.CommandText = """
                INSERT INTO scratch_notes(note_id, slug, title, relative_path, current_version, updated_at_utc)
                VALUES(@nid, @slug, @title, @path, @ver, @at)
                ON CONFLICT(note_id) DO UPDATE SET
                    title = excluded.title,
                    relative_path = excluded.relative_path,
                    current_version = excluded.current_version,
                    updated_at_utc = excluded.updated_at_utc;
                """;
            upsertNote.Parameters.AddWithValue("@nid", note.NoteId);
            upsertNote.Parameters.AddWithValue("@slug", note.Slug);
            upsertNote.Parameters.AddWithValue("@title", note.Title);
            upsertNote.Parameters.AddWithValue("@path", note.RelativePath);
            upsertNote.Parameters.AddWithValue("@ver", note.CurrentVersion);
            upsertNote.Parameters.AddWithValue("@at", FormatIso(note.UpdatedAtUtc));
            upsertNote.ExecuteNonQuery();

            using var insertVer = conn.CreateCommand();
            insertVer.Transaction = tx;
            insertVer.CommandText = """
                INSERT INTO scratch_note_versions(id, note_id, version, content, created_at_utc)
                VALUES(@id, @nid, @ver, @content, @at);
                """;
            insertVer.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("N")[..12]);
            insertVer.Parameters.AddWithValue("@nid", note.NoteId);
            insertVer.Parameters.AddWithValue("@ver", note.CurrentVersion);
            insertVer.Parameters.AddWithValue("@content", content);
            insertVer.Parameters.AddWithValue("@at", FormatIso(DateTime.UtcNow));
            insertVer.ExecuteNonQuery();

            tx.Commit();
        }
    }

    // --- Audit Log ---

    public void AppendAudit(string category, string action, string outcome, string details = "")
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO audit_log(timestamp_utc, category, action, outcome, details)
                VALUES(@at, @cat, @act, @out, @det);
                """;
            cmd.Parameters.AddWithValue("@at", FormatIso(DateTime.UtcNow));
            cmd.Parameters.AddWithValue("@cat", category);
            cmd.Parameters.AddWithValue("@act", action);
            cmd.Parameters.AddWithValue("@out", outcome);
            cmd.Parameters.AddWithValue("@det", details);
            cmd.ExecuteNonQuery();
        }
    }

    public List<AuditLogEntry> ListAuditLog(int limit = 100)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, timestamp_utc, category, action, outcome, details FROM audit_log ORDER BY id DESC LIMIT @lim;";
        cmd.Parameters.AddWithValue("@lim", limit);
        var list = new List<AuditLogEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new AuditLogEntry
            {
                Id = reader.GetInt64(0),
                TimestampUtc = ParseIso(reader.GetString(1)),
                Category = reader.GetString(2),
                Action = reader.GetString(3),
                Outcome = reader.GetString(4),
                Details = reader.GetString(5)
            });
        }
        return list;
    }

    public int PruneAuditLog(int keepLatest = 10000)
    {
        var keep = Math.Max(100, keepLatest);
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM audit_log
                WHERE id NOT IN (
                    SELECT id FROM audit_log ORDER BY id DESC LIMIT @keep
                );
                """;
            cmd.Parameters.AddWithValue("@keep", keep);
            return cmd.ExecuteNonQuery();
        }
    }

    private static AssistantTaskRecord ReadTask(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        Title = reader.GetString(1),
        CapabilityId = reader.GetString(2),
        RiskClass = Enum.TryParse<RiskClass>(reader.GetString(3), out var rc) ? rc : RiskClass.R1_WriteLocalReversible,
        State = Enum.TryParse<AssistantTaskState>(reader.GetString(4), out var st) ? st : AssistantTaskState.Created,
        IdempotencyKey = reader.GetString(5),
        PreviewText = reader.GetString(6),
        PayloadJson = reader.GetString(7),
        ResultSummary = reader.GetString(8),
        ErrorMessage = reader.GetString(9),
        CreatedAtUtc = ParseIso(reader.GetString(10)),
        UpdatedAtUtc = ParseIso(reader.GetString(11))
    };

    private static ExecutionReceiptRecord ReadReceipt(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        TaskId = reader.GetString(1),
        CapabilityId = reader.GetString(2),
        Summary = reader.GetString(3),
        AffectedResource = reader.GetString(4),
        UndoPayloadJson = reader.GetString(5),
        CanUndo = reader.GetInt32(6) == 1,
        UndoneAtUtc = reader.IsDBNull(7) ? null : ParseIso(reader.GetString(7)),
        ExecutedAtUtc = ParseIso(reader.GetString(8))
    };

    private static string FormatIso(DateTime dt) => dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTime ParseIso(string raw) =>
        DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed.ToUniversalTime()
            : DateTime.UtcNow;

    // --- Local Knowledge Base (FTS5 + Incremental Indexing) ---

    public void UpsertKnowledgeRoot(KnowledgeRootRecord root)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO knowledge_roots(id, folder_path, display_name, added_at_utc, last_indexed_utc, doc_count)
                VALUES(@id, @path, @name, @added, @indexed, @cnt)
                ON CONFLICT(folder_path) DO UPDATE SET
                    display_name = excluded.display_name,
                    last_indexed_utc = excluded.last_indexed_utc,
                    doc_count = excluded.doc_count;
                """;
            cmd.Parameters.AddWithValue("@id", root.Id);
            cmd.Parameters.AddWithValue("@path", root.FolderPath);
            cmd.Parameters.AddWithValue("@name", root.DisplayName);
            cmd.Parameters.AddWithValue("@added", FormatIso(root.AddedAtUtc));
            cmd.Parameters.AddWithValue("@indexed", FormatIso(root.LastIndexedUtc));
            cmd.Parameters.AddWithValue("@cnt", root.DocumentCount);
            cmd.ExecuteNonQuery();
        }
    }

    public List<KnowledgeRootRecord> ListKnowledgeRoots()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, folder_path, display_name, added_at_utc, last_indexed_utc, doc_count FROM knowledge_roots ORDER BY display_name ASC;";
        var list = new List<KnowledgeRootRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new KnowledgeRootRecord
            {
                Id = reader.GetString(0),
                FolderPath = reader.GetString(1),
                DisplayName = reader.GetString(2),
                AddedAtUtc = ParseIso(reader.GetString(3)),
                LastIndexedUtc = ParseIso(reader.GetString(4)),
                DocumentCount = reader.GetInt32(5)
            });
        }
        return list;
    }

    public bool RemoveKnowledgeRoot(string rootId)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            using (var delFts = conn.CreateCommand())
            {
                delFts.Transaction = tx;
                delFts.CommandText = """
                    DELETE FROM knowledge_chunks_fts
                    WHERE chunk_id IN (
                        SELECT c.id FROM knowledge_chunks c
                        INNER JOIN knowledge_documents d ON d.id = c.doc_id
                        WHERE d.root_id = @rid
                    );
                    """;
                delFts.Parameters.AddWithValue("@rid", rootId);
                delFts.ExecuteNonQuery();
            }

            int affected;
            using (var delRoot = conn.CreateCommand())
            {
                delRoot.Transaction = tx;
                delRoot.CommandText = "DELETE FROM knowledge_roots WHERE id = @rid;";
                delRoot.Parameters.AddWithValue("@rid", rootId);
                affected = delRoot.ExecuteNonQuery();
            }

            tx.Commit();
            return affected > 0;
        }
    }

    public Dictionary<string, (string DocId, string ContentHash)> GetDocumentHashesForRoot(string rootId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, full_path, content_hash FROM knowledge_documents WHERE root_id = @rid;";
        cmd.Parameters.AddWithValue("@rid", rootId);
        var map = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            map[reader.GetString(1)] = (reader.GetString(0), reader.GetString(2));
        return map;
    }

    public void DeleteKnowledgeDocument(string docId)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            using (var delFts = conn.CreateCommand())
            {
                delFts.Transaction = tx;
                delFts.CommandText = "DELETE FROM knowledge_chunks_fts WHERE chunk_id IN (SELECT id FROM knowledge_chunks WHERE doc_id = @did);";
                delFts.Parameters.AddWithValue("@did", docId);
                delFts.ExecuteNonQuery();
            }

            using (var delDoc = conn.CreateCommand())
            {
                delDoc.Transaction = tx;
                delDoc.CommandText = "DELETE FROM knowledge_documents WHERE id = @did;";
                delDoc.Parameters.AddWithValue("@did", docId);
                delDoc.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public void ReplaceKnowledgeDocument(
        string docId,
        string rootId,
        string relativePath,
        string fullPath,
        string contentHash,
        int lineCount,
        IReadOnlyList<(string ChunkId, int StartLine, int EndLine, string Content, int RedactedCount)> chunks)
    {
        ReplaceKnowledgeDocumentsBatch(new[]
        {
            (docId, rootId, relativePath, fullPath, contentHash, lineCount, chunks)
        });
    }

    /// <summary>
    /// Atomically replaces multiple knowledge documents and their FTS5 chunks in a single WAL transaction,
    /// resolving overlapping full_path IDs cleanly so foreign key constraints never fail.
    /// </summary>
    public void ReplaceKnowledgeDocumentsBatch(
        IEnumerable<(string DocId, string RootId, string RelativePath, string FullPath, string ContentHash, int LineCount, IReadOnlyList<(string ChunkId, int StartLine, int EndLine, string Content, int RedactedCount)> Chunks)> docs)
    {
        var adapted = docs.Select(d => (
            d.DocId,
            d.RootId,
            d.RelativePath,
            d.FullPath,
            d.ContentHash,
            d.LineCount,
            (IReadOnlyList<(string ChunkId, int StartLine, int EndLine, string Content, int RedactedCount, string SectionBreadcrumb)>)
            d.Chunks.Select(c => (c.ChunkId, c.StartLine, c.EndLine, c.Content, c.RedactedCount, "")).ToList()));
        ReplaceKnowledgeDocumentsBatchWithBreadcrumbs(adapted);
    }

    public void ReplaceKnowledgeDocumentsBatchWithBreadcrumbs(
        IEnumerable<(string DocId, string RootId, string RelativePath, string FullPath, string ContentHash, int LineCount, IReadOnlyList<(string ChunkId, int StartLine, int EndLine, string Content, int RedactedCount, string SectionBreadcrumb)> Chunks)> docs)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            var nowIso = FormatIso(DateTime.UtcNow);

            foreach (var (requestedDocId, rootId, relativePath, fullPath, contentHash, lineCount, chunks) in docs)
            {
                // Resolve canonical doc id by full_path so overlapping roots never violate FK constraints
                string effectiveDocId;
                using (var findCmd = conn.CreateCommand())
                {
                    findCmd.Transaction = tx;
                    findCmd.CommandText = "SELECT id FROM knowledge_documents WHERE full_path = @full LIMIT 1;";
                    findCmd.Parameters.AddWithValue("@full", fullPath);
                    effectiveDocId = findCmd.ExecuteScalar() as string ?? requestedDocId;
                }

                using (var delFts = conn.CreateCommand())
                {
                    delFts.Transaction = tx;
                    delFts.CommandText = "DELETE FROM knowledge_chunks_fts WHERE chunk_id IN (SELECT id FROM knowledge_chunks WHERE doc_id = @did);";
                    delFts.Parameters.AddWithValue("@did", effectiveDocId);
                    delFts.ExecuteNonQuery();
                }

                using (var delChunks = conn.CreateCommand())
                {
                    delChunks.Transaction = tx;
                    delChunks.CommandText = "DELETE FROM knowledge_chunks WHERE doc_id = @did;";
                    delChunks.Parameters.AddWithValue("@did", effectiveDocId);
                    delChunks.ExecuteNonQuery();
                }

                using (var upsertDoc = conn.CreateCommand())
                {
                    upsertDoc.Transaction = tx;
                    upsertDoc.CommandText = """
                        INSERT INTO knowledge_documents(id, root_id, relative_path, full_path, content_hash, line_count, indexed_at_utc)
                        VALUES(@id, @rid, @rel, @full, @hash, @lines, @at)
                        ON CONFLICT(full_path) DO UPDATE SET
                            root_id = excluded.root_id,
                            relative_path = excluded.relative_path,
                            content_hash = excluded.content_hash,
                            line_count = excluded.line_count,
                            indexed_at_utc = excluded.indexed_at_utc;
                        """;
                    upsertDoc.Parameters.AddWithValue("@id", effectiveDocId);
                    upsertDoc.Parameters.AddWithValue("@rid", rootId);
                    upsertDoc.Parameters.AddWithValue("@rel", relativePath);
                    upsertDoc.Parameters.AddWithValue("@full", fullPath);
                    upsertDoc.Parameters.AddWithValue("@hash", contentHash);
                    upsertDoc.Parameters.AddWithValue("@lines", lineCount);
                    upsertDoc.Parameters.AddWithValue("@at", nowIso);
                    upsertDoc.ExecuteNonQuery();
                }

                foreach (var (chunkId, startLine, endLine, content, redactedCount, breadcrumb) in chunks)
                {
                    using (var insChunk = conn.CreateCommand())
                    {
                        insChunk.Transaction = tx;
                        insChunk.CommandText = """
                            INSERT INTO knowledge_chunks(id, doc_id, start_line, end_line, content, redacted_count, section_breadcrumb)
                            VALUES(@cid, @did, @sl, @el, @content, @red, @bc);
                            """;
                        insChunk.Parameters.AddWithValue("@cid", chunkId);
                        insChunk.Parameters.AddWithValue("@did", effectiveDocId);
                        insChunk.Parameters.AddWithValue("@sl", startLine);
                        insChunk.Parameters.AddWithValue("@el", endLine);
                        insChunk.Parameters.AddWithValue("@content", content);
                        insChunk.Parameters.AddWithValue("@red", redactedCount);
                        insChunk.Parameters.AddWithValue("@bc", breadcrumb ?? "");
                        insChunk.ExecuteNonQuery();
                    }

                    using (var insFts = conn.CreateCommand())
                    {
                        insFts.Transaction = tx;
                        insFts.CommandText = "INSERT INTO knowledge_chunks_fts(chunk_id, content) VALUES(@cid, @content);";
                        insFts.Parameters.AddWithValue("@cid", chunkId);
                        var ftsContent = string.IsNullOrWhiteSpace(breadcrumb) ? content : $"{breadcrumb}\n{content}";
                        insFts.Parameters.AddWithValue("@content", BuildFtsIndexableText(relativePath, ftsContent));
                        insFts.ExecuteNonQuery();
                    }
                }
            }

            tx.Commit();
        }
    }

    public (string DocId, string RootId, string RelativePath, string FullPath, int LineCount)? GetKnowledgeDocument(string docId)
    {
        var doc = GetKnowledgeDocumentWithHash(docId);
        return doc == null
            ? null
            : (doc.Value.DocId, doc.Value.RootId, doc.Value.RelativePath, doc.Value.FullPath, doc.Value.LineCount);
    }

    public (string DocId, string RootId, string RelativePath, string FullPath, int LineCount, string ContentHash)? GetKnowledgeDocumentWithHash(string docId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, root_id, relative_path, full_path, line_count, COALESCE(content_hash, '') FROM knowledge_documents WHERE id = @id LIMIT 1;";
        cmd.Parameters.AddWithValue("@id", docId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        return (reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.GetString(5));
    }

    internal static string BuildFtsIndexableText(string relativePath, string content)
    {
        var baseText = $"{relativePath}\n{content}";
        var bigrams = ExtractCjkBigrams(baseText, maxBigrams: 2000);
        return bigrams.Count == 0 ? baseText : $"{baseText}\n{string.Join(' ', bigrams)}";
    }

    private static List<string> ExtractCjkBigrams(string text, int maxBigrams)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        var run = new StringBuilder();

        void FlushRun()
        {
            if (run.Length >= 2)
            {
                for (var i = 0; i < run.Length - 1 && list.Count < maxBigrams; i++)
                {
                    var bg = run.ToString(i, 2);
                    if (seen.Add(bg))
                        list.Add(bg);
                }
            }
            run.Clear();
        }

        foreach (var ch in text)
        {
            if (ch >= 0x4E00 && ch <= 0x9FFF)
            {
                run.Append(ch);
            }
            else if (run.Length > 0)
            {
                FlushRun();
                if (list.Count >= maxBigrams)
                    break;
            }
        }
        if (run.Length > 0 && list.Count < maxBigrams)
            FlushRun();

        return list;
    }

    private static readonly char[] KnowledgeQueryDelimiters =
    {
        ' ', '\t', '\r', '\n', ',', '.', '?', '!', ':', ';', '"', '\'', '(', ')', '[', ']', '/', '\\', '-', '_',
        '、', '，', '。', '：', '；', '？', '！', '（', '）', '【', '】', '“', '”', '《', '》', '—'
    };

    private static readonly char[] FilenameStemDelimiters =
    {
        ' ', '\t', '\r', '\n', ',', '?', '!', ':', ';', '"', '\'', '(', ')', '[', ']', '/', '\\',
        '、', '，', '。', '：', '；', '？', '！', '（', '）', '【', '】', '“', '”', '《', '》', '—'
    };

    public List<KnowledgeSearchHit> SearchKnowledgeChunks(string query, int limit = 6)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new List<KnowledgeSearchHit>();

        var hits = new List<KnowledgeSearchHit>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Preserve filename/identifier stems like `meeting_nov28` or `q3_financials.md`
        var filenameCandidates = query
            .Split(FilenameStemDelimiters, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 4 && t.All(ch => ch < 128 && (char.IsLetterOrDigit(ch) || ch is '_' or '.' or '-')))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToArray();

        var rawTokens = query
            .Split(KnowledgeQueryDelimiters, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToList();

        // Expand CJK runs into overlapping bigrams so FTS5 unicode61 matches Chinese infix phrases cleanly
        var ftsTerms = new List<string>();
        var seenTerm = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tok in rawTokens)
        {
            if (seenTerm.Add(tok))
                ftsTerms.Add(tok);
            foreach (var bg in ExtractCjkBigrams(tok, maxBigrams: 8))
            {
                if (seenTerm.Add(bg))
                    ftsTerms.Add(bg);
            }
            if (ftsTerms.Count >= 18)
                break;
        }
        var tokens = ftsTerms.ToArray();

        using var conn = OpenConnection();

        // 0. Priority filename / relative_path match (capped so large files never starve FTS5 content chunks)
        var pathCap = limit > 1 ? Math.Max(1, limit / 2) : 1;
        foreach (var stem in filenameCandidates)
        {
            if (hits.Count >= pathCap)
                break;
            using var pathCmd = conn.CreateCommand();
            pathCmd.CommandText = """
                SELECT d.id, d.relative_path, d.full_path, c.start_line, c.end_line, c.content, COALESCE(c.section_breadcrumb, '')
                FROM knowledge_chunks c
                INNER JOIN knowledge_documents d ON d.id = c.doc_id
                WHERE LOWER(d.relative_path) LIKE @stem
                ORDER BY c.start_line ASC
                LIMIT @lim;
                """;
            pathCmd.Parameters.AddWithValue("@stem", $"%{stem.ToLowerInvariant()}%");
            pathCmd.Parameters.AddWithValue("@lim", Math.Max(1, pathCap - hits.Count));
            using var reader = pathCmd.ExecuteReader();
            while (reader.Read())
            {
                var docId = reader.GetString(0);
                var startLine = reader.GetInt32(3);
                var endLine = reader.GetInt32(4);
                if (!seen.Add($"{docId}:{startLine}:{endLine}"))
                    continue;
                hits.Add(new KnowledgeSearchHit(
                    docId,
                    reader.GetString(1),
                    reader.GetString(2),
                    startLine,
                    endLine,
                    reader.GetString(5),
                    25.0,
                    reader.GetString(6)));
            }
        }

        // 1. Try fast FTS5 BM25 search when terms exist
        if (tokens.Length > 0 && hits.Count < limit)
        {
            var ftsExpr = string.Join(" OR ", tokens.Select(t => $"\"{t.Replace("\"", "", StringComparison.Ordinal)}\"*"));
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT d.id, d.relative_path, d.full_path, c.start_line, c.end_line, c.content, -bm25(knowledge_chunks_fts) AS rank_score, COALESCE(c.section_breadcrumb, '')
                    FROM knowledge_chunks_fts
                    INNER JOIN knowledge_chunks c ON c.id = knowledge_chunks_fts.chunk_id
                    INNER JOIN knowledge_documents d ON d.id = c.doc_id
                    WHERE knowledge_chunks_fts MATCH @expr
                    ORDER BY bm25(knowledge_chunks_fts) ASC
                    LIMIT @lim;
                    """;
                cmd.Parameters.AddWithValue("@expr", ftsExpr);
                cmd.Parameters.AddWithValue("@lim", limit);
                using var reader = cmd.ExecuteReader();
                while (reader.Read() && hits.Count < limit)
                {
                    var docId = reader.GetString(0);
                    var startLine = reader.GetInt32(3);
                    var endLine = reader.GetInt32(4);
                    if (!seen.Add($"{docId}:{startLine}:{endLine}"))
                        continue;
                    hits.Add(new KnowledgeSearchHit(
                        docId,
                        reader.GetString(1),
                        reader.GetString(2),
                        startLine,
                        endLine,
                        reader.GetString(5),
                        Math.Max(0.1, reader.GetDouble(6)),
                        reader.GetString(7)));
                }
            }
            catch
            {
                // Fallback to LIKE search below for exotic syntax / CJK substrings
            }
        }

        // 2. Fallback / CJK substring scan if FTS5 returned nothing
        if (hits.Count == 0)
        {
            var likeTerm = tokens.Length > 0 ? tokens[0] : query.Trim();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT d.id, d.relative_path, d.full_path, c.start_line, c.end_line, c.content, COALESCE(c.section_breadcrumb, '')
                FROM knowledge_chunks c
                INNER JOIN knowledge_documents d ON d.id = c.doc_id
                WHERE LOWER(c.content) LIKE @q OR LOWER(d.relative_path) LIKE @q OR LOWER(COALESCE(c.section_breadcrumb, '')) LIKE @q
                LIMIT @lim;
                """;
            cmd.Parameters.AddWithValue("@q", $"%{likeTerm.ToLowerInvariant()}%");
            cmd.Parameters.AddWithValue("@lim", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                hits.Add(new KnowledgeSearchHit(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt32(3),
                    reader.GetInt32(4),
                    reader.GetString(5),
                    1.0,
                    reader.GetString(6)));
            }
        }

        return hits;
    }

    public int GetTotalKnowledgeDocumentCount()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM knowledge_documents;";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // --- Read-Only Calendar & Mail Connectors ---

    public void UpsertConnectorSource(ConnectorSourceRecord source)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO connector_sources(id, kind, source_path, display_name, enabled, last_synced_utc, item_count)
                VALUES(@id, @kind, @path, @name, @enabled, @synced, @cnt)
                ON CONFLICT(source_path) DO UPDATE SET
                    display_name = excluded.display_name,
                    enabled = excluded.enabled,
                    last_synced_utc = excluded.last_synced_utc,
                    item_count = excluded.item_count;
                """;
            cmd.Parameters.AddWithValue("@id", source.Id);
            cmd.Parameters.AddWithValue("@kind", source.Kind);
            cmd.Parameters.AddWithValue("@path", source.SourcePath);
            cmd.Parameters.AddWithValue("@name", source.DisplayName);
            cmd.Parameters.AddWithValue("@enabled", source.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@synced", FormatIso(source.LastSyncedUtc));
            cmd.Parameters.AddWithValue("@cnt", source.ItemCount);
            cmd.ExecuteNonQuery();
        }
    }

    public List<ConnectorSourceRecord> ListConnectorSources()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, kind, source_path, display_name, enabled, last_synced_utc, item_count FROM connector_sources ORDER BY kind ASC, display_name ASC;";
        var list = new List<ConnectorSourceRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ConnectorSourceRecord
            {
                Id = reader.GetString(0),
                Kind = reader.GetString(1),
                SourcePath = reader.GetString(2),
                DisplayName = reader.GetString(3),
                Enabled = reader.GetInt32(4) == 1,
                LastSyncedUtc = ParseIso(reader.GetString(5)),
                ItemCount = reader.GetInt32(6)
            });
        }
        return list;
    }

    public bool RemoveConnectorSource(string sourceId)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM connector_sources WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", sourceId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public void UpsertConnectorItem(ConnectorItemRecord item)
    {
        lock (_writeLock)
        {
            item.UpdatedAtUtc = DateTime.UtcNow;
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO connector_items(id, source_id, external_uid, kind, title, sender, location, timestamp_utc, preview_text, redacted_count, updated_at_utc)
                VALUES(@id, @sid, @uid, @kind, @title, @sender, @loc, @ts, @preview, @red, @upd)
                ON CONFLICT(source_id, external_uid) DO UPDATE SET
                    title = excluded.title,
                    sender = excluded.sender,
                    location = excluded.location,
                    timestamp_utc = excluded.timestamp_utc,
                    preview_text = excluded.preview_text,
                    redacted_count = excluded.redacted_count,
                    updated_at_utc = excluded.updated_at_utc;
                """;
            cmd.Parameters.AddWithValue("@id", item.Id);
            cmd.Parameters.AddWithValue("@sid", item.SourceId);
            cmd.Parameters.AddWithValue("@uid", item.ExternalUid);
            cmd.Parameters.AddWithValue("@kind", item.Kind);
            cmd.Parameters.AddWithValue("@title", item.Title);
            cmd.Parameters.AddWithValue("@sender", item.Sender);
            cmd.Parameters.AddWithValue("@loc", item.Location);
            cmd.Parameters.AddWithValue("@ts", FormatIso(item.TimestampUtc));
            cmd.Parameters.AddWithValue("@preview", item.PreviewText);
            cmd.Parameters.AddWithValue("@red", item.RedactedCount);
            cmd.Parameters.AddWithValue("@upd", FormatIso(item.UpdatedAtUtc));
            cmd.ExecuteNonQuery();
        }
    }

    public List<ConnectorItemRecord> ListConnectorItems(string? kindFilter = null, string? query = null, int limit = 50)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        var sql = """
            SELECT id, source_id, external_uid, kind, title, sender, location, timestamp_utc, preview_text, redacted_count, updated_at_utc
            FROM connector_items
            WHERE 1=1
            """;
        if (!string.IsNullOrWhiteSpace(kindFilter))
        {
            sql += " AND kind = @kind";
            cmd.Parameters.AddWithValue("@kind", kindFilter);
        }
        if (!string.IsNullOrWhiteSpace(query))
        {
            sql += " AND (LOWER(title) LIKE @q OR LOWER(sender) LIKE @q OR LOWER(preview_text) LIKE @q)";
            cmd.Parameters.AddWithValue("@q", $"%{query.Trim().ToLowerInvariant()}%");
        }
        sql += kindFilter == "calendar_event"
            ? " ORDER BY timestamp_utc ASC LIMIT @lim;"
            : " ORDER BY timestamp_utc DESC LIMIT @lim;";
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@lim", limit);

        var list = new List<ConnectorItemRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ConnectorItemRecord
            {
                Id = reader.GetString(0),
                SourceId = reader.GetString(1),
                ExternalUid = reader.GetString(2),
                Kind = reader.GetString(3),
                Title = reader.GetString(4),
                Sender = reader.GetString(5),
                Location = reader.GetString(6),
                TimestampUtc = ParseIso(reader.GetString(7)),
                PreviewText = reader.GetString(8),
                RedactedCount = reader.GetInt32(9),
                UpdatedAtUtc = ParseIso(reader.GetString(10))
            });
        }
        return list;
    }

    public void UpsertConnectorItemsBatch(IEnumerable<ConnectorItemRecord> items)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            foreach (var item in items)
            {
                item.UpdatedAtUtc = DateTime.UtcNow;
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO connector_items(id, source_id, external_uid, kind, title, sender, location, timestamp_utc, preview_text, redacted_count, updated_at_utc)
                    VALUES(@id, @sid, @uid, @kind, @title, @sender, @loc, @ts, @preview, @red, @upd)
                    ON CONFLICT(source_id, external_uid) DO UPDATE SET
                        title = excluded.title,
                        sender = excluded.sender,
                        location = excluded.location,
                        timestamp_utc = excluded.timestamp_utc,
                        preview_text = excluded.preview_text,
                        redacted_count = excluded.redacted_count,
                        updated_at_utc = excluded.updated_at_utc;
                    """;
                cmd.Parameters.AddWithValue("@id", item.Id);
                cmd.Parameters.AddWithValue("@sid", item.SourceId);
                cmd.Parameters.AddWithValue("@uid", item.ExternalUid);
                cmd.Parameters.AddWithValue("@kind", item.Kind);
                cmd.Parameters.AddWithValue("@title", item.Title);
                cmd.Parameters.AddWithValue("@sender", item.Sender);
                cmd.Parameters.AddWithValue("@loc", item.Location);
                cmd.Parameters.AddWithValue("@ts", FormatIso(item.TimestampUtc));
                cmd.Parameters.AddWithValue("@preview", item.PreviewText);
                cmd.Parameters.AddWithValue("@red", item.RedactedCount);
                cmd.Parameters.AddWithValue("@upd", FormatIso(item.UpdatedAtUtc));
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public int PruneStaleConnectorItems(string sourceId, IReadOnlySet<string> retainedExternalUids)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            var existing = new List<(string Id, string Uid)>();
            using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT id, external_uid FROM connector_items WHERE source_id = @sid;";
                sel.Parameters.AddWithValue("@sid", sourceId);
                using var reader = sel.ExecuteReader();
                while (reader.Read())
                    existing.Add((reader.GetString(0), reader.GetString(1)));
            }

            var removed = 0;
            foreach (var (id, uid) in existing)
            {
                if (!retainedExternalUids.Contains(uid))
                {
                    using var del = conn.CreateCommand();
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM connector_items WHERE id = @id;";
                    del.Parameters.AddWithValue("@id", id);
                    removed += del.ExecuteNonQuery();
                }
            }
            tx.Commit();
            return removed;
        }
    }

    public int CountConnectorItems(string kind)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM connector_items WHERE kind = @kind;";
        cmd.Parameters.AddWithValue("@kind", kind);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public List<ConnectorItemRecord> ListUpcomingCalendarEvents(DateTime fromUtc, DateTime toUtc, int limit = 20)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, source_id, external_uid, kind, title, sender, location, timestamp_utc, preview_text, redacted_count, updated_at_utc
            FROM connector_items
            WHERE kind = 'calendar_event' AND timestamp_utc >= @from AND timestamp_utc <= @to
            ORDER BY timestamp_utc ASC
            LIMIT @lim;
            """;
        cmd.Parameters.AddWithValue("@from", FormatIso(fromUtc));
        cmd.Parameters.AddWithValue("@to", FormatIso(toUtc));
        cmd.Parameters.AddWithValue("@lim", limit);
        var list = new List<ConnectorItemRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ConnectorItemRecord
            {
                Id = reader.GetString(0),
                SourceId = reader.GetString(1),
                ExternalUid = reader.GetString(2),
                Kind = reader.GetString(3),
                Title = reader.GetString(4),
                Sender = reader.GetString(5),
                Location = reader.GetString(6),
                TimestampUtc = ParseIso(reader.GetString(7)),
                PreviewText = reader.GetString(8),
                RedactedCount = reader.GetInt32(9),
                UpdatedAtUtc = ParseIso(reader.GetString(10))
            });
        }
        return list;
    }

    /// <summary>
    /// Creates a consistent hot backup snapshot of assistant.db using SQLite's native Backup API.
    /// </summary>
    public void BackupToFile(string destinationPath)
    {
        lock (_writeLock)
        {
            var destDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);
            if (File.Exists(destinationPath))
                File.Delete(destinationPath);

            var destConnStr = new SqliteConnectionStringBuilder
            {
                DataSource = destinationPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString();

            using var src = OpenConnection();
            using var dst = new SqliteConnection(destConnStr);
            dst.Open();
            src.BackupDatabase(dst);
        }
    }

    public ConnectorItemRecord? GetConnectorItem(string id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, source_id, external_uid, kind, title, sender, location, timestamp_utc, preview_text, redacted_count, updated_at_utc
            FROM connector_items WHERE id = @id LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        return new ConnectorItemRecord
        {
            Id = reader.GetString(0),
            SourceId = reader.GetString(1),
            ExternalUid = reader.GetString(2),
            Kind = reader.GetString(3),
            Title = reader.GetString(4),
            Sender = reader.GetString(5),
            Location = reader.GetString(6),
            TimestampUtc = ParseIso(reader.GetString(7)),
            PreviewText = reader.GetString(8),
            RedactedCount = reader.GetInt32(9),
            UpdatedAtUtc = ParseIso(reader.GetString(10))
        };
    }

    // --- Schema v3/v8: Temporal Memory Evolution ---

    public bool SupersedeMemoryItem(string oldMemoryId, string newMemoryId)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            var nowIso = FormatIso(DateTime.UtcNow);
            int affected;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE memory_items
                    SET status = 'superseded',
                        valid_until_utc = @now,
                        invalidated_at_utc = @now,
                        superseded_by_id = @newId,
                        updated_at_utc = @now
                    WHERE id = @oldId AND status = 'active';
                    """;
                cmd.Parameters.AddWithValue("@oldId", oldMemoryId);
                cmd.Parameters.AddWithValue("@newId", newMemoryId);
                cmd.Parameters.AddWithValue("@now", nowIso);
                affected = cmd.ExecuteNonQuery();
            }

            if (affected > 0)
            {
                using (var delFts = conn.CreateCommand())
                {
                    delFts.Transaction = tx;
                    delFts.CommandText = "DELETE FROM memory_fts WHERE memory_id = @oldId;";
                    delFts.Parameters.AddWithValue("@oldId", oldMemoryId);
                    delFts.ExecuteNonQuery();
                }
                using (var delVec = conn.CreateCommand())
                {
                    delVec.Transaction = tx;
                    delVec.CommandText = "DELETE FROM memory_vectors WHERE memory_id = @oldId;";
                    delVec.Parameters.AddWithValue("@oldId", oldMemoryId);
                    delVec.ExecuteNonQuery();
                }
            }

            tx.Commit();
            return affected > 0;
        }
    }

    /// <summary>
    /// V8.1 Single-Transaction Atomic Supersede: verifies old row is still active, checks
    /// prevent_relearn tombstones, retires old row with invalidated_at_utc, deletes old
    /// FTS/vectors/queue items, inserts new active row + FTS + supersedes link, and optionally
    /// enqueues revision-guarded vector indexing — all inside ONE SQLite transaction!
    /// </summary>
    public long AtomicSupersedeMemoryItem(
        string oldMemoryId,
        CanonicalMemoryItem newDiskItem,
        IEnumerable<MemoryLinkRecord>? extraLinks = null,
        bool enqueueVector = false)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            // 1. Verify oldMemoryId is still active
            using (var checkOld = conn.CreateCommand())
            {
                checkOld.Transaction = tx;
                checkOld.CommandText = "SELECT COUNT(1) FROM memory_items WHERE id = @oldId AND status = 'active';";
                checkOld.Parameters.AddWithValue("@oldId", oldMemoryId);
                if (Convert.ToInt64(checkOld.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
                {
                    tx.Rollback();
                    return -1;
                }
            }

            // 2. Insert new item (checks prevent_relearn tombstones & assigns monotonic revision)
            var nextRev = UpsertMemoryItemInTx(conn, tx, newDiskItem, preserveMetadata: false);
            if (nextRev < 0)
            {
                tx.Rollback();
                return -1;
            }

            // 3. Retire oldMemoryId AND any additional rival active rows sharing the same non-empty slot key
            // (V8.1.1 Round 6 P1-02: ensures upgraded DBs with dual active A+B converge to single active C!)
            var retiredIds = new List<string> { oldMemoryId };
            if (!string.IsNullOrWhiteSpace(newDiskItem.MemoryKey))
            {
                using var rivalSel = conn.CreateCommand();
                rivalSel.Transaction = tx;
                rivalSel.CommandText = """
                    SELECT id FROM memory_items
                    WHERE status = 'active'
                      AND id != @newId
                      AND id != @oldId
                      AND LOWER(TRIM(memory_key)) = LOWER(TRIM(@slotKey));
                    """;
                rivalSel.Parameters.AddWithValue("@newId", newDiskItem.Id);
                rivalSel.Parameters.AddWithValue("@oldId", oldMemoryId);
                rivalSel.Parameters.AddWithValue("@slotKey", newDiskItem.MemoryKey);
                using var rivalReader = rivalSel.ExecuteReader();
                while (rivalReader.Read())
                {
                    var rid = rivalReader.IsDBNull(0) ? "" : rivalReader.GetString(0);
                    if (!string.IsNullOrWhiteSpace(rid))
                        retiredIds.Add(rid);
                }
            }

            var nowIso = FormatIso(DateTime.UtcNow);
            foreach (var retiredId in retiredIds)
            {
                using (var retire = conn.CreateCommand())
                {
                    retire.Transaction = tx;
                    retire.CommandText = """
                        UPDATE memory_items
                        SET status = 'superseded',
                            valid_until_utc = @now,
                            invalidated_at_utc = @now,
                            superseded_by_id = @newId,
                            updated_at_utc = @now
                        WHERE id = @oldId AND status = 'active';
                        """;
                    retire.Parameters.AddWithValue("@oldId", retiredId);
                    retire.Parameters.AddWithValue("@newId", newDiskItem.Id);
                    retire.Parameters.AddWithValue("@now", nowIso);
                    if (retire.ExecuteNonQuery() == 0 && string.Equals(retiredId, oldMemoryId, StringComparison.Ordinal))
                    {
                        tx.Rollback();
                        return -1;
                    }
                }

                // 4. Clean old FTS, vectors, and stale queue entries
                foreach (var sql in new[]
                {
                    "DELETE FROM memory_fts WHERE memory_id = @oldId;",
                    "DELETE FROM memory_vectors WHERE memory_id = @oldId;",
                    "DELETE FROM vector_index_queue WHERE target_kind = 'memory' AND target_id = @oldId;"
                })
                {
                    using var del = conn.CreateCommand();
                    del.Transaction = tx;
                    del.CommandText = sql;
                    del.Parameters.AddWithValue("@oldId", retiredId);
                    del.ExecuteNonQuery();
                }

                // V9 Package 3: Synchronously rebuild affected memory_scenes inside supersede tx!
                RebuildAffectedMemoryScenesInTx(conn, tx, retiredId, newDiskItem.SceneKey ?? "");
            }

            // 5. Record supersedes relation for every retired row + optional entity links
            var links = new List<MemoryLinkRecord>();
            foreach (var retiredId in retiredIds)
            {
                links.Add(new MemoryLinkRecord
                {
                    SourceMemoryId = newDiskItem.Id,
                    TargetMemoryId = retiredId,
                    RelationType = "supersedes",
                    Weight = 1.0
                });
            }
            if (extraLinks != null)
                links.AddRange(extraLinks);

            foreach (var link in links)
            {
                using var linkCmd = conn.CreateCommand();
                linkCmd.Transaction = tx;
                linkCmd.CommandText = """
                    INSERT INTO memory_links(id, source_memory_id, target_memory_id, relation_type, weight, created_at_utc)
                    VALUES(@id, @src, @dst, @rel, @w, @created)
                    ON CONFLICT(source_memory_id, target_memory_id, relation_type) DO UPDATE SET
                        weight = MAX(memory_links.weight, excluded.weight);
                    """;
                linkCmd.Parameters.AddWithValue("@id", link.Id);
                linkCmd.Parameters.AddWithValue("@src", link.SourceMemoryId);
                linkCmd.Parameters.AddWithValue("@dst", link.TargetMemoryId);
                linkCmd.Parameters.AddWithValue("@rel", link.RelationType);
                linkCmd.Parameters.AddWithValue("@w", Math.Clamp(link.Weight, 0.05, 1.0));
                linkCmd.Parameters.AddWithValue("@created", FormatIso(link.CreatedAtUtc));
                linkCmd.ExecuteNonQuery();
            }

            // 6. Optional revision-bound vector queue entry
            if (enqueueVector && newDiskItem.Status == "active")
            {
                using var qCmd = conn.CreateCommand();
                qCmd.Transaction = tx;
                qCmd.CommandText = """
                    INSERT INTO vector_index_queue(id, target_kind, target_id, target_revision, attempts, next_retry_utc, created_at_utc)
                    VALUES(@id, 'memory', @tid, @rev, 0, @now, @now)
                    ON CONFLICT(target_kind, target_id) DO UPDATE SET
                        target_revision = excluded.target_revision,
                        attempts = 0,
                        next_retry_utc = excluded.next_retry_utc;
                    """;
                qCmd.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("N")[..12]);
                qCmd.Parameters.AddWithValue("@tid", newDiskItem.Id);
                qCmd.Parameters.AddWithValue("@rev", nextRev);
                qCmd.Parameters.AddWithValue("@now", nowIso);
                qCmd.ExecuteNonQuery();
            }

            tx.Commit();
            return nextRev;
        }
    }

    // --- Schema v3/v8: Multi-Thread Conversations (incl. is_incognito) ---

    public void UpsertConversationThread(ConversationThreadRecord thread, bool preserveUpdatedAt = false)
    {
        lock (_writeLock)
        {
            if (!preserveUpdatedAt || thread.UpdatedAtUtc == default)
                thread.UpdatedAtUtc = DateTime.UtcNow;
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO conversation_threads(id, title, is_pinned, is_incognito, created_at_utc, updated_at_utc)
                VALUES(@id, @title, @pinned, @incog, @created, @updated)
                ON CONFLICT(id) DO UPDATE SET
                    title = excluded.title,
                    is_pinned = excluded.is_pinned,
                    is_incognito = excluded.is_incognito,
                    updated_at_utc = excluded.updated_at_utc;
                """;
            cmd.Parameters.AddWithValue("@id", thread.Id);
            cmd.Parameters.AddWithValue("@title", thread.Title);
            cmd.Parameters.AddWithValue("@pinned", thread.IsPinned ? 1 : 0);
            cmd.Parameters.AddWithValue("@incog", thread.IsIncognito ? 1 : 0);
            cmd.Parameters.AddWithValue("@created", FormatIso(thread.CreatedAtUtc));
            cmd.Parameters.AddWithValue("@updated", FormatIso(thread.UpdatedAtUtc));
            cmd.ExecuteNonQuery();
        }
    }

    public ConversationThreadRecord? GetConversationThread(string threadId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, title, is_pinned, COALESCE(is_incognito, 0), created_at_utc, updated_at_utc
            FROM conversation_threads
            WHERE id = @id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@id", threadId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        return new ConversationThreadRecord
        {
            Id = reader.GetString(0),
            Title = reader.GetString(1),
            IsPinned = reader.GetInt32(2) != 0,
            IsIncognito = reader.GetInt32(3) != 0,
            CreatedAtUtc = ParseIso(reader.GetString(4)),
            UpdatedAtUtc = ParseIso(reader.GetString(5))
        };
    }

    public bool SetThreadIncognito(string threadId, bool isIncognito)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE conversation_threads
                SET is_incognito = @incog, updated_at_utc = @now
                WHERE id = @id;
                """;
            cmd.Parameters.AddWithValue("@incog", isIncognito ? 1 : 0);
            cmd.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
            cmd.Parameters.AddWithValue("@id", threadId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public HashSet<string> ListAllIncognitoThreadIds()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM conversation_threads WHERE COALESCE(is_incognito, 0) = 1;";
        var ids = new HashSet<string>(StringComparer.Ordinal);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            ids.Add(reader.GetString(0));
        return ids;
    }

    public List<ConversationThreadRecord> ListConversationThreads(string? searchQuery = null, int limit = 50)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        if (string.IsNullOrWhiteSpace(searchQuery))
        {
            cmd.CommandText = """
                SELECT id, title, is_pinned, COALESCE(is_incognito, 0), created_at_utc, updated_at_utc
                FROM conversation_threads
                ORDER BY is_pinned DESC, updated_at_utc DESC
                LIMIT @lim;
                """;
        }
        else
        {
            cmd.CommandText = """
                SELECT DISTINCT t.id, t.title, t.is_pinned, COALESCE(t.is_incognito, 0), t.created_at_utc, t.updated_at_utc
                FROM conversation_threads t
                LEFT JOIN conversation_messages m ON m.thread_id = t.id AND COALESCE(m.is_incognito, 0) = 0
                WHERE COALESCE(t.is_incognito, 0) = 0
                  AND (LOWER(t.title) LIKE LOWER(@q) OR LOWER(COALESCE(m.content, '')) LIKE LOWER(@q))
                ORDER BY t.is_pinned DESC, t.updated_at_utc DESC
                LIMIT @lim;
                """;
            cmd.Parameters.AddWithValue("@q", $"%{searchQuery.Trim()}%");
        }
        cmd.Parameters.AddWithValue("@lim", limit);
        var list = new List<ConversationThreadRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ConversationThreadRecord
            {
                Id = reader.GetString(0),
                Title = reader.GetString(1),
                IsPinned = reader.GetInt32(2) != 0,
                IsIncognito = reader.GetInt32(3) != 0,
                CreatedAtUtc = ParseIso(reader.GetString(4)),
                UpdatedAtUtc = ParseIso(reader.GetString(5))
            });
        }
        return list;
    }

    public bool DeleteConversationThread(string threadId)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM conversation_threads WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", threadId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public void AppendConversationMessage(ConversationMessageRecord msg)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO conversation_messages(id, thread_id, role, content, llm_safe_content, provider_label, latency_ms, citations_json, created_at_utc, is_incognito, evidence_tainted)
                VALUES(@id, @tid, @role, @content, @safeContent, @prov, @lat, @cit, @created,
                    CASE WHEN @incog = 1 OR COALESCE((SELECT is_incognito FROM conversation_threads WHERE id = @tid), 0) = 1 THEN 1 ELSE 0 END,
                    @tainted);
                """;
            cmd.Parameters.AddWithValue("@id", msg.Id);
            cmd.Parameters.AddWithValue("@tid", msg.ThreadId);
            cmd.Parameters.AddWithValue("@role", msg.Role);
            cmd.Parameters.AddWithValue("@content", msg.Content);
            cmd.Parameters.AddWithValue("@safeContent", msg.LlmSafeContent ?? "");
            cmd.Parameters.AddWithValue("@prov", msg.ProviderLabel);
            cmd.Parameters.AddWithValue("@lat", msg.LatencyMs);
            cmd.Parameters.AddWithValue("@cit", msg.CitationsJson);
            cmd.Parameters.AddWithValue("@created", FormatIso(msg.CreatedAtUtc));
            cmd.Parameters.AddWithValue("@incog", msg.IsIncognito ? 1 : 0);
            cmd.Parameters.AddWithValue("@tainted", msg.EvidenceTainted.HasValue ? (msg.EvidenceTainted.Value ? 1 : 0) : DBNull.Value);
            cmd.ExecuteNonQuery();

            using var touch = conn.CreateCommand();
            touch.Transaction = tx;
            touch.CommandText = "UPDATE conversation_threads SET updated_at_utc = @now WHERE id = @tid;";
            touch.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
            touch.Parameters.AddWithValue("@tid", msg.ThreadId);
            touch.ExecuteNonQuery();
            tx.Commit();
        }
    }

    public List<ConversationMessageRecord> ListConversationMessages(
        string threadId,
        int limit = 200,
        bool excludeIncognito = false,
        bool excludeTainted = false)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        var incogFilter = excludeIncognito ? " AND COALESCE(is_incognito, 0) = 0" : "";
        var taintFilter = excludeTainted ? " AND COALESCE(evidence_tainted, 0) != 1" : "";
        // Select the LATEST @lim messages, then return them in chronological ASC order
        cmd.CommandText = $"""
            SELECT id, thread_id, role, content, COALESCE(llm_safe_content, ''), provider_label, latency_ms, citations_json, created_at_utc, is_incognito, evidence_tainted
            FROM (
                SELECT id, thread_id, role, content, COALESCE(llm_safe_content, '') AS llm_safe_content, provider_label, latency_ms, citations_json, created_at_utc, COALESCE(is_incognito, 0) AS is_incognito, evidence_tainted, rowid
                FROM conversation_messages
                WHERE thread_id = @tid{incogFilter}{taintFilter}
                ORDER BY created_at_utc DESC, rowid DESC
                LIMIT @lim
            )
            ORDER BY created_at_utc ASC, rowid ASC;
            """;
        cmd.Parameters.AddWithValue("@tid", threadId);
        cmd.Parameters.AddWithValue("@lim", Math.Max(1, limit));
        var list = new List<ConversationMessageRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ConversationMessageRecord
            {
                Id = reader.GetString(0),
                ThreadId = reader.GetString(1),
                Role = reader.GetString(2),
                Content = reader.GetString(3),
                LlmSafeContent = reader.GetString(4),
                ProviderLabel = reader.GetString(5),
                LatencyMs = reader.GetInt32(6),
                CitationsJson = reader.GetString(7),
                CreatedAtUtc = ParseIso(reader.GetString(8)),
                IsIncognito = reader.GetInt32(9) != 0,
                EvidenceTainted = reader.IsDBNull(10) ? null : reader.GetInt32(10) != 0
            });
        }
        return list;
    }

    // --- Schema v3: MCP Tool Security Pins (Anti-Rug-Pull) ---

    public void UpsertMcpToolPin(McpToolPinRecord pin)
    {
        lock (_writeLock)
        {
            pin.PinnedAtUtc = DateTime.UtcNow;
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO mcp_tool_pins(server_id, tool_name, schema_sha256, policy_mode, pinned_at_utc)
                VALUES(@sid, @tool, @sha, @mode, @at)
                ON CONFLICT(server_id, tool_name) DO UPDATE SET
                    schema_sha256 = excluded.schema_sha256,
                    policy_mode = excluded.policy_mode,
                    pinned_at_utc = excluded.pinned_at_utc;
                """;
            cmd.Parameters.AddWithValue("@sid", pin.ServerId);
            cmd.Parameters.AddWithValue("@tool", pin.ToolName);
            cmd.Parameters.AddWithValue("@sha", pin.SchemaSha256);
            cmd.Parameters.AddWithValue("@mode", pin.PolicyMode);
            cmd.Parameters.AddWithValue("@at", FormatIso(pin.PinnedAtUtc));
            cmd.ExecuteNonQuery();
        }
    }

    public McpToolPinRecord? GetMcpToolPin(string serverId, string toolName)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT server_id, tool_name, schema_sha256, policy_mode, pinned_at_utc
            FROM mcp_tool_pins
            WHERE server_id = @sid AND tool_name = @tool
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@sid", serverId);
        cmd.Parameters.AddWithValue("@tool", toolName);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        return new McpToolPinRecord
        {
            ServerId = reader.GetString(0),
            ToolName = reader.GetString(1),
            SchemaSha256 = reader.GetString(2),
            PolicyMode = reader.GetString(3),
            PinnedAtUtc = ParseIso(reader.GetString(4))
        };
    }

    public List<McpToolPinRecord> ListMcpToolPins(string? serverId = null)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        if (string.IsNullOrWhiteSpace(serverId))
        {
            cmd.CommandText = "SELECT server_id, tool_name, schema_sha256, policy_mode, pinned_at_utc FROM mcp_tool_pins ORDER BY server_id, tool_name;";
        }
        else
        {
            cmd.CommandText = "SELECT server_id, tool_name, schema_sha256, policy_mode, pinned_at_utc FROM mcp_tool_pins WHERE server_id = @sid ORDER BY tool_name;";
            cmd.Parameters.AddWithValue("@sid", serverId);
        }
        var list = new List<McpToolPinRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new McpToolPinRecord
            {
                ServerId = reader.GetString(0),
                ToolName = reader.GetString(1),
                SchemaSha256 = reader.GetString(2),
                PolicyMode = reader.GetString(3),
                PinnedAtUtc = ParseIso(reader.GetString(4))
            });
        }
        return list;
    }

    // --- Schema v3: Proactive Automation Rules ---

    public void UpsertAutomationRule(AutomationRuleRecord rule)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO automation_rules(id, name, trigger_kind, schedule_expr, target_path, action_kind, action_payload, enabled, last_run_utc, created_at_utc)
                VALUES(@id, @name, @trig, @sched, @path, @act, @payload, @en, @last, @created)
                ON CONFLICT(id) DO UPDATE SET
                    name = excluded.name,
                    trigger_kind = excluded.trigger_kind,
                    schedule_expr = excluded.schedule_expr,
                    target_path = excluded.target_path,
                    action_kind = excluded.action_kind,
                    action_payload = excluded.action_payload,
                    enabled = excluded.enabled,
                    last_run_utc = excluded.last_run_utc;
                """;
            cmd.Parameters.AddWithValue("@id", rule.Id);
            cmd.Parameters.AddWithValue("@name", rule.Name);
            cmd.Parameters.AddWithValue("@trig", rule.TriggerKind);
            cmd.Parameters.AddWithValue("@sched", rule.ScheduleExpr);
            cmd.Parameters.AddWithValue("@path", rule.TargetPath);
            cmd.Parameters.AddWithValue("@act", rule.ActionKind);
            cmd.Parameters.AddWithValue("@payload", rule.ActionPayload);
            cmd.Parameters.AddWithValue("@en", rule.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@last", rule.LastRunUtc.HasValue ? FormatIso(rule.LastRunUtc.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("@created", FormatIso(rule.CreatedAtUtc));
            cmd.ExecuteNonQuery();
        }
    }

    public List<AutomationRuleRecord> ListAutomationRules(bool enabledOnly = false)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = enabledOnly
            ? "SELECT id, name, trigger_kind, schedule_expr, target_path, action_kind, action_payload, enabled, last_run_utc, created_at_utc FROM automation_rules WHERE enabled = 1 ORDER BY created_at_utc ASC;"
            : "SELECT id, name, trigger_kind, schedule_expr, target_path, action_kind, action_payload, enabled, last_run_utc, created_at_utc FROM automation_rules ORDER BY created_at_utc ASC;";
        var list = new List<AutomationRuleRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new AutomationRuleRecord
            {
                Id = reader.GetString(0),
                Name = reader.GetString(1),
                TriggerKind = reader.GetString(2),
                ScheduleExpr = reader.GetString(3),
                TargetPath = reader.GetString(4),
                ActionKind = reader.GetString(5),
                ActionPayload = reader.GetString(6),
                Enabled = reader.GetInt32(7) != 0,
                LastRunUtc = reader.IsDBNull(8) ? null : ParseIso(reader.GetString(8)),
                CreatedAtUtc = ParseIso(reader.GetString(9))
            });
        }
        return list;
    }

    public bool DeleteAutomationRule(string id)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM automation_rules WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    // --- Schema v3: Hybrid RAG Chunk Embeddings ---

    public void UpsertChunkVectorsBatch(IEnumerable<(string ChunkId, string Model, float[] Vector)> vectors)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            foreach (var (chunkId, model, vec) in vectors)
            {
                if (vec.Length == 0)
                    continue;
                var blob = new byte[vec.Length * sizeof(float)];
                Buffer.BlockCopy(vec, 0, blob, 0, blob.Length);
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO knowledge_chunk_vectors(chunk_id, model, dimensions, vector_blob, quantization, scale)
                    VALUES(@cid, @model, @dim, @blob, 'f32', 1.0)
                    ON CONFLICT(chunk_id, model) DO UPDATE SET
                        dimensions = excluded.dimensions,
                        vector_blob = excluded.vector_blob,
                        quantization = 'f32',
                        scale = 1.0;
                    """;
                cmd.Parameters.AddWithValue("@cid", chunkId);
                cmd.Parameters.AddWithValue("@model", model);
                cmd.Parameters.AddWithValue("@dim", vec.Length);
                cmd.Parameters.AddWithValue("@blob", blob);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public List<(KnowledgeSearchHit Chunk, float[] Vector)> ListKnowledgeChunkVectors(string? model = null, int maxChunks = 1500)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = string.IsNullOrWhiteSpace(model)
            ? """
              SELECT c.doc_id, d.relative_path, d.full_path, c.start_line, c.end_line, c.content, v.vector_blob, COALESCE(c.section_breadcrumb, '')
              FROM knowledge_chunk_vectors v
              JOIN knowledge_chunks c ON c.id = v.chunk_id
              JOIN knowledge_documents d ON d.id = c.doc_id
              LIMIT @lim;
              """
            : """
              SELECT c.doc_id, d.relative_path, d.full_path, c.start_line, c.end_line, c.content, v.vector_blob, COALESCE(c.section_breadcrumb, '')
              FROM knowledge_chunk_vectors v
              JOIN knowledge_chunks c ON c.id = v.chunk_id
              JOIN knowledge_documents d ON d.id = c.doc_id
              WHERE v.model = @model
              LIMIT @lim;
              """;
        if (!string.IsNullOrWhiteSpace(model))
            cmd.Parameters.AddWithValue("@model", model);
        cmd.Parameters.AddWithValue("@lim", maxChunks);

        var results = new List<(KnowledgeSearchHit, float[])>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var blob = (byte[])reader.GetValue(6);
            if (blob.Length == 0 || blob.Length % sizeof(float) != 0)
                continue;
            var vec = new float[blob.Length / sizeof(float)];
            Buffer.BlockCopy(blob, 0, vec, 0, blob.Length);
            var hit = new KnowledgeSearchHit(
                DocumentId: reader.GetString(0),
                RelativePath: reader.GetString(1),
                FullPath: reader.GetString(2),
                StartLine: reader.GetInt32(3),
                EndLine: reader.GetInt32(4),
                Snippet: reader.GetString(5),
                Score: 0,
                SectionBreadcrumb: reader.GetString(7));
            results.Add((hit, vec));
        }
        return results;
    }

    // --- Schema v4: SQ8 / Float32 Quantized Chunk Vectors ---

    public void UpsertQuantizedChunkVectorsBatch(
        IEnumerable<(string ChunkId, string Model, int Dimensions, string Quantization, double Scale, byte[] Blob)> vectors)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            foreach (var (chunkId, model, dims, quant, scale, blob) in vectors)
            {
                if (blob.Length == 0 || dims <= 0)
                    continue;
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO knowledge_chunk_vectors(chunk_id, model, dimensions, vector_blob, quantization, scale)
                    VALUES(@cid, @model, @dim, @blob, @quant, @scale)
                    ON CONFLICT(chunk_id, model) DO UPDATE SET
                        dimensions = excluded.dimensions,
                        vector_blob = excluded.vector_blob,
                        quantization = excluded.quantization,
                        scale = excluded.scale;
                    """;
                cmd.Parameters.AddWithValue("@cid", chunkId);
                cmd.Parameters.AddWithValue("@model", model);
                cmd.Parameters.AddWithValue("@dim", dims);
                cmd.Parameters.AddWithValue("@blob", blob);
                cmd.Parameters.AddWithValue("@quant", string.IsNullOrWhiteSpace(quant) ? "f32" : quant);
                cmd.Parameters.AddWithValue("@scale", scale <= 0 ? 1.0 : scale);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public List<(KnowledgeSearchHit Chunk, int Dimensions, string Quantization, float Scale, byte[] Blob)> ListQuantizedKnowledgeChunkVectors(
        string? model = null,
        int maxChunks = 50000)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = string.IsNullOrWhiteSpace(model)
            ? """
              SELECT c.doc_id, d.relative_path, d.full_path, c.start_line, c.end_line, c.content,
                     v.dimensions, COALESCE(v.quantization, 'f32'), COALESCE(v.scale, 1.0), v.vector_blob,
                     COALESCE(c.section_breadcrumb, '')
              FROM knowledge_chunk_vectors v
              JOIN knowledge_chunks c ON c.id = v.chunk_id
              JOIN knowledge_documents d ON d.id = c.doc_id
              LIMIT @lim;
              """
            : """
              SELECT c.doc_id, d.relative_path, d.full_path, c.start_line, c.end_line, c.content,
                     v.dimensions, COALESCE(v.quantization, 'f32'), COALESCE(v.scale, 1.0), v.vector_blob,
                     COALESCE(c.section_breadcrumb, '')
              FROM knowledge_chunk_vectors v
              JOIN knowledge_chunks c ON c.id = v.chunk_id
              JOIN knowledge_documents d ON d.id = c.doc_id
              WHERE v.model = @model
              LIMIT @lim;
              """;
        if (!string.IsNullOrWhiteSpace(model))
            cmd.Parameters.AddWithValue("@model", model);
        cmd.Parameters.AddWithValue("@lim", maxChunks);

        var results = new List<(KnowledgeSearchHit, int, string, float, byte[])>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var blob = (byte[])reader.GetValue(9);
            if (blob.Length == 0)
                continue;
            var hit = new KnowledgeSearchHit(
                DocumentId: reader.GetString(0),
                RelativePath: reader.GetString(1),
                FullPath: reader.GetString(2),
                StartLine: reader.GetInt32(3),
                EndLine: reader.GetInt32(4),
                Snippet: reader.GetString(5),
                Score: 0,
                SectionBreadcrumb: reader.GetString(10));
            results.Add((hit, reader.GetInt32(6), reader.GetString(7), (float)reader.GetDouble(8), blob));
        }
        return results;
    }

    public List<(string ChunkId, string RelativePath, string Content)> ListAllKnowledgeChunksForReindex(int limit = 50000)
    {
        return ListAllKnowledgeChunksWithLinesForReindex(limit)
            .Select(c => (c.ChunkId, c.RelativePath, c.Content))
            .ToList();
    }

    public List<(string ChunkId, string RelativePath, int StartLine, int EndLine, string Content)> ListAllKnowledgeChunksWithLinesForReindex(int limit = 50000)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT c.id, d.relative_path, c.start_line, c.end_line, c.content
            FROM knowledge_chunks c
            JOIN knowledge_documents d ON d.id = c.doc_id
            LIMIT @lim;
            """;
        cmd.Parameters.AddWithValue("@lim", limit);
        var list = new List<(string, string, int, int, string)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetString(4)));
        return list;
    }

    // --- Schema v4: Cognitive Memory Links (Zettelkasten Associative Graph) ---

    public List<(string Id, string EntitiesJson)> ListRecentMemoryEntitiesForLinking(int limit = 32)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, COALESCE(entities_json, '[]')
            FROM memory_items
            WHERE status = 'active' AND entities_json IS NOT NULL AND entities_json <> '[]'
            ORDER BY updated_at_utc DESC
            LIMIT @lim;
            """;
        cmd.Parameters.AddWithValue("@lim", Math.Clamp(limit, 1, 256));
        var list = new List<(string, string)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add((reader.GetString(0), reader.GetString(1)));
        return list;
    }

    public void UpsertMemoryLink(MemoryLinkRecord link)
        => UpsertMemoryLinksBatch(new[] { link });

    public void UpsertMemoryLinksBatch(IEnumerable<MemoryLinkRecord> links)
    {
        var valid = links
            .Where(link =>
                !string.IsNullOrWhiteSpace(link.SourceMemoryId) &&
                !string.IsNullOrWhiteSpace(link.TargetMemoryId) &&
                link.SourceMemoryId != link.TargetMemoryId)
            .ToList();
        if (valid.Count == 0)
            return;

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO memory_links(id, source_memory_id, target_memory_id, relation_type, weight, created_at_utc)
                VALUES(@id, @src, @dst, @rel, @w, @at)
                ON CONFLICT(source_memory_id, target_memory_id, relation_type) DO UPDATE SET
                    weight = MAX(memory_links.weight, excluded.weight);
                """;
            var pId = cmd.Parameters.Add("@id", SqliteType.Text);
            var pSrc = cmd.Parameters.Add("@src", SqliteType.Text);
            var pDst = cmd.Parameters.Add("@dst", SqliteType.Text);
            var pRel = cmd.Parameters.Add("@rel", SqliteType.Text);
            var pW = cmd.Parameters.Add("@w", SqliteType.Real);
            var pAt = cmd.Parameters.Add("@at", SqliteType.Text);

            foreach (var link in valid)
            {
                pId.Value = link.Id;
                pSrc.Value = link.SourceMemoryId;
                pDst.Value = link.TargetMemoryId;
                pRel.Value = string.IsNullOrWhiteSpace(link.RelationType) ? "related_entity" : link.RelationType;
                pW.Value = Math.Clamp(link.Weight, 0.05, 1.0);
                pAt.Value = FormatIso(link.CreatedAtUtc);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public List<MemoryLinkRecord> ListMemoryLinksFor(string memoryId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, source_memory_id, target_memory_id, relation_type, weight, created_at_utc
            FROM memory_links
            WHERE source_memory_id = @id OR target_memory_id = @id
            ORDER BY weight DESC;
            """;
        cmd.Parameters.AddWithValue("@id", memoryId);
        var list = new List<MemoryLinkRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new MemoryLinkRecord
            {
                Id = reader.GetString(0),
                SourceMemoryId = reader.GetString(1),
                TargetMemoryId = reader.GetString(2),
                RelationType = reader.GetString(3),
                Weight = reader.GetDouble(4),
                CreatedAtUtc = ParseIso(reader.GetString(5))
            });
        }
        return list;
    }

    // --- Schema v4: Non-Destructive Thread Compaction Anchors ---

    public void UpsertThreadCompaction(ThreadCompactionRecord record)
    {
        lock (_writeLock)
        {
            record.UpdatedAtUtc = DateTime.UtcNow;
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO thread_compactions(
                    thread_id, compacted_up_to_message_id, summary_json, summary_markdown,
                    original_token_estimate, compacted_token_estimate, compaction_count, updated_at_utc)
                VALUES(@tid, @upto, @json, @md, @orig, @comp, @cnt, @at)
                ON CONFLICT(thread_id) DO UPDATE SET
                    compacted_up_to_message_id = excluded.compacted_up_to_message_id,
                    summary_json = excluded.summary_json,
                    summary_markdown = excluded.summary_markdown,
                    original_token_estimate = excluded.original_token_estimate,
                    compacted_token_estimate = excluded.compacted_token_estimate,
                    compaction_count = excluded.compaction_count,
                    updated_at_utc = excluded.updated_at_utc;
                """;
            cmd.Parameters.AddWithValue("@tid", record.ThreadId);
            cmd.Parameters.AddWithValue("@upto", record.CompactedUpToMessageId);
            cmd.Parameters.AddWithValue("@json", record.SummaryJson);
            cmd.Parameters.AddWithValue("@md", record.SummaryMarkdown);
            cmd.Parameters.AddWithValue("@orig", record.OriginalTokenEstimate);
            cmd.Parameters.AddWithValue("@comp", record.CompactedTokenEstimate);
            cmd.Parameters.AddWithValue("@cnt", record.CompactionCount);
            cmd.Parameters.AddWithValue("@at", FormatIso(record.UpdatedAtUtc));
            cmd.ExecuteNonQuery();
        }
    }

    public ThreadCompactionRecord? GetThreadCompaction(string threadId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT thread_id, compacted_up_to_message_id, summary_json, summary_markdown,
                   original_token_estimate, compacted_token_estimate, compaction_count, updated_at_utc
            FROM thread_compactions
            WHERE thread_id = @tid
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@tid", threadId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        return new ThreadCompactionRecord
        {
            ThreadId = reader.GetString(0),
            CompactedUpToMessageId = reader.GetString(1),
            SummaryJson = reader.GetString(2),
            SummaryMarkdown = reader.GetString(3),
            OriginalTokenEstimate = reader.GetInt32(4),
            CompactedTokenEstimate = reader.GetInt32(5),
            CompactionCount = reader.GetInt32(6),
            UpdatedAtUtc = ParseIso(reader.GetString(7))
        };
    }

    public void DeleteThreadCompaction(string threadId)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM thread_compactions WHERE thread_id = @tid;";
            cmd.Parameters.AddWithValue("@tid", threadId);
            cmd.ExecuteNonQuery();
        }
    }

    // --- Schema v4: LLM Token, Cache & Cost Ledger ---

    public void AppendLlmUsage(LlmUsageRecord usage)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO llm_usage_ledger(
                    created_at_utc, provider, model, operation, prompt_tokens,
                    completion_tokens, cached_tokens, latency_ms, estimated_cost_usd)
                VALUES(@at, @prov, @model, @op, @pt, @ct, @cache, @lat, @cost);
                """;
            cmd.Parameters.AddWithValue("@at", FormatIso(usage.CreatedAtUtc));
            cmd.Parameters.AddWithValue("@prov", usage.Provider);
            cmd.Parameters.AddWithValue("@model", usage.Model);
            cmd.Parameters.AddWithValue("@op", usage.Operation);
            cmd.Parameters.AddWithValue("@pt", Math.Max(0, usage.PromptTokens));
            cmd.Parameters.AddWithValue("@ct", Math.Max(0, usage.CompletionTokens));
            cmd.Parameters.AddWithValue("@cache", Math.Max(0, usage.CachedTokens));
            cmd.Parameters.AddWithValue("@lat", Math.Max(0, usage.LatencyMs));
            cmd.Parameters.AddWithValue("@cost", Math.Max(0, usage.EstimatedCostUsd));
            cmd.ExecuteNonQuery();
        }
    }

    public LlmUsageSummary GetLlmUsageSummary(int lastDays = 30)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        var sinceIso = FormatIso(DateTime.UtcNow.AddDays(-Math.Max(1, lastDays)));
        cmd.CommandText = """
            SELECT COUNT(1),
                   COALESCE(SUM(prompt_tokens), 0),
                   COALESCE(SUM(completion_tokens), 0),
                   COALESCE(SUM(cached_tokens), 0),
                   COALESCE(SUM(estimated_cost_usd), 0.0),
                   COALESCE(AVG(latency_ms), 0.0)
            FROM llm_usage_ledger
            WHERE created_at_utc >= @since;
            """;
        cmd.Parameters.AddWithValue("@since", sinceIso);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return new LlmUsageSummary(0, 0, 0, 0, 0, 0);
        return new LlmUsageSummary(
            TotalCalls: reader.GetInt32(0),
            TotalPromptTokens: reader.GetInt64(1),
            TotalCompletionTokens: reader.GetInt64(2),
            TotalCachedTokens: reader.GetInt64(3),
            TotalEstimatedCostUsd: reader.GetDouble(4),
            AverageLatencyMs: reader.GetDouble(5));
    }

    // --- Schema v6: Built-In Activity Tracker Sessions ---

    public void UpsertActivitySession(ActivitySessionRecord session)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO activity_sessions(
                    id, started_at_utc, ended_at_utc, process_name, window_title, category, duration_seconds)
                VALUES(@id, @start, @end, @proc, @title, @cat, @dur)
                ON CONFLICT(id) DO UPDATE SET
                    ended_at_utc = excluded.ended_at_utc,
                    window_title = excluded.window_title,
                    category = excluded.category,
                    duration_seconds = excluded.duration_seconds;
                """;
            cmd.Parameters.AddWithValue("@id", session.Id);
            cmd.Parameters.AddWithValue("@start", FormatIso(session.StartedAtUtc));
            cmd.Parameters.AddWithValue("@end", FormatIso(session.EndedAtUtc));
            cmd.Parameters.AddWithValue("@proc", session.ProcessName);
            cmd.Parameters.AddWithValue("@title", session.WindowTitle ?? "");
            cmd.Parameters.AddWithValue("@cat", session.Category ?? "other");
            cmd.Parameters.AddWithValue("@dur", Math.Max(0, session.DurationSeconds));
            cmd.ExecuteNonQuery();
        }
    }

    public List<ActivitySessionRecord> ListActivitySessions(DateTime sinceUtc, int limit = 200)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, started_at_utc, ended_at_utc, process_name, window_title, category, duration_seconds
            FROM activity_sessions
            WHERE ended_at_utc >= @since
            ORDER BY ended_at_utc DESC
            LIMIT @limit;
            """;
        cmd.Parameters.AddWithValue("@since", FormatIso(sinceUtc));
        cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 2000));

        var list = new List<ActivitySessionRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ActivitySessionRecord
            {
                Id = reader.GetString(0),
                StartedAtUtc = ParseIso(reader.GetString(1)),
                EndedAtUtc = ParseIso(reader.GetString(2)),
                ProcessName = reader.GetString(3),
                WindowTitle = reader.GetString(4),
                Category = reader.GetString(5),
                DurationSeconds = reader.GetDouble(6)
            });
        }
        return list;
    }

    public int PruneActivitySessionsOlderThan(DateTime cutoffUtc)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM activity_sessions WHERE ended_at_utc < @cutoff;";
            cmd.Parameters.AddWithValue("@cutoff", FormatIso(cutoffUtc));
            return cmd.ExecuteNonQuery();
        }
    }

    // --- Cross-Device Sync Helpers ---

    public bool UpsertConversationMessageIfMissing(ConversationMessageRecord msg)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            // V9 Schema v11: Sync-imported messages ALWAYS receive evidence_tainted = NULL (unknown/fail-closed).
            cmd.CommandText = """
                INSERT OR IGNORE INTO conversation_messages(
                    id, thread_id, role, content, llm_safe_content, provider_label, latency_ms, citations_json, created_at_utc, is_incognito, evidence_tainted)
                VALUES(@id, @tid, @role, @content, @safeContent, @prov, @lat, @cites, @created,
                    CASE WHEN @incog = 1 OR COALESCE((SELECT is_incognito FROM conversation_threads WHERE id = @tid), 0) = 1 THEN 1 ELSE 0 END,
                    NULL);
                """;
            cmd.Parameters.AddWithValue("@id", msg.Id);
            cmd.Parameters.AddWithValue("@tid", msg.ThreadId);
            cmd.Parameters.AddWithValue("@role", msg.Role);
            cmd.Parameters.AddWithValue("@content", msg.Content);
            cmd.Parameters.AddWithValue("@safeContent", msg.LlmSafeContent ?? "");
            cmd.Parameters.AddWithValue("@prov", msg.ProviderLabel ?? "Local");
            cmd.Parameters.AddWithValue("@lat", msg.LatencyMs);
            cmd.Parameters.AddWithValue("@cites", msg.CitationsJson ?? "[]");
            cmd.Parameters.AddWithValue("@created", FormatIso(msg.CreatedAtUtc));
            cmd.Parameters.AddWithValue("@incog", msg.IsIncognito ? 1 : 0);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public List<ScratchNoteSyncEntry> ListScratchNotesWithLatestContent()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT n.note_id, n.slug, n.title, n.relative_path, n.current_version,
                   COALESCE(v.content, ''), n.updated_at_utc
            FROM scratch_notes n
            LEFT JOIN scratch_note_versions v
              ON v.note_id = n.note_id AND v.version = n.current_version
            ORDER BY n.updated_at_utc DESC;
            """;

        var list = new List<ScratchNoteSyncEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ScratchNoteSyncEntry(
                NoteId: reader.GetString(0),
                Slug: reader.GetString(1),
                Title: reader.GetString(2),
                RelativePath: reader.GetString(3),
                Version: reader.GetInt32(4),
                Content: reader.GetString(5),
                UpdatedAtUtc: ParseIso(reader.GetString(6))));
        }
        return list;
    }

    // --- V7 Memory FTS5, Embedded Vector DB, Proposals, L3 Vault, MemScenes & Migration Markers ---

    public List<(string MemoryId, double Bm25Score)> SearchMemoryFts(string query, int limit = 20)
    {
        var results = new List<(string MemoryId, double Bm25Score)>();
        if (string.IsNullOrWhiteSpace(query))
            return results;

        var rawTokens = query
            .Split(KnowledgeQueryDelimiters, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToList();

        var ftsTerms = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tok in rawTokens)
        {
            if (seen.Add(tok))
                ftsTerms.Add(tok);
            foreach (var bg in ExtractCjkBigrams(tok, maxBigrams: 8))
            {
                if (seen.Add(bg))
                    ftsTerms.Add(bg);
            }
            if (ftsTerms.Count >= 18)
                break;
        }

        if (ftsTerms.Count == 0)
            return results;

        var expr = string.Join(" OR ", ftsTerms.Select(t => $"\"{t.Replace("\"", "", StringComparison.Ordinal)}\"*"));
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT f.memory_id, -bm25(memory_fts) AS rank_score
                FROM memory_fts f
                INNER JOIN memory_items m ON m.id = f.memory_id
                WHERE memory_fts MATCH @expr
                  AND m.status = 'active'
                  AND m.sensitivity_tier != 'L3'
                ORDER BY bm25(memory_fts) ASC
                LIMIT @lim;
                """;
            cmd.Parameters.AddWithValue("@expr", expr);
            cmd.Parameters.AddWithValue("@lim", Math.Clamp(limit, 1, 100));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                results.Add((reader.GetString(0), Math.Max(0.01, reader.GetDouble(1))));
            }
        }
        catch
        {
            // Exotic FTS5 syntax gracefully falls back to other recall channels
        }

        return results;
    }

    public void UpsertMemoryVector(MemoryVectorRecord vec)
    {
        UpsertMemoryVectorsBatch(new[] { vec });
    }

    public void UpsertMemoryVectorsBatch(IEnumerable<MemoryVectorRecord> vectors)
    {
        var list = vectors.ToList();
        if (list.Count == 0)
            return;

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            foreach (var vec in list)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO memory_vectors(memory_id, model, dimensions, vector_blob, quantization, scale)
                    VALUES(@mid, @model, @dims, @blob, @quant, @scale)
                    ON CONFLICT(memory_id, model) DO UPDATE SET
                        dimensions = excluded.dimensions,
                        vector_blob = excluded.vector_blob,
                        quantization = excluded.quantization,
                        scale = excluded.scale;
                    """;
                cmd.Parameters.AddWithValue("@mid", vec.MemoryId);
                cmd.Parameters.AddWithValue("@model", vec.Model);
                cmd.Parameters.AddWithValue("@dims", vec.Dimensions);
                cmd.Parameters.AddWithValue("@blob", vec.VectorBlob);
                cmd.Parameters.AddWithValue("@quant", vec.Quantization);
                cmd.Parameters.AddWithValue("@scale", vec.Scale);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>
    /// V8.1 Revision-Guarded Vector Commit: atomically verifies `memory_items.status == 'active'`,
    /// `sensitivity_tier != 'L3'`, and (when expectedRevision &gt; 0) `revision == expectedRevision`
    /// BEFORE writing vectors, preventing late async indexing from resurrecting forgotten/superseded tombstones!
    /// </summary>
    public bool UpsertMemoryVectorsIfRevisionMatches(
        string memoryId,
        long expectedRevision,
        IEnumerable<MemoryVectorRecord> vectors,
        bool completeQueueItem = false)
    {
        var list = vectors.ToList();
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            string? status = null;
            long currentRevision = 0;
            string? tier = null;
            using (var check = conn.CreateCommand())
            {
                check.Transaction = tx;
                check.CommandText = "SELECT status, revision, COALESCE(sensitivity_tier, 'L0') FROM memory_items WHERE id = @id LIMIT 1;";
                check.Parameters.AddWithValue("@id", memoryId);
                using var reader = check.ExecuteReader();
                if (reader.Read())
                {
                    status = reader.GetString(0);
                    currentRevision = reader.GetInt64(1);
                    tier = reader.GetString(2);
                }
            }

            // V8.1.1 P1: Never treat expectedRevision <= 0 as a wildcard!
            var isStaleOrInactive = expectedRevision <= 0
                                    || !string.Equals(status, "active", StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(tier, "L3", StringComparison.OrdinalIgnoreCase)
                                    || currentRevision != expectedRevision;
            if (isStaleOrInactive)
            {
                // Clean obsolete queue entries for forgotten/non-active rows or stale revisions
                if (!string.Equals(status, "active", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(tier, "L3", StringComparison.OrdinalIgnoreCase))
                {
                    using var delQ = conn.CreateCommand();
                    delQ.Transaction = tx;
                    delQ.CommandText = "DELETE FROM vector_index_queue WHERE target_kind = 'memory' AND target_id = @id;";
                    delQ.Parameters.AddWithValue("@id", memoryId);
                    delQ.ExecuteNonQuery();
                }
                else if (expectedRevision <= 0)
                {
                    using var delQ = conn.CreateCommand();
                    delQ.Transaction = tx;
                    delQ.CommandText = "DELETE FROM vector_index_queue WHERE target_kind = 'memory' AND target_id = @id AND COALESCE(target_revision, 0) <= 0;";
                    delQ.Parameters.AddWithValue("@id", memoryId);
                    delQ.ExecuteNonQuery();
                }
                else if (currentRevision > expectedRevision)
                {
                    using var delQ = conn.CreateCommand();
                    delQ.Transaction = tx;
                    delQ.CommandText = "DELETE FROM vector_index_queue WHERE target_kind = 'memory' AND target_id = @id AND target_revision > 0 AND target_revision <= @rev;";
                    delQ.Parameters.AddWithValue("@id", memoryId);
                    delQ.Parameters.AddWithValue("@rev", expectedRevision);
                    delQ.ExecuteNonQuery();
                }

                tx.Commit();
                return false;
            }

            foreach (var vec in list)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO memory_vectors(memory_id, model, dimensions, vector_blob, quantization, scale)
                    VALUES(@mid, @model, @dims, @blob, @quant, @scale)
                    ON CONFLICT(memory_id, model) DO UPDATE SET
                        dimensions = excluded.dimensions,
                        vector_blob = excluded.vector_blob,
                        quantization = excluded.quantization,
                        scale = excluded.scale;
                    """;
                cmd.Parameters.AddWithValue("@mid", vec.MemoryId);
                cmd.Parameters.AddWithValue("@model", vec.Model);
                cmd.Parameters.AddWithValue("@dims", vec.Dimensions);
                cmd.Parameters.AddWithValue("@blob", vec.VectorBlob);
                cmd.Parameters.AddWithValue("@quant", vec.Quantization);
                cmd.Parameters.AddWithValue("@scale", vec.Scale);
                cmd.ExecuteNonQuery();
            }

            if (completeQueueItem)
            {
                using var delQ = conn.CreateCommand();
                delQ.Transaction = tx;
                delQ.CommandText = """
                    DELETE FROM vector_index_queue
                    WHERE target_kind = 'memory' AND target_id = @id
                      AND target_revision > 0 AND target_revision <= @rev;
                    """;
                delQ.Parameters.AddWithValue("@id", memoryId);
                delQ.Parameters.AddWithValue("@rev", currentRevision);
                delQ.ExecuteNonQuery();
            }

            tx.Commit();
            return true;
        }
    }

    /// <summary>
    /// V8.1.1 P1 Revision-Guarded Batch Vector Commit: writes each vector ONLY if its parent
    /// `memory_items` row is STILL `status = 'active'`, `sensitivity_tier != 'L3'`, AND
    /// `revision == expectedRevision` inside the commit transaction. Prevents full rebuilds
    /// from resurrecting vectors for memories concurrently forgotten, superseded, or edited!
    /// </summary>
    public int UpsertMemoryVectorsBatchIfRevisionMatches(
        IEnumerable<(MemoryVectorRecord Vector, long ExpectedRevision)> guardedVectors)
    {
        var list = guardedVectors.ToList();
        if (list.Count == 0)
            return 0;

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            var verifiedCache = new Dictionary<(string MemoryId, long ExpectedRev), bool>();

            foreach (var (vec, expectedRev) in list)
            {
                if (expectedRev <= 0)
                    continue;

                var key = (vec.MemoryId, expectedRev);
                if (!verifiedCache.TryGetValue(key, out var valid))
                {
                    using var check = conn.CreateCommand();
                    check.Transaction = tx;
                    check.CommandText = """
                        SELECT COUNT(1) FROM memory_items
                        WHERE id = @id
                          AND status = 'active'
                          AND COALESCE(sensitivity_tier, 'L0') != 'L3'
                          AND revision = @rev;
                        """;
                    check.Parameters.AddWithValue("@id", vec.MemoryId);
                    check.Parameters.AddWithValue("@rev", expectedRev);
                    valid = Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
                    verifiedCache[key] = valid;
                }

                if (!valid)
                    continue;

                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO memory_vectors(memory_id, model, dimensions, vector_blob, quantization, scale)
                    VALUES(@mid, @model, @dims, @blob, @quant, @scale)
                    ON CONFLICT(memory_id, model) DO UPDATE SET
                        dimensions = excluded.dimensions,
                        vector_blob = excluded.vector_blob,
                        quantization = excluded.quantization,
                        scale = excluded.scale;
                    """;
                cmd.Parameters.AddWithValue("@mid", vec.MemoryId);
                cmd.Parameters.AddWithValue("@model", vec.Model);
                cmd.Parameters.AddWithValue("@dims", vec.Dimensions);
                cmd.Parameters.AddWithValue("@blob", vec.VectorBlob);
                cmd.Parameters.AddWithValue("@quant", vec.Quantization);
                cmd.Parameters.AddWithValue("@scale", vec.Scale);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
            return verifiedCache.Count(kv => kv.Value);
        }
    }

    public List<MemoryVectorRecord> ListMemoryVectors(string? model = null)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        if (!string.IsNullOrWhiteSpace(model))
        {
            cmd.CommandText = """
                SELECT v.memory_id, v.model, v.dimensions, v.quantization, v.scale, v.vector_blob
                FROM memory_vectors v
                INNER JOIN memory_items m ON m.id = v.memory_id
                WHERE m.status = 'active' AND m.sensitivity_tier != 'L3' AND v.model = @model;
                """;
            cmd.Parameters.AddWithValue("@model", model);
        }
        else
        {
            cmd.CommandText = """
                SELECT v.memory_id, v.model, v.dimensions, v.quantization, v.scale, v.vector_blob
                FROM memory_vectors v
                INNER JOIN memory_items m ON m.id = v.memory_id
                WHERE m.status = 'active' AND m.sensitivity_tier != 'L3';
                """;
        }

        var list = new List<MemoryVectorRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new MemoryVectorRecord(
                MemoryId: reader.GetString(0),
                Model: reader.GetString(1),
                Dimensions: reader.GetInt32(2),
                Quantization: reader.GetString(3),
                Scale: (float)reader.GetDouble(4),
                VectorBlob: (byte[])reader.GetValue(5)));
        }
        return list;
    }

    public void DeleteMemoryVectors(string memoryId)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM memory_vectors WHERE memory_id = @id;";
            cmd.Parameters.AddWithValue("@id", memoryId);
            cmd.ExecuteNonQuery();
        }
    }

    public int CountMemoryVectors(string? model = null)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        if (!string.IsNullOrWhiteSpace(model))
        {
            cmd.CommandText = "SELECT COUNT(1) FROM memory_vectors WHERE model = @model;";
            cmd.Parameters.AddWithValue("@model", model);
        }
        else
        {
            cmd.CommandText = "SELECT COUNT(1) FROM memory_vectors;";
        }
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public void UpsertPendingProposal(PendingMemoryProposal proposal)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO pending_memory_proposals(
                    id, proposed_content, category, memory_type, memory_key, sensitivity_tier,
                    scope_tags, scene_key, confidence, evidence_quote,
                    is_encrypted, ciphertext_blob, nonce_b64, tag_b64,
                    proposal_kind, conflicting_memory_id, aad_version,
                    status, created_at_utc, resolved_at_utc)
                VALUES(
                    @id, @content, @cat, @mtype, @key, @tier,
                    @scopes, @scene, @conf, @quote,
                    @enc, @cipher, @nonce, @tag,
                    @pkind, @conflictId, @aadVer,
                    @status, @created, @resolved)
                ON CONFLICT(id) DO UPDATE SET
                    proposed_content = excluded.proposed_content,
                    sensitivity_tier = excluded.sensitivity_tier,
                    scope_tags = excluded.scope_tags,
                    scene_key = excluded.scene_key,
                    confidence = excluded.confidence,
                    is_encrypted = excluded.is_encrypted,
                    ciphertext_blob = excluded.ciphertext_blob,
                    nonce_b64 = excluded.nonce_b64,
                    tag_b64 = excluded.tag_b64,
                    proposal_kind = excluded.proposal_kind,
                    conflicting_memory_id = excluded.conflicting_memory_id,
                    aad_version = excluded.aad_version,
                    status = excluded.status,
                    resolved_at_utc = excluded.resolved_at_utc;
                """;
            cmd.Parameters.AddWithValue("@id", proposal.Id);
            cmd.Parameters.AddWithValue("@content", proposal.ProposedContent);
            cmd.Parameters.AddWithValue("@cat", proposal.Category);
            cmd.Parameters.AddWithValue("@mtype", proposal.MemoryType);
            cmd.Parameters.AddWithValue("@key", proposal.MemoryKey);
            cmd.Parameters.AddWithValue("@tier", proposal.SensitivityTier);
            cmd.Parameters.AddWithValue("@scopes", proposal.ScopeTagsJson);
            cmd.Parameters.AddWithValue("@scene", proposal.SceneKey);
            cmd.Parameters.AddWithValue("@conf", proposal.Confidence);
            cmd.Parameters.AddWithValue("@quote", proposal.EvidenceQuote);
            cmd.Parameters.AddWithValue("@enc", proposal.IsEncrypted ? 1 : 0);
            cmd.Parameters.AddWithValue("@cipher", proposal.CiphertextBlob != null ? proposal.CiphertextBlob : DBNull.Value);
            cmd.Parameters.AddWithValue("@nonce", proposal.NonceB64);
            cmd.Parameters.AddWithValue("@tag", proposal.TagB64);
            cmd.Parameters.AddWithValue("@pkind", string.IsNullOrWhiteSpace(proposal.ProposalKind) ? "sensitive_l2" : proposal.ProposalKind);
            cmd.Parameters.AddWithValue("@conflictId", proposal.ConflictingMemoryId ?? "");
            cmd.Parameters.AddWithValue("@aadVer", proposal.AadVersion);
            cmd.Parameters.AddWithValue("@status", proposal.Status);
            cmd.Parameters.AddWithValue("@created", FormatIso(proposal.CreatedAtUtc));
            cmd.Parameters.AddWithValue("@resolved", proposal.ResolvedAtUtc.HasValue ? FormatIso(proposal.ResolvedAtUtc.Value) : DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public List<PendingMemoryProposal> ListPendingProposals(string? statusFilter = "pending")
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        var sql = """
            SELECT id, proposed_content, category, memory_type, memory_key, sensitivity_tier,
                   scope_tags, scene_key, confidence, evidence_quote,
                   is_encrypted, ciphertext_blob, nonce_b64, tag_b64,
                   status, created_at_utc, resolved_at_utc,
                   COALESCE(proposal_kind, 'sensitive_l2'), COALESCE(conflicting_memory_id, ''), COALESCE(aad_version, 0)
            FROM pending_memory_proposals
            WHERE 1=1
            """;
        if (!string.IsNullOrWhiteSpace(statusFilter))
        {
            sql += " AND status = @status";
            cmd.Parameters.AddWithValue("@status", statusFilter);
        }
        sql += " ORDER BY created_at_utc DESC;";
        cmd.CommandText = sql;

        var list = new List<PendingMemoryProposal>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadPendingProposal(reader));
        }
        return list;
    }

    public PendingMemoryProposal? GetPendingProposal(string id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, proposed_content, category, memory_type, memory_key, sensitivity_tier,
                   scope_tags, scene_key, confidence, evidence_quote,
                   is_encrypted, ciphertext_blob, nonce_b64, tag_b64,
                   status, created_at_utc, resolved_at_utc,
                   COALESCE(proposal_kind, 'sensitive_l2'), COALESCE(conflicting_memory_id, ''), COALESCE(aad_version, 0)
            FROM pending_memory_proposals
            WHERE id = @id LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadPendingProposal(reader) : null;
    }

    private static PendingMemoryProposal ReadPendingProposal(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        ProposedContent = reader.GetString(1),
        Category = reader.GetString(2),
        MemoryType = reader.GetString(3),
        MemoryKey = reader.GetString(4),
        SensitivityTier = reader.GetString(5),
        ScopeTagsJson = reader.GetString(6),
        SceneKey = reader.GetString(7),
        Confidence = reader.GetDouble(8),
        EvidenceQuote = reader.GetString(9),
        IsEncrypted = reader.GetInt32(10) == 1,
        CiphertextBlob = reader.IsDBNull(11) ? null : (byte[])reader.GetValue(11),
        NonceB64 = reader.GetString(12),
        TagB64 = reader.GetString(13),
        Status = reader.GetString(14),
        CreatedAtUtc = ParseIso(reader.GetString(15)),
        ResolvedAtUtc = reader.IsDBNull(16) ? null : ParseIso(reader.GetString(16)),
        ProposalKind = reader.GetString(17),
        ConflictingMemoryId = reader.GetString(18),
        AadVersion = reader.GetInt32(19)
    };

    public bool UpdatePendingProposalStatus(string id, string status)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            // A3 Logic Zero-Residue: immediately scrub redundant proposal ciphertext & preview
            // once resolved (both approved AND rejected)!
            cmd.CommandText = """
                UPDATE pending_memory_proposals
                SET status = @status,
                    resolved_at_utc = @now,
                    proposed_content = CASE WHEN @status IN ('approved', 'rejected') THEN '' ELSE proposed_content END,
                    evidence_quote = CASE WHEN @status IN ('approved', 'rejected') THEN '' ELSE evidence_quote END,
                    ciphertext_blob = CASE WHEN @status IN ('approved', 'rejected') THEN NULL ELSE ciphertext_blob END,
                    nonce_b64 = CASE WHEN @status IN ('approved', 'rejected') THEN '' ELSE nonce_b64 END,
                    tag_b64 = CASE WHEN @status IN ('approved', 'rejected') THEN '' ELSE tag_b64 END
                WHERE id = @id;
                """;
            cmd.Parameters.AddWithValue("@status", status);
            cmd.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
            cmd.Parameters.AddWithValue("@id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public void UpsertVaultEntry(KnowledgeVaultEntry entry)
    {
        lock (_writeLock)
        {
            entry.UpdatedAtUtc = DateTime.UtcNow;
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO knowledge_vault(id, title, category, ciphertext_blob, nonce_b64, tag_b64, aad_version, created_at_utc, updated_at_utc)
                VALUES(@id, @title, @cat, @cipher, @nonce, @tag, @aadVer, @created, @updated)
                ON CONFLICT(id) DO UPDATE SET
                    title = excluded.title,
                    category = excluded.category,
                    ciphertext_blob = excluded.ciphertext_blob,
                    nonce_b64 = excluded.nonce_b64,
                    tag_b64 = excluded.tag_b64,
                    aad_version = excluded.aad_version,
                    updated_at_utc = excluded.updated_at_utc;
                """;
            cmd.Parameters.AddWithValue("@id", entry.Id);
            cmd.Parameters.AddWithValue("@title", entry.Title);
            cmd.Parameters.AddWithValue("@cat", entry.Category);
            cmd.Parameters.AddWithValue("@cipher", entry.CiphertextBlob);
            cmd.Parameters.AddWithValue("@nonce", entry.NonceB64);
            cmd.Parameters.AddWithValue("@tag", entry.TagB64);
            cmd.Parameters.AddWithValue("@aadVer", entry.AadVersion);
            cmd.Parameters.AddWithValue("@created", FormatIso(entry.CreatedAtUtc));
            cmd.Parameters.AddWithValue("@updated", FormatIso(entry.UpdatedAtUtc));
            cmd.ExecuteNonQuery();
        }
    }

    public List<KnowledgeVaultEntry> ListVaultEntries()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, title, category, ciphertext_blob, nonce_b64, tag_b64, COALESCE(aad_version, 0), created_at_utc, updated_at_utc
            FROM knowledge_vault
            ORDER BY updated_at_utc DESC;
            """;
        var list = new List<KnowledgeVaultEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new KnowledgeVaultEntry
            {
                Id = reader.GetString(0),
                Title = reader.GetString(1),
                Category = reader.GetString(2),
                CiphertextBlob = (byte[])reader.GetValue(3),
                NonceB64 = reader.GetString(4),
                TagB64 = reader.GetString(5),
                AadVersion = reader.GetInt32(6),
                CreatedAtUtc = ParseIso(reader.GetString(7)),
                UpdatedAtUtc = ParseIso(reader.GetString(8))
            });
        }
        return list;
    }

    public KnowledgeVaultEntry? GetVaultEntry(string id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, title, category, ciphertext_blob, nonce_b64, tag_b64, COALESCE(aad_version, 0), created_at_utc, updated_at_utc
            FROM knowledge_vault WHERE id = @id LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        return new KnowledgeVaultEntry
        {
            Id = reader.GetString(0),
            Title = reader.GetString(1),
            Category = reader.GetString(2),
            CiphertextBlob = (byte[])reader.GetValue(3),
            NonceB64 = reader.GetString(4),
            TagB64 = reader.GetString(5),
            AadVersion = reader.GetInt32(6),
            CreatedAtUtc = ParseIso(reader.GetString(7)),
            UpdatedAtUtc = ParseIso(reader.GetString(8))
        };
    }

    public bool DeleteVaultEntry(string id)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM knowledge_vault WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public void ReplaceMemoryScenes(IEnumerable<MemorySceneRecord> scenes)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using (var clear = conn.CreateCommand())
            {
                clear.Transaction = tx;
                clear.CommandText = "DELETE FROM memory_scenes;";
                clear.ExecuteNonQuery();
            }

            foreach (var scene in scenes)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO memory_scenes(scene_key, title, scope_tag, max_sensitivity_tier, summary_markdown, source_memory_ids_json, updated_at_utc)
                    VALUES(@key, @title, @scope, @tier, @summary, @ids, @updated);
                    """;
                cmd.Parameters.AddWithValue("@key", scene.SceneKey);
                cmd.Parameters.AddWithValue("@title", scene.Title);
                cmd.Parameters.AddWithValue("@scope", scene.ScopeTag);
                cmd.Parameters.AddWithValue("@tier", scene.MaxSensitivityTier);
                cmd.Parameters.AddWithValue("@summary", scene.SummaryMarkdown);
                cmd.Parameters.AddWithValue("@ids", scene.SourceMemoryIdsJson);
                cmd.Parameters.AddWithValue("@updated", FormatIso(scene.UpdatedAtUtc));
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public List<MemorySceneRecord> ListMemoryScenes()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT scene_key, title, scope_tag, max_sensitivity_tier, summary_markdown, source_memory_ids_json, updated_at_utc
            FROM memory_scenes
            ORDER BY scene_key ASC;
            """;
        var list = new List<MemorySceneRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new MemorySceneRecord
            {
                SceneKey = reader.GetString(0),
                Title = reader.GetString(1),
                ScopeTag = reader.GetString(2),
                MaxSensitivityTier = reader.GetString(3),
                SummaryMarkdown = reader.GetString(4),
                SourceMemoryIdsJson = reader.GetString(5),
                UpdatedAtUtc = ParseIso(reader.GetString(6))
            });
        }
        return list;
    }

    public bool HasMigrationMarker(string key)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM migration_markers WHERE key = @key;";
        cmd.Parameters.AddWithValue("@key", key);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    public void SetMigrationMarker(string key, string details = "")
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO migration_markers(key, completed_at_utc, details)
                VALUES(@key, @now, @details)
                ON CONFLICT(key) DO UPDATE SET
                    completed_at_utc = excluded.completed_at_utc,
                    details = excluded.details;
                """;
            cmd.Parameters.AddWithValue("@key", key);
            cmd.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
            cmd.Parameters.AddWithValue("@details", details ?? "");
            cmd.ExecuteNonQuery();
        }
    }

    // --- Schema v8: Vector Index Queue & Prospective Memory Foresights ---

    public void EnqueueVectorIndex(
        string targetKind,
        string targetId,
        DateTime? nextRetryUtc = null,
        long targetRevision = 0)
    {
        if (string.IsNullOrWhiteSpace(targetKind) || string.IsNullOrWhiteSpace(targetId))
            return;

        var now = DateTime.UtcNow;
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            var effectiveRevision = targetRevision;
            if (string.Equals(targetKind, "memory", StringComparison.OrdinalIgnoreCase))
            {
                if (effectiveRevision <= 0)
                {
                    // V8.1.1 P1: Stamp current active non-L3 memory revision instead of wildcard 0!
                    using var lookup = conn.CreateCommand();
                    lookup.Transaction = tx;
                    lookup.CommandText = """
                        SELECT revision FROM memory_items
                        WHERE id = @tid AND status = 'active' AND COALESCE(sensitivity_tier, 'L0') != 'L3'
                        LIMIT 1;
                        """;
                    lookup.Parameters.AddWithValue("@tid", targetId);
                    var obj = lookup.ExecuteScalar();
                    if (obj == null || obj == DBNull.Value)
                    {
                        tx.Commit();
                        return;
                    }
                    effectiveRevision = Convert.ToInt64(obj, CultureInfo.InvariantCulture);
                    if (effectiveRevision <= 0)
                    {
                        tx.Commit();
                        return;
                    }
                }
                else
                {
                    // V8.1.1 P1-04: Even with explicit positive targetRevision, verify in-tx that the row is
                    // STILL active, non-L3, AND at that exact revision so stale enqueue calls are ignored!
                    using var verify = conn.CreateCommand();
                    verify.Transaction = tx;
                    verify.CommandText = """
                        SELECT COUNT(1) FROM memory_items
                        WHERE id = @tid AND status = 'active'
                          AND COALESCE(sensitivity_tier, 'L0') != 'L3'
                          AND revision = @rev;
                        """;
                    verify.Parameters.AddWithValue("@tid", targetId);
                    verify.Parameters.AddWithValue("@rev", effectiveRevision);
                    if (Convert.ToInt64(verify.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
                    {
                        tx.Commit();
                        return;
                    }
                }
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO vector_index_queue(id, target_kind, target_id, target_revision, attempts, next_retry_utc, created_at_utc)
                VALUES(@id, @kind, @tid, @rev, 0, @retry, @created)
                ON CONFLICT(target_kind, target_id) DO UPDATE SET
                    attempts = CASE WHEN excluded.target_revision > vector_index_queue.target_revision THEN 0 ELSE vector_index_queue.attempts END,
                    target_revision = MAX(vector_index_queue.target_revision, excluded.target_revision),
                    next_retry_utc = excluded.next_retry_utc;
                """;
            cmd.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("N")[..12]);
            cmd.Parameters.AddWithValue("@kind", targetKind);
            cmd.Parameters.AddWithValue("@tid", targetId);
            cmd.Parameters.AddWithValue("@rev", Math.Max(0, effectiveRevision));
            cmd.Parameters.AddWithValue("@retry", FormatIso(nextRetryUtc ?? now));
            cmd.Parameters.AddWithValue("@created", FormatIso(now));
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    public List<VectorIndexQueueRecord> ListDueVectorIndexQueue(DateTime? nowUtcOverride = null, int maxAttempts = 5, int limit = 50)
    {
        var nowUtc = (nowUtcOverride ?? DateTime.UtcNow).ToUniversalTime();
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, target_kind, target_id, COALESCE(target_revision, 0), attempts, next_retry_utc, created_at_utc
            FROM vector_index_queue
            WHERE attempts < @maxAtt AND next_retry_utc <= @now
            ORDER BY next_retry_utc ASC
            LIMIT @lim;
            """;
        cmd.Parameters.AddWithValue("@maxAtt", Math.Max(1, maxAttempts));
        cmd.Parameters.AddWithValue("@now", FormatIso(nowUtc));
        cmd.Parameters.AddWithValue("@lim", Math.Clamp(limit, 1, 200));
        var list = new List<VectorIndexQueueRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new VectorIndexQueueRecord
            {
                Id = reader.GetString(0),
                TargetKind = reader.GetString(1),
                TargetId = reader.GetString(2),
                TargetRevision = reader.GetInt64(3),
                Attempts = reader.GetInt32(4),
                NextRetryUtc = ParseIso(reader.GetString(5)),
                CreatedAtUtc = ParseIso(reader.GetString(6))
            });
        }
        return list;
    }

    public void CompleteVectorIndexQueueItem(string targetKind, string targetId, long? expectedRevision = null)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            if (expectedRevision.HasValue)
            {
                cmd.CommandText = """
                    DELETE FROM vector_index_queue
                    WHERE target_kind = @kind AND target_id = @tid AND target_revision = @rev;
                    """;
                cmd.Parameters.AddWithValue("@rev", expectedRevision.Value);
            }
            else
            {
                cmd.CommandText = "DELETE FROM vector_index_queue WHERE target_kind = @kind AND target_id = @tid;";
            }
            cmd.Parameters.AddWithValue("@kind", targetKind);
            cmd.Parameters.AddWithValue("@tid", targetId);
            cmd.ExecuteNonQuery();
        }
    }

    public void FailVectorIndexQueueItem(string targetKind, string targetId, TimeSpan backoff, long? expectedRevision = null)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            if (expectedRevision.HasValue)
            {
                cmd.CommandText = """
                    UPDATE vector_index_queue
                    SET attempts = attempts + 1,
                        next_retry_utc = @next
                    WHERE target_kind = @kind AND target_id = @tid AND target_revision = @rev;
                    """;
                cmd.Parameters.AddWithValue("@rev", expectedRevision.Value);
            }
            else
            {
                cmd.CommandText = """
                    UPDATE vector_index_queue
                    SET attempts = attempts + 1,
                        next_retry_utc = @next
                    WHERE target_kind = @kind AND target_id = @tid;
                    """;
            }
            cmd.Parameters.AddWithValue("@next", FormatIso(DateTime.UtcNow.Add(backoff)));
            cmd.Parameters.AddWithValue("@kind", targetKind);
            cmd.Parameters.AddWithValue("@tid", targetId);
            cmd.ExecuteNonQuery();
        }
    }

    public void UpsertMemoryForesight(MemoryForesightRecord foresight)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO memory_foresights(id, memory_id, trigger_cue, expires_at_utc, status, created_at_utc)
                VALUES(@id, @mid, @cue, @exp, @status, @created)
                ON CONFLICT(id) DO UPDATE SET
                    trigger_cue = excluded.trigger_cue,
                    expires_at_utc = excluded.expires_at_utc,
                    status = excluded.status;
                """;
            cmd.Parameters.AddWithValue("@id", foresight.Id);
            cmd.Parameters.AddWithValue("@mid", (object?)foresight.MemoryId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@cue", foresight.TriggerCue ?? "");
            cmd.Parameters.AddWithValue("@exp", foresight.ExpiresAtUtc.HasValue ? FormatIso(foresight.ExpiresAtUtc.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("@status", string.IsNullOrWhiteSpace(foresight.Status) ? "active" : foresight.Status);
            cmd.Parameters.AddWithValue("@created", FormatIso(foresight.CreatedAtUtc));
            cmd.ExecuteNonQuery();
        }
    }

    public List<MemoryForesightRecord> ListMemoryForesights(string? memoryId = null, string? statusFilter = "active")
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        var sql = "SELECT id, memory_id, trigger_cue, expires_at_utc, status, created_at_utc FROM memory_foresights WHERE 1=1";
        if (!string.IsNullOrWhiteSpace(memoryId))
        {
            sql += " AND memory_id = @mid";
            cmd.Parameters.AddWithValue("@mid", memoryId);
        }
        if (!string.IsNullOrWhiteSpace(statusFilter))
        {
            sql += " AND status = @status";
            cmd.Parameters.AddWithValue("@status", statusFilter);
        }
        sql += " ORDER BY created_at_utc DESC;";
        cmd.CommandText = sql;

        var list = new List<MemoryForesightRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new MemoryForesightRecord
            {
                Id = reader.GetString(0),
                MemoryId = reader.IsDBNull(1) ? null : reader.GetString(1),
                TriggerCue = reader.GetString(2),
                ExpiresAtUtc = reader.IsDBNull(3) ? null : ParseIso(reader.GetString(3)),
                Status = reader.GetString(4),
                CreatedAtUtc = ParseIso(reader.GetString(5))
            });
        }
        return list;
    }

    // --- Schema v9: Sync Peer Cursors (Anti-Replay), Atomic Peer Import & Pending Sidecar Deletes ---

    public long GetSyncPeerCursor(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return 0;
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT last_seq FROM sync_peer_cursors WHERE device_id = @did LIMIT 1;";
        cmd.Parameters.AddWithValue("@did", deviceId.Trim());
        var scalar = cmd.ExecuteScalar();
        return scalar == null || scalar == DBNull.Value ? 0 : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
    }

    public void SetSyncPeerCursor(string deviceId, long lastSeq)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return;
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO sync_peer_cursors(device_id, last_seq, updated_at_utc)
                VALUES(@did, @seq, @now)
                ON CONFLICT(device_id) DO UPDATE SET
                    last_seq = MAX(sync_peer_cursors.last_seq, excluded.last_seq),
                    updated_at_utc = excluded.updated_at_utc;
                """;
            cmd.Parameters.AddWithValue("@did", deviceId.Trim());
            cmd.Parameters.AddWithValue("@seq", Math.Max(0, lastSeq));
            cmd.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Atomically increments and returns the local monotonic export sequence stored under
    /// `self:&lt;deviceId&gt;` in `sync_peer_cursors` (shared C# &amp; Rust Wire v2 contract).
    /// </summary>
    public long NextLocalSyncSeq(string localDeviceId)
    {
        var key = $"self:{localDeviceId.Trim()}";
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            long current = 0;
            using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT last_seq FROM sync_peer_cursors WHERE device_id = @did LIMIT 1;";
                sel.Parameters.AddWithValue("@did", key);
                var scalar = sel.ExecuteScalar();
                if (scalar != null && scalar != DBNull.Value)
                    current = Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
            }
            var next = current + 1;
            using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = """
                    INSERT INTO sync_peer_cursors(device_id, last_seq, updated_at_utc)
                    VALUES(@did, @seq, @now)
                    ON CONFLICT(device_id) DO UPDATE SET
                        last_seq = excluded.last_seq,
                        updated_at_utc = excluded.updated_at_utc;
                    """;
                upd.Parameters.AddWithValue("@did", key);
                upd.Parameters.AddWithValue("@seq", next);
                upd.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
                upd.ExecuteNonQuery();
            }
            tx.Commit();
            return next;
        }
    }

    /// <summary>
    /// Atomically applies a verified peer sync import (memories, tombstones, reminders,
    /// non-incognito threads/messages) and advances `sync_peer_cursors` in ONE SQLite transaction.
    /// Any failure rolls back the entire peer batch cleanly without advancing the peer cursor!
    /// </summary>
    internal (int MemoriesChanged, int RemindersChanged, int ThreadsChanged, int MessagesChanged) ApplySyncPeerImportAtomic(
        string peerCursorKey,
        long peerSeq,
        IReadOnlyList<(CanonicalMemoryItem Item, bool IsForgetAction, bool PreventRelearn)> memoryOps,
        IReadOnlyList<ReminderItem> remindersToUpsert,
        IReadOnlyList<ConversationThreadRecord> threadsToUpsert,
        IReadOnlyList<ConversationMessageRecord> messagesToInsert)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            // Atomic anti-replay / anti-downgrade check inside the commit transaction
            if (!string.IsNullOrWhiteSpace(peerCursorKey))
            {
                using var curCmd = conn.CreateCommand();
                curCmd.Transaction = tx;
                curCmd.CommandText = "SELECT last_seq FROM sync_peer_cursors WHERE device_id = @id;";
                curCmd.Parameters.AddWithValue("@id", peerCursorKey.Trim());
                var curObj = curCmd.ExecuteScalar();
                var curSeq = curObj != null && curObj != DBNull.Value ? Convert.ToInt64(curObj) : 0L;
                if (peerSeq < 0 || (curSeq > 0 && peerSeq <= curSeq))
                {
                    tx.Rollback();
                    return (0, 0, 0, 0);
                }
            }

            var memChanged = 0;
            var remChanged = 0;
            var threadChanged = 0;
            var msgChanged = 0;
            var hadForget = false;

            foreach (var (item, isForgetAction, preventRelearn) in memoryOps)
            {
                if (isForgetAction)
                {
                    var forgetRes = ForgetMemoryItemInTx(
                        conn,
                        tx,
                        item.Id,
                        preventRelearn,
                        fallbackContentHash: item.ContentHash,
                        insertIfMissing: true);
                    if (forgetRes.Found)
                    {
                        hadForget = true;
                        memChanged++;
                    }
                }
                else
                {
                    var writtenRev = UpsertMemoryItemInTx(
                        conn,
                        tx,
                        item,
                        preserveMetadata: true,
                        enforceSyncLww: true);
                    if (writtenRev >= 0)
                        memChanged++;
                }
            }

            foreach (var rem in remindersToUpsert)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO reminders(id, title, notes, due_at_utc, recurrence, status, snoozed_until_utc, source, created_at_utc, updated_at_utc)
                    VALUES(@id, @title, @notes, @due, @rec, @status, @snooze, @source, @created, @updated)
                    ON CONFLICT(id) DO UPDATE SET
                        title = excluded.title,
                        notes = excluded.notes,
                        due_at_utc = excluded.due_at_utc,
                        recurrence = excluded.recurrence,
                        status = excluded.status,
                        snoozed_until_utc = excluded.snoozed_until_utc,
                        source = excluded.source,
                        updated_at_utc = excluded.updated_at_utc;
                    """;
                cmd.Parameters.AddWithValue("@id", rem.Id);
                cmd.Parameters.AddWithValue("@title", rem.Title);
                cmd.Parameters.AddWithValue("@notes", rem.Notes);
                cmd.Parameters.AddWithValue("@due", FormatIso(rem.DueAtUtc));
                cmd.Parameters.AddWithValue("@rec", rem.Recurrence);
                cmd.Parameters.AddWithValue("@status", rem.Status);
                cmd.Parameters.AddWithValue("@snooze", rem.SnoozedUntilUtc.HasValue ? FormatIso(rem.SnoozedUntilUtc.Value) : DBNull.Value);
                cmd.Parameters.AddWithValue("@source", rem.Source);
                cmd.Parameters.AddWithValue("@created", FormatIso(rem.CreatedAtUtc));
                cmd.Parameters.AddWithValue("@updated", FormatIso(rem.UpdatedAtUtc == default ? DateTime.UtcNow : rem.UpdatedAtUtc));
                cmd.ExecuteNonQuery();
                remChanged++;
            }

            foreach (var thread in threadsToUpsert)
            {
                if (thread.IsIncognito)
                    continue;
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                // V8.1.1 P0-06: Guard in-tx against overwriting an existing local incognito thread!
                cmd.CommandText = """
                    INSERT INTO conversation_threads(id, title, is_pinned, is_incognito, created_at_utc, updated_at_utc)
                    VALUES(@id, @title, @pinned, 0, @created, @updated)
                    ON CONFLICT(id) DO UPDATE SET
                        title = excluded.title,
                        is_pinned = excluded.is_pinned,
                        updated_at_utc = excluded.updated_at_utc
                    WHERE COALESCE(conversation_threads.is_incognito, 0) = 0;
                    """;
                cmd.Parameters.AddWithValue("@id", thread.Id);
                cmd.Parameters.AddWithValue("@title", thread.Title);
                cmd.Parameters.AddWithValue("@pinned", thread.IsPinned ? 1 : 0);
                cmd.Parameters.AddWithValue("@created", FormatIso(thread.CreatedAtUtc));
                cmd.Parameters.AddWithValue("@updated", FormatIso(thread.UpdatedAtUtc == default ? DateTime.UtcNow : thread.UpdatedAtUtc));
                if (cmd.ExecuteNonQuery() > 0)
                    threadChanged++;
            }

            foreach (var msg in messagesToInsert)
            {
                if (msg.IsIncognito)
                    continue;
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                // V8.1.1 P0-06 & V9 Schema v11: Guard in-tx against inserting synced messages into any local incognito thread,
                // and ALWAYS stamp imported peer messages evidence_tainted = NULL (unknown trust, fail-closed)!
                cmd.CommandText = """
                    INSERT OR IGNORE INTO conversation_messages(
                        id, thread_id, role, content, llm_safe_content, provider_label, latency_ms, citations_json, created_at_utc, is_incognito, evidence_tainted)
                    SELECT @id, @tid, @role, @content, @safeContent, @prov, @lat, @cites, @created, 0, NULL
                    WHERE NOT EXISTS (
                        SELECT 1 FROM conversation_threads WHERE id = @tid AND COALESCE(is_incognito, 0) = 1
                    );
                    """;
                cmd.Parameters.AddWithValue("@id", msg.Id);
                cmd.Parameters.AddWithValue("@tid", msg.ThreadId);
                cmd.Parameters.AddWithValue("@role", msg.Role);
                cmd.Parameters.AddWithValue("@content", msg.Content);
                cmd.Parameters.AddWithValue("@safeContent", msg.LlmSafeContent ?? "");
                cmd.Parameters.AddWithValue("@prov", msg.ProviderLabel ?? "Local");
                cmd.Parameters.AddWithValue("@lat", msg.LatencyMs);
                cmd.Parameters.AddWithValue("@cites", msg.CitationsJson ?? "[]");
                cmd.Parameters.AddWithValue("@created", FormatIso(msg.CreatedAtUtc));
                if (cmd.ExecuteNonQuery() > 0)
                    msgChanged++;
            }

            if (peerSeq > 0 && !string.IsNullOrWhiteSpace(peerCursorKey))
            {
                using var curCmd = conn.CreateCommand();
                curCmd.Transaction = tx;
                curCmd.CommandText = """
                    INSERT INTO sync_peer_cursors(device_id, last_seq, updated_at_utc)
                    VALUES(@did, @seq, @now)
                    ON CONFLICT(device_id) DO UPDATE SET
                        last_seq = MAX(sync_peer_cursors.last_seq, excluded.last_seq),
                        updated_at_utc = excluded.updated_at_utc;
                    """;
                curCmd.Parameters.AddWithValue("@did", peerCursorKey.Trim());
                curCmd.Parameters.AddWithValue("@seq", peerSeq);
                curCmd.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
                curCmd.ExecuteNonQuery();
            }

            tx.Commit();

            if (hadForget)
            {
                try
                {
                    using var ckpt = conn.CreateCommand();
                    ckpt.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    ckpt.ExecuteNonQuery();
                }
                catch
                {
                    // Best-effort WAL truncate
                }
            }

            return (memChanged, remChanged, threadChanged, msgChanged);
        }
    }

    public void EnqueuePendingSidecarDelete(string memoryId, string contentHash = "", string lastError = "")
    {
        if (string.IsNullOrWhiteSpace(memoryId))
            return;

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO pending_sidecar_deletes(memory_id, content_hash, queued_at_utc, attempts, last_error)
                VALUES(@mid, @hash, @now, 0, @err)
                ON CONFLICT(memory_id) DO UPDATE SET
                    content_hash = CASE WHEN excluded.content_hash != '' THEN excluded.content_hash ELSE pending_sidecar_deletes.content_hash END,
                    last_error = excluded.last_error;
                """;
            cmd.Parameters.AddWithValue("@mid", memoryId);
            cmd.Parameters.AddWithValue("@hash", contentHash ?? "");
            cmd.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
            cmd.Parameters.AddWithValue("@err", lastError ?? "");
            cmd.ExecuteNonQuery();
        }
    }

    public List<PendingSidecarDeleteRecord> ListPendingSidecarDeletes(int maxAttempts = 0, int limit = 50)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        // V8.1.1 P1-03: Never silently abandon failed Sidecar deletes after N attempts.
        // When maxAttempts <= 0 (default), return all pending rows ordered by lowest attempts first
        // so transient failures remain retryable indefinitely without starving fresh deletes.
        if (maxAttempts > 0)
        {
            cmd.CommandText = """
                SELECT memory_id, content_hash, queued_at_utc, attempts, last_error
                FROM pending_sidecar_deletes
                WHERE attempts < @maxAtt
                ORDER BY attempts ASC, queued_at_utc ASC
                LIMIT @lim;
                """;
            cmd.Parameters.AddWithValue("@maxAtt", maxAttempts);
        }
        else
        {
            cmd.CommandText = """
                SELECT memory_id, content_hash, queued_at_utc, attempts, last_error
                FROM pending_sidecar_deletes
                ORDER BY attempts ASC, queued_at_utc ASC
                LIMIT @lim;
                """;
        }
        cmd.Parameters.AddWithValue("@lim", Math.Clamp(limit, 1, 200));
        var list = new List<PendingSidecarDeleteRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new PendingSidecarDeleteRecord
            {
                MemoryId = reader.GetString(0),
                ContentHash = reader.GetString(1),
                QueuedAtUtc = ParseIso(reader.GetString(2)),
                Attempts = reader.GetInt32(3),
                LastError = reader.GetString(4)
            });
        }
        return list;
    }

    public void CompletePendingSidecarDelete(string memoryId, string? expectedContentHash = null)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            if (expectedContentHash != null)
            {
                cmd.CommandText = "DELETE FROM pending_sidecar_deletes WHERE memory_id = @mid AND content_hash = @hash;";
                cmd.Parameters.AddWithValue("@mid", memoryId);
                cmd.Parameters.AddWithValue("@hash", expectedContentHash);
            }
            else
            {
                cmd.CommandText = "DELETE FROM pending_sidecar_deletes WHERE memory_id = @mid;";
                cmd.Parameters.AddWithValue("@mid", memoryId);
            }
            cmd.ExecuteNonQuery();
        }
    }

    public void FailPendingSidecarDelete(string memoryId, string lastError)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE pending_sidecar_deletes
                SET attempts = attempts + 1,
                    last_error = @err
                WHERE memory_id = @mid;
                """;
            cmd.Parameters.AddWithValue("@err", lastError ?? "");
            cmd.Parameters.AddWithValue("@mid", memoryId);
            cmd.ExecuteNonQuery();
        }
    }
}
