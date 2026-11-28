using System.Globalization;
using System.IO;
using AemeathDesktopPet.Models;
using Microsoft.Data.Sqlite;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Canonical host-authoritative SQLite store (assistant.db) in WAL mode.
/// Owns reminders, canonical memory items, durable tasks/approvals/receipts,
/// versioned scratch notes, and privacy/action audit logs.
/// </summary>
public sealed class AssistantDatabase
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
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        }.ToString();

        InitializeSchema();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void InitializeSchema()
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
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
                CREATE INDEX IF NOT EXISTS idx_tasks_state ON assistant_tasks(state, created_at_utc);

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
                """;
            cmd.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    // --- Reminders ---

    public void UpsertReminder(ReminderItem item)
    {
        lock (_writeLock)
        {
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

    public long UpsertMemoryItem(CanonicalMemoryItem item)
    {
        lock (_writeLock)
        {
            item.UpdatedAtUtc = DateTime.UtcNow;
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            // Check prevent_relearn tombstone for matching normalized content
            if (item.Status == "active")
            {
                using var checkCmd = conn.CreateCommand();
                checkCmd.Transaction = tx;
                checkCmd.CommandText = """
                    SELECT COUNT(1) FROM memory_items
                    WHERE status = 'forgotten' AND prevent_relearn = 1
                      AND LOWER(TRIM(content)) = LOWER(TRIM(@content));
                    """;
                checkCmd.Parameters.AddWithValue("@content", item.Content);
                var blocked = Convert.ToInt64(checkCmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
                if (blocked)
                {
                    tx.Commit();
                    return -1;
                }
            }

            // Compute monotonic revision
            using var revCmd = conn.CreateCommand();
            revCmd.Transaction = tx;
            revCmd.CommandText = "SELECT COALESCE(MAX(revision), 0) + 1 FROM memory_items;";
            var nextRev = Convert.ToInt64(revCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            item.Revision = nextRev;

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO memory_items(id, category, memory_key, content, confidence, provenance, revision, status, prevent_relearn, expires_at_utc, created_at_utc, updated_at_utc)
                VALUES(@id, @cat, @key, @content, @conf, @prov, @rev, @status, @prevent, @exp, @created, @updated)
                ON CONFLICT(id) DO UPDATE SET
                    category = excluded.category,
                    memory_key = excluded.memory_key,
                    content = excluded.content,
                    confidence = excluded.confidence,
                    provenance = excluded.provenance,
                    revision = excluded.revision,
                    status = excluded.status,
                    prevent_relearn = excluded.prevent_relearn,
                    expires_at_utc = excluded.expires_at_utc,
                    updated_at_utc = excluded.updated_at_utc;
                """;
            cmd.Parameters.AddWithValue("@id", item.Id);
            cmd.Parameters.AddWithValue("@cat", item.Category);
            cmd.Parameters.AddWithValue("@key", item.MemoryKey);
            cmd.Parameters.AddWithValue("@content", item.Content);
            cmd.Parameters.AddWithValue("@conf", item.Confidence);
            cmd.Parameters.AddWithValue("@prov", item.Provenance);
            cmd.Parameters.AddWithValue("@rev", item.Revision);
            cmd.Parameters.AddWithValue("@status", item.Status);
            cmd.Parameters.AddWithValue("@prevent", item.PreventRelearn ? 1 : 0);
            cmd.Parameters.AddWithValue("@exp", item.ExpiresAtUtc.HasValue ? FormatIso(item.ExpiresAtUtc.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("@created", FormatIso(item.CreatedAtUtc));
            cmd.Parameters.AddWithValue("@updated", FormatIso(item.UpdatedAtUtc));
            cmd.ExecuteNonQuery();
            tx.Commit();
            return nextRev;
        }
    }

    public List<CanonicalMemoryItem> ListMemoryItems(string? statusFilter = "active", string? query = null)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        var sql = """
            SELECT id, category, memory_key, content, confidence, provenance, revision, status, prevent_relearn, expires_at_utc, created_at_utc, updated_at_utc
            FROM memory_items
            WHERE 1=1
            """;
        if (!string.IsNullOrWhiteSpace(statusFilter))
        {
            sql += " AND status = @status";
            cmd.Parameters.AddWithValue("@status", statusFilter);
        }
        if (!string.IsNullOrWhiteSpace(query))
        {
            sql += " AND (LOWER(content) LIKE @q OR LOWER(category) LIKE @q OR LOWER(memory_key) LIKE @q)";
            cmd.Parameters.AddWithValue("@q", $"%{query.Trim().ToLowerInvariant()}%");
        }
        sql += " ORDER BY updated_at_utc DESC;";
        cmd.CommandText = sql;

        var list = new List<CanonicalMemoryItem>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new CanonicalMemoryItem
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
                CreatedAtUtc = ParseIso(reader.GetString(10)),
                UpdatedAtUtc = ParseIso(reader.GetString(11))
            });
        }
        return list;
    }

    public long ForgetMemoryItem(string id, bool preventRelearn)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            using var revCmd = conn.CreateCommand();
            revCmd.Transaction = tx;
            revCmd.CommandText = "SELECT COALESCE(MAX(revision), 0) + 1 FROM memory_items;";
            var nextRev = Convert.ToInt64(revCmd.ExecuteScalar(), CultureInfo.InvariantCulture);

            if (preventRelearn)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE memory_items
                    SET status = 'forgotten', prevent_relearn = 1, revision = @rev, updated_at_utc = @now
                    WHERE id = @id;
                    """;
                cmd.Parameters.AddWithValue("@rev", nextRev);
                cmd.Parameters.AddWithValue("@now", FormatIso(DateTime.UtcNow));
                cmd.Parameters.AddWithValue("@id", id);
                cmd.ExecuteNonQuery();
            }
            else
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM memory_items WHERE id = @id;";
                cmd.Parameters.AddWithValue("@id", id);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
            return nextRev;
        }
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
}
