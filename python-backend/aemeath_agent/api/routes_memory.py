"""Memory system API endpoints — extraction, retrieval, distillation, and management."""

import json
import logging
import os
import sys
import uuid
from datetime import UTC, datetime
from pathlib import Path

from fastapi import APIRouter, Depends, HTTPException

from aemeath_agent.api.auth import require_auth
from aemeath_agent.api.models import (
    DistilledMemory,
    ExtractedFact,
    MemoryCoreUpdateRequest,
    MemoryCoreUpdateResponse,
    MemoryDistillRequest,
    MemoryDistillResponse,
    MemoryExtractRequest,
    MemoryExtractResponse,
    MemoryForgetRequest,
    MemoryForgetResponse,
    MemoryRetrieveResponse,
    MemoryRetrieveResult,
    MemoryStatusResponse,
)
from aemeath_agent.config import get_settings

router = APIRouter(prefix="/memory", tags=["memory"], dependencies=[Depends(require_auth)])
logger = logging.getLogger(__name__)

# ---------------------------------------------------------------------------
# Extraction prompt sent to the LLM after each conversation turn
# ---------------------------------------------------------------------------

_EXTRACTION_PROMPT = """\
You are a memory extraction assistant. Analyze the following conversation turn \
between a user and their AI companion. Extract ONLY meaningful, durable facts — \
skip casual filler.

## Conversation Turn
User: {user_message}
Assistant: {assistant_response}

## Instructions
Return a JSON object with these keys:
- "facts": list of {{"fact": str, "confidence": float, "category": str}}
  Categories: "name", "occupation", "interest", "relationship", "general"
  Only include facts the user explicitly stated or strongly implied.
- "events": list of {{"event": str, "date": str or null, "sentiment": str}}
  Include upcoming events, deadlines, or notable happenings mentioned.
- "preferences": list of {{"preference": str, "confidence": float}}
  Communication style, likes/dislikes, habits.

If nothing worth remembering was said, return empty lists.
Respond with ONLY valid JSON, no markdown fences.
"""

_DISTILLATION_PROMPT = """\
You are an observation summarizer for an AI companion. Analyze these observations \
about the user's activity and extract durable insights.

## Observations
{observations}

## Instructions
Return a JSON object with:
- "distilled": list of {{"content": str, "type": str, "importance": float}}
  type is one of: "activity_pattern", "interest", "habit", "mood", "observation"
  importance is 0.0 to 1.0 (routine observations ~0.3, notable patterns ~0.7)
- "patterns": list of short strings describing any recurring patterns detected

Summarize, don't repeat raw data. Focus on what would help a caring companion.
Respond with ONLY valid JSON, no markdown fences.
"""


def _get_extraction_llm():
    """Get a lightweight LLM for extraction (prefers Gemini Flash for cost)."""
    settings = get_settings()

    # Never leak to cloud providers when Ollama local mode is configured
    if (settings.ai_provider or "").strip().lower() == "ollama":
        from aemeath_agent.agent.graph import is_loopback_url

        base_url = (settings.ollama_chat_base_url or "").strip().rstrip("/")
        if not is_loopback_url(base_url):
            logger.warning("Refusing non-loopback Ollama base URL for extraction")
            return None
        try:
            from langchain_ollama import ChatOllama

            return ChatOllama(
                model=(settings.ollama_chat_model or "").strip() or "qwen2.5:7b",
                base_url=base_url,
                temperature=0,
                client_kwargs={"follow_redirects": False},
            )
        except Exception:
            logger.warning("Ollama unavailable for extraction; refusing cloud fallback")
            return None

    # Always prefer Gemini Flash for extraction (cheapest, fastest)
    if settings.google_api_key:
        try:
            from langchain_google_genai import ChatGoogleGenerativeAI

            return ChatGoogleGenerativeAI(
                model="gemini-2.0-flash",
                google_api_key=settings.google_api_key,
                temperature=0,
            )
        except Exception:
            logger.warning("Gemini Flash unavailable for extraction, trying fallback")

    # Fallback to configured provider
    if settings.ai_provider == "proxy":
        try:
            from langchain_anthropic import ChatAnthropic

            os.environ["ANTHROPIC_BASE_URL"] = f"{settings.proxy_base_url}/v1"
            return ChatAnthropic(
                model="claude-sonnet-4-5-20250929",
                temperature=0,
            )
        except Exception:
            logger.warning("Proxy fallback failed for extraction")

    if settings.anthropic_api_key:
        try:
            from langchain_anthropic import ChatAnthropic

            return ChatAnthropic(
                model="claude-sonnet-4-20250514",
                anthropic_api_key=settings.anthropic_api_key,
                temperature=0,
            )
        except Exception:
            logger.warning("Anthropic fallback failed for extraction")

    return None


def _parse_llm_json(text: str) -> dict:
    """Parse JSON from LLM response, stripping markdown fences if present."""
    text = text.strip()
    if text.startswith("```"):
        # Remove markdown code fences
        lines = text.split("\n")
        lines = [line for line in lines if not line.strip().startswith("```")]
        text = "\n".join(lines)
    return json.loads(text)


# ---------------------------------------------------------------------------
# POST /memory/extract — extract facts from a conversation turn
# ---------------------------------------------------------------------------


@router.post("/extract", response_model=MemoryExtractResponse)
async def extract_memories(request: MemoryExtractRequest) -> MemoryExtractResponse:
    """Extract facts, events, and preferences from a conversation turn.

    Uses a lightweight LLM call to identify durable facts worth remembering.
    Enforces V8.1 incognito blocking and fail-closed canonical assistant.db persistence.
    """
    if request.is_incognito:
        return MemoryExtractResponse()

    llm = _get_extraction_llm()
    if llm is None:
        logger.warning("No LLM available for memory extraction")
        return MemoryExtractResponse()

    prompt = _EXTRACTION_PROMPT.format(
        user_message=request.user_message,
        assistant_response=request.assistant_response,
    )

    try:
        response = await llm.ainvoke(prompt)
        content = response.content if hasattr(response, "content") else str(response)
        parsed = _parse_llm_json(content)
    except Exception:
        logger.exception("Memory extraction LLM call failed")
        return MemoryExtractResponse()

    facts = [
        ExtractedFact(
            fact=f.get("fact", ""),
            confidence=float(f.get("confidence", 0.5)),
            category=str(f.get("category") or "general"),
        )
        for f in parsed.get("facts", [])
        if f.get("fact")
    ]
    events = parsed.get("events", [])
    preferences = parsed.get("preferences", [])

    # Enforce host canonical assistant.db prevent_relearn tombstones & fail-closed V8.1 L2/L3 policy
    try:
        from aemeath_agent.agent.request_context import scoped_request_context
        from aemeath_agent.tools.save_memory import (
            _is_canonical_data_dir_configured,
            _normalize_canonical_category,
            _resolve_assistant_db,
            _sync_to_canonical_db_detailed_async,
        )

        with scoped_request_context(
            is_incognito=request.is_incognito,
            is_work_mode=request.is_work_mode,
            tainted=request.tainted,
        ):
            filtered_facts: list[ExtractedFact] = []
            for f in facts:
                res = await _sync_to_canonical_db_detailed_async(
                    f.fact, f.category, source="extract"
                )
                if res.allowed_for_plain_cache:
                    filtered_facts.append(
                        ExtractedFact(
                            fact=f.fact,
                            confidence=f.confidence,
                            category=_normalize_canonical_category(f.category),
                        )
                    )
            facts = filtered_facts

            filtered_prefs = []
            for p in preferences:
                pref_text = p.get("preference", "")
                if pref_text:
                    res = await _sync_to_canonical_db_detailed_async(
                        pref_text, "preference", source="extract"
                    )
                    if res.allowed_for_plain_cache:
                        filtered_prefs.append(p)
            preferences = filtered_prefs

            filtered_events = []
            for e in events:
                ev_text = e.get("event", "")
                if ev_text:
                    res = await _sync_to_canonical_db_detailed_async(
                        ev_text, "event", source="extract"
                    )
                    if res.allowed_for_plain_cache:
                        filtered_events.append(e)
            events = filtered_events

        canonical_mode = _resolve_assistant_db() is not None or _is_canonical_data_dir_configured()
    except Exception:
        logger.exception("Canonical assistant.db sync failed during extraction (fail-closed)")
        return MemoryExtractResponse()

    if canonical_mode:
        # Single-track canonical SQLite is authoritative; skip duplicate legacy JSON/Chroma writes
        return MemoryExtractResponse(facts=facts, events=events, preferences=preferences)

    # Persist to legacy memory store only in standalone mode without canonical assistant.db
    try:
        from aemeath_agent.agent.memory_store import (
            NAMESPACE_FACTS,
            NAMESPACE_PREFERENCES,
            get_memory_store,
        )
        from aemeath_agent.tools.save_memory import _compute_content_hash

        store = get_memory_store()
        for f in facts:
            store.put(
                NAMESPACE_FACTS,
                str(uuid.uuid4()),
                {
                    "content": f.fact,
                    "confidence": f.confidence,
                    "category": f.category,
                    "content_hash": _compute_content_hash(f.fact),
                },
            )
        for p in preferences:
            if p.get("preference"):
                store.put(
                    NAMESPACE_PREFERENCES,
                    str(uuid.uuid4()),
                    {
                        "content": p["preference"],
                        "confidence": p.get("confidence", 0.5),
                        "content_hash": _compute_content_hash(p["preference"]),
                    },
                )
    except Exception:
        logger.exception("Failed to persist extracted memories to store")

    # Also store in ChromaDB for semantic search (always persist doc "id" in metadata for forget)
    try:
        from aemeath_agent.rag.memory_vectorstore import get_memory_vectorstore
        from aemeath_agent.tools.save_memory import _compute_content_hash

        vs = get_memory_vectorstore()
        if vs is not None:
            now_iso = datetime.now(UTC).isoformat()
            texts = []
            metadatas = []
            ids = []

            for f in facts:
                doc_id = str(uuid.uuid4())
                texts.append(f.fact)
                metadatas.append(
                    {
                        "id": doc_id,
                        "type": "fact",
                        "category": f.category,
                        "importance": f.confidence,
                        "content_hash": _compute_content_hash(f.fact),
                        "created_at": now_iso,
                        "source": "conversation",
                    }
                )
                ids.append(doc_id)

            for e in events:
                if e.get("event"):
                    doc_id = str(uuid.uuid4())
                    texts.append(e["event"])
                    metadatas.append(
                        {
                            "id": doc_id,
                            "type": "event",
                            "date": e.get("date") or "",
                            "sentiment": e.get("sentiment") or "",
                            "importance": 0.7,
                            "content_hash": _compute_content_hash(e["event"]),
                            "created_at": now_iso,
                            "source": "conversation",
                        }
                    )
                    ids.append(doc_id)

            for p in preferences:
                if p.get("preference"):
                    doc_id = str(uuid.uuid4())
                    texts.append(p["preference"])
                    metadatas.append(
                        {
                            "id": doc_id,
                            "type": "preference",
                            "importance": p.get("confidence", 0.5),
                            "content_hash": _compute_content_hash(p["preference"]),
                            "created_at": now_iso,
                            "source": "conversation",
                        }
                    )
                    ids.append(doc_id)

            if texts:
                vs.add_texts(texts=texts, metadatas=metadatas, ids=ids)
    except Exception:
        logger.exception("Failed to store extracted memories in ChromaDB")

    return MemoryExtractResponse(facts=facts, events=events, preferences=preferences)


# ---------------------------------------------------------------------------
# GET /memory/retrieve — semantic search for relevant memories
# ---------------------------------------------------------------------------


@router.get("/retrieve", response_model=MemoryRetrieveResponse)
async def retrieve_memories(
    q: str,
    top_k: int = 3,
    is_work_mode: bool = False,
    destination: str = "cloud_llm",
) -> MemoryRetrieveResponse:
    """Search memories via canonical SQLite assistant.db first, falling back to ChromaDB."""
    if not q.strip():
        return MemoryRetrieveResponse()

    try:
        from aemeath_agent.tools.retrieve_memory import _search_canonical_db
        from aemeath_agent.tools.save_memory import _resolve_assistant_db

        canonical_hits = _search_canonical_db(
            q,
            category="all",
            limit=top_k,
            is_work_mode=is_work_mode,
            destination=destination,
        )
        if canonical_hits:
            return MemoryRetrieveResponse(
                memories=[
                    MemoryRetrieveResult(
                        content=h["content"],
                        type=h.get("type", ""),
                        created_at=h.get("created_at", ""),
                        importance=0.8,
                    )
                    for h in canonical_hits
                ]
            )

        if _resolve_assistant_db() is not None or is_work_mode:
            return MemoryRetrieveResponse()

        from aemeath_agent.rag.memory_vectorstore import get_memory_vectorstore

        vs = get_memory_vectorstore()
        if vs is None:
            return MemoryRetrieveResponse()

        results = vs.similarity_search_with_relevance_scores(q, k=top_k)
        memories = []
        for doc, score in results:
            memories.append(
                MemoryRetrieveResult(
                    content=doc.page_content,
                    type=doc.metadata.get("type", ""),
                    created_at=doc.metadata.get("created_at", ""),
                    importance=float(doc.metadata.get("importance", score)),
                )
            )
        return MemoryRetrieveResponse(memories=memories)
    except Exception:
        logger.exception("Memory retrieval failed")
        return MemoryRetrieveResponse()


# ---------------------------------------------------------------------------
# POST /memory/distill — distill observations into durable memories
# ---------------------------------------------------------------------------


@router.post("/distill", response_model=MemoryDistillResponse)
async def distill_observations(request: MemoryDistillRequest) -> MemoryDistillResponse:
    """Distill raw observations into durable episodic memories.

    Receives a batch of observations from C# (screen, activity, pomodoro),
    summarizes them via LLM, and stores the distilled facts.
    """
    if not request.observations:
        return MemoryDistillResponse()

    llm = _get_extraction_llm()
    if llm is None:
        logger.warning("No LLM available for observation distillation")
        return MemoryDistillResponse()

    obs_text = "\n".join(
        f"[{o.timestamp}] ({o.source}) {o.content}"
        for o in request.observations
    )
    prompt = _DISTILLATION_PROMPT.format(observations=obs_text)

    try:
        response = await llm.ainvoke(prompt)
        content = response.content if hasattr(response, "content") else str(response)
        parsed = _parse_llm_json(content)
    except Exception:
        logger.exception("Observation distillation LLM call failed")
        return MemoryDistillResponse()

    distilled = [
        DistilledMemory(
            content=d.get("content", ""),
            type=d.get("type", "observation"),
            importance=float(d.get("importance", 0.5)),
        )
        for d in parsed.get("distilled", [])
        if d.get("content")
    ]
    patterns = parsed.get("patterns", [])

    # Enforce host canonical assistant.db prevent_relearn tombstones & fail-closed L2/L3 policy
    try:
        from aemeath_agent.tools.save_memory import (
            _is_canonical_data_dir_configured,
            _resolve_assistant_db,
            _sync_to_canonical_db_detailed_async,
        )

        allowed_distilled: list[DistilledMemory] = []
        for item in distilled:
            res = await _sync_to_canonical_db_detailed_async(
                item.content, item.type or "episode"
            )
            if res.allowed_for_plain_cache:
                allowed_distilled.append(item)
        distilled = allowed_distilled
        canonical_mode = _resolve_assistant_db() is not None or _is_canonical_data_dir_configured()
    except Exception:
        logger.exception("Canonical assistant.db sync failed during distillation (fail-closed)")
        return MemoryDistillResponse()

    if canonical_mode:
        return MemoryDistillResponse(distilled=distilled, patterns=patterns)

    # Store distilled memories in ChromaDB (standalone mode only)
    try:
        from aemeath_agent.rag.memory_vectorstore import get_memory_vectorstore

        vs = get_memory_vectorstore()
        if vs is not None and distilled:
            now_iso = datetime.now(UTC).isoformat()
            texts = [d.content for d in distilled]
            ids = [str(uuid.uuid4()) for _ in distilled]
            metadatas = [
                {
                    "id": doc_id,
                    "type": d.type,
                    "importance": d.importance,
                    "created_at": now_iso,
                    "source": "observation",
                }
                for doc_id, d in zip(ids, distilled, strict=True)
            ]
            vs.add_texts(texts=texts, metadatas=metadatas, ids=ids)
    except Exception:
        logger.exception("Failed to store distilled memories in ChromaDB")

    return MemoryDistillResponse(distilled=distilled, patterns=patterns)


# ---------------------------------------------------------------------------
# POST /memory/core/update — update core memory
# ---------------------------------------------------------------------------


@router.post("/core/update", response_model=MemoryCoreUpdateResponse)
async def update_core_memory(request: MemoryCoreUpdateRequest) -> MemoryCoreUpdateResponse:
    """Update core memory from extraction results.

    Applies simple conflict resolution: new facts overwrite old ones in the
    same category. The C# side owns the canonical core_memory.json — this
    endpoint updates the Python-side mirror in the persistent store.
    """
    updated: list[str] = []
    conflicts: list[str] = []

    try:
        from aemeath_agent.agent.memory_store import (
            NAMESPACE_FACTS,
            NAMESPACE_PREFERENCES,
            get_memory_store,
        )
        from aemeath_agent.tools.save_memory import (
            _is_canonical_data_dir_configured,
            _normalize_canonical_category,
            _resolve_assistant_db,
            _sync_to_canonical_db_detailed_async,
        )

        canonical_mode = _resolve_assistant_db() is not None or _is_canonical_data_dir_configured()
        store = None if canonical_mode else get_memory_store()

        for fact_dict in request.user_facts:
            fact_text = fact_dict.get("fact", "")
            if not fact_text:
                continue
            category = fact_dict.get("category", "general")
            res = await _sync_to_canonical_db_detailed_async(fact_text, category)
            if not res.allowed_for_plain_cache:
                conflicts.append(f"blocked_relearn:{fact_text}")
                continue
            if store is not None:
                store.put(
                    NAMESPACE_FACTS,
                    str(uuid.uuid4()),
                    {
                        "content": fact_text,
                        "category": _normalize_canonical_category(category),
                    },
                )
            updated.append(fact_text)

        for pref_dict in request.preferences:
            pref_text = pref_dict.get("preference", "")
            if not pref_text:
                continue
            res = await _sync_to_canonical_db_detailed_async(pref_text, "preference")
            if not res.allowed_for_plain_cache:
                conflicts.append(f"blocked_relearn:{pref_text}")
                continue
            if store is not None:
                store.put(NAMESPACE_PREFERENCES, str(uuid.uuid4()), {"content": pref_text})
            updated.append(pref_text)

    except Exception:
        logger.exception("Core memory update failed")

    return MemoryCoreUpdateResponse(updated=updated, conflicts=conflicts)


# ---------------------------------------------------------------------------
# GET /memory/status — health check
# ---------------------------------------------------------------------------


@router.get("/status", response_model=MemoryStatusResponse)
async def memory_status() -> MemoryStatusResponse:
    """Return the current status of the memory system."""
    episodic_count = 0
    store_size = 0
    blocks: dict[str, str] = {}
    core_last_updated = ""

    try:
        from aemeath_agent.rag.memory_vectorstore import get_memory_vectorstore

        vs = get_memory_vectorstore()
        if vs is not None:
            collection = vs._collection
            episodic_count = collection.count()
    except Exception:
        logger.exception("Failed to get episodic memory count")

    try:
        from aemeath_agent.agent.memory_store import get_memory_blocks, get_memory_store

        store = get_memory_store()
        if store._json_path.exists():
            store_size = store._json_path.stat().st_size
            import json as _json

            raw = _json.loads(store._json_path.read_text(encoding="utf-8"))
            # Find latest updated_at across all items
            latest = ""
            for items in raw.values():
                for entry in items.values():
                    ts = entry.get("updated_at", "")
                    if ts > latest:
                        latest = ts
            core_last_updated = latest

        mb = get_memory_blocks()
        blocks = mb.get_all()
    except Exception:
        logger.exception("Failed to get memory store status")

    return MemoryStatusResponse(
        episodic_count=episodic_count,
        core_last_updated=core_last_updated,
        store_size_bytes=store_size,
        blocks=blocks,
    )


# ---------------------------------------------------------------------------
# DELETE /memory/forget — user-initiated memory deletion
# ---------------------------------------------------------------------------


def _has_persisted_chromadb_files(chromadb_path: str) -> bool:
    """Return True if a persisted ChromaDB directory exists on disk with files inside."""
    if not chromadb_path:
        return False
    root = Path(chromadb_path)
    if not root.is_dir():
        return False
    try:
        return any(entry.is_file() for entry in root.rglob("*"))
    except OSError:
        return True


@router.delete("/forget", response_model=MemoryForgetResponse)
async def forget_memories(request: MemoryForgetRequest) -> MemoryForgetResponse:
    """Delete memories by EXACT memory_id and/or content_hash only.

    Fuzzy query/similarity expansion and substring matching are disabled (P0-10).
    Store failures propagate as HTTP 500 so the host retains its retry entry.
    """
    deleted = 0
    target_id = (request.memory_id or "").strip()
    target_hash = (request.content_hash or "").strip().lower()

    if not target_id and not target_hash:
        raise HTTPException(
            status_code=400,
            detail="Exact memory_id or content_hash is required; query-based deletion is disabled.",
        )

    from aemeath_agent.tools.save_memory import _compute_content_hash

    errors: list[str] = []

    # Delete exact matches from ChromaDB episodic memories (never similarity search)
    try:
        from aemeath_agent.rag.memory_vectorstore import get_memory_vectorstore

        vs = get_memory_vectorstore()
        if vs is None:
            mv_mod = sys.modules.get("aemeath_agent.rag.memory_vectorstore")
            get_init_err = getattr(mv_mod, "get_memory_vectorstore_init_error", None)
            init_err = get_init_err() if callable(get_init_err) else None
            if isinstance(init_err, str) and init_err.strip():
                errors.append(f"chromadb: init_failed ({init_err.strip()})")
            elif _has_persisted_chromadb_files(get_settings().chromadb_path):
                errors.append("chromadb: persisted_store_unavailable")
        else:
            ids_to_delete: list[str] = []
            collection = getattr(vs, "_collection", None)
            if collection is not None and hasattr(collection, "get"):
                dump = collection.get(include=["documents", "metadatas"]) or {}
                all_ids = dump.get("ids") or []
                all_docs = dump.get("documents") or []
                all_metas = dump.get("metadatas") or []
                for idx, doc_id in enumerate(all_ids):
                    meta = (
                        all_metas[idx]
                        if idx < len(all_metas) and all_metas[idx]
                        else {}
                    )
                    doc_text = (
                        all_docs[idx]
                        if idx < len(all_docs) and all_docs[idx]
                        else ""
                    )
                    meta_mem_id = str(meta.get("memory_id") or meta.get("id") or "")
                    meta_hash = str(meta.get("content_hash") or "").lower()
                    doc_hash = _compute_content_hash(doc_text) if doc_text else ""
                    if (
                        (target_id and (doc_id == target_id or meta_mem_id == target_id))
                        or (
                            target_hash
                            and (meta_hash == target_hash or doc_hash == target_hash)
                        )
                    ) and doc_id not in ids_to_delete:
                        ids_to_delete.append(doc_id)

            if ids_to_delete:
                vs.delete(ids=ids_to_delete)
                deleted += len(ids_to_delete)
    except Exception as exc:
        logger.exception("Failed to delete episodic memories from ChromaDB")
        errors.append(f"chromadb: {type(exc).__name__}")

    # Delete exact matches from persistent store (never substring search)
    try:
        from aemeath_agent.agent.memory_store import get_memory_store

        store = get_memory_store()
        load_err = getattr(store, "load_error", None)
        if isinstance(load_err, str) and load_err.strip():
            reload_fn = getattr(store, "reload", None)
            if callable(reload_fn):
                reload_fn()
            load_err = getattr(store, "load_error", None)
        if isinstance(load_err, str) and load_err.strip():
            errors.append(f"memory_store: load_failed ({load_err.strip()})")
        else:
            keys_to_delete: list[tuple[tuple[str, ...], str]] = []

            for namespace, items in store._data.items():
                for key, item in items.items():
                    val = item.value or {}
                    content = str(val.get("content", ""))
                    val_mem_id = str(val.get("memory_id", ""))
                    val_hash = str(val.get("content_hash", "")).lower()
                    computed_hash = _compute_content_hash(content) if content else ""

                    matched = False
                    if target_id and (key == target_id or val_mem_id == target_id):
                        matched = True
                    elif target_hash and (val_hash == target_hash or computed_hash == target_hash):
                        matched = True

                    if matched:
                        keys_to_delete.append((namespace, key))

            for ns, k in keys_to_delete:
                store.delete(ns, k)
                deleted += 1
    except Exception as exc:
        logger.exception("Failed to delete from persistent store")
        errors.append(f"memory_store: {type(exc).__name__}")

    if errors:
        raise HTTPException(
            status_code=500,
            detail=f"Memory forget failed in store(s): {', '.join(errors)}",
        )

    return MemoryForgetResponse(deleted_count=deleted)
