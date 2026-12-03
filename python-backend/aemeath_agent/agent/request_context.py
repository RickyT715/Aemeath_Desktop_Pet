"""Request-scoped security & thread isolation context for the Python sidecar.

Uses Python `contextvars.ContextVar` so concurrent FastAPI `/agent/invoke` and
`/agent/stream` requests keep strictly isolated `thread_id`, `is_incognito`,
`is_work_mode`, `destination`, and untrusted-data `tainted` flags across async
tool calls without leaking state between WPF threads.
"""

from collections.abc import Iterator
from contextlib import contextmanager
from contextvars import ContextVar, Token
from dataclasses import dataclass


@dataclass(frozen=True)
class RequestSecurityContext:
    """Immutable snapshot of security boundaries for the active agent turn."""

    thread_id: str = "default"
    is_incognito: bool = False
    is_work_mode: bool = False
    destination: str = "cloud_llm"
    tainted: bool = False
    taint_sources: tuple[str, ...] = ()


_DEFAULT_CONTEXT = RequestSecurityContext()
_CURRENT_CONTEXT: ContextVar[RequestSecurityContext] = ContextVar(
    "aemeath_request_security_context",
    default=_DEFAULT_CONTEXT,
)


def get_request_context() -> RequestSecurityContext:
    """Return the active request security context (defaults to safe non-incognito context)."""
    return _CURRENT_CONTEXT.get()


def set_request_context(ctx: RequestSecurityContext) -> Token[RequestSecurityContext]:
    """Bind a security context for the current async execution context."""
    return _CURRENT_CONTEXT.set(ctx)


def reset_request_context(token: Token[RequestSecurityContext]) -> None:
    """Restore the previous security context token."""
    _CURRENT_CONTEXT.reset(token)


def mark_request_tainted(source: str) -> None:
    """Mark the current turn as tainted after reading untrusted external data."""
    cur = _CURRENT_CONTEXT.get()
    clean_source = (source or "external").strip()
    sources = cur.taint_sources
    if clean_source and clean_source not in sources:
        sources = (*sources, clean_source)
    _CURRENT_CONTEXT.set(
        RequestSecurityContext(
            thread_id=cur.thread_id,
            is_incognito=cur.is_incognito,
            is_work_mode=cur.is_work_mode,
            destination=cur.destination,
            tainted=True,
            taint_sources=sources,
        )
    )


@contextmanager
def scoped_request_context(
    *,
    thread_id: str = "default",
    is_incognito: bool = False,
    is_work_mode: bool = False,
    destination: str = "cloud_llm",
    tainted: bool = False,
) -> Iterator[RequestSecurityContext]:
    """Context manager binding a request-scoped security context and resetting cleanly on exit."""
    ctx = RequestSecurityContext(
        thread_id=(thread_id or "default").strip() or "default",
        is_incognito=bool(is_incognito),
        is_work_mode=bool(is_work_mode),
        destination=(destination or "cloud_llm").strip().lower() or "cloud_llm",
        tainted=bool(tainted),
    )
    token = set_request_context(ctx)
    try:
        yield ctx
    finally:
        reset_request_context(token)
