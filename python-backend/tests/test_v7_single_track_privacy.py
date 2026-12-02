"""V7 single-track canonical SQLite privacy & Option A tests for Python sidecar memory tools."""

import hashlib
import json
import sqlite3
from pathlib import Path

from aemeath_agent.tools.retrieve_memory import _search_canonical_db, retrieve_memory
from aemeath_agent.tools.save_memory import _sync_to_canonical_db, save_memory


def _init_v7_db(db_path: Path) -> None:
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
            is_encrypted INTEGER NOT NULL DEFAULT 0,
            search_summary TEXT NOT NULL DEFAULT '',
            content_hash TEXT NOT NULL DEFAULT '',
            created_at_utc TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL
        );
        CREATE VIRTUAL TABLE memory_fts USING fts5(memory_id UNINDEXED, content_text);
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
            status TEXT NOT NULL DEFAULT 'pending',
            created_at_utc TEXT NOT NULL,
            resolved_at_utc TEXT NULL
        );
        """
    )
    conn.commit()
    conn.close()


def test_python_save_memory_enforces_l3_block_l2_queue_and_hash_tombstone(
    tmp_path: Path, monkeypatch
) -> None:
    db_path = tmp_path / "assistant.db"
    _init_v7_db(db_path)
    monkeypatch.setenv("AEMEATH_DATA_DIR", str(tmp_path))

    # 1. L3 secret is strictly blocked from memory_items
    allowed_l3, msg_l3 = _sync_to_canonical_db("我的银行卡号是 6222021001112222", "facts")
    assert not allowed_l3
    assert "Vault" in msg_l3

    # 2. L2 sensitive fact routes to pending_memory_proposals (Option A), NOT raw memory_items
    res_l2 = json.loads(save_memory.invoke({"content": "我对花生严重过敏", "category": "facts"}))
    assert res_l2["status"] == "pending_confirmation"

    conn = sqlite3.connect(str(db_path))
    assert conn.execute("SELECT COUNT(1) FROM memory_items").fetchone()[0] == 0
    assert conn.execute("SELECT COUNT(1) FROM pending_memory_proposals").fetchone()[0] == 1

    # 3. Tombstone matched by SHA-256 content_hash blocks re-learning even when content is masked
    blocked_text = "User prefers dark theme"
    h = hashlib.sha256(blocked_text.strip().lower().encode("utf-8")).hexdigest()
    conn.execute(
        """
        INSERT INTO memory_items(
            id, category, content, status, prevent_relearn, is_encrypted,
            content_hash, created_at_utc, updated_at_utc
        )
        VALUES('t1', 'preference', '[Encrypted Private Memory]', 'forgotten', 1, 1,
               ?, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z')
        """,
        (h,),
    )
    conn.commit()
    conn.close()

    res_blocked = json.loads(
        save_memory.invoke({"content": blocked_text, "category": "preferences"})
    )
    assert res_blocked["status"] == "blocked"

    # 4. Normal L1 preference writes cleanly to canonical SQLite + memory_fts
    res_ok = json.loads(
        save_memory.invoke({"content": "喜欢用 Python 写自动化脚本", "category": "preferences"})
    )
    assert res_ok["status"] == "success"


def test_python_retrieve_memory_reads_safe_summary_for_encrypted_l2_and_skips_l3(
    tmp_path: Path, monkeypatch
) -> None:
    db_path = tmp_path / "assistant.db"
    _init_v7_db(db_path)
    monkeypatch.setenv("AEMEATH_DATA_DIR", str(tmp_path))

    conn = sqlite3.connect(str(db_path))
    conn.execute(
        """
        INSERT INTO memory_items(
            id, category, content, status, sensitivity_tier, is_encrypted,
            search_summary, created_at_utc, updated_at_utc
        )
        VALUES
            ('m_l2', 'health', '[Encrypted Private Memory]', 'active', 'L2', 1,
             '[health,dining] 对花生严重过敏', '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z'),
            ('m_l3', 'secret', 'TOP-SECRET-PASSPORT', 'active', 'L3', 0,
             'TOP-SECRET-PASSPORT', '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z')
        """
    )
    conn.execute(
        "INSERT INTO memory_fts(memory_id, content_text) VALUES('m_l2', 'health 花生 过敏')"
    )
    conn.commit()
    conn.close()

    hits = _search_canonical_db("花生", category="all")
    assert len(hits) == 1
    assert "花生严重过敏" in hits[0]["content"]
    assert "[Encrypted Private Memory]" not in hits[0]["content"]

    l3_result = json.loads(retrieve_memory.invoke({"query": "PASSPORT", "category": "all"}))
    assert l3_result["results"] == []
