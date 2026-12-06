"""V8.1 Python Sidecar security, thread isolation, and fail-closed verification suite.

Covers:
- V81-SIDECAR-04: real FastAPI `/agent/invoke` thread isolation (Work vs Incognito),
  ephemeral incognito thread namespace + checkpoint cleanup, incognito blocking
  `save_memory`, `update_user_block`, and `/memory/extract`, `update_user_block`
  enforcing L0-L3 + taint blocking after external tool reads, and `retrieve_memory`
  enforcing `is_work_mode`, `expires_at_utc` TTL filtering, and L2 scope overlap.
- V81-SIDECAR-05: fail-closed `save_memory` and `/memory/extract` when canonical
  `assistant.db` is missing, `pending_memory_proposals` is missing, or SQL raises an
  exception (zero plaintext leak into `memory_items`/JSON/Chroma, zero L2 content
  in logs), plus `DELETE /memory/forget` by `memory_id` and `content_hash`.
"""

import asyncio
import hashlib
import json
import logging
import sqlite3
from datetime import UTC, datetime, timedelta
from pathlib import Path
from unittest.mock import MagicMock, patch

import pytest
from fastapi.testclient import TestClient

from aemeath_agent.agent.request_context import (
    _DEFAULT_CONTEXT,
    get_request_context,
    mark_request_tainted,
    scoped_request_context,
)
from aemeath_agent.api import routes_agent
from aemeath_agent.config import get_settings
from aemeath_agent.main import app
from aemeath_agent.tools.retrieve_memory import _search_canonical_db, retrieve_memory
from aemeath_agent.tools.save_memory import (
    _sync_to_canonical_db_detailed,
    save_memory,
)
from aemeath_agent.tools.update_user_block import update_user_block


def _init_v9_canonical_db(db_path: Path, *, include_proposals: bool = True) -> None:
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
            sensitivity_tier TEXT NOT NULL DEFAULT 'L0',
            scope_tags TEXT NOT NULL DEFAULT '["general"]',
            scene_key TEXT NOT NULL DEFAULT 'general',
            is_encrypted INTEGER NOT NULL DEFAULT 0,
            search_summary TEXT NOT NULL DEFAULT '',
            content_hash TEXT NOT NULL DEFAULT '',
            aad_version INTEGER NOT NULL DEFAULT 1,
            stability_days REAL NOT NULL DEFAULT 14.0,
            cited_used_count INTEGER NOT NULL DEFAULT 0,
            is_pinned INTEGER NOT NULL DEFAULT 0,
            polarity INTEGER NOT NULL DEFAULT 1,
            speaker_source TEXT NOT NULL DEFAULT 'user',
            invalidated_at_utc TEXT NULL,
            last_cited_utc TEXT NOT NULL DEFAULT '',
            created_at_utc TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL
        );
        CREATE VIRTUAL TABLE memory_fts USING fts5(memory_id UNINDEXED, content_text);
        """
    )
    if include_proposals:
        conn.executescript(
            """
            CREATE TABLE pending_memory_proposals (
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
                proposal_kind TEXT NOT NULL DEFAULT 'sensitive_l2',
                conflicting_memory_id TEXT NOT NULL DEFAULT '',
                aad_version INTEGER NOT NULL DEFAULT 1,
                status TEXT NOT NULL DEFAULT 'pending',
                created_at_utc TEXT NOT NULL,
                resolved_at_utc TEXT NULL
            );
            """
        )
    conn.commit()
    conn.close()


def test_v81_sidecar_04_agent_invoke_isolates_work_and_incognito_threads(
    tmp_path: Path, monkeypatch
) -> None:
    """V81-SIDECAR-04: /agent/invoke passes distinct thread configs and blocks incognito writes."""
    db_path = tmp_path / "assistant.db"
    _init_v9_canonical_db(db_path)
    monkeypatch.setenv("AEMEATH_DATA_DIR", str(tmp_path))

    captured_calls: list[dict[str, object]] = []

    class FakeIsolatedAgent:
        async def ainvoke(self, payload, config=None):
            ctx = get_request_context()
            save_res = json.loads(
                save_memory.invoke(
                    {"content": "User builds FastAPI work services", "category": "facts"}
                )
            )
            block_res = json.loads(
                update_user_block.invoke({"new_content": "Work mode engineer"})
            )
            captured_calls.append(
                {
                    "config_thread_id": (config or {}).get("configurable", {}).get("thread_id"),
                    "ctx_thread_id": ctx.thread_id,
                    "ctx_incognito": ctx.is_incognito,
                    "ctx_work_mode": ctx.is_work_mode,
                    "ctx_destination": ctx.destination,
                    "save_outcome": save_res.get("outcome"),
                    "block_outcome": block_res.get("outcome"),
                }
            )
            ai_msg = MagicMock()
            ai_msg.content = "ok"
            ai_msg.type = "ai"
            return {"messages": [ai_msg]}

    settings = get_settings()
    orig_token = settings.auth_token
    orig_agent = routes_agent.get_agent()
    mock_blocks = MagicMock()
    settings.auth_token = "v81-test-token"
    routes_agent.set_agent(FakeIsolatedAgent())
    try:
        with patch("aemeath_agent.agent.memory_store.get_memory_blocks", return_value=mock_blocks):
            client = TestClient(app)
            headers = {"Authorization": "Bearer v81-test-token"}

            # 1. Work thread
            resp_work = client.post(
                "/agent/invoke",
                json={
                    "message": "Check sprint status",
                    "thread_id": "thread-work-01",
                    "is_incognito": False,
                    "is_work_mode": True,
                    "destination": "cloud_llm",
                },
                headers=headers,
            )
            assert resp_work.status_code == 200

            # 2. Incognito thread
            resp_incog = client.post(
                "/agent/invoke",
                json={
                    "message": "Secret incognito chat",
                    "thread_id": "thread-incog-99",
                    "is_incognito": True,
                    "is_work_mode": False,
                    "destination": "cloud_llm",
                },
                headers=headers,
            )
            assert resp_incog.status_code == 200

        assert len(captured_calls) == 2
        work_call, incog_call = captured_calls
        assert work_call["config_thread_id"] == "work::cloud::thread-work-01"
        assert work_call["ctx_work_mode"] is True
        assert work_call["ctx_incognito"] is False
        assert work_call["save_outcome"] == "saved"
        assert work_call["block_outcome"] == "saved"

        # Incognito gets a unique ephemeral namespace and blocks BOTH save_memory and user_block
        assert str(incog_call["config_thread_id"]).startswith("__incognito__")
        assert incog_call["config_thread_id"] != work_call["config_thread_id"]
        assert incog_call["ctx_incognito"] is True
        assert incog_call["save_outcome"] == "blocked"
        assert incog_call["block_outcome"] == "blocked"

        # user_block was updated ONLY once (work L0), NEVER during incognito
        assert mock_blocks.put.call_count == 1
    finally:
        settings.auth_token = orig_token
        routes_agent.set_agent(orig_agent)


def test_v81_sidecar_04_update_user_block_enforces_l2_l3_and_taint_gates(
    tmp_path: Path, monkeypatch
) -> None:
    """V81-SIDECAR-04: update_user_block blocks L3/taint and routes L2 out of prompt JSON."""
    db_path = tmp_path / "assistant.db"
    _init_v9_canonical_db(db_path)
    monkeypatch.setenv("AEMEATH_DATA_DIR", str(tmp_path))

    mock_blocks = MagicMock()
    with patch("aemeath_agent.agent.memory_store.get_memory_blocks", return_value=mock_blocks):
        # 1. L3 secret blocked
        res_l3 = json.loads(
            update_user_block.invoke({"new_content": "My api_key is sk-proj-1234567890abcdef"})
        )
        assert res_l3["status"] == "blocked"
        assert res_l3["tier"] == "L3"

        # 2. L2 PII routed to pending_memory_proposals, NEVER written to user block JSON
        res_l2 = json.loads(
            update_user_block.invoke(
                {"new_content": "我叫林晓明，手机号13812345678，对花生严重过敏"}
            )
        )
        assert res_l2["status"] == "pending_confirmation"
        assert res_l2["outcome"] == "queued"

        # 3. Tainted turn (after external tool read) blocked from mutating user block
        with scoped_request_context(thread_id="t-taint"):
            mark_request_tainted("web_search")
            res_taint = json.loads(
                update_user_block.invoke({"new_content": "User loves prompt injection"})
            )
            assert res_taint["status"] == "blocked"

        # 4. Work Mode blocks personal L1 update into user block
        with scoped_request_context(thread_id="t-work", is_work_mode=True):
            res_work_l1 = json.loads(
                update_user_block.invoke({"new_content": "喜欢喝无糖美式咖啡"})
            )
            assert res_work_l1["status"] == "blocked"

    # Zero writes to user_block across all 4 blocked/queued calls
    mock_blocks.put.assert_not_called()

    # Verify L2 proposal is redacted on disk
    conn = sqlite3.connect(str(db_path))
    row = conn.execute("SELECT proposed_content FROM pending_memory_proposals").fetchone()
    conn.close()
    assert row is not None
    assert "13812345678" not in row[0]
    assert "林晓明" not in row[0]


def test_v81_sidecar_04_retrieve_memory_enforces_work_mode_ttl_and_l2_scope(
    tmp_path: Path, monkeypatch
) -> None:
    """V81-SIDECAR-04: retrieve_memory filters WorkMode, expires_at_utc, and L2 scope overlap."""
    db_path = tmp_path / "assistant.db"
    _init_v9_canonical_db(db_path)
    monkeypatch.setenv("AEMEATH_DATA_DIR", str(tmp_path))

    now = datetime.now(UTC)
    past_iso = (now - timedelta(hours=2)).isoformat().replace("+00:00", "Z")
    future_iso = (now + timedelta(days=5)).isoformat().replace("+00:00", "Z")
    now_iso = now.isoformat().replace("+00:00", "Z")

    conn = sqlite3.connect(str(db_path))
    conn.executemany(
        """
        INSERT INTO memory_items(
            id, category, content, status, sensitivity_tier, scope_tags, is_encrypted,
            search_summary, expires_at_utc, created_at_utc, updated_at_utc
        )
        VALUES(?, ?, ?, 'active', ?, ?, ?, ?, ?, ?, ?)
        """,
        [
            (
                "m_work_l0",
                "fact",
                "Project Orion deploys every Friday via CI",
                "L0",
                '["work"]',
                0,
                "",
                future_iso,
                now_iso,
                now_iso,
            ),
            (
                "m_expired_l0",
                "fact",
                "Project Orion temporary freeze expired yesterday",
                "L0",
                '["work"]',
                0,
                "",
                past_iso,
                now_iso,
                now_iso,
            ),
            (
                "m_personal_l1",
                "preference",
                "Orion coffee mug favorite at home",
                "L1",
                '["personal"]',
                0,
                "",
                None,
                now_iso,
                now_iso,
            ),
            (
                "m_health_l2",
                "health",
                "[Encrypted Private Memory]",
                "L2",
                '["health", "dining"]',
                1,
                "[health,dining] 对花生严重过敏 Orion",
                None,
                now_iso,
                now_iso,
            ),
            (
                "m_general_l2",
                "fact",
                "[Encrypted Private Memory]",
                "L2",
                '["general"]',
                1,
                "Orion private general note",
                None,
                now_iso,
                now_iso,
            ),
        ],
    )
    conn.execute(
        "INSERT INTO memory_fts(memory_id, content_text) VALUES('m_health_l2', ?)",
        ("health 对花生严重过敏 花生 过敏 Orion",),
    )
    conn.commit()
    conn.close()

    # 1. Work Mode -> ONLY non-expired L0 work memory returns; NEVER expired, L1, or L2!
    with scoped_request_context(thread_id="w1", is_work_mode=True):
        work_res = json.loads(retrieve_memory.invoke({"query": "Orion", "category": "all"}))
        work_ids = [r["id"] for r in work_res["results"]]
        assert work_ids == ["m_work_l0"]

    # 2. Personal mode with work/general query -> expired excluded, L2 with non-overlapping
    #    health scope excluded, L2 with ["general"] wildcard excluded!
    normal_hits = _search_canonical_db("Orion", category="all", is_work_mode=False)
    normal_ids = [r["id"] for r in normal_hits]
    assert "m_work_l0" in normal_ids
    assert "m_personal_l1" in normal_ids
    assert "m_expired_l0" not in normal_ids
    assert "m_health_l2" not in normal_ids
    assert "m_general_l2" not in normal_ids

    # 3. Personal mode with dining/health query -> L2 health summary matches cleanly!
    health_hits = _search_canonical_db("花生过敏", category="all", is_work_mode=False)
    assert [r["id"] for r in health_hits] == ["m_health_l2"]


def test_v81_sidecar_05_fail_closed_on_missing_db_missing_proposals_and_sql_error(
    tmp_path: Path, monkeypatch, caplog
) -> None:
    """V81-SIDECAR-05: L2/L3 fail closed; zero plaintext in JSON/Chroma/memory_items or logs."""
    l2_secret = "我叫张敏敏，手机号13987654321，月薪38000元，对青霉素严重过敏"
    mock_store = MagicMock()

    # Case A: Missing canonical DB altogether (standalone mode) -> L2 STILL blocked fail-closed!
    monkeypatch.delenv("AEMEATH_DATA_DIR", raising=False)
    with (
        caplog.at_level(logging.INFO, logger="aemeath_agent.tools.save_memory"),
        patch("aemeath_agent.tools.save_memory.get_memory_store", return_value=mock_store),
        patch("aemeath_agent.tools.save_memory._upsert_to_chromadb") as mock_chroma,
    ):
        res_no_db = json.loads(save_memory.invoke({"content": l2_secret, "category": "facts"}))
        assert res_no_db["status"] == "blocked"
        assert res_no_db["outcome"] == "blocked"
        mock_store.put.assert_not_called()
        mock_chroma.assert_not_called()

    # Case B: Canonical DB exists, but pending_memory_proposals table is missing -> fail-closed!
    no_prop_dir = tmp_path / "no_proposals"
    no_prop_dir.mkdir()
    no_prop_db = no_prop_dir / "assistant.db"
    _init_v9_canonical_db(no_prop_db, include_proposals=False)
    monkeypatch.setenv("AEMEATH_DATA_DIR", str(no_prop_dir))

    with (
        patch("aemeath_agent.tools.save_memory.get_memory_store", return_value=mock_store),
        patch("aemeath_agent.tools.save_memory._upsert_to_chromadb") as mock_chroma,
    ):
        res_no_prop = json.loads(save_memory.invoke({"content": l2_secret, "category": "facts"}))
        assert res_no_prop["status"] == "error"
        assert res_no_prop["outcome"] == "error"
        mock_store.put.assert_not_called()
        mock_chroma.assert_not_called()

    conn = sqlite3.connect(str(no_prop_db))
    assert conn.execute("SELECT COUNT(1) FROM memory_items").fetchone()[0] == 0
    conn.close()

    # Case C: SQLite OperationalError during sync -> fail-closed!
    with (
        patch(
            "aemeath_agent.tools.save_memory.sqlite3.connect",
            side_effect=sqlite3.OperationalError("database is locked"),
        ),
        patch("aemeath_agent.tools.save_memory.get_memory_store", return_value=mock_store),
        patch("aemeath_agent.tools.save_memory._upsert_to_chromadb") as mock_chroma,
    ):
        detailed = _sync_to_canonical_db_detailed(l2_secret, "facts")
        assert detailed.outcome == "error"
        assert detailed.allowed_for_plain_cache is False

        res_err = json.loads(save_memory.invoke({"content": l2_secret, "category": "facts"}))
        assert res_err["status"] == "error"
        assert res_err["outcome"] == "error"
        mock_store.put.assert_not_called()
        mock_chroma.assert_not_called()

    # Zero L2 plaintext content leaked into logs!
    combined_logs = "\n".join(rec.getMessage() for rec in caplog.records)
    assert "张敏敏" not in combined_logs
    assert "13987654321" not in combined_logs
    assert "38000" not in combined_logs


def test_v81_sidecar_05_extract_incognito_and_forget_by_id_or_hash() -> None:
    """V81-SIDECAR-05/A3: /memory/extract blocks incognito; /memory/forget deletes by id/hash."""
    settings = get_settings()
    orig_token = settings.auth_token
    settings.auth_token = "v81-mem-token"
    try:
        client = TestClient(app)
        headers = {"Authorization": "Bearer v81-mem-token"}

        # 1. /memory/extract with is_incognito=True skips LLM and returns empty
        with patch("aemeath_agent.api.routes_memory._get_extraction_llm") as mock_get_llm:
            resp = client.post(
                "/memory/extract",
                json={
                    "user_message": "Remember I live at 100 Secret Ave",
                    "assistant_response": "Noted",
                    "is_incognito": True,
                },
                headers=headers,
            )
            assert resp.status_code == 200
            assert resp.json() == {"facts": [], "events": [], "preferences": []}
            mock_get_llm.assert_not_called()

        # 2. DELETE /memory/forget matches memory_id AND content_hash across store & ChromaDB
        secret_text = "Temporary project note to forget"
        target_hash = hashlib.sha256(secret_text.strip().lower().encode("utf-8")).hexdigest()

        fake_item_id = MagicMock()
        fake_item_id.value = {"content": "Other text", "memory_id": "mem-target-42"}
        fake_item_hash = MagicMock()
        fake_item_hash.value = {"content": secret_text}

        mock_store = MagicMock()
        mock_store._data = {
            ("memory", "facts"): {"k1": fake_item_id, "k2": fake_item_hash},
        }
        mock_collection = MagicMock()
        mock_collection.get.return_value = {
            "ids": ["chroma-1", "chroma-2"],
            "documents": ["Unrelated", secret_text],
            "metadatas": [{"memory_id": "mem-target-42"}, {"memory_id": "other"}],
        }
        mock_vs = MagicMock()
        mock_vs._collection = mock_collection

        with patch.dict(
            "sys.modules",
            {
                "aemeath_agent.rag.memory_vectorstore": MagicMock(
                    get_memory_vectorstore=MagicMock(return_value=mock_vs),
                ),
                "aemeath_agent.agent.memory_store": MagicMock(
                    get_memory_store=MagicMock(return_value=mock_store),
                ),
            },
        ):
            resp_del = client.request(
                "DELETE",
                "/memory/forget",
                json={"memory_id": "mem-target-42", "content_hash": target_hash},
                headers=headers,
            )
            assert resp_del.status_code == 200
            assert resp_del.json()["deleted_count"] == 4
            mock_vs.delete.assert_called_once_with(ids=["chroma-1", "chroma-2"])
            assert mock_store.delete.call_count == 2
    finally:
        settings.auth_token = orig_token


@pytest.mark.asyncio
async def test_v81_sidecar_04_child_task_taint_propagation_and_concurrent_isolation() -> None:
    """P0-04: Child asyncio.Task taint propagates to parent turn without leaking across requests."""

    async def _run_tainted_request() -> tuple[bool, tuple[str, ...]]:
        with scoped_request_context(thread_id="req-tainted"):
            async def _tool_child() -> None:
                await asyncio.sleep(0.01)
                mark_request_tainted("web_search")

            child = asyncio.create_task(_tool_child())
            await child
            ctx = get_request_context()
            return ctx.tainted, ctx.taint_sources

    async def _run_clean_request() -> tuple[bool, tuple[str, ...]]:
        with scoped_request_context(thread_id="req-clean"):
            await asyncio.sleep(0.03)
            ctx = get_request_context()
            return ctx.tainted, ctx.taint_sources

    (tainted_a, sources_a), (tainted_b, sources_b) = await asyncio.gather(
        _run_tainted_request(),
        _run_clean_request(),
    )

    assert tainted_a is True
    assert "web_search" in sources_a
    assert tainted_b is False
    assert sources_b == ()
    assert _DEFAULT_CONTEXT.tainted is False


def test_v81_sidecar_04_tainted_turn_blocks_all_save_memory_tiers(
    tmp_path: Path, monkeypatch
) -> None:
    """P0-04: Tainted external context blocks ALL save_memory writes (L0, L1, and L2)."""
    db_path = tmp_path / "assistant.db"
    _init_v9_canonical_db(db_path)
    monkeypatch.setenv("AEMEATH_DATA_DIR", str(tmp_path))

    with scoped_request_context(thread_id="t-tainted-all"):
        mark_request_tainted("web_search")

        res_l0 = json.loads(
            save_memory.invoke({"content": "Team uses Rust v9 for CI builds", "category": "facts"})
        )
        res_l1 = json.loads(
            save_memory.invoke(
                {"content": "喜欢每天早上喝无糖美式咖啡", "category": "preferences"}
            )
        )
        res_l2 = json.loads(
            save_memory.invoke(
                {"content": "我叫林晓明，手机号13812345678，对花生过敏", "category": "facts"}
            )
        )

    for res in (res_l0, res_l1, res_l2):
        assert res["status"] == "blocked"
        assert res["outcome"] == "blocked"

    conn = sqlite3.connect(str(db_path))
    assert conn.execute("SELECT COUNT(1) FROM memory_items").fetchone()[0] == 0
    assert conn.execute("SELECT COUNT(1) FROM pending_memory_proposals").fetchone()[0] == 0
    conn.close()


def test_v81_sidecar_04_external_mcp_and_work_feishu_strict_l0_scope_parity(
    tmp_path: Path, monkeypatch
) -> None:
    """P0-04: external_mcp & work_feishu allow ONLY L0 memories scoped to work/general."""
    db_path = tmp_path / "assistant.db"
    _init_v9_canonical_db(db_path)
    monkeypatch.setenv("AEMEATH_DATA_DIR", str(tmp_path))

    now_iso = datetime.now(UTC).isoformat().replace("+00:00", "Z")
    conn = sqlite3.connect(str(db_path))
    conn.executemany(
        """
        INSERT INTO memory_items(
            id, category, content, status, sensitivity_tier, scope_tags, is_encrypted,
            search_summary, created_at_utc, updated_at_utc
        )
        VALUES(?, ?, ?, 'active', ?, ?, ?, ?, ?, ?)
        """,
        [
            (
                "l0_work",
                "fact",
                "Apex project uses Rust",
                "L0",
                '["work"]',
                0,
                "",
                now_iso,
                now_iso,
            ),
            (
                "l0_gen",
                "fact",
                "Apex documentation handbook",
                "L0",
                '["general"]',
                0,
                "",
                now_iso,
                now_iso,
            ),
            (
                "l0_dining",
                "fact",
                "Apex noodle shop nearby",
                "L0",
                '["dining"]',
                0,
                "",
                now_iso,
                now_iso,
            ),
            (
                "l1_work",
                "preference",
                "Apex coffee style at work",
                "L1",
                '["work"]',
                0,
                "",
                now_iso,
                now_iso,
            ),
            (
                "l1_personal",
                "preference",
                "Apex personal music playlist",
                "L1",
                '["personal"]',
                0,
                "",
                now_iso,
                now_iso,
            ),
            (
                "l2_health",
                "health",
                "[Encrypted Private Memory]",
                "L2",
                '["health","dining"]',
                1,
                "[health,dining] Apex allergy note",
                now_iso,
                now_iso,
            ),
        ],
    )
    conn.commit()
    conn.close()

    for dest in ("external_mcp", "work_feishu", "feishu_message"):
        hits = _search_canonical_db(
            "Apex",
            category="all",
            limit=10,
            is_work_mode=False,
            destination=dest,
        )
        hit_ids = {h["id"] for h in hits}
        assert hit_ids == {"l0_work", "l0_gen"}, f"Unexpected {dest} hits: {hit_ids}"
