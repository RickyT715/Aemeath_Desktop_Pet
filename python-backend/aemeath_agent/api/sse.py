"""SSE event formatting helpers."""

import json
from typing import Any


def build_sse_payload(
    event_type: str,
    content: str = "",
    data: dict[str, Any] | None = None,
) -> str:
    """Build raw JSON payload for EventSourceResponse (avoids double 'data:' framing)."""
    payload: dict[str, Any] = {"type": event_type}
    if content:
        payload["content"] = content
    if data is not None:
        payload["data"] = data
    return json.dumps(payload)


def format_sse_event(
    event_type: str,
    content: str = "",
    data: dict[str, Any] | None = None,
) -> str:
    """Format a server-sent event as a standalone SSE data line."""
    return f"data: {build_sse_payload(event_type, content=content, data=data)}\n\n"


def format_sse_done() -> str:
    """Format a terminal 'done' SSE event."""
    return format_sse_event("done")


def format_sse_error(message: str) -> str:
    """Format an error SSE event."""
    return format_sse_event("error", content=message)
