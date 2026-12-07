"""Agent tools — all tools registered with the LangGraph agent."""

from typing import Any

from aemeath_agent.config import Settings
from aemeath_agent.tools.music_control import configure as configure_music
from aemeath_agent.tools.music_control import control_music
from aemeath_agent.tools.pet_stats import configure as configure_stats
from aemeath_agent.tools.pet_stats import get_pet_stats
from aemeath_agent.tools.rag_retrieval import rag_retrieve
from aemeath_agent.tools.retrieve_memory import retrieve_memory
from aemeath_agent.tools.save_memory import save_memory
from aemeath_agent.tools.screen_reader import configure as configure_screen
from aemeath_agent.tools.screen_reader import read_screen
from aemeath_agent.tools.system_info import get_system_info
from aemeath_agent.tools.todo import configure as configure_todo
from aemeath_agent.tools.todo import manage_todo
from aemeath_agent.tools.update_user_block import update_user_block
from aemeath_agent.tools.weather import configure as configure_weather
from aemeath_agent.tools.weather import get_weather
from aemeath_agent.tools.web_search import configure as configure_search
from aemeath_agent.tools.web_search import search_web

REMOTE_EGRESS_TOOL_NAMES = frozenset({"search_web", "get_weather"})


def is_local_only_profile(settings_or_profile: Settings | str | None) -> bool:
    """Return True when execution_profile is configured as local / local_only."""
    if settings_or_profile is None:
        return False
    if isinstance(settings_or_profile, str):
        raw = settings_or_profile
    else:
        raw = str(getattr(settings_or_profile, "execution_profile", "") or "")
    normalized = raw.strip().lower().replace("-", "_")
    return normalized in {"local", "local_only", "localonly"}


def get_all_tools(settings: Settings) -> list[Any]:
    """Return all agent tools, configured with the given settings.

    When ``settings.execution_profile == "local_only"``, remote egress tools
    (``search_web``, ``get_weather``) are strictly excluded.

    Args:
        settings: Application settings with API keys and ports.

    Returns:
        List of LangChain tool objects ready for agent registration.
    """
    local_only = is_local_only_profile(settings)

    # Configure tools that need API keys or ports
    if not local_only:
        configure_search(api_key=settings.tavily_api_key)
        configure_weather(api_key=settings.openweather_api_key)
    configure_todo(db_path=settings.todos_db_path)
    if settings.wpf_internal_token:
        configure_screen(
            wpf_port=settings.wpf_internal_port, auth_token=settings.wpf_internal_token
        )
        configure_music(
            wpf_port=settings.wpf_internal_port, auth_token=settings.wpf_internal_token
        )
        configure_stats(
            wpf_port=settings.wpf_internal_port, auth_token=settings.wpf_internal_token
        )
    else:
        configure_screen(wpf_port=settings.wpf_internal_port)
        configure_music(wpf_port=settings.wpf_internal_port)
        configure_stats(wpf_port=settings.wpf_internal_port)

    tools: list[Any] = []
    if not local_only:
        tools.extend([search_web, get_weather])
    tools.extend(
        [
            manage_todo,
            read_screen,
            control_music,
            get_pet_stats,
            rag_retrieve,
            get_system_info,
            save_memory,
            update_user_block,
            retrieve_memory,
        ]
    )
    return tools
