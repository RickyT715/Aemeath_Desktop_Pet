"""Todo list management tool unified with C# assistant.db (reminders table).

When the host's canonical `assistant.db` exists in AEMEATH_DATA_DIR (or when configured
directly), reads/writes go straight to the canonical `reminders` table in WAL mode so
Python agent tasks appear immediately in Aemeath Command Center. Standalone unit tests
configuring an explicit legacy `todos.db` path continue to work transparently.
"""

import json
import logging
import os
import sqlite3
import uuid
from datetime import UTC, datetime, timedelta
from pathlib import Path

from langchain_core.tools import tool

from aemeath_agent.agent.request_context import get_request_context

logger = logging.getLogger(__name__)

_WRITE_ACTIONS = frozenset({"add", "complete", "delete"})

_db_path: str = "data/todos.db"
_explicit_override: bool = False


def configure(db_path: str = "data/todos.db") -> None:
    """Set the todo database path."""
    global _db_path, _explicit_override
    _db_path = db_path
    _explicit_override = db_path != "data/todos.db" and not db_path.endswith("assistant.db")


def _resolve_assistant_db() -> Path | None:
    if _db_path.endswith("assistant.db"):
        return Path(_db_path)
    # Production unification: when settings.todos_db_path points to <data_dir>/todos.db
    # and the host's canonical assistant.db sits beside it, always use assistant.db.
    try:
        sibling = Path(_db_path).expanduser().resolve().parent / "assistant.db"
        if sibling.exists():
            return sibling
    except Exception:
        pass
    if _explicit_override:
        return None
    data_dir = os.environ.get("AEMEATH_DATA_DIR", "").strip()
    if data_dir:
        candidate = Path(data_dir).expanduser().resolve() / "assistant.db"
        if candidate.exists():
            return candidate
    return None


def _open_assistant_conn(path: Path) -> sqlite3.Connection:
    conn = sqlite3.connect(str(path), timeout=5.0)
    conn.row_factory = sqlite3.Row
    conn.execute("PRAGMA journal_mode=WAL;")
    conn.execute("PRAGMA busy_timeout=5000;")
    return conn


def _get_connection() -> sqlite3.Connection:
    Path(_db_path).parent.mkdir(parents=True, exist_ok=True)
    conn = sqlite3.connect(_db_path)
    conn.row_factory = sqlite3.Row
    conn.execute("""
        CREATE TABLE IF NOT EXISTS todos (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            task TEXT NOT NULL,
            due_date TEXT DEFAULT '',
            completed INTEGER DEFAULT 0,
            created_at TEXT DEFAULT (datetime('now'))
        )
    """)
    conn.commit()
    return conn


def _parse_due_utc(due_date: str) -> str:
    now = datetime.now(UTC)
    if due_date:
        for fmt in ("%Y-%m-%d %H:%M", "%Y-%m-%d"):
            try:
                parsed = datetime.strptime(due_date.strip(), fmt).replace(tzinfo=UTC)
                return parsed.isoformat().replace("+00:00", "Z")
            except ValueError:
                continue
    return (now + timedelta(hours=1)).isoformat().replace("+00:00", "Z")


def _handle_canonical_assistant_db(
    db_path: Path, action: str, task: str, task_id: int, due_date: str
) -> str:
    conn = _open_assistant_conn(db_path)
    try:
        now_iso = datetime.now(UTC).isoformat().replace("+00:00", "Z")
        if action == "add":
            if not task:
                return json.dumps({"status": "error", "message": "Task description is required."})
            rid = uuid.uuid4().hex[:12]
            due_iso = _parse_due_utc(due_date)
            conn.execute(
                """
                INSERT INTO reminders(
                    id, title, notes, due_at_utc, recurrence, status,
                    snoozed_until_utc, source, created_at_utc, updated_at_utc
                )
                VALUES(?, ?, '', ?, '', 'pending', NULL, 'python_agent', ?, ?)
                """,
                (rid, task, due_iso, now_iso, now_iso),
            )
            conn.commit()
            return json.dumps({"status": "success", "id": rid, "message": f"Added task: {task}"})

        if action == "list":
            rows = conn.execute(
                """
                SELECT rowid, id, title, due_at_utc, status, created_at_utc
                FROM reminders
                ORDER BY CASE WHEN status = 'completed' THEN 1 ELSE 0 END, due_at_utc ASC
                """
            ).fetchall()
            tasks = [
                {
                    "id": r["rowid"],
                    "reminder_id": r["id"],
                    "task": r["title"],
                    "due_date": r["due_at_utc"],
                    "completed": r["status"] == "completed",
                    "created_at": r["created_at_utc"],
                }
                for r in rows
            ]
            return json.dumps({"status": "success", "tasks": tasks})

        if action == "complete":
            if task_id <= 0:
                return json.dumps({"status": "error", "message": "Valid task_id is required."})
            cur = conn.execute(
                "UPDATE reminders SET status = 'completed', updated_at_utc = ? WHERE rowid = ?",
                (now_iso, task_id),
            )
            conn.commit()
            if cur.rowcount == 0:
                return json.dumps({"status": "error", "message": f"Task {task_id} not found."})
            return json.dumps({"status": "success", "message": f"Completed task {task_id}."})

        if action == "delete":
            if task_id <= 0:
                return json.dumps({"status": "error", "message": "Valid task_id is required."})
            cur = conn.execute("DELETE FROM reminders WHERE rowid = ?", (task_id,))
            conn.commit()
            if cur.rowcount == 0:
                return json.dumps({"status": "error", "message": f"Task {task_id} not found."})
            return json.dumps({"status": "success", "message": f"Deleted task {task_id}."})

        return json.dumps({"status": "error", "message": f"Unknown action: {action}"})
    finally:
        conn.close()


@tool
def manage_todo(action: str, task: str = "", task_id: int = 0, due_date: str = "") -> str:
    """Manage the user's todo list. Actions: 'add', 'complete', 'delete', 'list'.

    Use when the user wants to track tasks, set reminders, or manage their schedule.

    Args:
        action: One of 'add', 'complete', 'delete', 'list'.
        task: Task description (required for 'add').
        task_id: Task ID (required for 'complete' and 'delete').
        due_date: Optional due date in YYYY-MM-DD format (for 'add').
    """
    try:
        if action in _WRITE_ACTIONS:
            ctx = get_request_context()
            if ctx.is_incognito:
                return json.dumps(
                    {
                        "status": "blocked",
                        "outcome": "blocked",
                        "message": "Blocked: incognito mode disables persistent todo writes.",
                    }
                )
            if ctx.tainted:
                return json.dumps(
                    {
                        "status": "blocked",
                        "outcome": "blocked",
                        "message": (
                            "Blocked: untrusted external context cannot modify persistent todos."
                        ),
                    }
                )

        canonical_db = _resolve_assistant_db()
        if canonical_db is not None:
            return _handle_canonical_assistant_db(canonical_db, action, task, task_id, due_date)

        conn = _get_connection()

        if action == "add":
            if not task:
                return json.dumps({"status": "error", "message": "Task description is required."})
            conn.execute(
                "INSERT INTO todos (task, due_date) VALUES (?, ?)",
                (task, due_date),
            )
            conn.commit()
            return json.dumps({"status": "success", "message": f"Added task: {task}"})

        elif action == "complete":
            if task_id <= 0:
                return json.dumps({"status": "error", "message": "Valid task_id is required."})
            cursor = conn.execute("UPDATE todos SET completed = 1 WHERE id = ?", (task_id,))
            conn.commit()
            if cursor.rowcount == 0:
                return json.dumps({"status": "error", "message": f"Task {task_id} not found."})
            return json.dumps({"status": "success", "message": f"Completed task {task_id}."})

        elif action == "delete":
            if task_id <= 0:
                return json.dumps({"status": "error", "message": "Valid task_id is required."})
            cursor = conn.execute("DELETE FROM todos WHERE id = ?", (task_id,))
            conn.commit()
            if cursor.rowcount == 0:
                return json.dumps({"status": "error", "message": f"Task {task_id} not found."})
            return json.dumps({"status": "success", "message": f"Deleted task {task_id}."})

        elif action == "list":
            rows = conn.execute(
                "SELECT id, task, due_date, completed, created_at FROM todos ORDER BY completed, id"
            ).fetchall()
            tasks = [
                {
                    "id": r["id"],
                    "task": r["task"],
                    "due_date": r["due_date"],
                    "completed": bool(r["completed"]),
                    "created_at": r["created_at"],
                }
                for r in rows
            ]
            return json.dumps({"status": "success", "tasks": tasks})

        else:
            return json.dumps({"status": "error", "message": f"Unknown action: {action}"})

    except Exception as e:
        logger.exception("Todo tool failed")
        return json.dumps({"status": "error", "message": str(e)})
    finally:
        if "conn" in locals():
            conn.close()
