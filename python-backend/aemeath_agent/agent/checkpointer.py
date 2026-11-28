"""SQLite checkpointer factory for LangGraph agent persistence."""

from pathlib import Path

import aiosqlite
from langgraph.checkpoint.sqlite.aio import AsyncSqliteSaver

_active_conn: aiosqlite.Connection | None = None


async def create_checkpointer(db_path: str) -> AsyncSqliteSaver:
    """Create and initialize an AsyncSqliteSaver backed by an explicit aiosqlite connection."""
    global _active_conn

    await close_checkpointer()
    Path(db_path).parent.mkdir(parents=True, exist_ok=True)
    conn = await aiosqlite.connect(db_path)
    saver = AsyncSqliteSaver(conn)
    await saver.setup()
    _active_conn = conn
    return saver


async def close_checkpointer() -> None:
    """Close the active checkpointer SQLite connection on graceful shutdown."""
    global _active_conn
    if _active_conn is not None:
        try:
            await _active_conn.close()
        finally:
            _active_conn = None
