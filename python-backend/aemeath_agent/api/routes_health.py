"""Health, liveness, and readiness endpoints."""

import time

from fastapi import APIRouter, Depends

from aemeath_agent.api.auth import require_auth
from aemeath_agent.api.models import HealthResponse

router = APIRouter(tags=["health"])

_start_time = time.monotonic()


def _get_agent_state() -> tuple[bool, str, str, str]:
    from aemeath_agent.api.routes_agent import (
        get_agent,
        get_agent_init_error,
        get_agent_llm_base_url,
        get_agent_provider,
    )

    agent = get_agent()
    if agent is not None:
        return True, "", get_agent_provider(), get_agent_llm_base_url()
    return False, get_agent_init_error() or "Agent not initialized", "none", ""


@router.get("/health", response_model=HealthResponse)
async def health_check() -> HealthResponse:
    """Return legacy process health status, version, uptime, and live agent provider.

    Use /v1/readiness to distinguish full agent readiness from degraded mode.
    """
    _agent_ready, _reason, provider, llm_base_url = _get_agent_state()
    return HealthResponse(
        status="ok",
        version="0.2.0",
        uptime=round(time.monotonic() - _start_time, 2),
        provider=provider,
        llm_base_url=llm_base_url,
    )


@router.get("/v1/live")
async def liveness_check() -> dict[str, str | float]:
    """Unauthenticated process liveness probe (process running only)."""
    return {
        "status": "live",
        "version": "0.2.0",
        "uptime": round(time.monotonic() - _start_time, 2),
    }


@router.get("/v1/readiness", dependencies=[Depends(require_auth)])
async def readiness_check() -> dict[str, str | bool | float]:
    """Authenticated readiness probe that truthfully reports agent availability and provider."""
    agent_ready, reason, provider, llm_base_url = _get_agent_state()
    return {
        "status": "ready" if agent_ready else "degraded",
        "agent_ready": agent_ready,
        "reason": reason,
        "provider": provider,
        "llm_base_url": llm_base_url,
        "version": "0.2.0",
        "uptime": round(time.monotonic() - _start_time, 2),
    }
