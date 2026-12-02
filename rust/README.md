# Aemeath Desktop Pet & Personal AI Assistant — Pure Rust Rewrite (`rust/`)

This Cargo workspace is a **100% pure-Rust rewrite** of both the `.NET 8 / WPF` desktop host (`src/AemeathDesktopPet/`) and the optional `Python FastAPI / LangGraph` cognitive sidecar (`python-backend/`), compiled into a single **~14.6 MB native Windows binary (`aemeath-rust.exe`)** with **zero `.NET` runtime, zero Python virtualenv, zero Node.js, and zero WebView2 dependencies**.

It maintains **byte-for-byte storage compatibility** with the existing `.NET` edition:
- Shared SQLite WAL database **`assistant.db` (Schema v7)** — all 20 regular tables, 2 FTS5 virtual tables (`memory_fts`, `knowledge_chunks_fts`), and 21 explicit indexes.
- Shared Windows DPAPI **`secrets.vault`** (`CurrentUser`, entropy `AemeathDesktopPet.SecretVault.v1`).
- Shared **`config.json`** (zero plaintext secrets) and machine-local **`device-profile.json`**.

## Workspace Layout (8 Crates)

| Crate | Responsibility |
|---|---|
| `aemeath-core` | Schema v7 SQLite WAL store, Windows DPAPI `secrets.vault`, `AppConfig`, `DeviceProfile`, domain models, verified portable backup |
| `aemeath-memory` | V7 Unified Memory: AES-256-GCM field encryption, MRL-512 / 256-dim SQ8 SIMD vector DB (`qwen3-embedding:0.6b` + offline `local-semantic-hash-v1`), 4-way RRF recall, L0–L3 Contextual Integrity Gate, Option B reversible cloud pseudonymizer, Option A confirmation queue (CaMeL taint guard + SimpleMem ISO dates + SHA-256 tombstones), MIRIX-2.0 L3 Vault, AutoDream + `MemScenes`, Legacy JSON migration, E2EE Cross-Device Sync |
| `aemeath-knowledge` | Local RAG v3 (allowlisted folder batch indexing, secret redaction, FTS5 CJK bigrams + SQ8 vectors + RRF + optional Qwen3 reranker, line citations), read-only `.ics`/`.eml`/`.mbox` connectors, KV-cache `ContextWindowManager` (`/compact`), `PersonaService`, `SkillEngineService` |
| `aemeath-runtime` | R0–R4 `PolicyEngine` & `CapabilityBroker` (approvals, diff preview, reversible `Undo` receipts), `DailyPlannerService` (EN/ZH NL reminders, timeline conflicts, focus blocks, 3 workflow recipes), Plug-and-Play plugins (`BuiltInActivityTrackerService`, `FeishuAssistantService` HMAC-SHA256 / Calendar v4, Pomodoro events), offline `LocalIntentRouter` & `/antigravity` handoff |
| `aemeath-ai` | Multi-provider LLM client (`ollama`, `claude`, `gemini`, `openai_compat`, `proxy`, offline fallback), native **ReAct Agent Loop** with all **11 native Rust tools** (replacing Python LangGraph), TTS (`gptsovits`, `local_tts`, `openaitts`, `elevenlabs`, `fishaudio`, `rodio` playback + barge-in), STT (`local_whisper`, `whisper`, `gemini`), Vision & dHash screen awareness |
| `aemeath-server` | Axum loopback HTTP+SSE server (constant-time Bearer auth, `/health`, `/v1/live`, `/v1/readiness`, `/agent/invoke`, `/agent/stream`, `/memory/*`, `/rag/*`, `/stt/transcribe`, `/vision/analyze`, `/internal/*`) + MCP JSON-RPC 2.0 `2024-11-05` Server (`--mcp-server`, 8 tools, strict L0 isolation) & SHA-256 schema pinning guard |
| `aemeath-engine` | 26-state Pet Behavior FSM, 60 FPS `PhysicsEngine`, pure-Rust GIF frame compositor (`AnimationEngine`), `ParticleSystem`, `PaperPlane`, `GlitchEffect`, 12-state `CatBehaviorEngine`, `TimeAwareness` |
| `aemeath-app` | Main desktop binary (`aemeath-rust.exe`): pure-Rust `eframe/egui` 6-tab Command Center + transparent always-on-top animated GIF Pet viewport + Windows system tray + Work PC Mode toggle + `--benchmark` & `--gui-self-test` |

## Build, Test & Run

From `rust/`:

```powershell
# Lint & formatting
cargo fmt --all -- --check
cargo clippy --workspace --all-targets -- -D warnings

# Run all unit, integration, MCP stdio, HTTP+SSE, and live GUI E2E tests
cargo test --workspace

# Build optimized Release single binary (~14.6 MB)
cargo build --release --bin aemeath-rust

# Launch desktop GUI (Home Mode or Work PC Mode)
.\target\release\aemeath-rust.exe
.\target\release\aemeath-rust.exe --work-mode

# Headless modes
.\target\release\aemeath-rust.exe --mcp-server
.\target\release\aemeath-rust.exe --server-only --port 18900
.\target\release\aemeath-rust.exe --benchmark
.\target\release\aemeath-rust.exe --gui-self-test
```
