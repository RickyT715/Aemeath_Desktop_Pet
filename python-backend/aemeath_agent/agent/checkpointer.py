"""SQLite checkpointer factory and tainted-thread persistence for LangGraph agents."""

import logging
import sqlite3
from datetime import UTC, datetime
from pathlib import Path

import aiosqlite
from langgraph.checkpoint.sqlite.aio import AsyncSqliteSaver

logger = logging.getLogger(__name__)

_TAINTED_THREADS_DDL = """
CREATE TABLE IF NOT EXISTS tainted_threads (
    thread_id TEXT PRIMARY KEY,
    marked_at_utc TEXT NOT NULL
)
"""

_active_conn: aiosqlite.Connection | None = None
_active_db_path: str | None = None
_in_memory_tainted_threads: set[tuple[str, str]] = set()


def _is_in_memory_db_path(db_path: str) -> bool:
    return not db_path or db_path == ":memory:" or db_path.startswith(":memory:")


def _normalize_db_key(db_path: str | Path | None) -> str:
    raw = str(db_path or "").strip()
    if _is_in_memory_db_path(raw):
        return raw
    try:
        return str(Path(raw).expanduser().resolve())
    except OSError:
        return raw


def get_active_checkpointer_db_path() -> str | None:
    """Return the normalized SQLite path for the active checkpointer, if initialized."""
    return _active_db_path


def reset_tainted_threads_cache() -> None:
    """Clear the in-memory tainted-thread fallback set (primarily for tests)."""
    _in_memory_tainted_threads.clear()


def mark_thread_tainted(
    db_path: str | Path | None,
    thread_id: str,
    *,
    strict: bool = False,
) -> None:
    """Persist a tainted checkpoint thread_id in agent_state.db (with in-memory fallback)."""
    clean_tid = (thread_id or "").strip()
    if not clean_tid:
        return
    norm_db = _normalize_db_key(db_path)
    _in_memory_tainted_threads.add((norm_db, clean_tid))

    if _is_in_memory_db_path(norm_db):
        return

    now_iso = datetime.now(UTC).isoformat().replace("+00:00", "Z")
    conn: sqlite3.Connection | None = None
    try:
        Path(norm_db).parent.mkdir(parents=True, exist_ok=True)
        conn = sqlite3.connect(norm_db, timeout=5.0)
        conn.execute("PRAGMA journal_mode=WAL;")
        conn.execute("PRAGMA busy_timeout=5000;")
        conn.execute(_TAINTED_THREADS_DDL)
        conn.execute(
            """
            INSERT INTO tainted_threads(thread_id, marked_at_utc)
            VALUES(?, ?)
            ON CONFLICT(thread_id) DO UPDATE SET marked_at_utc = excluded.marked_at_utc
            """,
            (clean_tid, now_iso),
        )
        conn.commit()
    except Exception:
        logger.warning(
            "Failed to persist tainted thread state to %s; retaining in-memory fallback",
            norm_db,
        )
        if strict:
            raise
    finally:
        if conn is not None:
            conn.close()


def is_thread_tainted(db_path: str | Path | None, thread_id: str) -> bool:
    """Return True if thread_id was previously marked tainted in memory or agent_state.db."""
    clean_tid = (thread_id or "").strip()
    if not clean_tid:
        return False
    norm_db = _normalize_db_key(db_path)
    if (norm_db, clean_tid) in _in_memory_tainted_threads:
        return True

    if _is_in_memory_db_path(norm_db):
        return False
    db_file = Path(norm_db)
    if not db_file.exists():
        return False

    conn: sqlite3.Connection | None = None
    try:
        conn = sqlite3.connect(norm_db, timeout=5.0)
        conn.execute("PRAGMA busy_timeout=5000;")
        table_row = conn.execute(
            "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'tainted_threads'"
        ).fetchone()
        if table_row is None:
            return False
        row = conn.execute(
            "SELECT 1 FROM tainted_threads WHERE thread_id = ?",
            (clean_tid,),
        ).fetchone()
        if row is not None:
            _in_memory_tainted_threads.add((norm_db, clean_tid))
            return True
        return False
    except Exception:
        logger.warning(
            "Failed to query tainted thread state from %s; failing closed as tainted",
            norm_db,
        )
        return True
    finally:
        if conn is not None:
            conn.close()


async def amark_thread_tainted(
    db_path: str | Path | None,
    thread_id: str,
    *,
    strict: bool = False,
) -> None:
    """Async wrapper around mark_thread_tainted."""
    mark_thread_tainted(db_path, thread_id, strict=strict)


async def ais_thread_tainted(db_path: str | Path | None, thread_id: str) -> bool:
    """Async wrapper around is_thread_tainted."""
    return is_thread_tainted(db_path, thread_id)


async def create_checkpointer(db_path: str) -> AsyncSqliteSaver:
    """Create and initialize an AsyncSqliteSaver backed by an explicit aiosqlite connection."""
    global _active_conn, _active_db_path

    await close_checkpointer()
    Path(db_path).parent.mkdir(parents=True, exist_ok=True)
    conn = await aiosqlite.connect(db_path)
    await conn.execute("PRAGMA journal_mode=WAL;")
    await conn.execute("PRAGMA busy_timeout=5000;")
    saver = AsyncSqliteSaver(conn)
    await saver.setup()
    await conn.execute(_TAINTED_THREADS_DDL)
    await conn.commit()
    _active_conn = conn
    _active_db_path = _normalize_db_key(db_path)
    return saver


async def close_checkpointer() -> None:
    """Close the active checkpointer SQLite connection without clearing in-memory taint fallback."""
    global _active_conn, _active_db_path
    try:
        if _active_conn is not None:
            await _active_conn.close()
    finally:
        _active_conn = None
        _active_db_path = None
