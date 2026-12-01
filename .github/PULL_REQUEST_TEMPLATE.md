## Summary

<!-- Explain what changed, why it was needed, and link any relevant issues (`Closes #...`). -->

## Verification Performed

- [ ] `dotnet format AemeathDesktopPet.sln --verify-no-changes`
- [ ] `dotnet build AemeathDesktopPet.sln -c Release`
- [ ] `dotnet test tests/AemeathDesktopPet.Tests/ -c Release`
- [ ] `dotnet test tests/Aemeath.UiTests/ -c Release` (for WPF/UI changes)
- [ ] `ruff check .` & `pytest -v --cov=aemeath_agent` (for Python sidecar changes)
- [ ] `./tools/ci/Test-CiDelivery.ps1` (for CI/CD workflow or contract changes)

## Configuration, Privacy, API-Key & Compatibility Impact

<!-- Explicitly note any changes to `config.json`, DPAPI secret storage, `LocalOnly` egress boundaries, SQLite schema migrations, or Python sidecar API contracts. State "None" if not applicable. -->

- **ExecutionProfile / Privacy Impact**: None
- **Schema / Migration Impact**: None
- **API-Key / Secret Handling Impact**: None

## Visual Proof (WPF UI Changes Only)

<!-- Attach screenshots or GIFs for any visible WPF layout, theme, or animation changes. -->
