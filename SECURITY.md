# Security Policy

## Supported Versions

Security fixes are applied to the latest commit on `main`.

## Security & Privacy Architecture Guarantees

Aemeath Desktop Pet enforces defense-in-depth across its C# WPF host and optional Python sidecar:

1. **ExecutionProfile Enforcement (`LocalOnly` / `Hybrid` / `Cloud`)**:
   - In `LocalOnly`, all non-loopback network egress (cloud LLM APIs, Antigravity cloud dispatch, MCP external tools, cloud STT/TTS/Vision) is strictly blocked at the host boundary.
2. **Encrypted Secret Storage**:
   - User API keys are encrypted at rest via Windows DPAPI (`CurrentUser` scope) in `secrets.vault`, never stored in plaintext inside `config.json`.
   - Sidecar and WPF internal loopback bridges use per-launch ephemeral Bearer tokens.
3. **Secret Redaction & Untrusted Data Quarantine**:
   - Desktop OCR, clipboard, attached files, and local RAG excerpts run secret redaction **before** head/tail truncation and are wrapped in `<untrusted_data>` tags with delimiter breakout neutralization.
   - CaMeL-inspired taint tracking blocks suspicious exfiltration mutations while processing untrusted observations.
4. **Fail-Closed Capabilities & MCP Security**:
   - All mutating actions require explicit `CapabilityBroker` approval with reversible receipts.
   - MCP stdio child processes run with scrubbed allowlisted environments, Windows Job Object containment, static tool-poisoning scans, and fail-closed SHA-256 schema pinning.
   - OpenXML document ingestion prohibits DTD/XXE processing.
5. **Sanctioned Integrations Only**:
   - External assistant integrations (including Google Antigravity) use exclusively official, documented interfaces (`agy` CLI and loopback `ConversationService`), never credential scraping or undocumented proxy bypasses.

## Reporting a Vulnerability

Please **do not** open a public GitHub issue for security vulnerabilities, credential leaks, or sandbox escapes.

Instead:
- Use GitHub's **Security Advisories** (**Security → Advisories → Report a vulnerability**) on this repository, or contact the maintainer (`@RickyT715`) privately.
- Include reproduction steps, affected component/file paths, and potential impact.

We aim to acknowledge reports within 72 hours and ship a verified fix with regression tests and green CI/CD checks.
