# Aemeath Desktop Pet & Personal AI Assistant

[![CI](https://github.com/RickyT715/Aemeath_Desktop_Pet/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/RickyT715/Aemeath_Desktop_Pet/actions/workflows/ci.yml)
[![Security & Supply Chain](https://github.com/RickyT715/Aemeath_Desktop_Pet/actions/workflows/security.yml/badge.svg?branch=main)](https://github.com/RickyT715/Aemeath_Desktop_Pet/actions/workflows/security.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4.svg)](https://dotnet.microsoft.com/download/dotnet/8.0)
[![Python 3.11+](https://img.shields.io/badge/Python-3.11%2B-3776AB.svg)](python-backend/pyproject.toml)

English | [中文](README_CN.md)

Aemeath is a Windows-first, local-first personal AI assistant and animated desktop companion built with **.NET 8 / WPF** and an optional **FastAPI / LangGraph** Python sidecar. It combines an always-on-top interactive pet (toggleable off for **Work PC Mode**), a 6-tab **Command Center**, a **V7 Unified Vector & Privacy-Aware Memory System** (`L0–L3` Contextual Integrity + AES-256-GCM + reversible cloud pseudonymization), local offline RAG v3, an AI Daily Schedule Planner, plug-and-play device plugins (Feishu Assistant, Built-In Activity Tracker, Pomodoro), AES-256-GCM Cross-Device Sync, Antigravity handoff, and multi-provider voice/TTS.

Core assistant capabilities — daily briefs, natural-language reminders, local knowledge base search, unified V7 memory, approval-gated actions, and offline responses — work **100% locally without Python or any cloud API key**.

> **Visual Architecture Guide (PDF)**: For an illustrated 6-page walkthrough of the V7 memory architecture, embedded vector DB, 4-way RRF recall, L0–L3 privacy matrix, Option A preference writing, and Option B reversible cloud pseudonymization, see **[`docs/Aemeath_V7_Memory_System_Guide.pdf`](docs/Aemeath_V7_Memory_System_Guide.pdf)**.

## Table of Contents

- [Highlights](#highlights)
- [Quick Start](#quick-start)
- [Using Aemeath](#using-aemeath)
- [V7 Unified Vector & Privacy-Aware Memory System](#v7-unified-vector--privacy-aware-memory-system)
- [Architecture](#architecture)
- [Features & Plug-and-Play Plugins](#features--plug-and-play-plugins)
- [Python AI Sidecar & MCP](#python-ai-sidecar--mcp)
- [Data Storage, Privacy & Security](#data-storage-privacy--security)
- [Project Layout](#project-layout)
- [Testing & CI/CD](#testing--cicd)
- [Current Boundaries](#current-boundaries)
- [Design Documents](#design-documents)
- [Contributing, License & IP Disclaimer](#contributing-license--ip-disclaimer)

## Highlights

| Area | Implemented Capability |
|---|---|
| **V7 Memory System** | Single-track SQLite `assistant.db` (Schema v7), one-time automatic migration of legacy JSON files, embedded vector DB (`qwen3-embedding:0.6b` MRL-512 SQ8 SIMD + offline bilingual semantic hash), 4-way RRF recall, `L0–L3` privacy tiers, AES-256-GCM at rest, **Option B** reversible cloud pseudonymization, **Option A** L2 confirmation queue, MIRIX-2.0 **L3 Knowledge Vault**, AutoDream consolidation & `MemScene` synthesis |
| **Command Center (6 Tabs)** | `Today` (brief, reminders, AI Daily Planner, Feishu sync), `Conversation` (multi-thread SQLite history, KV-cache context budget, `/compact`, Antigravity handoff, push-to-talk voice), `Knowledge & Feeds` (local RAG v3 + read-only `.ics`/`.eml`/`.mbox`), `Tasks & Approvals` (R0–R4 policy broker, diff preview, undo receipts, proactive automations), `Memory Center` (tier selector, L2 proposals, L3 Vault, `MEMORY.md` export), `Privacy & Diagnostics` |
| **Work PC Mode & Unified Persona** | Single persona source (`PersonaService`) across Pet Chat, Command Center, Screen Awareness, and Python sidecar; 1-click **Work Mode (Pet-Off)** disables pet overlay, screen capture, activity tracker, and proactive chatter while keeping calendar, planner, reminders, and Feishu assistant active |
| **Plug-and-Play Plugin System** | Per-device plugin toggles stored in machine-local `device-profile.json` (`builtin.activity_tracker`, `plugin.feishu_assistant`, `plugin.pomodoro_pipe`, companion launchers) so Home PC and Work PC run different plugin sets |
| **Local Knowledge Base (RAG v3)** | Allowlisted folder watching with FTS5 (CJK bigrams) + `Qwen3-Embedding-0.6B` SQ8 + RRF + `Qwen3-Reranker-0.6B` + line-range citations and automatic secret redaction |
| **Cross-Device Sync** | Vendor-neutral per-device JSONL sync over OneDrive / iCloud / Syncthing / NAS with optional **PBKDF2 + AES-256-GCM E2EE**, cross-device L2 re-encryption across distinct DPAPI keys, Tombstone-Wins merge, and strict L3 Vault exclusion |
| **Security & Egress Control** | `LocalOnly` / `Hybrid` / `Cloud` execution profiles, **Windows DPAPI `secrets.vault`** (zero plaintext keys in `config.json`), `<untrusted_data>` quarantine & CaMeL taint guard, authenticated loopback Bearer tokens |

## Quick Start

### Prerequisites

- Windows 10 or 11
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- Optional: [Ollama](https://ollama.com/) (`qwen3-embedding:0.6b` / `qwen3-reranker:0.6b` / local chat model) for fully local neural embeddings and local LLM chat
- Optional: Python 3.11+ only if enabling the FastAPI / LangGraph sidecar

### Run the WPF Application

```powershell
git clone https://github.com/RickyT715/Aemeath_Desktop_Pet.git
cd Aemeath_Desktop_Pet
.\run.bat
```

Or run directly with the .NET CLI:

```powershell
dotnet run --project src/AemeathDesktopPet
```

On first launch, Aemeath initializes `%LOCALAPPDATA%\AemeathDesktopPet\assistant.db` (Schema v7), Windows DPAPI `secrets.vault`, `config.json`, and `device-profile.json`. Any legacy pre-V7 JSON memory files are automatically migrated once and safely backed up as `*.migrated.bak`.

### Optional: Set Up the Python AI Sidecar

```powershell
cd python-backend
py -3.11 -m venv .venv
.\.venv\Scripts\Activate.ps1
python -m pip install -e ".[dev]"
python -m aemeath_agent.main
```

`pyproject.toml` includes `langgraph-checkpoint-sqlite`. When started by the WPF host (`SidecarIntegrationService`), both loopback HTTP bridges exchange ephemeral **Bearer authentication tokens**, and the sidecar shares the same canonical `assistant.db` via `AEMEATH_DATA_DIR`.

> Do not rely on `/health` alone to verify sidecar agent readiness: FastAPI can report healthy in degraded mode if no LLM credentials are configured. Exercise `/agent/invoke` or the Python test suite as well.

## Using Aemeath

- **Command Center**: Open from the tray icon, pet context menu, or quick input (`Ctrl+Shift+A` / tray shortcut).
- **Natural-language commands**:
  - Reminders: `"remind me in 20m to stretch"`, `"每天早上9点提醒我写日报"`
  - Daily Brief & AI Planner: `"daily brief"`, `"规划今天的日程"`
  - Explicit Memory: `"remember that I prefer dark mode"`, `"记住我对花生严重过敏"`, `"forget peanut allergy"`
  - Reversible Actions (queued to **Tasks & Approvals**): `"save note Title: content"`, `"draft email to ... subject ... body ..."`, `"发飞书消息 ..."`
  - Context Control: `"/compact"` (non-destructive anchored compaction), `"/antigravity <prompt>"` (packaged context handoff)
- **Desktop Pet Interactions** (when Desktop Pet overlay is enabled): Click to interact, hover 2s for happy reaction, drag to reposition, double-click to chat, right-click for menu, or switch to **Work Mode (Pet-Off)** from Settings/tray on work PCs.

## V7 Unified Vector & Privacy-Aware Memory System

> Full illustrated guide with architecture diagrams, Schema v7 ERD, and worked Option A / Option B flows: **[`docs/Aemeath_V7_Memory_System_Guide.pdf`](docs/Aemeath_V7_Memory_System_Guide.pdf)**

All memory entry points — Command Center, Pet Chat (`MemoryBridgeService`), Antigravity handoff, Cross-Device Sync, and the Python sidecar (`save_memory.py` / `retrieve_memory.py` / `/memory/*`) — now operate on a **single canonical SQLite WAL database (`assistant.db`, Schema v7)**:

1. **One-Time Automatic Migration (`LegacyMemoryMigrationService`)**: Migrates `core_memory.json`, `procedural_memory.json`, `observation_buffer.json`, `memory_store.json`, and `memory_blocks.json` once (tracked in `migration_markers`), automatically classifying and encrypting L2 fields while keeping `*.migrated.bak` backups.
2. **Embedded Vector Database + 4-Way Hybrid RRF Recall (`MemoryVectorIndexService`, `CanonicalMemoryManager`)**:
   - **Channel 1 — Dense Vector (`0.42`)**: SQLite `memory_vectors` using `Qwen3EmbeddingProvider` (`qwen3-embedding:0.6b`, MRL-512 SQ8 SIMD) when Ollama is online, seamlessly backed by zero-dependency `local-semantic-hash-v1` (256-dim bilingual concept-anchor SQ8) offline.
   - **Channel 2 — SQLite FTS5 BM25 (`0.28`)**: `memory_fts` with CJK bigram expansion.
   - **Channel 3 — Stanford Tripartite (`0.22`)**: Type-specific decay half-lives (`14d` episodic / `90d` semantic / `120d` belief / `180d` procedural) × importance × relevance + access reinforcement.
   - **Channel 4 — 1-Hop Entity Graph & SimpleMem Scope Alignment (`0.08`)**: Zettelkasten `memory_links` + cross-scope safety coupling (e.g., dining queries automatically include `health` allergy constraints).
   - Optional cross-encoder reranking via `Qwen3RerankerProvider`.
3. **4-Tier Contextual Integrity Privacy Matrix (`PrivacySensitivityClassifier`, `ContextualIntegrityGate`)**:

| Tier | Examples | Storage & Indexing | Local Ollama | Cloud LLM / Antigravity | Work PC / Feishu / MCP | Cross-Device Sync |
|---|---|---|---|---|---|---|
| **L0 General** | Tech stack, work projects, reply style | Plaintext + FTS5 + Vector | Direct | Direct | Allowed (`work`/`general`) | Plain / E2EE |
| **L1 Preference** | Food tastes, coffee, hobbies, schedule | Plaintext + FTS5 + Vector | Direct | Scoped | **Blocked** | Plain / E2EE |
| **L2 🔒 Private** | Real name, address, allergies/health, salary/budget, family | **AES-256-GCM ciphertext** (DPAPI DEK); scrubbed `search_summary` only | On-scope local decrypt | **Option B: Reversible Pseudonymization** (`[PERSON_1]`, `[ADDRESS_1]`, `[AMOUNT_1]`) → restored in local UI | **Blocked** | Plain **blocked**; E2EE re-encrypted per device |
| **L3 🔐 Vault** | Passwords, ID/passport numbers, bank cards, private keys | Isolated `knowledge_vault` (**zero vectors, zero FTS5**) | **Never recalled** | **Never recalled** | **Never recalled** | **Never synced** |

4. **Option A Preference Write Policy (`PreferenceExtractionService`)**:
   - **CaMeL Taint Guard** skips automatic extraction on any turn containing `<untrusted_data>` (preventing Memory Poisoning).
   - **SimpleMem Temporal Normalization** anchors relative time expressions (`"tomorrow"` / `"明天"`) to absolute ISO dates (`2026-12-03`).
   - `L0` & `L1` preferences auto-save and vectorize seamlessly; implicitly extracted `L2` sensitive items queue **encrypted** in `pending_memory_proposals` awaiting 1-click **Approve (L2 🔒)** or **Reject & Block Re-learn** (writing a SHA-256 `content_hash` cryptographic erasure tombstone) in Memory Center.
5. **AutoDream Consolidation (`MemoryConsolidationService`)**: Enforces TTL expiration, privacy-safe deduplication, 30-day low-importance episodic decay, entity graph linking, and EverMemOS `memory_scenes` profile clustering.

## Architecture

```mermaid
flowchart TB
    subgraph UI["WPF Host (.NET 8)"]
        PET["Pet Overlay (Toggleable / Work Mode)"]
        CC["Command Center (6 Tabs + Memory Center UI)"]
        CTX["ContextWindowManager (KV-Cache Prefix + Compaction)"]
    end

    subgraph MEM["V7 Unified Memory & Local Knowledge"]
        WRITE["PreferenceExtractionService (Option A · SimpleMem · CaMeL)"]
        MIG["LegacyMemoryMigrationService (One-Time JSON -> SQLite)"]
        DB[("assistant.db (Schema v7)\nmemory_items · memory_vectors · memory_fts\npending_proposals · knowledge_vault · memory_scenes")]
        VAULT[("Windows DPAPI\nsecrets.vault (DEK + API Keys)")]
        RECALL["CanonicalMemoryManager (4-Way RRF + Qwen3 SQ8 SIMD)"]
        GATE["ContextualIntegrityGate (L0-L3 + Option B Pseudonymizer)"]
        RAG["LocalKnowledgeService (RAG v3 FTS5 + Qwen3 + Reranker)"]
    end

    subgraph EXT["Inference, Plugins & Sync"]
        LOCAL["Local Ollama / Loopback LLM"]
        CLOUD["Cloud APIs (Gemini / Claude / OpenAI-Compat / Antigravity)"]
        PLUGINS["Plug-and-Play Plugins (Feishu · Activity Tracker · Pomodoro · MCP)"]
        SYNC["CrossDeviceSyncService (JSONL / AES-256-GCM E2EE)"]
        PY["Optional FastAPI / LangGraph Sidecar (Bearer Auth)"]
    end

    PET --> CC
    CC --> CTX
    CC --> WRITE
    MIG --> DB
    WRITE --> DB
    VAULT -. AES-256-GCM DEK .-> DB
    DB --> RECALL --> GATE
    RAG --> CTX
    GATE -->|"Local on-scope"| LOCAL
    GATE -->|"Option B Pseudonymize -> UI Restore"| CLOUD
    GATE -->|"L0 work/general only"| PLUGINS
    DB <-->|"E2EE re-encrypt L2 · Never L3"| SYNC
    PY <-->|"Shared assistant.db + Bearer HTTP"| DB
```

## Features & Plug-and-Play Plugins

- **Unified Persona (`PersonaService`)**: Presets (`companion`, `work_assistant`, `concise_coder`, `custom`) with live sync across Pet Chat, Command Center, Screen Awareness, and Python sidecar.
- **AI Daily Schedule Planner (`DailyPlannerService`)**: Synthesizes reminders, `.ics`/Feishu calendar events, recent activity sessions, and personal schedule preferences into an actionable daily plan; optionally proposes an approval-gated Markdown note or Feishu card.
- **Plug-and-Play Device Plugins (`IntegrationPluginService` + `DeviceProfileService`)**:
  - **Built-In Activity Tracker** (`activity_sessions` Schema v6): Local foreground window time tracking with privacy blacklist and zero-egress Work PC toggle.
  - **Feishu / Lark Assistant** (`FeishuAssistantService`): Read-only calendar sync (R0) and approval-gated webhook/bot interactive card sending (R3).
  - **Pomodoro / To-Do Named-Pipe Bridge** & **Companion App Launcher**.
- **Speech & Vision**:
  - **TTS**: Edge TTS, GPT-SoVITS (V4 / V2Pro + SOTA Aemeath preset profiles), Fish Audio, ElevenLabs, and OpenAI TTS.
  - **STT**: Local Whisper (`local_whisper`), direct OpenAI Whisper, Gemini STT, and sidecar STT with push-to-talk hotkey (`Ctrl+F2`).
  - **Screen Awareness**: Opt-in vision pipeline (Ollama / Gemini / Claude / Hybrid) with blacklist, protected-window checks, downscaling, change detection, and non-skipping fullscreen default (configurable).
- **Antigravity Bridge (`AntigravityChatService`)**: Dispatches packaged context (stable prefix, active skills, compacted thread summary, RAG hits, and Option B pseudonymized L2 memories) to Antigravity and restores placeholders locally.

## Python AI Sidecar & MCP

- **Python Sidecar (`python-backend/`)**: Optional FastAPI + LangGraph ReAct agent with SQLite checkpointing, Bearer auth on all protected routes, config sync, RAG bridge fallback to WPF `InternalApiServer`, and unified single-track access to `assistant.db`.
- **MCP Support**:
  - **MCP Client (`McpClientService` + `McpToolCapabilityHandler`)**: Approval-gated execution of configured external MCP tools (with L0-only Contextual Integrity isolation).
  - **MCP Server (`AemeathDesktopPet.exe --mcp-server`)**: Headless JSON-RPC 2.0 stdio server exposing pet & assistant tools (`AemeathPetTools`).

## Data Storage, Privacy & Security

All local state defaults to `%LOCALAPPDATA%\AemeathDesktopPet\` (overridable via `AEMEATH_DATA_DIR` for isolated testing/profiles):

| File | Purpose & Protection |
|---|---|
| `assistant.db` | Canonical SQLite WAL database (Schema v7): reminders, threads, compactions, tasks/approvals/receipts, local RAG chunks/vectors, activity sessions, and V7 unified memory (`memory_items`, `memory_vectors`, `memory_fts`, `pending_memory_proposals`, `knowledge_vault`, `memory_scenes`, `migration_markers`) |
| `secrets.vault` | Windows DPAPI-encrypted secret store holding all API keys, sync passphrase, Feishu secrets, and the 256-bit AES-256-GCM memory DEK (`memory.dek_b64`) — **zero plaintext secrets in `config.json`** |
| `config.json` | Non-secret application settings, provider selections, persona, and sync preferences |
| `device-profile.json` | Machine-local device ID, mode (`home`/`work`), and per-device plugin enablement (never synced) |
| `*.migrated.bak` | Automatic non-destructive backups of pre-V7 legacy JSON memory files after one-time migration |

## Project Layout

```text
src/AemeathDesktopPet/
  Host/           .NET Generic Host composition root & background scheduler
  Views/          WPF windows (PetWindow, CommandCenterWindow, SettingsWindow, etc.)
  ViewModels/     MVVM orchestration (PetViewModel, CommandCenterViewModel, etc.)
  Models/         Domain, config, plugin, and V7 memory privacy models
  Services/       V7 memory, vector DB, crypto, RAG v3, sync, Feishu, planner, AI/TTS/STT
  Engine/         26-state pet behavior, animation, physics, particles, window-edge manager
  Resources/      GIF sprites and tray_icon.ico
  Themes/         Dark-mode WCAG-verified WPF theme dictionary
python-backend/
  aemeath_agent/  FastAPI, LangGraph agent, tools, RAG, STT, vision, Bearer auth
  tests/          Pytest unit, contract, security, and V7 single-track tests
tests/
  AemeathDesktopPet.Tests/  xUnit unit, integration, security, and stress tests (1,074 tests)
  Aemeath.UiTests/          Live WPF WCAG contrast, layout, a11y, and process E2E tests (3 tests)
  TtsIntegrationTest/       Manual TTS provider test harness
docs/
  Aemeath_V7_Memory_System_Guide.pdf  Illustrated 6-page V7 Memory System Guide (PDF)
  architecture.md                     Canonical runtime architecture reference
  memory_system_design.md             Historical design rationale + V7 evolution notes
  archive/                            Archived early design notes & animation guides
Directory.Build.props / Directory.Packages.props  Shared .NET build settings & Central Package Management
```

## Testing & CI/CD

Run full .NET validation from the repository root:

```powershell
dotnet format AemeathDesktopPet.sln --verify-no-changes
dotnet build AemeathDesktopPet.sln -c Release
dotnet test tests/AemeathDesktopPet.Tests/ -c Release --no-build
dotnet test tests/Aemeath.UiTests/ -c Release --no-build
```

Run Python validation from `python-backend/`:

```powershell
ruff check .
pytest -v --cov=aemeath_agent
```

GitHub Actions enforces **13 checks** across every PR and `main` push: Delivery Contract, Delivery Environment, Verification Contracts, Dependency Qualification, `.NET Release Build` (zero compiler/analyzer warnings), `.NET Format, Unit & Stress Tests`, `Python Clean-Venv Lint & Tests`, `Live Sidecar E2E & Real WPF GUI Verification`, `CodeQL (C# & Python)`, `Dependency CVE, SBOM & Secret Hygiene Audit`, and `PR Governance` (**1,348 local tests passing**).

## Current Boundaries

- **External services require user configuration**: Cloud LLM/TTS/STT providers, Feishu bot credentials, and local Ollama models (`qwen3-embedding:0.6b`, `qwen3-reranker:0.6b`) are optional user-supplied dependencies; offline fallbacks remain active when unconfigured.
- **Sidecar packaging is separate**: Standard `.NET` builds do not bundle the Python sidecar executable (see [`python-backend/scripts/build_exe.py`](python-backend/scripts/build_exe.py)).
- **Art placeholders**: Several of the 26 pet animation states reuse existing GIF assets, and the optional black-cat companion window uses a lightweight glyph placeholder.

## Design Documents

- **[`docs/Aemeath_V7_Memory_System_Guide.pdf`](docs/Aemeath_V7_Memory_System_Guide.pdf)** — Illustrated 6-page guide to the current V7 Unified Vector & Privacy-Aware Memory System
- [`docs/architecture.md`](docs/architecture.md) — Canonical runtime architecture
- [`docs/memory_system_design.md`](docs/memory_system_design.md) — Historical memory design ledger & V7 summary
- [`docs/archive/`](docs/archive/README.md) — Archived early design notes
- [`REQUIREMENTS.md`](REQUIREMENTS.md) — Product scope and requirement ledger
- [`CHECKLIST.md`](CHECKLIST.md) — Evidence-based implementation ledger
- [`CHANGELOG.md`](CHANGELOG.md) — Release history and notable changes
- [`AGENTS.md`](AGENTS.md) — Repository engineering and AI-assistant guidelines

## Contributing, License & IP Disclaimer

- **Contributing**: Pull requests, bug reports, and ideas are welcome! Please read [`CONTRIBUTING.md`](CONTRIBUTING.md), [`CODE_OF_CONDUCT.md`](CODE_OF_CONDUCT.md), and [`.github/SUPPORT.md`](.github/SUPPORT.md) before opening an issue or PR.
- **Security**: Please report suspected security or privacy vulnerabilities responsibly following [`SECURITY.md`](SECURITY.md).
- **Source Code License**: Original source code in this repository is licensed under the **[MIT License](LICENSE)**. Third-party NuGet packages, Python packages, and optional AI model weights remain under their respective licenses — see [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md).
- **Unofficial Fan-Project Intellectual Property Disclaimer**: This is an **unofficial, non-commercial fan project** and is not affiliated with, endorsed by, sponsored by, or approved by **Kuro Games (库洛游戏)** or ***Wuthering Waves* (鸣潮)**. All character names, likenesses, artwork inspirations, and related intellectual property belong exclusively to their respective copyright holders. The MIT license applies solely to the original software source code written for this project and grants no license to third-party trademarks, character IP, or copyrighted visual/audio assets. See [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md) for full details and takedown contact information.
