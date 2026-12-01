"""Regression tests for v5 canonical tombstone enforcement and /config/sync agent rebuild."""

import sqlite3
from pathlib import Path
from unittest.mock import AsyncMock, MagicMock, patch

from fastapi.testclient import TestClient

from aemeath_agent.api import routes_agent
from aemeath_agent.config import get_settings
from aemeath_agent.main import app


def _create_canonical_db_with_tombstone(db_path: Path, blocked_content: str) -> None:
    conn = sqlite3.connect(str(db_path))
    conn.executescript(
        """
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
    conn.execute(
        """
        INSERT INTO memory_items(
            id, category, memory_key, content, confidence, provenance,
            revision, status, prevent_relearn, created_at_utc, updated_at_utc
        )
        VALUES(
            'tomb-v5', 'fact', '', ?, 1.0, 'user',
            1, 'forgotten', 1, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z'
        )
        """,
        (blocked_content,),
    )
    conn.commit()
    conn.close()


def test_memory_extract_blocks_prevent_relearn_tombstone(tmp_path, monkeypatch):
    blocked_fact = "User lives at 42 Secret Lane"
    allowed_fact = "User develops WPF desktop apps"
    db_path = tmp_path / "assistant.db"
    _create_canonical_db_with_tombstone(db_path, blocked_fact)
    monkeypatch.setenv("AEMEATH_DATA_DIR", str(tmp_path))

    fake_llm = MagicMock()
    fake_response = MagicMock()
    fake_response.content = (
        '{"facts": ['
        f'{{"fact": "{blocked_fact}", "confidence": 0.95, "category": "general"}},'
        f'{{"fact": "{allowed_fact}", "confidence": 0.9, "category": "occupation"}}'
        '], "events": [], "preferences": []}'
    )
    fake_llm.ainvoke = AsyncMock(return_value=fake_response)

    settings = get_settings()
    orig_token = settings.auth_token
    settings.auth_token = "test-v5-token"
    try:
        with (
            patch("aemeath_agent.api.routes_memory._get_extraction_llm", return_value=fake_llm),
            patch(
                "aemeath_agent.rag.memory_vectorstore.get_memory_vectorstore",
                return_value=None,
            ),
        ):
            client = TestClient(app)
            resp = client.post(
                "/memory/extract",
                json={
                    "user_message": "I build WPF apps and never save my old address",
                    "assistant_response": "Got it!",
                },
                headers={"Authorization": "Bearer test-v5-token"},
            )
            assert resp.status_code == 200
            data = resp.json()
            returned_facts = [f["fact"] for f in data["facts"]]
            assert allowed_fact in returned_facts
            assert blocked_fact not in returned_facts

        # Verify canonical DB has only the allowed fact added (tombstone intact)
        conn = sqlite3.connect(str(db_path))
        active_contents = [
            r[0]
            for r in conn.execute(
                "SELECT content FROM memory_items WHERE status = 'active'"
            ).fetchall()
        ]
        conn.close()
        assert allowed_fact in active_contents
        assert blocked_fact not in active_contents
    finally:
        settings.auth_token = orig_token


def test_memory_distill_and_core_update_enforce_canonical_tombstones(tmp_path, monkeypatch):
    blocked_text = "User checks secret bank portal every Friday"
    allowed_text = "User codes in C# every morning"
    db_path = tmp_path / "assistant.db"
    _create_canonical_db_with_tombstone(db_path, blocked_text)
    monkeypatch.setenv("AEMEATH_DATA_DIR", str(tmp_path))

    fake_llm = MagicMock()
    fake_response = MagicMock()
    fake_response.content = (
        '{"distilled": ['
        f'{{"content": "{blocked_text}", "type": "habit", "importance": 0.8}},'
        f'{{"content": "{allowed_text}", "type": "habit", "importance": 0.7}}'
        '], "patterns": ["morning coding"]}'
    )
    fake_llm.ainvoke = AsyncMock(return_value=fake_response)

    settings = get_settings()
    orig_token = settings.auth_token
    settings.auth_token = "test-v5-token"
    try:
        with (
            patch("aemeath_agent.api.routes_memory._get_extraction_llm", return_value=fake_llm),
            patch(
                "aemeath_agent.rag.memory_vectorstore.get_memory_vectorstore",
                return_value=None,
            ),
        ):
            client = TestClient(app)
            distill_resp = client.post(
                "/memory/distill",
                json={
                    "observations": [
                        {
                            "timestamp": "2026-12-01T09:00:00Z",
                            "source": "activity",
                            "content": "Coding in VS Code",
                        }
                    ]
                },
                headers={"Authorization": "Bearer test-v5-token"},
            )
            assert distill_resp.status_code == 200
            distilled = [d["content"] for d in distill_resp.json()["distilled"]]
            assert allowed_text in distilled
            assert blocked_text not in distilled

            core_resp = client.post(
                "/memory/core/update",
                json={
                    "user_facts": [
                        {"fact": blocked_text, "category": "general", "confidence": 0.9},
                        {
                            "fact": "User prefers dark theme",
                            "category": "general",
                            "confidence": 0.9,
                        },
                    ],
                    "preferences": [],
                },
                headers={"Authorization": "Bearer test-v5-token"},
            )
            assert core_resp.status_code == 200
            body = core_resp.json()
            assert any("dark theme" in item for item in body["updated"])
            assert not any("bank portal" in item for item in body["updated"])
            assert any("blocked_relearn" in item for item in body["conflicts"])
    finally:
        settings.auth_token = orig_token


def test_config_sync_rebuilds_agent_when_provider_or_key_changes():
    settings = get_settings()
    orig_token = settings.auth_token
    orig_provider = settings.ai_provider
    orig_google_key = settings.google_api_key
    orig_agent = routes_agent.get_agent()

    fake_rebuilt_agent = MagicMock(name="rebuilt_agent")
    settings.auth_token = "test-v5-sync"
    try:
        with patch(
            "aemeath_agent.agent.graph.create_aemeath_agent",
            new=AsyncMock(return_value=fake_rebuilt_agent),
        ) as mock_create:
            client = TestClient(app)
            resp = client.post(
                "/config/sync",
                json={"ai_provider": "gemini", "google_api_key": "fake-unit-test-key"},
                headers={"Authorization": "Bearer test-v5-sync"},
            )
            assert resp.status_code == 200
            payload = resp.json()
            assert payload["status"] == "ok"
            assert payload["agent"] == "rebuilt"
            mock_create.assert_awaited_once()
            assert routes_agent.get_agent() is fake_rebuilt_agent
    finally:
        settings.auth_token = orig_token
        settings.ai_provider = orig_provider
        settings.google_api_key = orig_google_key
        routes_agent.set_agent(orig_agent, init_error="")
