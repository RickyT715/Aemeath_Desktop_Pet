"""Retrieve memory tool — V8.1 canonical assistant.db search (WorkMode + TTL + scope-gated)."""

import json
import logging
import os
import re
import sqlite3
from datetime import UTC, datetime
from pathlib import Path

from langchain_core.tools import tool

from aemeath_agent.agent.request_context import get_request_context

logger = logging.getLogger(__name__)

_QUERY_SPLIT_RE = re.compile(
    r"[\s,.;:?!\"'()\[\]/\\\-_、，。：；？！（）【】“”《》—]{1,16}"
)
_SUMMARY_SCOPE_PREFIX_RE = re.compile(r"^\[([A-Za-z0-9_,-]{1,80})\]")
_ENCRYPTED_PLACEHOLDER = "[Encrypted Private Memory]"


def _parse_iso_utc(raw: str | None) -> datetime | None:
    text = (raw or "").strip()
    if not text:
        return None
    try:
        dt = datetime.fromisoformat(text.replace("Z", "+00:00"))
        if dt.tzinfo is None:
            dt = dt.replace(tzinfo=UTC)
        return dt.astimezone(UTC)
    except ValueError:
        return None


def _is_expired(expires_at_utc: str | None, now_utc: datetime) -> bool:
    exp = _parse_iso_utc(expires_at_utc)
    return exp is not None and exp <= now_utc


def _parse_item_scopes(
    scope_tags_json: str | None,
    search_summary: str,
    safe_text: str,
    category: str,
) -> set[str]:
    from aemeath_agent.tools.save_memory import _infer_scope_tags

    if scope_tags_json:
        try:
            parsed = json.loads(scope_tags_json)
            if isinstance(parsed, list):
                tags = {str(t).strip().lower() for t in parsed if str(t).strip()}
                if tags:
                    return tags
        except (ValueError, TypeError):
            pass

    prefix_match = _SUMMARY_SCOPE_PREFIX_RE.match((search_summary or "").strip())
    if prefix_match:
        tags = {t.strip().lower() for t in prefix_match.group(1).split(",") if t.strip()}
        if tags:
            return tags

    return set(_infer_scope_tags(safe_text, category))


def _row_allowed_for_context(
    *,
    tier: str,
    item_scopes: set[str],
    query_scopes: set[str],
    is_work_mode: bool,
    destination: str,
) -> bool:
    norm_tier = (tier or "L0").strip().upper()
    if norm_tier == "L3":
        return False

    if is_work_mode:
        # Strict V8.1 Work Mode: ONLY L0 memories scoped to work are eligible
        return norm_tier == "L0" and "work" in item_scopes

    if destination in ("work_feishu", "feishu_message"):
        return norm_tier == "L0"
    if destination == "external_mcp":
        return norm_tier in ("L0", "L1")

    if norm_tier == "L2":
        # No "general" wildcard match for L2 (V8.1 Contextual Integrity parity)
        item_specific = {s for s in item_scopes if s != "general"}
        query_specific = {s for s in query_scopes if s != "general"}
        if not item_specific or not query_specific:
            return False
        return bool(item_specific & query_specific)

    return True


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


def _search_canonical_db(
    query: str,
    category: str = "all",
    limit: int = 5,
    *,
    is_work_mode: bool | None = None,
    destination: str | None = None,
) -> list[dict[str, str]]:
    """Search host-authoritative C# SQLite assistant.db safely.

    - Strictly excludes L3 Vault rows, non-active rows, and expired rows (expires_at_utc).
    - Enforces Work Mode (L0 + work scope only) and L2 scope overlap (no general wildcard).
    - For encrypted L2 rows (is_encrypted=1) or L2 tier, returns only PII-scrubbed search_summary.
    - Prefers memory_fts (BM25) when present, falling back to LIKE over safe content/summary.
    """
    data_dir = os.environ.get("AEMEATH_DATA_DIR", "").strip()
    if not data_dir:
        return []
    db_path = Path(data_dir).expanduser().resolve() / "assistant.db"
    if not db_path.exists():
        return []

    ctx = get_request_context()
    work_mode = ctx.is_work_mode if is_work_mode is None else bool(is_work_mode)
    dest = (ctx.destination if destination is None else destination or "cloud_llm").strip().lower()
    now_utc = datetime.now(UTC)

    from aemeath_agent.tools.save_memory import _infer_scope_tags

    query_scopes = set(_infer_scope_tags(query, "" if category == "all" else category))

    conn = sqlite3.connect(str(db_path), timeout=5.0)
    conn.row_factory = sqlite3.Row
    try:
        cols = _table_columns(conn, "memory_items")
        has_v7 = "is_encrypted" in cols and "search_summary" in cols and "sensitivity_tier" in cols
        has_scopes = "scope_tags" in cols
        has_expires = "expires_at_utc" in cols
        cat_map = {"facts": "fact", "preferences": "preference", "episodes": "episode"}
        mapped_cat = cat_map.get(category, category)

        tier_expr = "COALESCE(m.sensitivity_tier, 'L0')" if has_v7 else "'L0'"
        enc_expr = "COALESCE(m.is_encrypted, 0)" if has_v7 else "0"
        summary_expr = "COALESCE(m.search_summary, '')" if has_v7 else "''"
        scopes_expr = "COALESCE(m.scope_tags, '')" if has_scopes else "''"
        expires_expr = "m.expires_at_utc" if has_expires else "NULL"
        safe_expr = (
            "CASE WHEN m.is_encrypted = 1 OR COALESCE(m.sensitivity_tier, 'L0') = 'L2' "
            "THEN COALESCE(m.search_summary, '') ELSE m.content END"
            if has_v7
            else "m.content"
        )
        fetch_limit = max(limit * 5, 25)

        results: list[dict[str, str]] = []
        seen_ids: set[str] = set()

        def _maybe_append(r: sqlite3.Row, source_name: str) -> None:
            if len(results) >= limit:
                return
            mem_id = r["id"]
            if mem_id in seen_ids:
                return
            if _is_expired(r["expires_at_utc"], now_utc):
                return
            text = (r["safe_text"] or "").strip()
            if not text or text == _ENCRYPTED_PLACEHOLDER:
                return
            tier = str(r["sensitivity_tier"] or "L0").upper()
            item_scopes = _parse_item_scopes(
                r["scope_tags"],
                str(r["search_summary"] or ""),
                text,
                str(r["category"] or ""),
            )
            if not _row_allowed_for_context(
                tier=tier,
                item_scopes=item_scopes,
                query_scopes=query_scopes,
                is_work_mode=work_mode,
                destination=dest,
            ):
                return
            seen_ids.add(mem_id)
            results.append(
                {
                    "id": mem_id,
                    "content": text,
                    "type": r["category"],
                    "source": source_name,
                    "created_at": r["updated_at_utc"],
                }
            )

        # 1. Try SQLite FTS5 first when available (with V8 CJK bigram expansion)
        if _table_exists(conn, "memory_fts") and query.strip():
            tokens = _build_fts_query_terms(query)
            if tokens:
                expr = " OR ".join(f'"{t}"*' for t in tokens)
                try:
                    sql = f"""
                        SELECT m.id, m.category, m.updated_at_utc,
                               {tier_expr} AS sensitivity_tier,
                               {enc_expr} AS is_encrypted,
                               {summary_expr} AS search_summary,
                               {scopes_expr} AS scope_tags,
                               {expires_expr} AS expires_at_utc,
                               {safe_expr} AS safe_text
                        FROM memory_fts f
                        INNER JOIN memory_items m ON m.id = f.memory_id
                        WHERE memory_fts MATCH ?
                          AND m.status = 'active'
                          AND {tier_expr} != 'L3'
                    """
                    params: list[object] = [expr]
                    if category != "all":
                        sql += " AND m.category = ?"
                        params.append(mapped_cat)
                    sql += " ORDER BY bm25(memory_fts) ASC LIMIT ?"
                    params.append(fetch_limit)
                    for r in conn.execute(sql, params).fetchall():
                        _maybe_append(r, "canonical_sqlite_fts")
                except sqlite3.OperationalError:
                    pass

        # 2. Fallback / supplement with LIKE on safe columns
        if len(results) < limit:
            like_tier = "COALESCE(sensitivity_tier, 'L0')" if has_v7 else "'L0'"
            like_enc = "COALESCE(is_encrypted, 0)" if has_v7 else "0"
            like_summary = "COALESCE(search_summary, '')" if has_v7 else "''"
            like_scopes = "COALESCE(scope_tags, '')" if has_scopes else "''"
            like_expires = "expires_at_utc" if has_expires else "NULL"
            like_safe = (
                "CASE WHEN is_encrypted = 1 OR COALESCE(sensitivity_tier, 'L0') = 'L2' "
                "THEN COALESCE(search_summary, '') ELSE content END"
                if has_v7
                else "content"
            )
            if has_v7:
                sql = f"""
                    SELECT id, category, updated_at_utc,
                           {like_tier} AS sensitivity_tier,
                           {like_enc} AS is_encrypted,
                           {like_summary} AS search_summary,
                           {like_scopes} AS scope_tags,
                           {like_expires} AS expires_at_utc,
                           {like_safe} AS safe_text
                    FROM memory_items
                    WHERE status = 'active'
                      AND {like_tier} != 'L3'
                      AND (
                            (is_encrypted = 0 AND {like_tier} != 'L2'
                             AND LOWER(content) LIKE LOWER(?))
                         OR ((is_encrypted = 1 OR {like_tier} = 'L2')
                             AND LOWER(search_summary) LIKE LOWER(?))
                      )
                """
                params = [f"%{query}%", f"%{query}%"]
            else:
                sql = f"""
                    SELECT id, category, updated_at_utc,
                           {like_tier} AS sensitivity_tier,
                           {like_enc} AS is_encrypted,
                           {like_summary} AS search_summary,
                           {like_scopes} AS scope_tags,
                           {like_expires} AS expires_at_utc,
                           {like_safe} AS safe_text
                    FROM memory_items
                    WHERE status = 'active' AND LOWER(content) LIKE LOWER(?)
                """
                params = [f"%{query}%"]

            if category != "all":
                sql += " AND category = ?"
                params.append(mapped_cat)
            sql += " ORDER BY revision DESC LIMIT ?"
            params.append(fetch_limit)

            for r in conn.execute(sql, params).fetchall():
                _maybe_append(r, "canonical_sqlite")

        return results[:limit]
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
    ctx = get_request_context()
    results: list[dict[str, str]] = []

    # 0. Search host-authoritative C# SQLite memory_items first (single-track primary)
    for hit in _search_canonical_db(
        query,
        category,
        is_work_mode=ctx.is_work_mode,
        destination=ctx.destination,
    ):
        results.append(hit)

    # When canonical assistant.db is active or Work Mode is on, NEVER read legacy personal stores
    data_dir = os.environ.get("AEMEATH_DATA_DIR", "").strip()
    canonical_active = bool(
        data_dir and (Path(data_dir).expanduser().resolve() / "assistant.db").exists()
    )

    if not canonical_active and not ctx.is_work_mode:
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
