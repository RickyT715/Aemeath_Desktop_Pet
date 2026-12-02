"""Save memory tool — V7 single-track canonical assistant.db writer with privacy & tombstones."""

import hashlib
import json
import logging
import os
import re
import sqlite3
import uuid
from datetime import UTC, datetime
from pathlib import Path

from langchain_core.tools import tool

from aemeath_agent.agent.memory_store import (
    NAMESPACE_EPISODES,
    NAMESPACE_FACTS,
    NAMESPACE_PREFERENCES,
    get_memory_store,
)

logger = logging.getLogger(__name__)

_L3_PATTERN = re.compile(
    r"(?i)(密码|银行卡号|信用卡号|身份证号|护照号|助记词|私钥|password|passcode|"
    r"api[\s_-]?key|secret[\s_-]?key|credit[\s_-]?card|ssn|private\s+key|\b\d{17}[\dXx]\b)"
)
_L2_PATTERN = re.compile(
    r"(?i)(过敏|哮喘|糖尿病|高血压|医院|焦虑|抑郁|失眠|工资|月薪|年薪|存款|负债|房贷|"
    r"月预算|家庭住址|住址|手机号|allergic|allergy|medical|diagnosis|salary|income|"
    r"mortgage|debt|home\s+address|phone\s+number|\b1[3-9]\d{9}\b)"
)
_L1_PATTERN = re.compile(
    r"(?i)(喜欢|不喜欢|讨厌|偏好|习惯|爱吃|不吃|忌口|咖啡|奶茶|作息|早起|熬夜|游戏|音乐|"
    r"prefer|favorite|favourite|hobby|coffee|spicy|vegetarian)"
)


def _compute_content_hash(content: str) -> str:
    normalized = (content or "").strip().lower()
    if not normalized:
        return ""
    return hashlib.sha256(normalized.encode("utf-8")).hexdigest()


def _classify_sensitivity(content: str, category: str) -> str:
    text = (content or "").strip()
    cat = (category or "").strip().lower()
    if _L3_PATTERN.search(text) or cat in ("secret", "credential", "vault"):
        return "L3"
    if _L2_PATTERN.search(text) or cat in ("health", "finance", "private", "medical"):
        return "L2"
    if _L1_PATTERN.search(text) or cat in ("preference", "preferences", "hobby", "lifestyle"):
        return "L1"
    return "L0"


def _resolve_assistant_db() -> Path | None:
    data_dir = os.environ.get("AEMEATH_DATA_DIR", "").strip()
    if not data_dir:
        return None
    candidate = Path(data_dir).expanduser().resolve() / "assistant.db"
    return candidate if candidate.exists() else None


def _table_columns(conn: sqlite3.Connection, table_name: str) -> set[str]:
    rows = conn.execute(f"PRAGMA table_info({table_name})").fetchall()
    return {r[1] for r in rows}


def _table_exists(conn: sqlite3.Connection, table_name: str) -> bool:
    row = conn.execute(
        "SELECT COUNT(1) FROM sqlite_master WHERE name = ?",
        (table_name,),
    ).fetchone()
    return bool(row and row[0] > 0)


def _sync_to_canonical_db(
    content: str,
    category: str,
    source: str = "python_agent",
) -> tuple[bool, str]:
    """Check prevent_relearn tombstones (text + SHA-256 content_hash), enforce V7 privacy tiers,
    and upsert into canonical SQLite assistant.db (routing L2 extractions to Option A queue).

    Returns (allowed_for_plain_cache, reason_or_id).
    """
    tier = _classify_sensitivity(content, category)
    if tier == "L3":
        return False, "Blocked: L3 secrets must be stored exclusively via local Knowledge Vault."

    db_path = _resolve_assistant_db()
    if db_path is None:
        return True, ""

    content_hash = _compute_content_hash(content)
    conn = sqlite3.connect(str(db_path), timeout=5.0)
    try:
        conn.execute("PRAGMA journal_mode=WAL;")
        conn.execute("PRAGMA busy_timeout=5000;")

        cols = _table_columns(conn, "memory_items")
        has_hash = "content_hash" in cols

        if has_hash:
            row = conn.execute(
                """
                SELECT COUNT(1) FROM memory_items
                WHERE status = 'forgotten' AND prevent_relearn = 1
                  AND (LOWER(TRIM(content)) = LOWER(TRIM(?))
                       OR (content_hash != '' AND content_hash = ?))
                """,
                (content, content_hash),
            ).fetchone()
        else:
            row = conn.execute(
                """
                SELECT COUNT(1) FROM memory_items
                WHERE status = 'forgotten' AND prevent_relearn = 1
                  AND LOWER(TRIM(content)) = LOWER(TRIM(?))
                """,
                (content,),
            ).fetchone()

        if row and row[0] > 0:
            return False, "Blocked by Memory Center prevent-relearn tombstone."

        now_iso = datetime.now(UTC).isoformat().replace("+00:00", "Z")
        cat_map = {"facts": "fact", "preferences": "preference", "episodes": "episode"}
        canonical_cat = cat_map.get(category, category)

        # Option A: L2 sensitive items extracted from Python never write plaintext into memory_items
        # or ChromaDB — queue them into pending_memory_proposals for C# host encryption & approval!
        if tier == "L2" and _table_exists(conn, "pending_memory_proposals"):
            prop_id = uuid.uuid4().hex[:12]
            conn.execute(
                """
                INSERT INTO pending_memory_proposals(
                    id, proposed_content, category, memory_type, memory_key,
                    sensitivity_tier, scope_tags, scene_key, confidence,
                    evidence_quote, is_encrypted, ciphertext_blob, nonce_b64,
                    tag_b64, status, created_at_utc, resolved_at_utc
                )
                VALUES(?, ?, ?, 'belief', '', 'L2', '["general"]', 'personal_private',
                       0.72, '', 0, NULL, '', '', 'pending', ?, NULL)
                """,
                (prop_id, content, canonical_cat, now_iso),
            )
            conn.commit()
            return False, f"Queued L2 private memory for confirmation ({prop_id})."

        rev_row = conn.execute("SELECT COALESCE(MAX(revision), 0) + 1 FROM memory_items").fetchone()
        next_rev = int(rev_row[0]) if rev_row else 1
        mem_id = uuid.uuid4().hex[:12]

        if has_hash and "sensitivity_tier" in cols:
            conn.execute(
                """
                INSERT INTO memory_items(
                    id, category, memory_key, content, confidence, provenance,
                    revision, status, prevent_relearn, expires_at_utc,
                    sensitivity_tier, content_hash, created_at_utc, updated_at_utc
                )
                VALUES(?, ?, '', ?, 0.80, ?, ?, 'active', 0, NULL, ?, ?, ?, ?)
                """,
                (
                    mem_id,
                    canonical_cat,
                    content,
                    source,
                    next_rev,
                    tier,
                    content_hash,
                    now_iso,
                    now_iso,
                ),
            )
        else:
            conn.execute(
                """
                INSERT INTO memory_items(
                    id, category, memory_key, content, confidence, provenance,
                    revision, status, prevent_relearn, expires_at_utc,
                    created_at_utc, updated_at_utc
                )
                VALUES(?, ?, '', ?, 0.80, ?, ?, 'active', 0, NULL, ?, ?)
                """,
                (mem_id, canonical_cat, content, source, next_rev, now_iso, now_iso),
            )

        if _table_exists(conn, "memory_fts"):
            conn.execute(
                "INSERT INTO memory_fts(memory_id, content_text) VALUES(?, ?)",
                (mem_id, f"{canonical_cat} {content}"),
            )

        conn.commit()
        return True, mem_id
    except Exception:
        logger.exception("Canonical SQLite memory sync failed (non-fatal)")
        return True, ""
    finally:
        conn.close()


@tool
def save_memory(content: str, category: str = "facts", tags: str = "") -> str:
    """Save an important fact, preference, or memorable moment about the user.

    Use this when you learn something worth remembering for future conversations,
    such as the user's name, occupation, interests, or a significant event.

    Args:
        content: The information to remember.
        category: One of 'facts', 'episodes', 'preferences'.
        tags: Comma-separated topic tags for easier retrieval (e.g. "name,personal").
    """
    try:
        allowed, reason = _sync_to_canonical_db(content, category, source="python_agent")
        if not allowed:
            status = "pending_confirmation" if reason.startswith("Queued L2") else "blocked"
            return json.dumps({"status": status, "message": reason})

        # Keep legacy fallback store updated only when canonical SQLite is absent (isolated tests)
        if _resolve_assistant_db() is None:
            store = get_memory_store()
            namespace_map = {
                "facts": NAMESPACE_FACTS,
                "episodes": NAMESPACE_EPISODES,
                "preferences": NAMESPACE_PREFERENCES,
            }
            namespace = namespace_map.get(category, NAMESPACE_FACTS)
            tag_list = [t.strip() for t in tags.split(",") if t.strip()] if tags else []
            store.put(namespace, str(uuid.uuid4()), {"content": content, "tags": tag_list})
            _upsert_to_chromadb(content, category, tag_list)

        logger.info("Saved memory [%s]: %s", category, content[:80])
        return json.dumps({"status": "success", "message": f"Remembered: {content[:100]}"})
    except Exception as e:
        logger.exception("Save memory failed")
        return json.dumps({"status": "error", "message": str(e)})


def _upsert_to_chromadb(content: str, category: str, tags: list[str]) -> None:
    """Store the memory in ChromaDB for semantic search, with basic dedup."""
    try:
        from aemeath_agent.rag.memory_vectorstore import get_memory_vectorstore

        vs = get_memory_vectorstore()
        if vs is None:
            return

        try:
            existing = vs.similarity_search_with_relevance_scores(content, k=1)
            if existing:
                _doc, score = existing[0]
                if score > 0.85:
                    logger.info(
                        "Skipping ChromaDB upsert — similar memory exists (score=%.2f)", score
                    )
                    return
        except Exception:
            pass

        doc_id = str(uuid.uuid4())
        now_iso = datetime.now(UTC).isoformat()
        metadata = {
            "id": doc_id,
            "type": category,
            "importance": 0.6,
            "created_at": now_iso,
            "source": "agent_save",
            "tags": ",".join(tags) if tags else "",
        }
        vs.add_texts(
            texts=[content],
            metadatas=[metadata],
            ids=[doc_id],
        )
    except Exception:
        logger.exception("ChromaDB upsert failed (non-fatal)")
