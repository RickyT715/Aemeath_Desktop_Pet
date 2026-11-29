"""Retrieve memory tool — searches canonical assistant.db, ChromaDB, and JSON store."""

import json
import logging
import os
import sqlite3
from pathlib import Path

from langchain_core.tools import tool

logger = logging.getLogger(__name__)


def _search_canonical_db(query: str, category: str) -> list[dict[str, str]]:
    data_dir = os.environ.get("AEMEATH_DATA_DIR", "").strip()
    if not data_dir:
        return []
    db_path = Path(data_dir).expanduser().resolve() / "assistant.db"
    if not db_path.exists():
        return []

    conn = sqlite3.connect(str(db_path), timeout=5.0)
    conn.row_factory = sqlite3.Row
    try:
        cat_map = {"facts": "fact", "preferences": "preference", "episodes": "episode"}
        mapped_cat = cat_map.get(category, category)
        if category == "all":
            rows = conn.execute(
                """
                SELECT content, category, updated_at_utc FROM memory_items
                WHERE status = 'active' AND LOWER(content) LIKE LOWER(?)
                ORDER BY revision DESC LIMIT 5
                """,
                (f"%{query}%",),
            ).fetchall()
        else:
            rows = conn.execute(
                """
                SELECT content, category, updated_at_utc FROM memory_items
                WHERE status = 'active' AND category = ? AND LOWER(content) LIKE LOWER(?)
                ORDER BY revision DESC LIMIT 5
                """,
                (mapped_cat, f"%{query}%"),
            ).fetchall()
        return [
            {
                "content": r["content"],
                "type": r["category"],
                "source": "canonical_sqlite",
                "created_at": r["updated_at_utc"],
            }
            for r in rows
        ]
    except Exception:
        logger.exception("Canonical SQLite memory search failed")
        return []
    finally:
        conn.close()


@tool
def retrieve_memory(query: str, category: str = "all") -> str:
    """Search my long-term memory for facts related to a query.

    Use when the user references something from the past, or when
    I want to recall relevant context before responding.

    Args:
        query: The search query to find relevant memories.
        category: Filter by category — 'facts', 'episodes', 'preferences', or 'all'.
    """
    results: list[dict[str, str]] = []

    # 0. Search host-authoritative C# SQLite memory_items first
    for hit in _search_canonical_db(query, category):
        results.append(hit)

    # 1. Search ChromaDB episodic memories (semantic search)
    try:
        from aemeath_agent.rag.memory_vectorstore import get_memory_vectorstore

        vs = get_memory_vectorstore()
        if vs is not None:
            docs_with_scores = vs.similarity_search_with_relevance_scores(query, k=5)
            for doc, score in docs_with_scores:
                doc_type = doc.metadata.get("type", "memory")
                if category != "all" and doc_type != category:
                    continue
                if any(r["content"] == doc.page_content for r in results):
                    continue
                results.append(
                    {
                        "content": doc.page_content,
                        "type": doc_type,
                        "source": "episodic",
                        "score": f"{score:.2f}",
                        "created_at": doc.metadata.get("created_at", ""),
                    }
                )
    except Exception:
        logger.exception("ChromaDB memory search failed")

    # 2. Search persistent JSON store (keyword matching)
    try:
        from aemeath_agent.agent.memory_store import (
            NAMESPACE_EPISODES,
            NAMESPACE_FACTS,
            NAMESPACE_PREFERENCES,
            get_memory_store,
        )

        store = get_memory_store()
        query_lower = query.lower()

        namespace_map = {
            "facts": [NAMESPACE_FACTS],
            "episodes": [NAMESPACE_EPISODES],
            "preferences": [NAMESPACE_PREFERENCES],
            "all": [NAMESPACE_FACTS, NAMESPACE_EPISODES, NAMESPACE_PREFERENCES],
        }
        namespaces = namespace_map.get(category, namespace_map["all"])

        for ns in namespaces:
            for _key, item in store._data.get(ns, {}).items():
                content = item.value.get("content", "")
                if query_lower in content.lower():
                    if any(r["content"] == content for r in results):
                        continue
                    ns_name = ns[-1] if ns else "unknown"
                    results.append(
                        {
                            "content": content,
                            "type": ns_name,
                            "source": "store",
                            "created_at": item.updated_at.isoformat() if item.updated_at else "",
                        }
                    )
    except Exception:
        logger.exception("Persistent store memory search failed")

    if not results:
        return json.dumps(
            {
                "status": "success",
                "message": "No relevant memories found.",
                "results": [],
            }
        )

    results = results[:5]
    return json.dumps({"status": "success", "results": results})
