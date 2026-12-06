"""Agent invoke and stream endpoints."""

import json
import logging
import uuid
from typing import Any

from fastapi import APIRouter, Depends, HTTPException
from langgraph.checkpoint.base import BaseCheckpointSaver
from langgraph.checkpoint.memory import InMemorySaver
from sse_starlette.sse import EventSourceResponse

from aemeath_agent.agent.checkpointer import (
    get_active_checkpointer_db_path,
    is_thread_tainted,
    mark_thread_tainted,
)
from aemeath_agent.agent.graph import create_incognito_agent
from aemeath_agent.agent.request_context import (
    get_request_context,
    mark_request_tainted,
    scoped_request_context,
)
from aemeath_agent.api.auth import require_auth
from aemeath_agent.api.models import AgentRequest, AgentResponse
from aemeath_agent.api.sse import build_sse_payload
from aemeath_agent.config import get_settings

router = APIRouter(prefix="/agent", tags=["agent"], dependencies=[Depends(require_auth)])
logger = logging.getLogger(__name__)

_VALID_PROVIDERS = frozenset({"ollama", "claude", "gemini", "proxy", "none"})

# The agent is injected at startup via set_agent()
_agent: Any = None
_incognito_agent: Any = None
_agent_kwargs: dict[str, Any] = {}
_agent_init_error: str = ""
_agent_provider: str = "none"
_agent_llm_base_url: str = ""


def set_agent(
    agent: Any,
    init_error: str = "",
    *,
    provider: str | None = None,
    llm_base_url: str | None = None,
    incognito_agent: Any = None,
    **kwargs: Any,
) -> None:
    """Set the global agent instance and companion in-memory incognito graph."""
    global _agent, _incognito_agent, _agent_kwargs, _agent_init_error
    global _agent_provider, _agent_llm_base_url

    _agent = agent
    _agent_kwargs = kwargs
    _agent_init_error = init_error

    if agent is None:
        _incognito_agent = None
        _agent_provider = "none"
        _agent_llm_base_url = ""
        return

    _incognito_agent = (
        incognito_agent if incognito_agent is not None else create_incognito_agent(agent)
    )

    if isinstance(provider, str) and provider in _VALID_PROVIDERS:
        _agent_provider = provider
    else:
        agent_prov = getattr(agent, "_aemeath_provider", None)
        _agent_provider = (
            agent_prov
            if isinstance(agent_prov, str) and agent_prov in _VALID_PROVIDERS
            else "none"
        )

    if isinstance(llm_base_url, str):
        _agent_llm_base_url = llm_base_url
    else:
        agent_url = getattr(agent, "_aemeath_llm_base_url", None)
        _agent_llm_base_url = agent_url if isinstance(agent_url, str) else ""


def get_agent() -> Any:
    """Return the active persistent agent instance (or None when degraded)."""
    return _agent


def get_incognito_agent() -> Any:
    """Return the active in-memory incognito agent instance (or None if unavailable)."""
    return _incognito_agent


def get_agent_init_error() -> str:
    """Return the last initialization error, if any."""
    return _agent_init_error


def get_agent_provider() -> str:
    """Return the effective provider actually used by the live agent ('none' if degraded)."""
    if _agent is None:
        return "none"
    return _agent_provider


def get_agent_llm_base_url() -> str:
    """Return the live agent's LLM base URL (Ollama or proxy URL; '' otherwise)."""
    if _agent is None:
        return ""
    return _agent_llm_base_url


_UNSET: Any = object()


def _select_agent_for_request(
    *,
    is_incognito: bool,
    agent: Any = _UNSET,
    incognito_agent: Any = _UNSET,
) -> Any:
    """Select the persistent graph for normal turns or an in-memory graph for incognito turns.

    Incognito turns NEVER run on a disk checkpointer (e.g. AsyncSqliteSaver).
    """
    base_agent = _agent if agent is _UNSET else agent
    incog_agent = _incognito_agent if incognito_agent is _UNSET else incognito_agent
    if not is_incognito:
        return base_agent
    if incog_agent is not None:
        return incog_agent
    checkpointer = getattr(base_agent, "checkpointer", None)
    if isinstance(checkpointer, BaseCheckpointSaver) and not isinstance(
        checkpointer, InMemorySaver
    ):
        derived = create_incognito_agent(base_agent)
        if derived is not None:
            return derived
        raise RuntimeError(
            "Incognito turn refused: cannot isolate from persistent disk checkpointer."
        )
    return base_agent


def _resolve_request_flags(request: AgentRequest) -> tuple[bool, bool, str, bool]:
    """Resolve effective (is_incognito, is_work_mode, destination, tainted) from request/context."""
    ctx = request.context or {}
    is_incognito = bool(request.is_incognito or ctx.get("is_incognito", False))
    is_work_mode = bool(request.is_work_mode or ctx.get("is_work_mode", False))
    explicit_dest = (
        request.destination
        if "destination" in request.model_fields_set and (request.destination or "").strip()
        else None
    )
    raw_dest = explicit_dest or ctx.get("destination") or request.destination or "cloud_llm"
    destination = str(raw_dest).strip().lower() or "cloud_llm"
    tainted = bool(request.tainted or ctx.get("tainted", False))
    return is_incognito, is_work_mode, destination, tainted


def _build_effective_thread_id(
    thread_id: str,
    *,
    is_incognito: bool = False,
    is_work_mode: bool = False,
    destination: str = "cloud_llm",
    provider: str | None = None,
) -> str:
    """Partition LangGraph checkpoint keys by incognito, Work Mode, and active provider.

    Any turn executed by the local Ollama provider (`active_provider == "ollama"`) ALWAYS
    uses the isolated `local_ollama::` namespace regardless of request `destination`, while
    non-Ollama (Cloud) turns ALWAYS use the `cloud::` namespace (`work::cloud::` in Work
    Mode), so Cloud NEVER reads `local_ollama::` checkpoints or legacy pre-prefix bare keys.
    """
    base = (thread_id or "default").strip() or "default"
    if is_incognito:
        return f"__incognito__{base}__{uuid.uuid4().hex[:12]}"

    active_provider = (
        provider.strip().lower() if isinstance(provider, str) else get_agent_provider()
    )
    provider_ns = "local_ollama" if active_provider == "ollama" else "cloud"

    if is_work_mode:
        return f"work::{provider_ns}::{base}"
    return f"{provider_ns}::{base}"


def _build_config(
    thread_id: str,
    *,
    is_incognito: bool = False,
    is_work_mode: bool = False,
    destination: str = "cloud_llm",
    provider: str | None = None,
) -> dict[str, Any]:
    """Build LangGraph configurable dict with thread, Work Mode, trust, and incognito isolation."""
    effective_thread = _build_effective_thread_id(
        thread_id,
        is_incognito=is_incognito,
        is_work_mode=is_work_mode,
        destination=destination,
        provider=provider,
    )
    return {"configurable": {"thread_id": effective_thread, "user_id": "owner"}}


def _resolve_taint_db_path(agent: Any) -> str:
    """Resolve the checkpoint SQLite DB path for persistent tainted-thread tracking."""
    agent_db = getattr(agent, "_aemeath_checkpoint_db_path", None)
    if isinstance(agent_db, str) and agent_db.strip():
        return agent_db.strip()
    active_db = get_active_checkpointer_db_path()
    if active_db:
        return active_db
    checkpointer = getattr(agent, "checkpointer", None)
    if isinstance(checkpointer, BaseCheckpointSaver) and not isinstance(
        checkpointer, InMemorySaver
    ):
        return get_settings().agent_db_path
    return f":memory:{id(agent)}"


async def _clear_incognito_checkpoint(agent: Any, ephemeral_thread_id: str) -> None:
    """Clear the ephemeral incognito thread from the in-memory checkpointer after the turn."""
    checkpointer = getattr(agent, "checkpointer", None)
    if checkpointer is None or not isinstance(checkpointer, BaseCheckpointSaver):
        return
    try:
        if hasattr(checkpointer, "adelete_thread"):
            await checkpointer.adelete_thread(ephemeral_thread_id)
        elif hasattr(checkpointer, "delete_thread"):
            checkpointer.delete_thread(ephemeral_thread_id)
    except Exception:
        logger.debug("Ephemeral incognito checkpoint cleanup skipped")


def _extract_text_content(raw_content: Any) -> str:
    """Flatten string or Anthropic/OpenAI structured content-block lists into clean text."""
    if isinstance(raw_content, str):
        return raw_content
    if isinstance(raw_content, list):
        parts: list[str] = []
        for item in raw_content:
            if isinstance(item, str):
                parts.append(item)
            elif isinstance(item, dict) and item.get("type") == "text":
                parts.append(str(item.get("text", "")))
        if parts:
            return "".join(parts)
    return json.dumps(raw_content)


def _is_assistant_token(token: Any) -> bool:
    """Exclude tool outputs from assistant text token streaming."""
    msg_type = getattr(token, "type", None)
    if msg_type in {"tool", "human", "system"}:
        return False
    return bool(getattr(token, "content", ""))


@router.post("/stream")
async def stream_agent(request: AgentRequest) -> EventSourceResponse:
    """Stream agent responses as Server-Sent Events.

    Event types: token, tool_call, tool_result, done, error.
    """
    is_incognito, is_work_mode, destination, tainted = _resolve_request_flags(request)
    agent_snap = _agent
    incognito_snap = _incognito_agent
    provider_snap = get_agent_provider()
    if destination == "local_ollama" and provider_snap != "ollama":
        raise HTTPException(
            status_code=409,
            detail=(
                "Refused: request requires local_ollama destination "
                "but active Sidecar provider is not ollama."
            ),
        )

    config = _build_config(
        request.thread_id,
        is_incognito=is_incognito,
        is_work_mode=is_work_mode,
        destination=destination,
        provider=provider_snap,
    )

    async def event_generator():
        if agent_snap is None:
            yield build_sse_payload("error", content="Agent not initialized")
            yield build_sse_payload("done", data={"tainted": True})
            return

        effective_thread_id = config["configurable"]["thread_id"]
        input_messages: dict[str, Any] = {
            "messages": [{"role": "user", "content": request.message}]
        }

        if request.context:
            input_messages["context"] = request.context

        active_agent: Any = None
        taint_db_path = _resolve_taint_db_path(agent_snap)
        on_taint = (
            None
            if is_incognito
            else (lambda _s: mark_thread_tainted(taint_db_path, effective_thread_id, strict=True))
        )
        final_tainted = tainted
        stream_failed = False
        with scoped_request_context(
            thread_id=request.thread_id,
            is_incognito=is_incognito,
            is_work_mode=is_work_mode,
            destination=destination,
            tainted=tainted,
            on_taint=on_taint,
        ):
            try:
                if not is_incognito:
                    if tainted:
                        mark_request_tainted("host_request")
                    elif is_thread_tainted(taint_db_path, effective_thread_id):
                        mark_request_tainted("checkpoint_history")
                elif tainted:
                    mark_request_tainted("host_request")

                active_agent = _select_agent_for_request(
                    is_incognito=is_incognito,
                    agent=agent_snap,
                    incognito_agent=incognito_snap,
                )
                async for mode, chunk in active_agent.astream(
                    input_messages,
                    config=config,
                    stream_mode=["messages", "updates"],
                ):
                    if mode == "messages":
                        token, _metadata = chunk
                        if _is_assistant_token(token):
                            content = _extract_text_content(token.content)
                            yield build_sse_payload("token", content=content)
                        if hasattr(token, "tool_calls") and token.tool_calls:
                            for tc in token.tool_calls:
                                yield build_sse_payload(
                                    "tool_call",
                                    content=tc.get("name", ""),
                                    data={"name": tc.get("name", ""), "args": tc.get("args", {})},
                                )
                    elif mode == "updates":
                        for source, update in chunk.items():
                            if source == "tools":
                                yield build_sse_payload(
                                    "tool_result",
                                    data={"result": str(update)},
                                )
            except Exception:
                logger.exception("Agent stream error")
                stream_failed = True
                yield build_sse_payload("error", content="Internal agent error")
            finally:
                ctx_tainted = get_request_context().tainted
                final_tainted = stream_failed or ctx_tainted
                if is_incognito and active_agent is not None:
                    await _clear_incognito_checkpoint(active_agent, effective_thread_id)
                elif not is_incognito and ctx_tainted:
                    mark_thread_tainted(taint_db_path, effective_thread_id)

        yield build_sse_payload("done", data={"tainted": final_tainted})

    return EventSourceResponse(event_generator())


@router.post("/invoke", response_model=AgentResponse)
async def invoke_agent(request: AgentRequest) -> AgentResponse:
    """One-shot agent invocation (non-streaming)."""
    is_incognito, is_work_mode, destination, tainted = _resolve_request_flags(request)
    agent_snap = _agent
    incognito_snap = _incognito_agent
    provider_snap = get_agent_provider()
    if destination == "local_ollama" and provider_snap != "ollama":
        raise HTTPException(
            status_code=409,
            detail=(
                "Refused: request requires local_ollama destination "
                "but active Sidecar provider is not ollama."
            ),
        )

    if agent_snap is None:
        return AgentResponse(
            reply="Agent not initialized",
            tool_calls=[],
            thread_id=request.thread_id,
            tainted=True,
        )

    config = _build_config(
        request.thread_id,
        is_incognito=is_incognito,
        is_work_mode=is_work_mode,
        destination=destination,
        provider=provider_snap,
    )
    effective_thread_id = config["configurable"]["thread_id"]
    input_messages: dict[str, Any] = {"messages": [{"role": "user", "content": request.message}]}

    if request.context:
        input_messages["context"] = request.context

    active_agent: Any = None
    taint_db_path = _resolve_taint_db_path(agent_snap)
    on_taint = (
        None
        if is_incognito
        else (lambda _s: mark_thread_tainted(taint_db_path, effective_thread_id, strict=True))
    )
    with scoped_request_context(
        thread_id=request.thread_id,
        is_incognito=is_incognito,
        is_work_mode=is_work_mode,
        destination=destination,
        tainted=tainted,
        on_taint=on_taint,
    ):
        try:
            if not is_incognito:
                if tainted:
                    mark_request_tainted("host_request")
                elif is_thread_tainted(taint_db_path, effective_thread_id):
                    mark_request_tainted("checkpoint_history")
            elif tainted:
                mark_request_tainted("host_request")

            active_agent = _select_agent_for_request(
                is_incognito=is_incognito,
                agent=agent_snap,
                incognito_agent=incognito_snap,
            )
            result = await active_agent.ainvoke(input_messages, config=config)
            messages = result.get("messages", [])
            reply = ""
            tool_calls: list[dict[str, Any]] = []

            for msg in reversed(messages):
                msg_type = getattr(msg, "type", None)
                if (
                    msg_type not in {"tool", "human", "system"}
                    and hasattr(msg, "content")
                    and msg.content
                    and not reply
                ):
                    reply = _extract_text_content(msg.content)
                if hasattr(msg, "tool_calls") and msg.tool_calls:
                    tool_calls.extend(
                        {"name": tc.get("name", ""), "args": tc.get("args", {})}
                        for tc in msg.tool_calls
                    )

            final_tainted = get_request_context().tainted
            return AgentResponse(
                reply=reply,
                tool_calls=tool_calls,
                thread_id=request.thread_id,
                tainted=final_tainted,
            )
        except Exception:
            logger.exception("Agent invoke error")
            return AgentResponse(
                reply="I ran into an error processing your request.",
                tool_calls=[],
                thread_id=request.thread_id,
                tainted=True,
            )
        finally:
            if is_incognito and active_agent is not None:
                await _clear_incognito_checkpoint(active_agent, effective_thread_id)
            elif not is_incognito and get_request_context().tainted:
                mark_thread_tainted(taint_db_path, effective_thread_id)
