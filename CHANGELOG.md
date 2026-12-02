# Changelog

All notable changes to Aemeath Desktop Pet are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added
- Open-source repository governance and legal suite: `LICENSE` (MIT), `CONTRIBUTING.md`, `CODE_OF_CONDUCT.md`, `THIRD_PARTY_NOTICES.md`, `CHANGELOG.md`, and `.github/SUPPORT.md`.
- Central Package Management (`Directory.Packages.props`) for unified NuGet versioning across all `.NET` projects.
- Expanded `.gitattributes` (binary markers & cross-OS line-ending enforcement) and hardened `.gitignore`.
- Illustrated 6-page V7 Memory System PDF guide (`docs/Aemeath_V7_Memory_System_Guide.pdf`) and refreshed bilingual `README.md` / `README_CN.md`.

### Changed
- Removed 9 duplicate root GIF files (~5.6 MB) already stored under `src/AemeathDesktopPet/Resources/Sprites/`.
- Archived 4 legacy early design documents under `docs/archive/` to keep the repository root clean.
- Fixed high-signal Roslyn analyzer issues (`CA1869` cached `JsonSerializerOptions`, `CA1806` Win32 P/Invoke return checks, `CA1725` STT interface parameter alignment, `CA1816` `Dispose` finalizer suppression) reducing `.NET` Release build warnings from 482 to 0, and enabled additional Ruff lint rules (`B`, `C4`) in `python-backend/pyproject.toml`.

## [0.7.0] - 2026-12-02

### Added
- **V7 Unified Single-Track Vector & Privacy-Aware Memory System** (`PR #23`, `f5cd417`):
  - SQLite `assistant.db` Schema v7 (`memory_vectors`, `memory_fts`, `pending_memory_proposals`, `knowledge_vault`, `memory_scenes`, `migration_markers`).
  - `LegacyMemoryMigrationService` one-time idempotent migration of legacy JSON memory files with `*.migrated.bak` backups.
  - `MemoryVectorIndexService` embedded vector database (`qwen3-embedding:0.6b` MRL-512 SQ8 SIMD + offline bilingual `local-semantic-hash-v1`) and 4-way RRF hybrid recall + optional `Qwen3RerankerProvider`.
  - 4-tier Contextual Integrity privacy classification (`L0–L3`), `MemoryCryptoService` (AES-256-GCM with DPAPI-sealed DEK), **Option B** reversible on-device cloud pseudonymization, **Option A** confirmation-gated preference extraction (SimpleMem ISO date normalization + CaMeL taint guard), MIRIX-2.0 **L3 Knowledge Vault**, AutoDream consolidation (`MemScene` synthesis + TTL archival), and E2EE cross-device L2 re-encryption.
  - Upgraded Memory Center UI with tier cycle button, pending L2 proposal approval card, L3 Vault lock/unlock card, `Reindex Vectors`, and `Export MEMORY.md`.

## [0.6.0] - 2026-12-02

### Added
- **Unified Persona, Work PC Mode & Plug-and-Play Plugins** (`PR #22`, `98f083c`):
  - `PersonaService` unified persona across Pet Chat, Command Center, Screen Awareness, and Python sidecar.
  - One-click **Work Mode (Pet-Off)** preset disabling desktop pet overlay, capture, activity tracking, and proactive chatter while preserving planner, reminders, and assistant tools.
  - Per-device plugin registry (`IntegrationPluginService` + `DeviceProfileService`), Built-In Activity Tracker (Schema v6), Feishu / Lark Assistant plugin (R0 calendar sync + R3 approval-gated interactive card), AI Daily Schedule Planner (`DailyPlannerService`), vendor-neutral Cross-Device Sync (`CrossDeviceSyncService`), and SOTA Aemeath GPT-SoVITS TTS enhancements.

## [0.5.0] - 2026-12-01

### Added
- **Command Center, Local RAG v3, Context Engineering, Antigravity Bridge & CI/CD Governance**:
  - 6-tab Command Center (`Today`, `Conversation`, `Knowledge & Feeds`, `Tasks & Approvals`, `Memory Center`, `Privacy & Diagnostics`).
  - Local Knowledge Base (RAG v3: FTS5 + `Qwen3-Embedding-0.6B` SQ8 + RRF + `Qwen3-Reranker-0.6B`), KV-cache-stable `ContextWindowManager` with `/compact` anchored compaction, Windows DPAPI `secrets.vault`, `PolicyEngine` / `CapabilityBroker` approval & undo receipts, MCP client & `--mcp-server`, and official Antigravity bridge (`AntigravityChatService`).
  - Full GitHub Actions CI/CD, CodeQL (C# & Python), CVE/SBOM/secret hygiene audit, Dependabot grouping, and live WPF WCAG/GUI E2E verification.
