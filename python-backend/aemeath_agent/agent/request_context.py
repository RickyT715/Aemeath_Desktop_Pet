"""Request-scoped security & thread isolation context for the Python sidecar.

Uses Python `contextvars.ContextVar` backed by a per-request mutable taint
container so concurrent FastAPI `/agent/invoke` and `/agent/stream` requests
keep strictly isolated `thread_id`, `is_incognito`, `is_work_mode`, and
`destination` boundaries while untrusted tool calls executed in child
`asyncio.Task` / `copy_context()` workers propagate taint back to the parent
turn cleanly.
"""

from collections.abc import Callable, Iterator
from contextlib import contextmanager
from contextvars import ContextVar, Token
from dataclasses import dataclass


class _TaintState:
    """Per-request mutable taint state shared across child tasks of ONE turn."""

    __slots__ = ("tainted", "sources", "_on_taint")

    def __init__(
        self,
        tainted: bool = False,
        on_taint: Callable[[str], None] | None = None,
    ) -> None:
        self.tainted: bool = bool(tainted)
        self.sources: list[str] = []
        self._on_taint = on_taint

    def mark(self, source: str) -> None:
        self.tainted = True
        clean = (source or "external").strip() or "external"
        if clean not in self.sources:
            self.sources.append(clean)
        if self._on_taint is not None:
            self._on_taint(clean)


@dataclass(frozen=True)
class RequestSecurityContext:
    """Security boundaries for the active agent turn."""

    thread_id: str = "default"
    is_incognito: bool = False
    is_work_mode: bool = False
    destination: str = "cloud_llm"
    _tainted: bool = False
    _taint_sources: tuple[str, ...] = ()
    _taint_state: _TaintState | None = None

    @property
    def tainted(self) -> bool:
        if self._taint_state is not None:
            return self._taint_state.tainted
        return self._tainted

    @property
    def taint_sources(self) -> tuple[str, ...]:
        if self._taint_state is not None:
            return tuple(self._taint_state.sources)
        return self._taint_sources


_DEFAULT_CONTEXT = RequestSecurityContext()
_CURRENT_CONTEXT: ContextVar[RequestSecurityContext] = ContextVar(
    "aemeath_request_security_context",
    default=_DEFAULT_CONTEXT,
)


def get_request_context() -> RequestSecurityContext:
    """Return the active request security context (defaults to safe immutable context)."""
    return _CURRENT_CONTEXT.get()


def set_request_context(ctx: RequestSecurityContext) -> Token[RequestSecurityContext]:
    """Bind a security context for the current async execution context."""
    return _CURRENT_CONTEXT.set(ctx)


def reset_request_context(token: Token[RequestSecurityContext]) -> None:
    """Restore the previous security context token."""
    _CURRENT_CONTEXT.reset(token)


def mark_request_tainted(source: str) -> None:
    """Mark the active turn as tainted after reading untrusted external data.

    When inside `scoped_request_context`, updates the turn's shared `_TaintState`
    in place so child `asyncio.Task` / executor workers propagate taint back to
    the parent turn without affecting any concurrent requests or `_DEFAULT_CONTEXT`.
    """
    cur = _CURRENT_CONTEXT.get()
    if cur._taint_state is not None:
        cur._taint_state.mark(source)
        return

    clean_source = (source or "external").strip()
    sources = cur._taint_sources
    if clean_source and clean_source not in sources:
        sources = (*sources, clean_source)
    _CURRENT_CONTEXT.set(
        RequestSecurityContext(
            thread_id=cur.thread_id,
            is_incognito=cur.is_incognito,
            is_work_mode=cur.is_work_mode,
            destination=cur.destination,
            _tainted=True,
            _taint_sources=sources,
            _taint_state=None,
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
    on_taint: Callable[[str], None] | None = None,
) -> Iterator[RequestSecurityContext]:
    """Context manager binding an isolated per-request security context with child-task taint."""
    ctx = RequestSecurityContext(
        thread_id=(thread_id or "default").strip() or "default",
        is_incognito=bool(is_incognito),
        is_work_mode=bool(is_work_mode),
        destination=(destination or "cloud_llm").strip().lower() or "cloud_llm",
        _taint_state=_TaintState(tainted=bool(tainted), on_taint=on_taint),
    )
    token = set_request_context(ctx)
    try:
        yield ctx
    finally:
        reset_request_context(token)
