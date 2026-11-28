"""Tests for the real SQLite checkpointer factory (agent/checkpointer.py)."""

import pytest
from langgraph.checkpoint.sqlite.aio import AsyncSqliteSaver

from aemeath_agent.agent.checkpointer import close_checkpointer, create_checkpointer


@pytest.mark.asyncio
async def test_parent_dirs_created(tmp_path):
    """Verify that parent directories are created if they don't exist."""
    nested = tmp_path / "a" / "b" / "c" / "agent.db"
    saver = await create_checkpointer(str(nested))
    try:
        assert isinstance(saver, AsyncSqliteSaver)
        assert nested.parent.exists()
        assert nested.exists()
    finally:
        await close_checkpointer()


@pytest.mark.asyncio
async def test_returns_async_sqlite_saver(tmp_path):
    """Verify the returned object is a real initialized AsyncSqliteSaver."""
    db_path = str(tmp_path / "test.db")
    result = await create_checkpointer(db_path)
    try:
        assert isinstance(result, AsyncSqliteSaver)
    finally:
        await close_checkpointer()


@pytest.mark.asyncio
async def test_setup_initializes_checkpoints_table(tmp_path):
    """Verify setup() creates checkpoint tables on disk cleanly."""
    import sqlite3

    db_path = str(tmp_path / "test_tables.db")
    await create_checkpointer(db_path)
    await close_checkpointer()

    with sqlite3.connect(db_path) as conn:
        tables = {
            row[0]
            for row in conn.execute(
                "SELECT name FROM sqlite_master WHERE type='table'"
            ).fetchall()
        }
    assert "checkpoints" in tables
