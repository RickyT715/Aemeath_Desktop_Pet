# Aemeath V8 Memory & AI Assistant — Converged Implementation Plan

> **Governance**: Synthesized from independent SOTA research by `neon-architect` (330 curated sources, 18 forensic findings `F01–F18`) and `carbon-architect` (320 curated sources, 12 forensic findings `G-01..G-12`), followed by adversarial cross-review on the shared Swarm board (`#4`, `#5`, `#8`, `#9`).  
> **Scope**: Dual-edition full optimization across **BOTH** the standard `.NET 8 / WPF + Python` edition (`src/AemeathDesktopPet/`, `python-backend/`, `main` branch) **AND** the 8-crate pure-Rust edition (`rust/`, `rust` branch), maintaining 100% backward compatibility with existing V7 `assistant.db` and `secrets.vault`.

---

## 1. Three-Party Consensus & Dispute Adjudication Ledger

| Decision Area | Neon Proposal | Carbon Proposal | Final Coordinator Ruling (V8 Core) |
|---|---|---|---|
| **Live P0 Privacy & Security Leaks** | Rust `privacy.rs` `"general"` L2 leak + `memory_scenes` tier leak + loopback SSRF + AES-GCM AAD + `Skill.AllowedTools` + Sync wire format | C# `AgenticToolOrchestrator:615` raw L2 cloud leak + `Work Mode` prefix/router leaks + JIT Top-K decrypt + Rust `agent.rs:503` L1 override & taint + Markdown image exfil | **ADOPT ALL 100%**: Every single P0 security/privacy defect caught by either architect ships immediately in BOTH editions. |
| **Schema v8 Structure** | 6 new tables + 24 cols (`memory_conflicts`, `prospective_triggers`, `policy_rules`, `vector_index_queue`, `knowledge_doc_links`, `eval_runs`) | Additive columns on `memory_items` + `memory_foresights` + `thread_context_pins`, single unified proposal queue | **CONSOLIDATED ADDITIVE SCHEMA v8**: Extend `memory_items`, `pending_memory_proposals` (unified `proposal_kind`: `'sensitive_l2' \| 'conflict_review'` + `conflicting_memory_id` + `aad_version`), `knowledge_vault`, `conversation_threads` (`is_incognito`), `knowledge_chunks` (`section_breadcrumb`), plus ONLY **2** new tables: `vector_index_queue` (bounded retries) & `memory_foresights` (`ON DELETE CASCADE`). Positive `stability_days DEFAULT 14.0` (eliminates div-by-zero). |
| **Cryptographic Erasure & AAD** | Wipe all metadata + `AAD="{id}\|{tier}\|v8"` | Keep `slot_key` for tombstone match; bind immutable `table:id` in AAD + `.v7.bak.db` | **HYBRID BEST**: Bind **immutable** `AAD="{table}\|{id}\|v8"` (`aad_version=1`, keeping `aad_version=0` legacy read fallback so tier edits never corrupt ciphertext!). On `ForgetMemory(preventRelearn=true)`, wipe ALL sensitive metadata (`memory_key`, `content`, `search_summary`, `evidence_quote`, `entities_json`, `ciphertext_blob`, `nonce_b64`, `tag_b64`), wipe `memory_foresights`, rebuild affected `memory_scenes` synchronously, and match tombstones solely by SHA-256 `content_hash`. |
| **Encrypted L2 Contradiction & Decay** | Top-5 neighbor dedup (`cos>=0.90`) + FSRS on recall | `SlotKeyResolver` + `content_hash != old_hash` supersession + FSRS on `cited_used_count` + `is_pinned` | **ADOPT CARBON'S FIX + NEON'S GUARD**: For encrypted L2 rows sharing `memory_key`/`search_summary` where `content_hash != old_hash`, **SUPERSEDE** (never drop as duplicate!). Drive FSRS stability strictly from `cited_used_count` + `>=1d` spaced interval + `is_pinned` immunity + `speaker_source` anti-echo. |
| **Partial Neural Union & Memory Abstention** | Coverage-gated neural union (`>=90%`) + Memory Recall CRAG Abstention floor + PPR hub damping | `0.75/0.25` rank-RRF union + 16d polarity subspace + 12-domain `LoCoMo-Plus` coupling | **HYBRID BEST**: Coverage-gated neural activation (`>=90%`) with score-space fallback union (`max(neural, hash)` per row) so un-embedded rows are NEVER invisible; clause-scoped negation/polarity-aware offline hashing; **CRAG Abstention floor on Memory Recall** (prevents off-topic cognitive leakage); 12-domain safety coupling yielding strictly to Work Mode & Option B; inverse-degree PPR damping excluding `supersedes`/`contradicts`. |
| **Python Sidecar Write Delegation** | Sole C# writer via loopback | Keep standalone Python fallback when `AEMEATH_WPF_PORT` unset | **ADOPT CARBON'S REFINEMENT**: Delegate via authenticated loopback when WPF host is attached; retain standalone L0/L1 WAL writes + safe masked L2 guard when invoked standalone (`python -m aemeath_agent.main`), plus fix `retrieve_memory.py` CJK bigram FTS5! |
| **Capabilities Scope & Binary Bloat** | Wasmtime WASI (`+35MB`), in-process ONNX (`>600MB`), remote MCP OAuth 2.1 | 16 capabilities incl. live meeting audio & Pet drag-OCR | **LEAN HIGH-ROI V8 CORE**: Defer Wasmtime, bundled ONNX DLLs, OAuth 2.1 browser flow, live meeting audio capture, and Pet drag-OCR to V8.x plugins. Ship in BOTH editions now: `/incognito` private threads, `planner.rollover_overdue`, declarative YAML recipes + 5-field `CronScheduleMatcher`, `kb.expand_lines` (ReadAgent), RAG v4 heading breadcrumbs + `.aemeathignore` + fast-skip, Markdown image exfil stripper, Luhn & ISO-7064 PII checksums, and randomized Spotlighting nonces. |
| **Rust SQLite Concurrency & Windows Safety** | WAL ReadPool + Priority Lanes | `mmap_size=64MB` + `VersionedVectorCache` | **ADOPT NEON'S WINDOWS FIX + CARBON'S SPLIT**: Writer-first WAL init, `mmap_size=0` on Windows (prevents file lock/temp cleanup bugs), 4-connection ReadPool + serialized WriteConn in Rust `AssistantDatabase`, `PRAGMA data_version` cache freshness! |

---

## 2. Additive Schema v8 Specification (Identical in C# & Rust)

All migrations execute inside a single transaction inside `InitializeSchema()` / `initialize_schema()` and record `version = 8` in `schema_migrations`:

```sql
-- 1. Additive columns on memory_items (idempotent via PRAGMA table_info check)
ALTER TABLE memory_items ADD COLUMN aad_version INTEGER NOT NULL DEFAULT 0;
ALTER TABLE memory_items ADD COLUMN stability_days REAL NOT NULL DEFAULT 14.0;
ALTER TABLE memory_items ADD COLUMN cited_used_count INTEGER NOT NULL DEFAULT 0;
ALTER TABLE memory_items ADD COLUMN is_pinned INTEGER NOT NULL DEFAULT 0;
ALTER TABLE memory_items ADD COLUMN polarity INTEGER NOT NULL DEFAULT 1;
ALTER TABLE memory_items ADD COLUMN speaker_source TEXT NOT NULL DEFAULT 'user';
ALTER TABLE memory_items ADD COLUMN invalidated_at_utc TEXT NULL;

-- 2. Unified proposal & conflict review columns on pending_memory_proposals
ALTER TABLE pending_memory_proposals ADD COLUMN proposal_kind TEXT NOT NULL DEFAULT 'sensitive_l2';
ALTER TABLE pending_memory_proposals ADD COLUMN conflicting_memory_id TEXT NOT NULL DEFAULT '';
ALTER TABLE pending_memory_proposals ADD COLUMN aad_version INTEGER NOT NULL DEFAULT 0;

-- 3. AAD binding on knowledge_vault
ALTER TABLE knowledge_vault ADD COLUMN aad_version INTEGER NOT NULL DEFAULT 0;

-- 4. Incognito thread flag on conversation_threads
ALTER TABLE conversation_threads ADD COLUMN is_incognito INTEGER NOT NULL DEFAULT 0;

-- 5. Structural heading breadcrumb on knowledge_chunks (RAG v4)
ALTER TABLE knowledge_chunks ADD COLUMN section_breadcrumb TEXT NOT NULL DEFAULT '';

-- 6. Durable bounded-retry vector indexing outbox
CREATE TABLE IF NOT EXISTS vector_index_queue (
    id TEXT PRIMARY KEY,
    target_kind TEXT NOT NULL,
    target_id TEXT NOT NULL,
    attempts INTEGER NOT NULL DEFAULT 0,
    next_retry_utc TEXT NOT NULL,
    created_at_utc TEXT NOT NULL,
    UNIQUE(target_kind, target_id)
);
CREATE INDEX IF NOT EXISTS idx_vec_queue_retry ON vector_index_queue(next_retry_utc ASC);

-- 7. Prospective memory foresights (cascade-wiped on ForgetMemory)
CREATE TABLE IF NOT EXISTS memory_foresights (
    id TEXT PRIMARY KEY,
    memory_id TEXT NULL,
    trigger_cue TEXT NOT NULL DEFAULT '',
    expires_at_utc TEXT NULL,
    status TEXT NOT NULL DEFAULT 'active',
    created_at_utc TEXT NOT NULL,
    FOREIGN KEY(memory_id) REFERENCES memory_items(id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS idx_foresights_status ON memory_foresights(status, expires_at_utc);
```

---

## 3. Workstream A — Normal Edition (`.NET 8 / WPF + Python`) Implementation Scope

Owned by `dotnet-author` in isolated `workspace:"share"` (MUST NOT modify `rust/`, `REQUIREMENTS.md`, or `docs/verification/**`):

1. **P0 Security & Privacy Hardening (`src/AemeathDesktopPet/Services/`)**:
   - `AgenticToolOrchestrator.cs`:
     - Route `recall_memory` tool through `CanonicalMemoryManager.PreparePromptBlockAsync(...)` with `MemoryEgressDestination.CloudLlm` / `LocalOllama` and current `WorkMode` flag (eliminating raw decrypted L2 cloud leak `G-01`!).
     - Enforce `SkillDefinition.AllowedTools` allowlist and scan `SKILL.md` for prompt-injection phrases before injecting skill text into prompts.
     - Strip external Markdown image exfiltration URLs (`![...](https?://...)`) from assistant replies via `MarkdownSanitizer` helper.
     - Upgrade `<untrusted_data>` wrapping with per-turn randomized 64-bit hex Spotlighting nonces (`<untrusted_data nonce="...">`) and sanitize breakout tags.
   - `ContextWindowManager.cs` & `LocalIntentRouter.cs`:
     - Enforce Work Mode isolation (`isWorkMode`) in `BuildStableSystemPrefix` and offline memory recall so L1/L2 personal memories never leak in Work Mode (`G-04`).
     - Support `/incognito` command & `is_incognito` thread flag: suppress automatic `PreferenceExtractionService` extraction completely on incognito turns.
   - `MemoryCryptoService.cs` & `AssistantDatabase.cs`:
     - Upgrade to Schema v8 DDL above.
     - Add AAD-bound `EncryptWithAad(plaintext, table, id)` (`aad_version=1`, `AAD = "{table}|{id}|v8"`) and `DecryptWithAad(ciphertext, nonce, tag, table, id, aadVersion)` (seamless fallback to empty AAD for `aadVersion == 0` legacy rows!).
     - Upgrade `ForgetMemoryItem(id, preventRelearn=true)` to zero-residue cryptographic erasure: clear `memory_key`, `content`, `search_summary`, `evidence_quote`, `entities_json`, `ciphertext_blob`, `nonce_b64`, `tag_b64`, delete `memory_foresights` rows for `memory_id`, delete vectors & FTS5, and synchronously rebuild affected `memory_scenes`!
   - `PrivacySensitivityClassifier.cs`:
     - Add **Luhn checksum** for 16-digit credit/bank cards and **ISO 7064 MOD 11-2 checksum** for 18-digit Chinese national IDs so benign order/tracking numbers aren't falsely flagged L3!
     - Expand 12-domain scope inference (`work`, `dining`, `health`, `finance`, `relationship`, `schedule`, `hobby`, `location`, `travel`, `shopping`, `fitness`, `general`) with safety coupling.
2. **Search Precision & Memory Stability (`CanonicalMemoryManager.cs`, `MemoryVectorIndexService.cs`, `MemoryConsolidationService.cs`, `LocalKnowledgeService.cs`)**:
   - **JIT Top-K Decryption**: Do NOT decrypt all L2 rows in RAM during ranking (`RankMemories` / `RecallForContextAsync`); score encrypted rows using `search_summary` / vectors / FTS5 and decrypt ONLY the final returned Top-K items!
   - **Memory Recall CRAG Abstention Gate**: Require at least one query-grounded signal (vector hit, FTS5 hit, lexical relevance `>= 0.10`, or explicit non-general scope overlap) before Cognitive/Stability scores promote a memory when a non-empty query is provided!
   - **Coverage-Gated Neural Union**: In `MemoryVectorIndexService.SearchVectorsAsync`, only use neural vectors alone when neural coverage `>= 90%` of active non-L3 memories; otherwise compute score-space union (`max(neural, fallback_hash)` per memory ID) so partially indexed memories are never blind!
   - **Clause-Scoped Polarity-Aware `LocalSemanticHashEmbedder`**: Detect positive (`+1`) vs negation/avoidance (`-1`) clauses (e.g., `"不吃/讨厌/过敏/忌口/避免/hate/avoid/never"`) and project signed polarity features into dedicated buckets so opposing preferences diverge cleanly!
   - **Encrypted-L2-Safe Contradiction & FSRS Stability**:
     - Canonicalize `memory_key` (`SlotKeyResolver`) for high-value slots (`diet.allergy`, `finance.monthly_budget`, `location.home`, `identity.name`, `preference.coffee`, etc.).
     - When `content_hash != existing.ContentHash` on matching `memory_key` (including encrypted L2 updates like `"月预算 5000 元"` -> `"月预算 8000 元"`), **SUPERSEDE** (`valid_until_utc`, `invalidated_at_utc`, `superseded_by_id`) instead of archiving as duplicate!
     - Respect `is_pinned` immunity & drive FSRS `stability_days` from `cited_used_count` (with `>= 1d` spacing guard) rather than passive `access_count`!
   - **RAG v4 Structural Breadcrumbs & `.aemeathignore`**:
     - Track Markdown `# / ## / ###` headings into `knowledge_chunks.section_breadcrumb` and surface in citations; skip files matching `.aemeathignore` patterns; add `ExpandChunkContext(docId, startLine, endLine, padLines)` (`kb.expand_lines`).
3. **Hostable Capabilities (`DailyPlannerService.cs`, `ProactiveAutomationService.cs`)**:
   - Add `RolloverOverdueReminders()` in `DailyPlannerService` (surfaces overdue reminders cleanly in Today's plan and offers 1-click rollover to today).
   - Add deterministic 5-field `CronScheduleMatcher` (`min hour dom month dow`) for `automation_rules` (`trigger_kind = 'cron'`).
4. **Python Sidecar Security & CJK Fix (`python-backend/aemeath_agent/`)**:
   - `tools/retrieve_memory.py`: Add CJK bigram FTS5 expansion (matching C# & Rust!) so unspaced Chinese queries work reliably.
   - `tools/save_memory.py`: Never write raw L2 PII into `pending_memory_proposals.proposed_content` — mask PII summary before queueing (`[L2 Redacted Pending Approval]`) so plaintext L2 never lands on SQLite disk from Python, while keeping standalone mode (`python -m aemeath_agent.main`) 100% functional!

---

## 4. Workstream B — Pure Rust Edition (`rust/`) Implementation Scope

Owned by `rust-author` in isolated `workspace:"share"` (MUST modify ONLY files under `rust/`):

1. **P0 Security & Privacy Fixes (`aemeath-core`, `aemeath-memory`, `aemeath-knowledge`, `aemeath-ai`, `aemeath-server`)**:
   - `aemeath-memory/src/privacy.rs`:
     - **FIX `has_scope_overlap`**: Remove `|| q == "general"` wildcard bug that leaked L2 rows on general queries!
     - **FIX `memory_scenes` egress**: Enforce `max_sensitivity_tier` filtering on scenes (block `L2`/`L3` scenes in Work Mode / Feishu / MCP, and scrub/restrict on Cloud).
     - Add **Luhn** (16-digit card) & **ISO 7064 MOD 11-2** (18-digit CN ID) checksum validators to `PrivacySensitivityClassifier` + 12-domain scope inference.
     - Add `strip_external_markdown_images(text)` utility.
   - `aemeath-memory/src/vector.rs` & `aemeath-knowledge/src/rag.rs`:
     - **FIX SSRF bypass**: Parse URL via strict host/IP loopback checker (`127.0.0.1`, `::1`, exact `localhost` with `:`/`/` boundary — rejects `http://localhost.evil.com`!) and set `reqwest::redirect::Policy::none()`.
   - `aemeath-memory/src/crypto.rs` & `aemeath-core/src/db.rs`:
     - Upgrade to exact **Schema v8** DDL matching C# byte-for-byte!
     - Implement **AES-256-GCM AAD v1** (`encrypt_with_aad(plaintext, table, id)` with `AAD = "{table}|{id}|v8"`, `aad_version = 1`; backward-compatible `aad_version = 0` legacy fallback!).
     - Implement **zero-residue cryptographic erasure** on `forget_memory_item` (wiping `memory_key`, `content`, `search_summary`, `evidence_quote`, `entities_json`, `ciphertext_blob`, `nonce_b64`, `tag_b64`, `memory_foresights`, vectors, FTS5, + synchronous `memory_scenes` rebuild).
   - `aemeath-ai/src/agent.rs`:
     - **FIX `tool_update_user_block`**: Run `PrivacySensitivityClassifier` instead of hardcoding `Some(L1)` (blocks L3, queues L2 safely!).
     - **FIX mid-loop CaMeL taint**: Track `turn_had_untrusted` across ReAct steps and block `save_memory` / `update_user_block` / `manage_todo` mutations once tainted!
     - **FIX KV-cache prefix stability**: Keep `system_prompt` byte-stable across turns and inject per-turn dynamic recalled memories into a separate user-context block!
     - Apply `strip_external_markdown_images` on assistant replies & randomized 64-bit hex Spotlighting nonces on `<untrusted_data>`.
   - `aemeath-memory/src/sync.rs`:
     - **FIX unencrypted-L2 import bug**: Reject active L2 rows arriving inside unencrypted (`encrypted: false`) sync envelopes!
     - Support reading BOTH Rust snake_case and C# camelCase sync envelope aliases for cross-edition interoperability!
2. **Search Precision, Memory Stability & RAG v4 (`aemeath-memory`, `aemeath-knowledge`)**:
   - Upgrade `LocalSemanticHashEmbedder` with clause-scoped polarity projection (`+1` vs `-1` buckets) so opposing tastes diverge cleanly!
   - Implement **Coverage-Gated Neural Union** in `MemoryVectorIndexService::search_async` (`>=90%` coverage gate else score-space union with fallback hash).
   - Implement **Memory Recall CRAG Abstention Gate** in `CanonicalMemoryManager::recall_sync` + inverse-degree hub damping on 1-hop graph links excluding `supersedes`/`contradicts`.
   - Implement **SlotKeyResolver** + encrypted-L2 `content_hash != old_hash` supersession + `cited_used_count` / `is_pinned` FSRS stability + `speaker_source` anti-echo!
   - Upgrade `LocalKnowledgeService` (RAG v4): Markdown heading breadcrumb extraction into `section_breadcrumb`, `.aemeathignore` filtering, `expand_chunk_context` (`kb.expand_lines`).
3. **Hostable Capabilities & WAL Concurrency (`aemeath-core`, `aemeath-runtime`, `aemeath-app`)**:
   - Upgrade `AssistantDatabase` from single `Mutex<Connection>` to **4-connection WAL ReadPool + serialized WriteConn** (`mmap_size=0` on Windows, writer-first WAL init!) + `PRAGMA data_version` helper!
   - Add `/incognito` command & `is_incognito` thread flag in `LocalIntentRouter` & `NativeReactAgent`!
   - Add `rollover_overdue_reminders()` in `DailyPlannerService` + 5-field `CronScheduleMatcher` in `aemeath-runtime`!
   - Implement real `file.organize` & `feishu.send_message` dispatch wiring in `CapabilityBroker`!

---

## 5. Delivery, Branch & CI/CD Strategy

1. Both `dotnet-author` and `rust-author` implement in isolated `workspace:"share"` worktrees with zero file overlap.
2. `verifier` audits BOTH diffs against `test_plan.md`, runs full `.NET` + `Python` + `Rust` test suites + Release builds + benchmarks, and verifies zero warnings.
3. Coordinator lands:
   - **Normal `.NET/Python` V8 changes** onto a clean feature branch off `main` → PR → all 13 GitHub Actions checks green → squash-merge into `main` → verify post-merge `main` CI 8/8 green!
   - **Pure Rust V8 changes** (rebased/merged with `main` so `rust` stays cleanly in sync!) → push to `origin/rust` → verify `Rust Rewrite CI` green on GitHub Actions!
