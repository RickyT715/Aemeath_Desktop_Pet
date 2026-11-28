"""Agent invoke and stream endpoints."""

import json
import logging
from typing import Any

from fastapi import APIRouter, Depends
from sse_starlette.sse import EventSourceResponse

from aemeath_agent.api.auth import require_auth
from aemeath_agent.api.models import AgentRequest, AgentResponse
from aemeath_agent.api.sse import build_sse_payload

router = APIRouter(prefix="/agent", tags=["agent"], dependencies=[Depends(require_auth)])
logger = logging.getLogger(__name__)

# The agent is injected at startup via set_agent()
_agent: Any = None
_agent_kwargs: dict[str, Any] = {}
_agent_init_error: str = ""


def set_agent(agent: Any, init_error: str = "", **kwargs: Any) -> None:
    """Set the global agent instance (called during app lifespan)."""
    global _agent, _agent_kwargs, _agent_init_error
    _agent = agent
    _agent_kwargs = kwargs
    _agent_init_error = init_error


def get_agent() -> Any:
    """Return the active agent instance (or None when degraded)."""
    return _agent


def get_agent_init_error() -> str:
    """Return the last initialization error, if any."""
    return _agent_init_error


def _build_config(thread_id: str) -> dict[str, Any]:
    return {"configurable": {"thread_id": thread_id, "user_id": "owner"}}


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

    async def event_generator():
        if _agent is None:
            yield build_sse_payload("error", content="Agent not initialized")
            yield build_sse_payload("done")
            return

        config = _build_config(request.thread_id)
        input_messages: dict[str, Any] = {
            "messages": [{"role": "user", "content": request.message}]
        }

        if request.context:
            input_messages["context"] = request.context

        try:
            async for mode, chunk in _agent.astream(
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
            yield build_sse_payload("error", content="Internal agent error")

        yield build_sse_payload("done")

    return EventSourceResponse(event_generator())


@router.post("/invoke", response_model=AgentResponse)
async def invoke_agent(request: AgentRequest) -> AgentResponse:
    """One-shot agent invocation (non-streaming)."""
    if _agent is None:
        return AgentResponse(
            reply="Agent not initialized",
            tool_calls=[],
            thread_id=request.thread_id,
        )

    config = _build_config(request.thread_id)
    input_messages: dict[str, Any] = {"messages": [{"role": "user", "content": request.message}]}

    if request.context:
        input_messages["context"] = request.context

    try:
        result = await _agent.ainvoke(input_messages, config=config)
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

        return AgentResponse(reply=reply, tool_calls=tool_calls, thread_id=request.thread_id)
    except Exception:
        logger.exception("Agent invoke error")
        return AgentResponse(
            reply="I ran into an error processing your request.",
            tool_calls=[],
            thread_id=request.thread_id,
        )
