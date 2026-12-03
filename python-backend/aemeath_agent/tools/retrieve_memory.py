"""Retrieve memory tool — V8 canonical assistant.db search (CJK FTS5 + privacy-safe)."""

import json
import logging
import os
import re
import sqlite3
from pathlib import Path

from langchain_core.tools import tool

logger = logging.getLogger(__name__)

_QUERY_SPLIT_RE = re.compile(
    r"[\s,.;:?!\"'()\[\]/\\\-_、，。：；？！（）【】“”《》—]+"
)


def _extract_cjk_bigrams(text: str, max_bigrams: int = 16) -> list[str]:
    """Expand contiguous CJK runs into overlapping 2-char bigrams matching C# & Rust FTS5."""
    seen: set[str] = set()
    bigrams: list[str] = []
    run: list[str] = []

    def _flush() -> None:
        if len(run) >= 2:
            joined = "".join(run)
            for i in range(len(joined) - 1):
                if len(bigrams) >= max_bigrams:
                    break
                bg = joined[i : i + 2]
                if bg not in seen:
                    seen.add(bg)
                    bigrams.append(bg)
        run.clear()

    for ch in text:
        if "\u4e00" <= ch <= "\u9fff":
            run.append(ch)
        elif run:
            _flush()
            if len(bigrams) >= max_bigrams:
                break
    if run and len(bigrams) < max_bigrams:
        _flush()
    return bigrams


def _build_fts_query_terms(query: str) -> list[str]:
    """Build FTS5 search terms with CJK bigram expansion so unspaced Chinese queries match."""
    raw_tokens = [
        tok.strip().replace('"', "")
        for tok in _QUERY_SPLIT_RE.split(query or "")
        if len(tok.strip()) >= 2
    ]
    terms: list[str] = []
    seen: set[str] = set()
    for tok in raw_tokens[:10]:
        key = tok.lower()
        if key not in seen:
            seen.add(key)
            terms.append(tok)
        for bg in _extract_cjk_bigrams(tok, max_bigrams=8):
            if bg not in seen:
                seen.add(bg)
                terms.append(bg)
        if len(terms) >= 18:
            break
    return terms[:18]


def _table_columns(conn: sqlite3.Connection, table_name: str) -> set[str]:
    rows = conn.execute(f"PRAGMA table_info({table_name})").fetchall()
    return {r[1] for r in rows}


def _table_exists(conn: sqlite3.Connection, table_name: str) -> bool:
    row = conn.execute(
        "SELECT COUNT(1) FROM sqlite_master WHERE name = ?",
        (table_name,),
    ).fetchone()
    return bool(row and row[0] > 0)


def _search_canonical_db(query: str, category: str = "all", limit: int = 5) -> list[dict[str, str]]:
    """Search host-authoritative C# SQLite assistant.db safely.

    - Strictly excludes L3 Vault rows and non-active rows.
    - For encrypted L2 rows (is_encrypted=1), returns ONLY the PII-scrubbed search_summary,
      never leaking raw ciphertext or placeholder strings.
    - Prefers memory_fts (BM25) when present, falling back to LIKE over safe content/summary.
    """
    data_dir = os.environ.get("AEMEATH_DATA_DIR", "").strip()
    if not data_dir:
        return []
    db_path = Path(data_dir).expanduser().resolve() / "assistant.db"
    if not db_path.exists():
        return []

    conn = sqlite3.connect(str(db_path), timeout=5.0)
    conn.row_factory = sqlite3.Row
    try:
        cols = _table_columns(conn, "memory_items")
        has_v7 = "is_encrypted" in cols and "search_summary" in cols and "sensitivity_tier" in cols
        cat_map = {"facts": "fact", "preferences": "preference", "episodes": "episode"}
        mapped_cat = cat_map.get(category, category)

        results: list[dict[str, str]] = []
        seen_ids: set[str] = set()

        # 1. Try SQLite FTS5 first when available (with V8 CJK bigram expansion)
        if _table_exists(conn, "memory_fts") and query.strip():
            tokens = _build_fts_query_terms(query)
            if tokens:
                expr = " OR ".join(f'"{t}"*' for t in tokens)
                try:
                    if has_v7:
                        sql = """
                            SELECT m.id, m.category, m.updated_at_utc,
                                   CASE WHEN m.is_encrypted = 1 THEN m.search_summary
                                        ELSE m.content END AS safe_text
                            FROM memory_fts f
                            INNER JOIN memory_items m ON m.id = f.memory_id
                            WHERE memory_fts MATCH ?
                              AND m.status = 'active'
                              AND COALESCE(m.sensitivity_tier, 'L0') != 'L3'
                        """
                    else:
                        sql = """
                            SELECT m.id, m.category, m.updated_at_utc, m.content AS safe_text
                            FROM memory_fts f
                            INNER JOIN memory_items m ON m.id = f.memory_id
                            WHERE memory_fts MATCH ? AND m.status = 'active'
                        """
                    params: list[object] = [expr]
                    if category != "all":
                        sql += " AND m.category = ?"
                        params.append(mapped_cat)
                    sql += " ORDER BY bm25(memory_fts) ASC LIMIT ?"
                    params.append(limit)
                    for r in conn.execute(sql, params).fetchall():
                        text = (r["safe_text"] or "").strip()
                        if not text or r["id"] in seen_ids:
                            continue
                        seen_ids.add(r["id"])
                        results.append(
                            {
                                "content": text,
                                "type": r["category"],
                                "source": "canonical_sqlite_fts",
                                "created_at": r["updated_at_utc"],
                            }
                        )
                except sqlite3.OperationalError:
                    pass

        # 2. Fallback / supplement with LIKE on safe columns
        if len(results) < limit:
            remaining = limit - len(results)
            if has_v7:
                sql = """
                    SELECT id, category, updated_at_utc,
                           CASE WHEN is_encrypted = 1 THEN search_summary
                                ELSE content END AS safe_text
                    FROM memory_items
                    WHERE status = 'active'
                      AND COALESCE(sensitivity_tier, 'L0') != 'L3'
                      AND (
                            (is_encrypted = 0 AND LOWER(content) LIKE LOWER(?))
                         OR (is_encrypted = 1 AND LOWER(search_summary) LIKE LOWER(?))
                      )
                """
                params = [f"%{query}%", f"%{query}%"]
            else:
                sql = """
                    SELECT id, category, updated_at_utc, content AS safe_text
                    FROM memory_items
                    WHERE status = 'active' AND LOWER(content) LIKE LOWER(?)
                """
                params = [f"%{query}%"]

            if category != "all":
                sql += " AND category = ?"
                params.append(mapped_cat)
            sql += " ORDER BY revision DESC LIMIT ?"
            params.append(remaining)

            for r in conn.execute(sql, params).fetchall():
                text = (r["safe_text"] or "").strip()
                if not text or r["id"] in seen_ids:
                    continue
                seen_ids.add(r["id"])
                results.append(
                    {
                        "content": text,
                        "type": r["category"],
                        "source": "canonical_sqlite",
                        "created_at": r["updated_at_utc"],
                    }
                )

        return results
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

    # 0. Search host-authoritative C# SQLite memory_items first (single-track primary)
    for hit in _search_canonical_db(query, category):
        results.append(hit)

    # When canonical assistant.db is active, avoid split-brain reads from legacy JSON files
    data_dir = os.environ.get("AEMEATH_DATA_DIR", "").strip()
    canonical_active = bool(
        data_dir and (Path(data_dir).expanduser().resolve() / "assistant.db").exists()
    )

    if not canonical_active:
        # 1. Search ChromaDB episodic memories (legacy fallback)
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

        # 2. Search persistent JSON store (legacy fallback)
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
                                "created_at": item.updated_at.isoformat()
                                if item.updated_at
                                else "",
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
