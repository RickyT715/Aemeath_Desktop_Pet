"""Security, auth, readiness, config-sync, and real checkpointer tests."""

from pathlib import Path

import pytest
from fastapi.testclient import TestClient

from aemeath_agent.agent.checkpointer import close_checkpointer, create_checkpointer
from aemeath_agent.api.routes_agent import set_agent
from aemeath_agent.config import get_settings, reset_settings
from aemeath_agent.main import create_app


@pytest.fixture
def authed_client(monkeypatch: pytest.MonkeyPatch, tmp_path: Path):
    monkeypatch.setenv("AEMEATH_AUTH_TOKEN", "test-ephemeral-token-256bit")
    monkeypatch.setenv("AEMEATH_DATA_DIR", str(tmp_path))
    reset_settings()
    set_agent(None, init_error="test degraded")
    app = create_app()
    app.router.lifespan_context = None  # type: ignore[assignment]
    client = TestClient(app, raise_server_exceptions=False)
    yield client
    monkeypatch.delenv("AEMEATH_AUTH_TOKEN", raising=False)
    reset_settings()


def test_live_probe_is_unauthenticated_while_readiness_requires_token(authed_client: TestClient):
    live = authed_client.get("/v1/live")
    assert live.status_code == 200
    assert live.json()["status"] == "live"

    unauth_ready = authed_client.get("/v1/readiness")
    assert unauth_ready.status_code == 401

    wrong_ready = authed_client.get(
        "/v1/readiness", headers={"Authorization": "Bearer wrong-token"}
    )
    assert wrong_ready.status_code == 401

    authed_ready = authed_client.get(
        "/v1/readiness", headers={"Authorization": "Bearer test-ephemeral-token-256bit"}
    )
    assert authed_ready.status_code == 200
    payload = authed_ready.json()
    assert payload["agent_ready"] is False
    assert payload["status"] == "degraded"


def test_protected_routes_reject_unauthenticated_requests(authed_client: TestClient):
    for method, path, body in [
        ("POST", "/agent/invoke", {"message": "hi"}),
        ("POST", "/config/sync", {"ai_provider": "gemini"}),
        ("POST", "/rag/ingest", {"path": "C:/Windows/win.ini"}),
        ("GET", "/memory/status", None),
        ("POST", "/v1/runtime/shutdown", None),
    ]:
        resp = authed_client.request(method, path, json=body)
        assert resp.status_code == 401, f"{method} {path} should require bearer auth"


def test_rag_ingest_blocks_path_traversal_and_outside_roots(
    authed_client: TestClient, tmp_path: Path
):
    headers = {"Authorization": "Bearer test-ephemeral-token-256bit"}

    traversal = authed_client.post(
        "/rag/ingest",
        headers=headers,
        json={"path": str(tmp_path / ".." / "secret.txt")},
    )
    assert traversal.status_code == 403

    outside = authed_client.post(
        "/rag/ingest",
        headers=headers,
        json={"path": str(tmp_path.parent / "outside.txt")},
    )
    assert outside.status_code == 403


def test_config_sync_persists_in_singleton_settings(authed_client: TestClient):
    headers = {"Authorization": "Bearer test-ephemeral-token-256bit"}
    resp = authed_client.post(
        "/config/sync",
        headers=headers,
        json={"ai_provider": "gemini", "vision_provider": "ollama"},
    )
    assert resp.status_code == 200
    assert get_settings().ai_provider == "gemini"
    assert get_settings().vision_provider == "ollama"


async def test_real_async_sqlite_checkpointer_setup_and_close(tmp_path: Path):
    db_file = tmp_path / "checkpoints.db"
    saver = await create_checkpointer(str(db_file))
    try:
        assert saver is not None
        assert db_file.exists()
    finally:
        await close_checkpointer()
