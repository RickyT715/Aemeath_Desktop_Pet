"""LangGraph agent factory — creates the Aemeath ReAct agent."""

import ipaddress
import logging
import os
from typing import Any
from urllib.parse import urlsplit

from langchain_core.messages import SystemMessage
from langgraph.checkpoint.base import BaseCheckpointSaver
from langgraph.checkpoint.memory import InMemorySaver
from langgraph.prebuilt import create_react_agent

from aemeath_agent.agent.checkpointer import create_checkpointer
from aemeath_agent.agent.memory_store import get_memory_store
from aemeath_agent.agent.prompts import build_system_prompt
from aemeath_agent.config import Settings

logger = logging.getLogger(__name__)


def is_loopback_url(url: str) -> bool:
    """Return True iff url is an http(s) URL targeting localhost, 127.0.0.0/8, or ::1."""
    raw = (url or "").strip()
    if not raw:
        return False
    try:
        parsed = urlsplit(raw)
    except ValueError:
        return False
    if parsed.scheme.lower() not in {"http", "https"}:
        return False
    if parsed.username is not None or parsed.password is not None:
        return False
    host = parsed.hostname
    if not host:
        return False
    normalized = host.strip().lower().rstrip(".")
    if normalized == "localhost":
        return True
    try:
        addr = ipaddress.ip_address(normalized)
    except ValueError:
        return False
    if isinstance(addr, ipaddress.IPv6Address) and addr.ipv4_mapped is not None:
        return addr.ipv4_mapped.is_loopback
    return addr.is_loopback


def _export_provider_env(settings: Settings) -> None:
    """Propagate AEMEATH_* credentials into standard provider environment variables."""
    if settings.anthropic_api_key:
        os.environ["ANTHROPIC_API_KEY"] = settings.anthropic_api_key
    if settings.google_api_key:
        os.environ["GOOGLE_API_KEY"] = settings.google_api_key
    if settings.openai_api_key:
        os.environ["OPENAI_API_KEY"] = settings.openai_api_key


def _build_ollama_chat_model(base_url: str, model_name: str) -> Any:
    """Instantiate a real local tool-calling Ollama chat model; refuse non-loopback or missing."""
    clean_url = (base_url or "").strip().rstrip("/")
    if not is_loopback_url(clean_url):
        raise ValueError(
            f"Refusing non-loopback Ollama base URL '{clean_url}'; "
            "local Ollama provider requires localhost, 127.0.0.0/8, or ::1."
        )

    clean_model = (model_name or "").strip() or "qwen2.5:7b"

    try:
        from langchain_ollama import ChatOllama

        return ChatOllama(
            model=clean_model,
            base_url=clean_url,
            client_kwargs={"follow_redirects": False},
        )
    except ImportError:
        pass

    try:
        import httpx
        from langchain_openai import ChatOpenAI

        return ChatOpenAI(
            model=clean_model,
            base_url=f"{clean_url}/v1",
            api_key="ollama",
            http_client=httpx.Client(follow_redirects=False),
            http_async_client=httpx.AsyncClient(follow_redirects=False),
        )
    except ImportError:
        pass

    raise RuntimeError(
        "Ollama chat provider requested, but no tool-calling Ollama client "
        "(langchain-ollama or langchain-openai) is installed; refusing cloud fallback."
    )


def _get_model_string(settings: Settings) -> str:
    """Return the LangGraph model string based on configured provider."""
    provider = (settings.ai_provider or "").strip().lower()
    if provider == "ollama":
        base_url = (settings.ollama_chat_base_url or "").strip().rstrip("/")
        if not is_loopback_url(base_url):
            raise ValueError(
                f"Refusing non-loopback Ollama base URL '{base_url}'; "
                "local Ollama provider requires localhost, 127.0.0.0/8, or ::1."
            )
        os.environ.pop("ANTHROPIC_BASE_URL", None)
        model_name = (settings.ollama_chat_model or "").strip() or "qwen2.5:7b"
        return f"ollama:{model_name}"
    if provider == "gemini":
        return "google_genai:gemini-2.0-flash"
    if provider == "proxy":
        os.environ["ANTHROPIC_BASE_URL"] = f"{settings.proxy_base_url.rstrip('/')}/v1"
        return "anthropic:claude-sonnet-4-5-20250929"
    os.environ.pop("ANTHROPIC_BASE_URL", None)
    return "anthropic:claude-sonnet-4-20250514"


def _build_model(settings: Settings) -> tuple[Any, str, str]:
    """Build the model (instance or model string) and return (model, provider, llm_base_url)."""
    provider = (settings.ai_provider or "").strip().lower()
    if provider == "ollama":
        os.environ.pop("ANTHROPIC_BASE_URL", None)
        base_url = (settings.ollama_chat_base_url or "").strip().rstrip("/")
        model_name = (settings.ollama_chat_model or "").strip() or "qwen2.5:7b"
        chat_model = _build_ollama_chat_model(base_url, model_name)
        return chat_model, "ollama", base_url
    if provider == "gemini":
        return _get_model_string(settings), "gemini", ""
    if provider == "proxy":
        proxy_base = (settings.proxy_base_url or "").strip().rstrip("/")
        return _get_model_string(settings), "proxy", proxy_base
    return _get_model_string(settings), "claude", ""


def create_incognito_agent(agent: Any) -> Any:
    """Create a sibling graph compiled with an ephemeral in-memory checkpointer."""
    if agent is None:
        return None
    checkpointer = getattr(agent, "checkpointer", None)
    if isinstance(checkpointer, BaseCheckpointSaver) and callable(getattr(agent, "copy", None)):
        return agent.copy(update={"checkpointer": InMemorySaver()})
    return None


def _make_dynamic_prompt(settings: Settings) -> Any:
    """Build a per-turn LangGraph prompt callable honoring live incognito/work_mode/profile.

    Evaluating ``build_system_prompt`` dynamically per turn guarantees persistent
    ``user_block`` is NEVER baked into a shared compiled graph and leaked across
    ``/incognito`` or Work Mode requests.
    """

    def _prompt_for_state(state: dict[str, Any]) -> list[Any]:
        raw_ctx = state.get("context") if isinstance(state, dict) else None
        prompt_ctx: dict[str, Any] = dict(raw_ctx) if isinstance(raw_ctx, dict) else {}
        if "execution_profile" not in prompt_ctx:
            prompt_ctx["execution_profile"] = getattr(settings, "execution_profile", "hybrid")
        if getattr(settings, "work_mode", False) and not prompt_ctx.get("is_work_mode"):
            prompt_ctx["is_work_mode"] = True
        system_prompt = build_system_prompt(prompt_ctx)
        messages = list(state.get("messages", [])) if isinstance(state, dict) else []
        return [SystemMessage(content=system_prompt), *messages]

    return _prompt_for_state


async def create_aemeath_agent(settings: Settings) -> Any:
    """Create and return a fully configured LangGraph ReAct agent."""
    from aemeath_agent.tools import (
        REMOTE_EGRESS_TOOL_NAMES,
        get_all_tools,
        is_local_only_profile,
    )

    _export_provider_env(settings)
    model, effective_provider, llm_base_url = _build_model(settings)
    local_only = is_local_only_profile(settings)
    logger.info(
        "Creating agent [provider=%s model=%s base_url=%s local_only=%s]",
        effective_provider,
        model if isinstance(model, str) else type(model).__name__,
        llm_base_url or "<default>",
        local_only,
    )

    checkpointer = await create_checkpointer(settings.agent_db_path)
    store = get_memory_store()
    tools = get_all_tools(settings)
    if local_only:
        tools = [
            t for t in tools if getattr(t, "name", "") not in REMOTE_EGRESS_TOOL_NAMES
        ]
    dynamic_prompt = _make_dynamic_prompt(settings)

    agent = create_react_agent(
        model,
        tools=tools,
        prompt=dynamic_prompt,
        checkpointer=checkpointer,
        store=store,
    )
    try:
        agent._aemeath_provider = effective_provider
        agent._aemeath_llm_base_url = llm_base_url
        agent._aemeath_checkpoint_db_path = settings.agent_db_path
        agent._aemeath_execution_profile = getattr(settings, "execution_profile", "hybrid")
    except (AttributeError, TypeError):
        pass

    logger.info("Agent created with %d tools [provider=%s]", len(tools), effective_provider)
    return agent
