"""Save memory tool — respects C# assistant.db tombstones and syncs canonical memory."""

import json
import logging
import os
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


def _resolve_assistant_db() -> Path | None:
    data_dir = os.environ.get("AEMEATH_DATA_DIR", "").strip()
    if not data_dir:
        return None
    candidate = Path(data_dir).expanduser().resolve() / "assistant.db"
    return candidate if candidate.exists() else None


def _sync_to_canonical_db(content: str, category: str) -> tuple[bool, str]:
    """Check prevent_relearn tombstones and upsert into C# canonical memory_items.

    Returns (allowed, reason).
    """
    db_path = _resolve_assistant_db()
    if db_path is None:
        return True, ""

    conn = sqlite3.connect(str(db_path), timeout=5.0)
    try:
        conn.execute("PRAGMA journal_mode=WAL;")
        conn.execute("PRAGMA busy_timeout=5000;")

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

        rev_row = conn.execute("SELECT COALESCE(MAX(revision), 0) + 1 FROM memory_items").fetchone()
        next_rev = int(rev_row[0]) if rev_row else 1
        cat_map = {"facts": "fact", "preferences": "preference", "episodes": "episode"}
        canonical_cat = cat_map.get(category, category)
        now_iso = datetime.now(UTC).isoformat().replace("+00:00", "Z")
        mem_id = uuid.uuid4().hex[:12]

        conn.execute(
            """
            INSERT INTO memory_items(
                id, category, memory_key, content, confidence, provenance,
                revision, status, prevent_relearn, expires_at_utc,
                created_at_utc, updated_at_utc
            )
            VALUES(?, ?, '', ?, 0.80, 'python_agent', ?, 'active', 0, NULL, ?, ?)
            """,
            (mem_id, canonical_cat, content, next_rev, now_iso, now_iso),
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
        allowed, reason = _sync_to_canonical_db(content, category)
        if not allowed:
            return json.dumps({"status": "blocked", "message": reason})

        store = get_memory_store()

        namespace_map = {
            "facts": NAMESPACE_FACTS,
            "episodes": NAMESPACE_EPISODES,
            "preferences": NAMESPACE_PREFERENCES,
        }
        namespace = namespace_map.get(category, NAMESPACE_FACTS)

        tag_list = [t.strip() for t in tags.split(",") if t.strip()] if tags else []

        key = str(uuid.uuid4())
        store.put(namespace, key, {"content": content, "tags": tag_list})

        logger.info("Saved memory [%s]: %s", category, content[:80])

        # Also upsert into ChromaDB for semantic retrieval
        _upsert_to_chromadb(content, category, tag_list)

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

        # Basic conflict resolution: check if a very similar memory exists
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
            pass  # If dedup check fails, just insert anyway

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
