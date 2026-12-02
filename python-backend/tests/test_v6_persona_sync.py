"""Tests for V6 unified persona synchronization into the Python sidecar."""

from fastapi.testclient import TestClient

from aemeath_agent.agent.prompts import CHARACTER_PROMPT, build_system_prompt
from aemeath_agent.config import get_settings, reset_settings
from aemeath_agent.main import app


def test_config_sync_updates_unified_persona_prompt() -> None:
    """Syncing persona_prompt via /config/sync overrides build_system_prompt cleanly."""
    reset_settings()
    settings = get_settings()
    settings.auth_token = ""

    custom_persona = "You are Aemeath Work Focus, concise and schedule-oriented."
    client = TestClient(app)

    try:
        resp = client.post("/config/sync", json={"persona_prompt": custom_persona})
        assert resp.status_code == 200
        body = resp.json()
        assert body["status"] == "ok"
        assert "persona_prompt" in body["updated"]

        prompt = build_system_prompt({"mood": 80, "energy": 70, "affection": 60})
        assert custom_persona in prompt
        assert "Startorch Academy" not in prompt

        # Clearing persona_prompt restores the default CHARACTER_PROMPT
        resp_clear = client.post("/config/sync", json={"persona_prompt": ""})
        assert resp_clear.status_code == 200
        default_prompt = build_system_prompt({"mood": 80})
        assert CHARACTER_PROMPT in default_prompt
    finally:
        reset_settings()
