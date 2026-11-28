"""Bearer token authentication dependency for loopback sidecar endpoints."""

import hmac

from fastapi import Header, HTTPException, status

from aemeath_agent.config import get_settings


async def require_auth(authorization: str | None = Header(default=None)) -> None:
    """Enforce per-launch Bearer token auth when AEMEATH_AUTH_TOKEN is configured."""
    expected = get_settings().auth_token
    if not expected:
        return

    if not authorization or not authorization.startswith("Bearer "):
        raise HTTPException(
            status_code=status.HTTP_401_UNAUTHORIZED,
            detail="Missing or invalid Authorization header.",
        )

    provided = authorization[len("Bearer ") :].strip()
    if not hmac.compare_digest(provided, expected):
        raise HTTPException(
            status_code=status.HTTP_401_UNAUTHORIZED,
            detail="Invalid bearer token.",
        )
