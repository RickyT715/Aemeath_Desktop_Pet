"""Application configuration via environment variables and .env file."""

import os
from pathlib import Path

from pydantic import Field
from pydantic_settings import BaseSettings, SettingsConfigDict


def _resolve_data_dir() -> Path:
    explicit = os.environ.get("AEMEATH_DATA_DIR", "").strip()
    if explicit:
        return Path(explicit).expanduser().resolve()
    local_app_data = os.environ.get("LOCALAPPDATA", "").strip()
    if local_app_data:
        return Path(local_app_data) / "AemeathDesktopPet"
    return Path.home() / ".aemeath"


def _default_agent_db_path() -> str:
    return str(_resolve_data_dir() / "agent_state_v2.db")


def _default_chromadb_path() -> str:
    return str(_resolve_data_dir() / "chromadb")


def _default_todos_db_path() -> str:
    return str(_resolve_data_dir() / "todos.db")


class Settings(BaseSettings):
    """Backend configuration loaded from environment variables and .env file."""

    model_config = SettingsConfigDict(
        env_file=".env",
        env_file_encoding="utf-8",
        env_prefix="AEMEATH_",
        extra="ignore",
    )

    # AI provider: "claude", "gemini", "proxy", or "ollama"
    ai_provider: str = "claude"

    # Execution profile: "local_only", "hybrid", or "cloud"
    execution_profile: str = "hybrid"

    # Work mode isolation flag (when true, suppresses persistent personal user_block injection)
    work_mode: bool = False

    # API keys
    anthropic_api_key: str = ""
    google_api_key: str = ""
    openai_api_key: str = ""
    tavily_api_key: str = ""
    openweather_api_key: str = ""

    # Per-launch shared secret issued by the WPF host (empty disables auth in isolated unit tests)
    auth_token: str = ""

    # WPF internal API (ephemeral authenticated loopback bridge)
    wpf_internal_port: int = 18901
    wpf_internal_token: str = ""

    # Isolated data root and persistence paths
    data_dir: str = Field(default_factory=lambda: str(_resolve_data_dir()))
    agent_db_path: str = Field(default_factory=_default_agent_db_path)
    chromadb_path: str = Field(default_factory=_default_chromadb_path)
    todos_db_path: str = Field(default_factory=_default_todos_db_path)

    # Comma-separated directories allowed for RAG ingestion (defaults to data_dir)
    allowed_rag_roots: str = ""

    # Embedding model: "gemini" or "local"
    embedding_model: str = "gemini"

    # Vision provider: "gemini", "claude", "ollama", "hybrid"
    vision_provider: str = "gemini"

    # Ollama settings (vision + local chat agent)
    ollama_base_url: str = "http://localhost:11434"
    ollama_model_name: str = "llava"
    ollama_chat_base_url: str = "http://localhost:11434"
    ollama_chat_model: str = "qwen2.5:7b"

    # Proxy settings (claude-code-proxy)
    proxy_base_url: str = "http://localhost:42069"

    # Unified persona synced from WPF host (overrides default CHARACTER_PROMPT when non-empty)
    persona_prompt: str = ""

    # Server
    host: str = "127.0.0.1"
    port: int = 18900


_cached_settings: Settings | None = None


def get_settings() -> Settings:
    """Return the runtime singleton Settings instance."""
    global _cached_settings
    if _cached_settings is None:
        _cached_settings = Settings()
    return _cached_settings


def reset_settings() -> Settings:
    """Reload Settings from the current environment (primarily for tests)."""
    global _cached_settings
    _cached_settings = Settings()
    return _cached_settings
