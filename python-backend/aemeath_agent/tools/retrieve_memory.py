"""Retrieve memory tool — V8.1 canonical assistant.db search (WorkMode + TTL + scope-gated)."""

import json
import logging
import os
import re
import sqlite3
from datetime import UTC, datetime, timedelta
from pathlib import Path
from typing import Any

from langchain_core.tools import tool

from aemeath_agent.agent.request_context import get_request_context, mark_request_tainted

logger = logging.getLogger(__name__)

_QUERY_SPLIT_RE = re.compile(
    r"[\s,.;:?!\"'()\[\]/\\\-_、，。：；？！（）【】“”《》—]{1,16}"
)
_SUMMARY_SCOPE_PREFIX_RE = re.compile(r"^\[([A-Za-z0-9_,-]{1,80})\]")
_ASCII_TOKEN_RE = re.compile(r"[a-z0-9][a-z0-9_\-\.]{1,31}")
_DATE_OR_NUMBER_RE = re.compile(
    r"\d{4}[-/年]\d{1,2}(?:[-/月]\d{1,2}日?)?|"
    r"\d{1,2}月\d{1,2}[日号]|"
    r"\d{1,2}:\d{2}|"
    r"(?<![a-zA-Z])\d{1,12}(?:\.\d{1,4})?(?:%|元|万|千|k|m|mg|ml|kg|km|天|周|月|年|小时|分钟)?(?![a-zA-Z])",
    re.IGNORECASE,
)
_NEGATION_RE = re.compile(
    r"(?i)(?:\b(?:no|not|never|don't|dont|doesn't|doesnt|cannot|can't|cant|avoid|dislike|hate|"
    r"allergic|allergy|without|forbid|stop)\b|不吃|不要|不能|不会|不喜欢|讨厌|忌口|过敏|禁止|避免)"
)
_ENCRYPTED_PLACEHOLDER = "[Encrypted Private Memory]"
_MMR_CANDIDATE_POOL = 16
_MMR_MAX_SELECTED = 6
_MMR_LAMBDA = 0.72
_MMR_STOP_WORDS = frozenset(
    {
        "the",
        "and",
        "for",
        "with",
        "that",
        "this",
        "from",
        "have",
        "will",
        "user",
        "prefers",
        "about",
        "into",
        "when",
    }
)
_TRUSTED_LOCAL_PROVENANCES = frozenset(
    {
        "user",
        "user_confirmed_proposal",
        "temporal_supersede",
        "conversation",
        "proposal",
        "python_agent",
        "manual",
    }
)
_UNTRUSTED_CONTENT_MARKERS = (
    "[source: web",
    "[source: mcp",
    "[source: tool",
    "[source: attachment",
    "<untrusted_data",
)


def _extract_mmr_tokens(text: str) -> set[str]:
    lowered = (text or "").lower()
    tokens: set[str] = set()
    for m in _ASCII_TOKEN_RE.finditer(lowered):
        tok = m.group(0)
        if len(tok) >= 2 and tok not in _MMR_STOP_WORDS:
            tokens.add(tok)
    for bg in _extract_cjk_bigrams(lowered, max_bigrams=64):
        tokens.add(bg)
    return tokens


def _extract_dates_and_numbers(text: str) -> set[str]:
    return {m.group(0).lower() for m in _DATE_OR_NUMBER_RE.finditer(text or "")}


def _detect_polarity(text: str, db_polarity: int | None = None) -> int:
    if db_polarity is not None and db_polarity < 0:
        return -1
    if _NEGATION_RE.search(text or ""):
        return -1
    return 1


def _mmr_redundancy(
    cand_tokens: set[str],
    cand_nums: set[str],
    cand_polarity: int,
    sel_tokens: set[str],
    sel_nums: set[str],
    sel_polarity: int,
) -> float:
    if not cand_tokens or not sel_tokens:
        return 0.0
    inter = len(cand_tokens & sel_tokens)
    union = len(cand_tokens | sel_tokens)
    sim = inter / union if union > 0 else 0.0
    # Preserve opposite-polarity constraints (e.g. likes X vs avoids/allergic to X)
    if cand_polarity != sel_polarity:
        sim *= 0.15
    # Preserve distinct dates/numbers/quantities across similar templates
    if cand_nums and (cand_nums - sel_nums):
        sim *= 0.45
    return sim


def _select_with_lexical_mmr(
    candidates: list[dict[str, Any]],
    *,
    max_select: int = _MMR_MAX_SELECTED,
    lambda_val: float = _MMR_LAMBDA,
) -> list[dict[str, Any]]:
    """Bounded lexical MMR diversity over <=16 candidates -> <=6 selected."""
    if not candidates:
        return []
    pool = candidates[:_MMR_CANDIDATE_POOL]
    k = max(1, min(max_select, _MMR_MAX_SELECTED, len(pool)))
    if len(pool) <= 1:
        return pool[:k]

    n = len(pool)
    feats: list[tuple[set[str], set[str], int, float]] = []
    for idx, item in enumerate(pool):
        content = str(item.get("content", ""))
        raw_pol = item.get("_polarity")
        pol = _detect_polarity(content, raw_pol if isinstance(raw_pol, int) else None)
        # Smooth rank-normalized relevance in (0, 1] matching RRF decay
        rel = 1.0 / (1.0 + 0.04 * idx)
        feats.append((_extract_mmr_tokens(content), _extract_dates_and_numbers(content), pol, rel))

    selected_indices: list[int] = []
    remaining = list(range(n))

    while remaining and len(selected_indices) < k:
        best_idx = remaining[0]
        best_score = float("-inf")
        for idx in remaining:
            c_toks, c_nums, c_pol, rel = feats[idx]
            if not selected_indices:
                mmr_score = rel
            else:
                max_sim = max(
                    _mmr_redundancy(
                        c_toks,
                        c_nums,
                        c_pol,
                        feats[s][0],
                        feats[s][1],
                        feats[s][2],
                    )
                    for s in selected_indices
                )
                mmr_score = lambda_val * rel - (1.0 - lambda_val) * max_sim
            if mmr_score > best_score:
                best_score = mmr_score
                best_idx = idx
        selected_indices.append(best_idx)
        remaining.remove(best_idx)

    return [pool[i] for i in selected_indices]


def _is_untrusted_memory_item(item: dict[str, Any]) -> bool:
    """Return True iff recalled memory has untrusted, external, or unknown provenance."""
    content_lower = str(item.get("content", "")).lower()
    if any(marker in content_lower for marker in _UNTRUSTED_CONTENT_MARKERS):
        return True

    source = str(item.get("source", "")).strip().lower()
    if source not in {"canonical_sqlite_fts", "canonical_sqlite"}:
        return True

    has_speaker = bool(item.get("_has_speaker_col", False))
    speaker = str(item.get("_speaker_source", "")).strip().lower()
    provenance = str(item.get("_provenance", "")).strip().lower()

    if has_speaker:
        if speaker != "user":
            return True
    if provenance not in _TRUSTED_LOCAL_PROVENANCES:
        return True
    return False


def _is_outside_validity_window(
    valid_from_utc: str | None,
    valid_until_utc: str | None,
    superseded_by_id: str | None,
    now_utc: datetime,
) -> bool:
    if (superseded_by_id or "").strip():
        return True
    vf = _parse_iso_utc(valid_from_utc)
    if vf is not None and vf > now_utc + timedelta(seconds=5):
        return True
    vu = _parse_iso_utc(valid_until_utc)
    if vu is not None and vu <= now_utc:
        return True
    return False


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

    if destination in ("work_feishu", "feishu_message", "external_mcp"):
        return norm_tier == "L0" and bool(item_scopes & {"work", "general"})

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
    limit: int = _MMR_MAX_SELECTED,
    *,
    is_work_mode: bool | None = None,
    destination: str | None = None,
    include_internal_meta: bool = False,
) -> list[dict[str, Any]]:
    """Search host-authoritative C# SQLite assistant.db safely.

    - Strictly excludes L3 Vault rows, non-active rows, expired/invalidated/superseded rows.
    - Enforces Work Mode (L0 + work scope only) and L2 scope overlap (no general wildcard).
    - For encrypted L2 rows (is_encrypted=1) or L2 tier, returns only PII-scrubbed search_summary.
    - Prefers memory_fts (BM25) when present, falling back to LIKE over safe content/summary.
    - Applies bounded lexical MMR diversity (<=16 candidates -> <=6 selected, lambda=0.72).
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
        has_provenance = "provenance" in cols
        has_speaker = "speaker_source" in cols
        has_polarity = "polarity" in cols
        has_valid_from = "valid_from_utc" in cols
        has_valid_until = "valid_until_utc" in cols
        has_superseded = "superseded_by_id" in cols
        cat_map = {"facts": "fact", "preferences": "preference", "episodes": "episode"}
        mapped_cat = cat_map.get(category, category)

        tier_expr = "COALESCE(m.sensitivity_tier, 'L0')" if has_v7 else "'L0'"
        enc_expr = "COALESCE(m.is_encrypted, 0)" if has_v7 else "0"
        summary_expr = "COALESCE(m.search_summary, '')" if has_v7 else "''"
        scopes_expr = "COALESCE(m.scope_tags, '')" if has_scopes else "''"
        expires_expr = "m.expires_at_utc" if has_expires else "NULL"
        prov_expr = "COALESCE(m.provenance, '')" if has_provenance else "'user'"
        speaker_expr = "COALESCE(m.speaker_source, '')" if has_speaker else "'user'"
        polarity_expr = "COALESCE(m.polarity, 1)" if has_polarity else "1"
        valid_from_expr = "m.valid_from_utc" if has_valid_from else "NULL"
        valid_until_expr = "m.valid_until_utc" if has_valid_until else "NULL"
        superseded_expr = "COALESCE(m.superseded_by_id, '')" if has_superseded else "''"
        safe_expr = (
            "CASE WHEN m.is_encrypted = 1 OR COALESCE(m.sensitivity_tier, 'L0') = 'L2' "
            "THEN COALESCE(m.search_summary, '') ELSE m.content END"
            if has_v7
            else "m.content"
        )
        effective_limit = max(1, min(limit, _MMR_MAX_SELECTED))
        fetch_limit = max(_MMR_CANDIDATE_POOL * 2, 32)

        candidates: list[dict[str, Any]] = []
        seen_ids: set[str] = set()

        def _maybe_append(r: sqlite3.Row, source_name: str) -> None:
            if len(candidates) >= _MMR_CANDIDATE_POOL:
                return
            mem_id = r["id"]
            if mem_id in seen_ids:
                return
            if _is_expired(r["expires_at_utc"], now_utc):
                return
            if _is_outside_validity_window(
                r["valid_from_utc"],
                r["valid_until_utc"],
                r["superseded_by_id"],
                now_utc,
            ):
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
            candidates.append(
                {
                    "id": mem_id,
                    "content": text,
                    "type": r["category"],
                    "source": source_name,
                    "created_at": r["updated_at_utc"],
                    "_provenance": str(r["provenance"] or ""),
                    "_speaker_source": str(r["speaker_source"] or ""),
                    "_has_speaker_col": has_speaker,
                    "_polarity": int(r["polarity"] or 1),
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
                               {prov_expr} AS provenance,
                               {speaker_expr} AS speaker_source,
                               {polarity_expr} AS polarity,
                               {valid_from_expr} AS valid_from_utc,
                               {valid_until_expr} AS valid_until_utc,
                               {superseded_expr} AS superseded_by_id,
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
        if len(candidates) < _MMR_CANDIDATE_POOL:
            like_tier = "COALESCE(sensitivity_tier, 'L0')" if has_v7 else "'L0'"
            like_enc = "COALESCE(is_encrypted, 0)" if has_v7 else "0"
            like_summary = "COALESCE(search_summary, '')" if has_v7 else "''"
            like_scopes = "COALESCE(scope_tags, '')" if has_scopes else "''"
            like_expires = "expires_at_utc" if has_expires else "NULL"
            like_prov = "COALESCE(provenance, '')" if has_provenance else "'user'"
            like_speaker = "COALESCE(speaker_source, '')" if has_speaker else "'user'"
            like_polarity = "COALESCE(polarity, 1)" if has_polarity else "1"
            like_valid_from = "valid_from_utc" if has_valid_from else "NULL"
            like_valid_until = "valid_until_utc" if has_valid_until else "NULL"
            like_superseded = "COALESCE(superseded_by_id, '')" if has_superseded else "''"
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
                           {like_prov} AS provenance,
                           {like_speaker} AS speaker_source,
                           {like_polarity} AS polarity,
                           {like_valid_from} AS valid_from_utc,
                           {like_valid_until} AS valid_until_utc,
                           {like_superseded} AS superseded_by_id,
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
                           {like_prov} AS provenance,
                           {like_speaker} AS speaker_source,
                           {like_polarity} AS polarity,
                           {like_valid_from} AS valid_from_utc,
                           {like_valid_until} AS valid_until_utc,
                           {like_superseded} AS superseded_by_id,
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

        selected = _select_with_lexical_mmr(
            candidates,
            max_select=effective_limit,
            lambda_val=_MMR_LAMBDA,
        )
        if include_internal_meta:
            return selected
        return [
            {k: v for k, v in item.items() if not k.startswith("_")}
            for item in selected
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
    ctx = get_request_context()
    results: list[dict[str, Any]] = []

    # 0. Search host-authoritative C# SQLite memory_items first (single-track primary)
    for hit in _search_canonical_db(
        query,
        category,
        limit=_MMR_MAX_SELECTED,
        is_work_mode=ctx.is_work_mode,
        destination=ctx.destination,
        include_internal_meta=True,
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
                docs_with_scores = vs.similarity_search_with_relevance_scores(query, k=6)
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

    selected = _select_with_lexical_mmr(
        results,
        max_select=_MMR_MAX_SELECTED,
        lambda_val=_MMR_LAMBDA,
    )

    # V9 Package 1: Call mark_request_tainted ONLY when recalled items carry untrusted,
    # external, or unknown provenance — keep clean speaker_source='user' facts untainted!
    if any(_is_untrusted_memory_item(item) for item in selected):
        mark_request_tainted("retrieve_memory")

    public_results = [
        {k: v for k, v in item.items() if not k.startswith("_")}
        for item in selected
    ]
    return json.dumps({"status": "success", "results": public_results})
