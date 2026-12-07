# Aemeath V9 — Minimal-Entity Memory & Agent Optimization Plan

> **Guiding Principle — Occam's Razor (*"如无必要，勿增实体"*):**
> `0` new SQLite tables · `1` nullable host-local column (Schema v11) · `0` new Sync Wire v2 DTO fields · `0` new tool names · `0` new background daemons · `0` extra hot-path LLM calls · `100%` V8.1.1 security and privacy invariant preservation.

## 1. Research Distillation (6 Verified Primary Sources)

| Topic | Primary Source | V9 Mechanism Adopted | Explicitly Cut (Occam's Razor) |
|---|---|---|---|
| Long Memory Search Modeling | *Meta Long Memory Search Modeling* (Chen et al., Engineering at Meta, Dec 4, 2026) | Privacy-safe lexical MMR diversity (`λ = 0.72` memories, `λ = 0.75` KB + overlapping line-range coalescing) over `<=16` directly grounded candidates | Feature stores, separate reranker servers, archival 1,000-message scanning |
| Recursive Language Models (RLMs) | *Recursive Language Models* (Zhang, Kraska, Khattab, MIT CSAIL, `arXiv:2512.24601`, rev May 2026) | Hardened existing `kb.expand_lines` (`<=24` lines, `<=2,400` chars, `<=256 KiB`, `content_hash` staleness check, live allowlist/symlink/ignore checks, pre-slice whole-doc secret redaction) | Arbitrary Python REPL `exec()`, recursive sub-LM trees, cross-mode scratch/history browsers |
| PuzzleMixEscape & CoordMem | *PuzzleMixEscape / CoordMem* (Chen, Wang, Huang, `arXiv:2612.00725`, Dec 2026) | Standalone greeting bypass, dropping unsolicited `general` scene wildcard, single post-pseudonymization token budget (`<=600` normal / `<=384` tight, `<=6` refs), mid-loop observation masking & duplicate-call loop breaker | Unbounded raw tool dumps, persistent `VerifiedEvidence`/`FailedAttempts` compaction ledgers |
| NoteTaker | *Learning to Learn Experiential Knowledge* (Chen, Xiao, Zettlemoyer et al., `arXiv:2612.06319`, Dec 2026) | Unified bounded 4-member revocable `memory_scenes` resolved live from active `memory_items` on explicit recap or exact scope match (`<=2` extra members) | Resident SFT/RL notebook writer, uncalibrated same-turn `cited_used_count`/`utility_score`/`reuse_case` feedback loops |
| SkillRL | *SkillRL* (Xia, Yao et al., `arXiv:2602.08234`, NeurIPS 2026) | Strict multi-skill `AllowedTools` intersection (closing permissive union bug) while preserving user-authored procedural memories & `SKILL.md` descriptors | GRPO policy training, autonomous `SKILL.md` editing, background edit-diff skill mining |
| Language Models Need Sleep | Lee et al. (`arXiv:2605.26099`) & Behrouz et al. (`arXiv:2606.03979`, Google Research) | Unified transactional offline scene hygiene (empty scene deletion, fixed-clock idempotency, strict consolidation compatibility merge guards) | Parametric fast-weight/LoRA updates, synthetic dreaming, LLM scene rewriters, materialized `sleep_bridge` edges |

## 2. Schema v11 Migration (C# / Rust Parity, Wire v2 Byte-Compatible)

```sql
ALTER TABLE conversation_messages
    ADD COLUMN evidence_tainted INTEGER NULL
    CHECK (evidence_tainted IS NULL OR evidence_tainted IN (0, 1));

INSERT OR IGNORE INTO schema_migrations(version, applied_at_utc) VALUES (11, @now);
```

- **Tri-State Trust Semantics:**
  - `NULL`: pre-v11 legacy row or Wire v2 imported peer message (**unknown trust**, fail-closed).
  - `0`: locally host-attested clean turn.
  - `1`: tainted turn (external RAG/KB/web/OCR/attachment/MCP evidence entered the turn).
- **Wire v2 Compatibility:** `ConversationMessageRecord.EvidenceTainted` is `[JsonIgnore]` (zero wire DTO changes; Header AAD `"{deviceId}|{schemaVersion}|{seq}|{encrypted}"` unchanged). Tainted messages (`evidence_tainted == 1`) are excluded from Wire v2 history export, and all imported peer messages are unconditionally stamped `evidence_tainted = NULL`.

## 3. Five Minimal High-Leverage Packages

### Package 1 — Sticky CaMeL Taint, `/incognito` RAM-Only Offload & Security Closures
- **Schema v11 & sticky taint persistence:** Persist `evidence_tainted` (`0`/`1`) on locally created turns and seed `ContextWindowManager.PrepareWindow` sticky taint from persisted thread history (`1` or `NULL` fails closed; `0` stays clean).
- **`/incognito` zero disk offload:** `ContextWindowManager.TruncateAndOffload` (`allowDiskOffload: false`) keeps oversized private messages/attachments/tool outputs strictly in bounded RAM — zero files created under `thread_scratch/`.
- **WPF security closures:**
  - `CanonicalMemoryManager`: fail closed in `AddMemoryInternal` and `QueuePendingProposal` when `tier == L2_SensitivePrivate && _crypto == null`.
  - `LocalKnowledgeService`: omit raw user query prefixes from `audit_log` (log hit count, scope, latency only).
  - `ChatPromptBuilder`: `BuildSpotlightedMemoryUserMessage` emits randomized host-registered Spotlighting nonces (`nonce="..."`) + `SanitizeUntrustedDelimiters`.
- **Python sidecar security closures:**
  - `tools/__init__.py` & `agent/graph.py`: exclude remote `search_web` and `get_weather` when `execution_profile == "local_only"` (synced via env & `/config/sync`).
  - `agent/prompts.py` & `agent/graph.py`: dynamic per-turn system prompt omits persistent `_get_user_block()` whenever `is_incognito` or `work_mode` is active.
  - `tools/retrieve_memory.py`: bounded lexical MMR (`<=16` candidates, `<=6` selected, `λ=0.72`, protecting opposite-polarity & date/number constraints) and conditional `mark_request_tainted` ONLY when recalled items carry untrusted/external/unknown provenance.

### Package 2 — Trivial-Turn Bypass, Privacy-Safe Lexical MMR & Single Evidence Budget
- Standalone greeting/acknowledgment bypass (`<=16` chars, zero attachments/slash commands/recall cues) skips SQL/FTS5/vector/KB retrieval in `LocalIntentRouter` and `CanonicalMemoryManager`.
- Privacy-safe lexical MMR (`λ=0.72` memories over `<=16` directly grounded candidates using scrubbed `SearchSummary` for L2 — zero bulk L2 decryption; `λ=0.75` + overlapping line-range coalescing on KB chunks).
- Passive `access_count` and citation updates are suppressed on incognito and tainted turns; 1-hop associative expansion requires live active/eligible endpoints, explicit `related_entity` links, and never traverses L2/L3 nodes.
- Drops unsolicited `s.ScopeTag == "general"` scene wildcard dump and enforces ONE measured serialized post-pseudonymization token budget (`<=600` normal / `<=384` tight, `<=6` refs).

### Package 3 — Unified Transactional Revocable `memory_scenes` & Strict Consolidation
- Merges scheduled consolidation and forget/edit/supersede scene rebuilds into ONE deterministic transactional helper (`AssistantDatabase.BuildDeterministicMemoryScene` / `SyncMemoryScenesTransactional`): validates live status/expiry/validity window/supersession, selects `<=4` deduplicated IDs (pin → importance → recency → id), emits compact scrubbed local preview (`<=4` bullets × `<=90` chars; L2 uses `search_summary` only, never L3), deletes empty scenes, and skips identical writes for fixed-clock idempotency (`0` mutations on double run).
- `CanonicalMemoryManager.PreparePromptBlockAsync` resolves `source_memory_ids_json` LIVE from `memory_items` through `ContextualIntegrityGate` ONLY on explicit recap or exact matched non-general scope (`<=2` extra members), ignoring stale cached prose.
- `MemoryConsolidationService` never merges across mismatched `sensitivity_tier`, `scope_tags`, `category`, `memory_type`, `polarity`, or double-pinned rows.

### Package 4 — Bounded ReAct Tool Loop & Hardened `kb.expand_lines`
- `LocalKnowledgeService.ExpandChunkContext` enforces `<=24` lines, `<=2,400` returned chars, `<=256 KiB` source file cap, live allowlisted root/ignore/symlink check, `content_hash` staleness rejection, and whole-doc pre-slice secret redaction across LF/CRLF/lone-CR. Always marks tainted with host-nonce Spotlighting.
- `AgenticToolOrchestrator` enforces `<=3,200`-char observation bounds, keeps the 2 most recent tool observations full while masking older steps to 1-line deterministic traces (`[Prior tool step masked: <tool_name> -> <status> (<N> chars)]`, zero raw untrusted payload), canonicalizes JSON arguments for per-turn `seen_calls` duplicate-call breaking, caps total tool calls at `<=12` across `6` rounds with a deterministic budget-exhausted summary, and preserves R1 human-approved `propose_*` workflows (`meeting-prep`) under `[TAINT WARNING]` + `IsSuspiciousTaintedMutation`.

### Package 5 — Multi-Skill `AllowedTools` Intersection Hardening
- `AgenticToolOrchestrator.ComputeEffectiveSkillAllowedTools` computes the strict **intersection** across all matched skills declaring non-empty `AllowedTools` (empty intersection permits `0` tools; skills with empty `AllowedTools` remain non-restrictive) and enforces that exact allowlist at both provider schema advertisement and runtime tool dispatch.
