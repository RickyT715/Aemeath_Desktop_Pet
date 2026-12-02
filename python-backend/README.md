# Aemeath Agent Sidecar (`python-backend`)

Optional local **FastAPI + LangGraph** cognitive sidecar for [Aemeath Desktop Pet](../README.md).

Core desktop assistant features (Command Center, V7 Unified Memory, local RAG v3, Daily Planner, Work PC Mode, and plug-and-play plugins) run natively in the `.NET 8 / WPF` host without Python. Enable this sidecar when you want the LangGraph ReAct agent loop, SQLite checkpointing, additional web/weather tools, or Python-side vision/STT routes.

## Quick Start

```powershell
py -3.11 -m venv .venv
.\.venv\Scripts\Activate.ps1
python -m pip install -e ".[dev]"
python -m aemeath_agent.main
```

## Validation

```powershell
ruff check .
pytest -v --cov=aemeath_agent
```

> Do not rely solely on `GET /health` to verify agent readiness: FastAPI can report healthy while the agent is in degraded mode without configured LLM credentials. Exercise `/agent/invoke` or the test suite as well.

## Security & Shared State

- All protected HTTP routes enforce ephemeral loopback **Bearer token authentication** when launched by the WPF host (`SidecarIntegrationService`).
- Memory tools (`save_memory`, `retrieve_memory`, `/memory/*`) share the single canonical SQLite database (`assistant.db`, Schema v7) via `AEMEATH_DATA_DIR`, enforcing L3 vault exclusion, L2 confirmation gating, and SHA-256 `content_hash` anti-relearn tombstones.
- Licensed under the [MIT License](../LICENSE). See [`../THIRD_PARTY_NOTICES.md`](../THIRD_PARTY_NOTICES.md) for third-party dependency licenses and fan-project IP notices.
