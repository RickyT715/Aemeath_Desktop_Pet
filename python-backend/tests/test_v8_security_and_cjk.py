"""V8 security, PII checksum, and CJK bigram FTS5 verification suite for Python sidecar."""

import json
import sqlite3
from pathlib import Path

from aemeath_agent.tools.retrieve_memory import (
    _build_fts_query_terms,
    _extract_cjk_bigrams,
    _search_canonical_db,
    retrieve_memory,
)
from aemeath_agent.tools.save_memory import (
    _classify_sensitivity,
    _is_valid_cn_id,
    _is_valid_luhn,
    _mask_l2_pii_summary,
    save_memory,
)


def _init_v8_db(db_path: Path) -> None:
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
            aad_version INTEGER NOT NULL DEFAULT 0,
            stability_days REAL NOT NULL DEFAULT 14.0,
            cited_used_count INTEGER NOT NULL DEFAULT 0,
            is_pinned INTEGER NOT NULL DEFAULT 0,
            polarity INTEGER NOT NULL DEFAULT 1,
            speaker_source TEXT NOT NULL DEFAULT 'user',
            invalidated_at_utc TEXT NULL,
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
            proposal_kind TEXT NOT NULL DEFAULT 'sensitive_l2',
            conflicting_memory_id TEXT NOT NULL DEFAULT '',
            aad_version INTEGER NOT NULL DEFAULT 0,
            status TEXT NOT NULL DEFAULT 'pending',
            created_at_utc TEXT NOT NULL,
            resolved_at_utc TEXT NULL
        );
        """
    )
    conn.commit()
    conn.close()


def test_prec04_cjk_bigram_fts5_recall_unspaced_chinese(tmp_path: Path, monkeypatch) -> None:
    """PREC-04: Unspaced Chinese query '花生过敏' finds '我对花生严重过敏' via FTS5 bigrams."""
    db_path = tmp_path / "assistant.db"
    _init_v8_db(db_path)
    monkeypatch.setenv("AEMEATH_DATA_DIR", str(tmp_path))

    # Simulate C#-indexed row with CJK bigram-expanded memory_fts (matching AssistantDatabase.cs)
    raw_summary = "我对花生严重过敏"
    bigrams = " ".join(_extract_cjk_bigrams(raw_summary))
    conn = sqlite3.connect(str(db_path))
    conn.execute(
        """
        INSERT INTO memory_items(
            id, category, content, status, sensitivity_tier, is_encrypted,
            search_summary, created_at_utc, updated_at_utc
        )
        VALUES(
            'm_allergy', 'health', '[Encrypted Private Memory]', 'active', 'L2', 1,
            '[health,dining] 我对花生严重过敏', '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z'
        )
        """
    )
    conn.execute(
        "INSERT INTO memory_fts(memory_id, content_text) VALUES('m_allergy', ?)",
        (f"health {raw_summary}\n{bigrams}",),
    )
    conn.commit()
    conn.close()

    terms = _build_fts_query_terms("花生过敏")
    assert "花生" in terms
    assert "过敏" in terms

    hits = _search_canonical_db("花生过敏", category="all")
    assert len(hits) == 1
    assert hits[0]["source"] == "canonical_sqlite_fts"
    assert "我对花生严重过敏" in hits[0]["content"]

    tool_out = json.loads(retrieve_memory.invoke({"query": "花生过敏", "category": "all"}))
    assert tool_out["status"] == "success"
    assert len(tool_out["results"]) == 1
    assert "我对花生严重过敏" in tool_out["results"][0]["content"]

    # Standalone Python save_memory also writes CJK bigram-expanded FTS5 entries
    save_res = json.loads(
        save_memory.invoke(
            {"content": "每天早上习惯喝一杯无糖美式咖啡", "category": "preferences"}
        )
    )
    assert save_res["status"] == "success"
    coffee_hits = _search_canonical_db("美式咖啡", category="all")
    assert len(coffee_hits) == 1
    assert coffee_hits[0]["source"] == "canonical_sqlite_fts"
    assert "无糖美式咖啡" in coffee_hits[0]["content"]


def test_sec11_python_save_memory_masks_l2_pii_in_pending_proposals(
    tmp_path: Path, monkeypatch
) -> None:
    """SEC-11: Python save_memory NEVER writes plaintext L2 PII into pending_memory_proposals."""
    db_path = tmp_path / "assistant.db"
    _init_v8_db(db_path)
    monkeypatch.setenv("AEMEATH_DATA_DIR", str(tmp_path))

    raw_l2 = (
        "我叫林晓明，住在朝阳区建国路88号，手机号13812345678，"
        "邮箱lin@example.com，月预算15000元，对花生严重过敏"
    )
    res = json.loads(save_memory.invoke({"content": raw_l2, "category": "facts"}))
    assert res["status"] == "pending_confirmation"

    conn = sqlite3.connect(str(db_path))
    assert conn.execute("SELECT COUNT(1) FROM memory_items").fetchone()[0] == 0
    row = conn.execute(
        "SELECT proposed_content, sensitivity_tier, proposal_kind FROM pending_memory_proposals"
    ).fetchone()
    conn.close()

    assert row is not None
    stored_content, tier, proposal_kind = row
    assert tier == "L2"
    assert proposal_kind == "sensitive_l2"
    assert stored_content.startswith("[L2 Redacted Pending Approval]")

    # Raw PII MUST NOT exist anywhere in proposed_content on disk!
    for secret in ("林晓明", "建国路88号", "13812345678", "lin@example.com", "15000元"):
        assert secret not in stored_content
    # Non-identifying safety constraint remains visible for user review
    assert "花生严重过敏" in stored_content

    # Direct helper check on English PII as well
    en_masked = _mask_l2_pii_summary(
        "My name is Alice Chen, I live at 450 Park Avenue, monthly budget $4200, allergic to nuts"
    )
    assert "Alice Chen" not in en_masked
    assert "450 Park Avenue" not in en_masked
    assert "$4200" not in en_masked
    assert "allergic to nuts" in en_masked


def test_sec09_python_pii_checksum_validators_luhn_and_iso7064() -> None:
    """SEC-09: Benign non-checksum 16/18-digit IDs are not L3; valid Luhn/ISO-7064 are L3."""
    # Benign 16-digit tracking number (fails Luhn) and 18-digit order number (fails ISO-7064)
    assert not _is_valid_luhn("1234567812345678")
    assert not _is_valid_cn_id("123456789012345678")
    assert _classify_sensitivity("My parcel tracking number is 1234567812345678", "facts") != "L3"
    assert _classify_sensitivity("Order reference 123456789012345678 shipped", "facts") != "L3"

    # Valid Luhn 16-digit card & valid ISO 7064 MOD 11-2 18-char CN ID -> L3!
    assert _is_valid_luhn("4532015112830366")
    assert _is_valid_cn_id("11010519491231002X")
    assert _classify_sensitivity("Card 4532-0151-1283-0366", "facts") == "L3"
    assert _classify_sensitivity("ID 11010519491231002X", "facts") == "L3"
