# Contributing to Aemeath Desktop Pet

Thank you for your interest in contributing to Aemeath Desktop Pet! This guide explains how to set up your environment, follow our coding conventions, run tests, and submit pull requests.

Please also read our [Code of Conduct](CODE_OF_CONDUCT.md) and [Security Policy](SECURITY.md) before participating.

## Development Environment Setup

### Prerequisites

- **OS**: Windows 10 or Windows 11 (WPF desktop host)
- **.NET SDK**: .NET 8 SDK (version constraint pinned in [`global.json`](global.json))
- **Python** *(optional, for sidecar development)*: Python 3.11 or 3.12
- **Git**: Configured with the repository's `.gitattributes` line-ending rules

### First Build & Test

```powershell
# 1. Restore, build, and verify formatting
dotnet format AemeathDesktopPet.sln --verify-no-changes
dotnet build AemeathDesktopPet.sln -c Release

# 2. Run .NET unit, integration, and security tests
dotnet test tests/AemeathDesktopPet.Tests/ -c Release --no-build

# 3. Run live WPF UI, WCAG contrast, accessibility, and process E2E tests
dotnet test tests/Aemeath.UiTests/ -c Release --no-build
```

### Python Sidecar Setup (Optional)

```powershell
cd python-backend
py -3.12 -m venv .venv
.\.venv\Scripts\Activate.ps1
python -m pip install -e ".[dev]"
ruff check .
pytest -v --cov=aemeath_agent
```

> Do not rely on `/health` alone to validate sidecar startup: FastAPI can report healthy in degraded mode when no LLM provider credentials are configured. Exercise `/agent/invoke` or the Python test suite.

## Repository Layout

- `src/AemeathDesktopPet/` — .NET 8 WPF desktop application (`Host/`, `Views/`, `ViewModels/`, `Models/`, `Services/`, `Engine/`, `Themes/`, `Resources/`)
- `python-backend/aemeath_agent/` — Optional FastAPI / LangGraph sidecar (`agent/`, `api/`, `rag/`, `stt/`, `tools/`, `vision/`)
- `tests/AemeathDesktopPet.Tests/` — xUnit unit, integration, security, and stress tests
- `tests/Aemeath.UiTests/` — Live WPF visual, WCAG contrast, layout, and compiled-exe E2E tests
- `docs/` — Architecture docs, PDF guides, ADRs, PRDs, and archived early designs (`docs/archive/`)
- `tools/` — CI delivery and verification scripts

## Coding Style & Engineering Rules

All style rules are enforced via [`.editorconfig`](.editorconfig), [`Directory.Build.props`](Directory.Build.props), [`Directory.Packages.props`](Directory.Packages.props), and [`python-backend/pyproject.toml`](python-backend/pyproject.toml):

- **C#**:
  - 4-space indentation, UTF-8, CRLF endings, file-scoped namespaces, nullable-safe code.
  - `PascalCase` for types/members, `I` prefix for interfaces, `_camelCase` for private fields.
  - Manage all NuGet package versions centrally in [`Directory.Packages.props`](Directory.Packages.props) — do not hardcode `Version=` inside `.csproj` files.
  - Keep UI logic out of `.xaml.cs` code-behind when it belongs in a ViewModel or Service.
  - Maintain **zero compiler/analyzer warnings** on `dotnet build AemeathDesktopPet.sln -c Release`.
- **XAML / XML / JSON / YAML**: 2-space indentation.
- **Python**: 4-space indentation, `snake_case`, 100-character max line length, passing `ruff check .`.

## Privacy, Security & Frozen Verification Boundaries

- **Never** store API keys, tokens, or L2/L3 personal secrets in plaintext inside `config.json`, `assistant.db` plaintext columns, or committed files. Use Windows DPAPI (`ISecretStore` / `secrets.vault`) and `MemoryCryptoService`.
- **Never** bypass `PolicyEngine` (`LocalOnly` / `Hybrid` / `Cloud`), `CapabilityBroker` approval gates, `<untrusted_data>` quarantine, or `ContextualIntegrityGate` privacy tiers (`L0–L3`).
- **Never** modify frozen verification evidence under `docs/verification/**` or `REQUIREMENTS.md` unless explicitly executing a governance update.
- **Never** commit real credentials or synthetic key prefixes resembling live provider tokens.

## Branching, Commits & Pull Requests

1. Create a descriptive branch from `main` (e.g., `feat/<topic>`, `fix/<issue>`, `docs/<topic>`, `chore/<topic>`).
2. Write concise, imperative commit messages (e.g., `Fix L2 tombstone hash check` or `Add Feishu calendar sync`).
3. **Commit Hygiene**: Do not include `Co-Authored-By:` trailers or automated AI tool attribution lines (enforced by `.github/workflows/pr-governance.yml`).
4. Before opening a PR, run all relevant local formatters, builds, and test suites.
5. Fill out [`.github/PULL_REQUEST_TEMPLATE.md`](.github/PULL_REQUEST_TEMPLATE.md), noting configuration, privacy, API-key, or compatibility impacts, and attach screenshots/GIFs for visible WPF UI changes.
6. All 13 required GitHub Actions checks (CI, CodeQL C#/Python, CVE/SBOM/Secret Hygiene, Live Sidecar & WPF GUI E2E, PR Governance) must pass before merge.

## Reporting Bugs & Requesting Features

- Use the structured [Bug Report](.github/ISSUE_TEMPLATE/bug_report.yml) or [Feature Request](.github/ISSUE_TEMPLATE/feature_request.yml) templates.
- For security vulnerabilities, **do not** open a public issue — follow [SECURITY.md](SECURITY.md).
