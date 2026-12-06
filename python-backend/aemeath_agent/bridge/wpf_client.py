"""HTTP client for the C# WPF authenticated loopback bridge API."""

import logging
from typing import Any

import httpx

logger = logging.getLogger(__name__)


class WpfBridgeClient:
    """Async HTTP client for the WPF loopback bridge API."""

    def __init__(
        self,
        base_url: str = "http://127.0.0.1:18901",
        timeout: float = 10.0,
        auth_token: str = "",
    ):
        self.base_url = base_url.rstrip("/")
        self.timeout = timeout
        self.auth_token = auth_token

    def _headers(self) -> dict[str, str]:
        if self.auth_token:
            return {"Authorization": f"Bearer {self.auth_token}"}
        return {}

    async def _get(self, path: str) -> dict[str, Any]:
        async with httpx.AsyncClient(timeout=self.timeout, follow_redirects=False) as client:
            response = await client.get(f"{self.base_url}{path}", headers=self._headers())
            response.raise_for_status()
            return response.json()

    async def _post(self, path: str, data: dict[str, Any] | None = None) -> dict[str, Any]:
        async with httpx.AsyncClient(timeout=self.timeout, follow_redirects=False) as client:
            response = await client.post(
                f"{self.base_url}{path}", json=data or {}, headers=self._headers()
            )
            response.raise_for_status()
            return response.json()

    def _post_sync(self, path: str, data: dict[str, Any] | None = None) -> dict[str, Any]:
        with httpx.Client(timeout=self.timeout, follow_redirects=False) as client:
            response = client.post(
                f"{self.base_url}{path}", json=data or {}, headers=self._headers()
            )
            response.raise_for_status()
            return response.json()

    async def propose_memory(
        self,
        content: str,
        category: str = "fact",
        tags: list[str] | None = None,
        source: str = "sidecar",
    ) -> dict[str, Any]:
        """Delegate a memory proposal to the WPF host for encrypted L2 persistence."""
        return await self._post(
            "/internal/memory/propose",
            {
                "content": content,
                "category": category,
                "tags": list(tags) if tags else [],
                "source": source,
            },
        )

    def propose_memory_sync(
        self,
        content: str,
        category: str = "fact",
        tags: list[str] | None = None,
        source: str = "sidecar",
    ) -> dict[str, Any]:
        """Synchronous variant of propose_memory for sync LangChain tools."""
        return self._post_sync(
            "/internal/memory/propose",
            {
                "content": content,
                "category": category,
                "tags": list(tags) if tags else [],
                "source": source,
            },
        )

    async def get_stats(self) -> dict[str, Any]:
        """Get pet mood, energy, and affection stats."""
        return await self._get("/internal/stats")

    async def get_screen(self) -> dict[str, Any]:
        """Capture and analyze the current screen."""
        return await self._get("/internal/screen")

    async def control_music(self, action: str, value: str = "") -> dict[str, Any]:
        """Control music playback."""
        return await self._post("/internal/music/control", {"action": action, "value": value})

    async def send_speech_bubble(self, text: str) -> dict[str, Any]:
        """Display a speech bubble on the pet."""
        return await self._post("/internal/speech", {"text": text})

    async def trigger_animation(self, animation: str) -> dict[str, Any]:
        """Trigger a specific pet animation."""
        return await self._post("/internal/animation", {"name": animation})

    async def health_check(self) -> bool:
        """Check if the WPF internal API is reachable."""
        try:
            await self._get("/internal/health")
            return True
        except Exception:
            return False
