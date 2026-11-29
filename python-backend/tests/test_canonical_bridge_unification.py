"""Tests for Python <-> C# canonical SQLite unification and authenticated WPF bridge."""

import json
import sqlite3
from pathlib import Path
from unittest.mock import AsyncMock, MagicMock, patch

import pytest
from fastapi.testclient import TestClient

from aemeath_agent.bridge.wpf_client import WpfBridgeClient
from aemeath_agent.config import get_settings
from aemeath_agent.main import app


def _init_canonical_assistant_db(db_path: Path) -> None:
    conn = sqlite3.connect(str(db_path))
    conn.executescript(
        """
        CREATE TABLE reminders (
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
        CREATE TABLE memory_items (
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
        """
    )
    conn.commit()
    conn.close()


def test_manage_todo_unifies_with_canonical_assistant_db(tmp_path, monkeypatch):
    from aemeath_agent.tools import todo as todo_mod

    db_path = tmp_path / "assistant.db"
    _init_canonical_assistant_db(db_path)
    monkeypatch.setenv("AEMEATH_DATA_DIR", str(tmp_path))
    todo_mod.configure("data/todos.db")

    add_res = json.loads(
        todo_mod.manage_todo.invoke(
            {"action": "add", "task": "Review PR #3", "due_date": "2026-12-01"}
        )
    )
    assert add_res["status"] == "success"

    # Confirm row exists in C# canonical reminders table with source='python_agent'
    conn = sqlite3.connect(str(db_path))
    rows = conn.execute("SELECT title, status, source FROM reminders").fetchall()
    conn.close()
    assert len(rows) == 1
    assert rows[0] == ("Review PR #3", "pending", "python_agent")

    list_res = json.loads(todo_mod.manage_todo.invoke({"action": "list"}))
    assert list_res["status"] == "success"
    assert len(list_res["tasks"]) == 1
    rowid = list_res["tasks"][0]["id"]

    comp_res = json.loads(todo_mod.manage_todo.invoke({"action": "complete", "task_id": rowid}))
    assert comp_res["status"] == "success"

    list_after = json.loads(todo_mod.manage_todo.invoke({"action": "list"}))
    assert list_after["tasks"][0]["completed"] is True

    del_res = json.loads(todo_mod.manage_todo.invoke({"action": "delete", "task_id": rowid}))
    assert del_res["status"] == "success"
    assert json.loads(todo_mod.manage_todo.invoke({"action": "list"}))["tasks"] == []


def test_save_and_retrieve_memory_enforce_tombstones_and_sync_canonical_db(tmp_path, monkeypatch):
    from aemeath_agent.agent import memory_store as ms_mod
    from aemeath_agent.tools.retrieve_memory import retrieve_memory
    from aemeath_agent.tools.save_memory import save_memory

    db_path = tmp_path / "assistant.db"
    _init_canonical_assistant_db(db_path)
    conn = sqlite3.connect(str(db_path))
    conn.execute(
        """
        INSERT INTO memory_items(
            id, category, memory_key, content, confidence, provenance,
            revision, status, prevent_relearn, created_at_utc, updated_at_utc
        )
        VALUES(
            'tomb1', 'fact', '', 'Never store my old phone number', 1.0, 'user',
            1, 'forgotten', 1, '2026-11-29T00:00:00Z', '2026-11-29T00:00:00Z'
        )
        """
    )
    conn.commit()
    conn.close()

    monkeypatch.setenv("AEMEATH_DATA_DIR", str(tmp_path))
    ms_mod._store = None

    # Blocked by prevent-relearn tombstone
    blocked = json.loads(
        save_memory.invoke({"content": "Never store my old phone number", "category": "facts"})
    )
    assert blocked["status"] == "blocked"

    # Normal save writes to canonical assistant.db and is recalled by retrieve_memory
    with patch("aemeath_agent.rag.memory_vectorstore.get_memory_vectorstore", return_value=None):
        ok = json.loads(
            save_memory.invoke(
                {"content": "User builds Windows WPF assistants", "category": "facts"}
            )
        )
        assert ok["status"] == "success"

        found = json.loads(retrieve_memory.invoke({"query": "WPF assistants", "category": "all"}))
        assert found["status"] == "success"
        assert any(r["source"] == "canonical_sqlite" for r in found["results"])


@pytest.mark.asyncio
async def test_wpf_bridge_client_and_config_sync_send_bearer_auth():
    captured_headers: list[dict[str, str]] = []

    mock_resp = MagicMock()
    mock_resp.raise_for_status = MagicMock()
    mock_resp.json.return_value = {"mood": 90}

    async def fake_get(url, headers=None, **kwargs):
        captured_headers.append(dict(headers or {}))
        return mock_resp

    with patch("aemeath_agent.bridge.wpf_client.httpx.AsyncClient") as mock_cls:
        mock_client = AsyncMock()
        mock_client.get = fake_get
        mock_cls.return_value.__aenter__.return_value = mock_client

        bridge = WpfBridgeClient(base_url="http://127.0.0.1:54321", auth_token="secret-bridge-tok")
        stats = await bridge.get_stats()
        assert stats["mood"] == 90
        assert captured_headers[0]["Authorization"] == "Bearer secret-bridge-tok"

    # Verify /config/sync updates wpf_internal_port & wpf_internal_token on tools
    settings = get_settings()
    orig = (settings.auth_token, settings.wpf_internal_port, settings.wpf_internal_token)
    try:
        settings.auth_token = "tok-sync-bridge"
        client = TestClient(app)
        resp = client.post(
            "/config/sync",
            headers={"Authorization": "Bearer tok-sync-bridge"},
            json={"wpf_internal_port": 55123, "wpf_internal_token": "ephemeral-tok-99"},
        )
        assert resp.status_code == 200
        assert settings.wpf_internal_port == 55123
        assert settings.wpf_internal_token == "ephemeral-tok-99"

        from aemeath_agent.tools import music_control, pet_stats, rag_retrieval, screen_reader

        assert pet_stats._wpf_port == 55123
        assert pet_stats._wpf_token == "ephemeral-tok-99"
        assert music_control._wpf_port == 55123
        assert screen_reader._wpf_token == "ephemeral-tok-99"
        assert rag_retrieval._wpf_port == 55123
        assert rag_retrieval._wpf_token == "ephemeral-tok-99"
    finally:
        settings.auth_token, settings.wpf_internal_port, settings.wpf_internal_token = orig


def test_manage_todo_production_sibling_todos_db_path_still_unifies_to_assistant_db(
    tmp_path, monkeypatch
):
    """Regression: config.py passes <data_dir>/todos.db; must still unify onto assistant.db."""
    from aemeath_agent.tools import todo as todo_mod

    db_path = tmp_path / "assistant.db"
    _init_canonical_assistant_db(db_path)
    monkeypatch.setenv("AEMEATH_DATA_DIR", str(tmp_path))
    todo_mod.configure(str(tmp_path / "todos.db"))

    res = json.loads(
        todo_mod.manage_todo.invoke({"action": "add", "task": "Production path unification test"})
    )
    assert res["status"] == "success"

    conn = sqlite3.connect(str(db_path))
    rows = conn.execute("SELECT title, source FROM reminders").fetchall()
    conn.close()
    assert rows == [("Production path unification test", "python_agent")]
    assert not (tmp_path / "todos.db").exists()


def test_rag_retrieve_uses_authenticated_wpf_bridge_when_local_retriever_uninitialized():
    from aemeath_agent.tools import rag_retrieval

    orig = (rag_retrieval._retriever, rag_retrieval._wpf_port, rag_retrieval._wpf_token)
    try:
        rag_retrieval.configure(None)
        rag_retrieval.configure_wpf_bridge(55444, "bridge-tok-123")

        mock_resp = MagicMock()
        mock_resp.status_code = 200
        mock_resp.json.return_value = {
            "hits": [{"citation": "[Doc: spec.md#L1-L5]", "snippet": "Qwen3 RAG specification"}]
        }

        with patch("aemeath_agent.tools.rag_retrieval.httpx.post", return_value=mock_resp) as m:
            raw = rag_retrieval.rag_retrieve.invoke({"query": "Qwen3 RAG"})
            parsed = json.loads(raw)
            assert parsed["status"] == "success"
            assert parsed["results"][0]["source"] == "[Doc: spec.md#L1-L5]"
            _, kwargs = m.call_args
            assert kwargs["headers"]["Authorization"] == "Bearer bridge-tok-123"
    finally:
        rag_retrieval._retriever, rag_retrieval._wpf_port, rag_retrieval._wpf_token = orig
