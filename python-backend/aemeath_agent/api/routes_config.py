"""Configuration sync endpoint — accepts runtime config updates from WPF app."""

import asyncio
import logging
import os

from fastapi import APIRouter, Depends

from aemeath_agent.api.auth import require_auth
from aemeath_agent.api.models import ConfigSyncRequest
from aemeath_agent.config import get_settings

router = APIRouter(prefix="/config", tags=["config"], dependencies=[Depends(require_auth)])
logger = logging.getLogger(__name__)
_rebuild_lock = asyncio.Lock()

_AGENT_REBUILD_FIELDS = {
    "ai_provider",
    "execution_profile",
    "anthropic_api_key",
    "google_api_key",
    "openai_api_key",
    "proxy_base_url",
    "ollama_chat_base_url",
    "ollama_chat_model",
}


@router.post("/sync")
async def sync_config(request: ConfigSyncRequest) -> dict[str, str]:
    """Update backend configuration at runtime in the singleton Settings object."""
    settings = get_settings()
    updated_fields: list[str] = []

    for field_name, value in request.model_dump(exclude_none=True).items():
        if hasattr(settings, field_name):
            setattr(settings, field_name, value)
            updated_fields.append(field_name)

    if isinstance(settings.anthropic_api_key, str) and settings.anthropic_api_key:
        os.environ["ANTHROPIC_API_KEY"] = settings.anthropic_api_key
    if isinstance(settings.google_api_key, str) and settings.google_api_key:
        os.environ["GOOGLE_API_KEY"] = settings.google_api_key
    if isinstance(settings.openai_api_key, str) and settings.openai_api_key:
        os.environ["OPENAI_API_KEY"] = settings.openai_api_key

    # Re-configure dependent API tools dynamically when keys sync
    if isinstance(settings.tavily_api_key, str) and settings.tavily_api_key:
        from aemeath_agent.tools.web_search import configure as configure_search

        configure_search(settings.tavily_api_key)
    if isinstance(settings.openweather_api_key, str) and settings.openweather_api_key:
        from aemeath_agent.tools.weather import configure as configure_weather

        configure_weather(settings.openweather_api_key)

    if "wpf_internal_port" in updated_fields or "wpf_internal_token" in updated_fields:
        from aemeath_agent.tools.music_control import configure as configure_music
        from aemeath_agent.tools.pet_stats import configure as configure_stats
        from aemeath_agent.tools.rag_retrieval import configure_wpf_bridge as configure_rag_bridge
        from aemeath_agent.tools.screen_reader import configure as configure_screen

        configure_music(settings.wpf_internal_port, settings.wpf_internal_token)
        configure_stats(settings.wpf_internal_port, settings.wpf_internal_token)
        configure_screen(settings.wpf_internal_port, settings.wpf_internal_token)
        configure_rag_bridge(settings.wpf_internal_port, settings.wpf_internal_token)

    agent_rebuilt = "unchanged"
    if _AGENT_REBUILD_FIELDS.intersection(updated_fields):
        async with _rebuild_lock:
            try:
                from aemeath_agent.agent.graph import create_aemeath_agent
                from aemeath_agent.api.routes_agent import set_agent

                rebuilt = await create_aemeath_agent(settings)
                set_agent(rebuilt, init_error="")
                agent_rebuilt = "rebuilt"
            except Exception as exc:
                from aemeath_agent.api.routes_agent import set_agent

                set_agent(None, init_error=str(exc))
                agent_rebuilt = f"degraded:{type(exc).__name__}"
                logger.warning("Agent rebuild after config sync failed: %s", exc)

    logger.info("Config sync: updated fields %s (agent=%s)", updated_fields, agent_rebuilt)
    return {
        "status": "ok",
        "updated": ", ".join(updated_fields) if updated_fields else "none",
        "agent": agent_rebuilt,
    }
