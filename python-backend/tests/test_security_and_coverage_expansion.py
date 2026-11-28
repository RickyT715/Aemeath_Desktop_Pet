"""Expanded security, runtime-bug regression, and coverage tests for python-backend."""

import base64
import json
from pathlib import Path
from unittest.mock import AsyncMock, MagicMock, patch

import httpx
import pytest
from fastapi.testclient import TestClient

from aemeath_agent.config import Settings, get_settings
from aemeath_agent.main import create_app, set_active_server


def _authed_headers(token: str = "test-secret-token") -> dict[str, str]:
    return {"Authorization": f"Bearer {token}"}


# ---------------------------------------------------------------------------
# 1. RAG path-boundary, glob_pattern traversal & route coverage
# ---------------------------------------------------------------------------


def test_rag_glob_pattern_traversal_rejected_403(tmp_path: Path):
    settings = get_settings()
    orig = (settings.data_dir, settings.allowed_rag_roots, settings.auth_token)
    settings.data_dir = str(tmp_path)
    settings.allowed_rag_roots = ""
    settings.auth_token = "tok-rag"

    try:
        app = create_app()
        client = TestClient(app)
        resp = client.post(
            "/rag/ingest",
            headers=_authed_headers("tok-rag"),
            json={
                "path": str(tmp_path),
                "is_directory": True,
                "glob_pattern": "../*.toml",
            },
        )
        assert resp.status_code == 403
        assert "traversal" in resp.json()["detail"].lower()
    finally:
        settings.data_dir, settings.allowed_rag_roots, settings.auth_token = orig


def test_rag_ingest_query_and_status_endpoints(tmp_path: Path):
    sample = tmp_path / "notes.md"
    sample.write_text("Aemeath local RAG test document", encoding="utf-8")

    settings = get_settings()
    orig = (settings.data_dir, settings.allowed_rag_roots, settings.auth_token)
    settings.data_dir = str(tmp_path)
    settings.allowed_rag_roots = ""
    settings.auth_token = "tok-rag2"

    try:
        app = create_app()
        client = TestClient(app)

        with (
            patch(
                "aemeath_agent.rag.ingestion.ingest_documents",
                new_callable=AsyncMock,
                return_value=3,
            ),
            patch("aemeath_agent.rag.retriever.reset_retriever"),
        ):
            r_file = client.post(
                "/rag/ingest",
                headers=_authed_headers("tok-rag2"),
                json={"path": str(sample), "is_directory": False},
            )
            assert r_file.status_code == 200
            assert r_file.json()["documents_ingested"] == "3"

        mock_doc = MagicMock(
            page_content="Chunk text",
            metadata={"source": "notes.md", "score": 0.91},
        )
        mock_retriever = MagicMock()
        mock_retriever.ainvoke = AsyncMock(return_value=[mock_doc])
        with patch("aemeath_agent.rag.retriever.get_retriever", return_value=mock_retriever):
            r_query = client.post(
                "/rag/query",
                headers=_authed_headers("tok-rag2"),
                json={"query": "Aemeath", "top_k": 3},
            )
            assert r_query.status_code == 200
            assert r_query.json()["status"] == "ok"
            assert len(r_query.json()["results"]) == 1

        mock_vs = MagicMock()
        mock_vs._collection.count.return_value = 7
        mock_vs._collection.name = "aemeath_docs"
        with patch("aemeath_agent.rag.vectorstore.get_vectorstore", return_value=mock_vs):
            r_status = client.get("/rag/status", headers=_authed_headers("tok-rag2"))
            assert r_status.status_code == 200
            body = r_status.json()
            assert body["initialized"] is True
            assert body["document_count"] == 7
    finally:
        settings.data_dir, settings.allowed_rag_roots, settings.auth_token = orig


# ---------------------------------------------------------------------------
# 2. Memory Vectorstore coverage
# ---------------------------------------------------------------------------


def test_memory_vectorstore_init_caching_and_reset(tmp_path: Path):
    import aemeath_agent.rag.memory_vectorstore as mvs

    mvs.reset_memory_vectorstore()
    fake_settings = Settings(  # type: ignore[call-arg]
        _env_file=None,
        google_api_key="",
        data_dir=str(tmp_path),
    )

    fake_chroma = MagicMock()
    with (
        patch(
            "aemeath_agent.rag.memory_vectorstore.get_settings",
            return_value=fake_settings,
        ),
        patch(
            "aemeath_agent.rag.memory_vectorstore._create_embeddings",
            return_value=MagicMock(),
        ),
        patch("aemeath_agent.rag.memory_vectorstore.Chroma", return_value=fake_chroma),
    ):
        vs1 = mvs.get_memory_vectorstore()
        vs2 = mvs.get_memory_vectorstore()
        assert vs1 is fake_chroma
        assert vs2 is vs1
        assert Path(fake_settings.chromadb_path).exists()

    mvs.reset_memory_vectorstore()
    with (
        patch(
            "aemeath_agent.rag.memory_vectorstore.get_settings",
            return_value=fake_settings,
        ),
        patch(
            "aemeath_agent.rag.memory_vectorstore._create_embeddings",
            side_effect=RuntimeError("no embeddings"),
        ),
    ):
        assert mvs.get_memory_vectorstore() is None
    mvs.reset_memory_vectorstore()


# ---------------------------------------------------------------------------
# 3. STT & Vision routes + header auth (zero ?key= leak) + zero temp files
# ---------------------------------------------------------------------------


def test_stt_and_vision_routes_and_auth():
    settings = get_settings()
    orig = (
        settings.auth_token,
        settings.openai_api_key,
        settings.google_api_key,
        settings.anthropic_api_key,
    )
    settings.auth_token = "tok-media"
    settings.openai_api_key = "sk-test"
    settings.google_api_key = "AIza-test"
    settings.anthropic_api_key = "sk-ant-test"

    try:
        app = create_app()
        client = TestClient(app)

        b64_wav = base64.b64encode(b"RIFF0000WAVEfmt ").decode()
        with patch(
            "aemeath_agent.stt.whisper_provider.transcribe_whisper",
            new_callable=AsyncMock,
            return_value="hello world",
        ):
            r_stt = client.post(
                "/stt/transcribe",
                headers=_authed_headers("tok-media"),
                json={"audio_base64": b64_wav, "provider": "whisper", "language": "en"},
            )
            assert r_stt.status_code == 200
            assert r_stt.json()["text"] == "hello world"

        b64_png = base64.b64encode(b"\x89PNG\r\n\x1a\n1234").decode()
        with patch(
            "aemeath_agent.vision.analyzer.analyze",
            new_callable=AsyncMock,
            return_value="IDE window visible",
        ):
            r_vis = client.post(
                "/vision/analyze",
                headers=_authed_headers("tok-media"),
                json={"image_base64": b64_png, "prompt": "What is shown?", "provider": "gemini"},
            )
            assert r_vis.status_code == 200
            assert r_vis.json()["analysis"] == "IDE window visible"
    finally:
        (
            settings.auth_token,
            settings.openai_api_key,
            settings.google_api_key,
            settings.anthropic_api_key,
        ) = orig


@pytest.mark.asyncio
async def test_gemini_providers_use_header_not_query_param_and_claude_detects_png():
    from aemeath_agent.stt.gemini_provider import transcribe_gemini
    from aemeath_agent.vision.claude_vision import analyze_claude
    from aemeath_agent.vision.gemini_vision import analyze_gemini
    from aemeath_agent.vision.hybrid_vision import analyze_hybrid

    captured_calls: list[dict] = []

    async def fake_post(self, url, **kwargs):
        captured_calls.append({"url": url, "kwargs": kwargs})
        resp = MagicMock(spec=httpx.Response)
        resp.raise_for_status = MagicMock()
        if "anthropic" in url:
            resp.json.return_value = {"content": [{"text": "claude-ok"}]}
        else:
            resp.json.return_value = {
                "candidates": [{"content": {"parts": [{"text": "gemini-ok"}]}}]
            }
        return resp

    png_b64 = base64.b64encode(b"\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR").decode()
    with patch.object(httpx.AsyncClient, "post", new=fake_post):
        assert await transcribe_gemini(png_b64, api_key="secret-g-key") == "gemini-ok"
        assert await analyze_gemini(png_b64, "desc", api_key="secret-g-key") == "gemini-ok"
        assert await analyze_claude(png_b64, "desc", api_key="secret-c-key") == "claude-ok"

    # Zero ?key= query params on Gemini calls; secret strictly in x-goog-api-key header
    assert "params" not in captured_calls[0]["kwargs"]
    assert captured_calls[0]["kwargs"]["headers"]["x-goog-api-key"] == "secret-g-key"
    assert captured_calls[1]["kwargs"]["headers"]["x-goog-api-key"] == "secret-g-key"
    # Claude detected PNG media_type automatically
    claude_src = captured_calls[2]["kwargs"]["json"]["messages"][0]["content"][0]["source"]
    assert claude_src["media_type"] == "image/png"

    # Hybrid vision falls back cleanly to local Ollama text when cloud step errors
    s = Settings(_env_file=None, ai_provider="gemini", google_api_key="g-key")  # type: ignore[call-arg]
    with (
        patch(
            "aemeath_agent.vision.hybrid_vision.analyze_ollama",
            new_callable=AsyncMock,
            return_value="local-desc",
        ),
        patch(
            "aemeath_agent.vision.hybrid_vision._cloud_gemini",
            new_callable=AsyncMock,
            side_effect=RuntimeError("boom"),
        ),
    ):
        assert await analyze_hybrid(png_b64, "summarize", s) == "local-desc"


# ---------------------------------------------------------------------------
# 4. Graceful shutdown, AEMEATH_DATA_DIR isolation, content blocks & weather
# ---------------------------------------------------------------------------


def test_runtime_shutdown_sets_server_should_exit_cleanly():
    settings = get_settings()
    orig_tok = settings.auth_token
    settings.auth_token = "tok-stop"
    fake_server = MagicMock()
    fake_server.should_exit = False
    set_active_server(fake_server)

    try:
        app = create_app()
        client = TestClient(app)
        resp = client.post("/v1/runtime/shutdown", headers=_authed_headers("tok-stop"))
        assert resp.status_code == 200
        assert resp.json()["status"] == "shutting_down"
    finally:
        set_active_server(None)
        settings.auth_token = orig_tok


def test_memory_store_honors_aemeath_data_dir_and_atomic_write(tmp_path: Path, monkeypatch):
    from aemeath_agent.agent.memory_store import JsonPersistentStore, _default_memory_dir

    monkeypatch.setenv("AEMEATH_DATA_DIR", str(tmp_path))
    assert _default_memory_dir() == tmp_path

    store = JsonPersistentStore()
    store.put(("memory", "facts"), "k1", {"content": "isolated fact"})
    assert (tmp_path / "memory_store.json").exists()
    assert not list(tmp_path.glob("*.tmp"))


def test_extract_text_content_flattens_anthropic_blocks():
    from aemeath_agent.api.routes_agent import _extract_text_content

    blocks = [{"type": "text", "text": "Hello "}, {"type": "text", "text": "Aemeath!"}]
    assert _extract_text_content(blocks) == "Hello Aemeath!"


def test_weather_imperial_uses_mph_and_redacts_key():
    from aemeath_agent.tools.weather import configure, get_weather

    configure("test-weather-secret-key")
    mock_resp = MagicMock()
    mock_resp.raise_for_status = MagicMock()
    mock_resp.json.return_value = {
        "name": "Seattle",
        "weather": [{"description": "cloudy"}],
        "main": {"temp": 55, "feels_like": 52, "humidity": 70},
        "wind": {"speed": 8.5},
    }
    with patch("httpx.get", return_value=mock_resp):
        result = json.loads(get_weather.invoke({"location": "Seattle", "units": "imperial"}))
        assert result["status"] == "success"
        assert result["data"]["wind_speed"] == "8.5 mph"
        assert result["data"]["temperature"] == "55°F"

    with patch("httpx.get", side_effect=RuntimeError("failed with test-weather-secret-key")):
        err = json.loads(get_weather.invoke({"location": "Seattle", "units": "metric"}))
        assert err["status"] == "error"
        assert "test-weather-secret-key" not in err["message"]
        assert "[REDACTED]" in err["message"]

    configure("")
