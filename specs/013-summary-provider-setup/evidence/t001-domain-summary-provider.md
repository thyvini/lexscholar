# Evidence: T001 — Domain `ServiceLocation` and `SummaryProvider` Presets & Validation

## Summary
- Restored `ServiceLocation` (`Local | Elsewhere`) and `ServiceLocation.classify` in `src/LexScholar.Domain/Summaries.fs`.
- Added `src/LexScholar.Domain/SummaryProvider.fs` defining `ProviderId`, the 6 curated presets (`gemini`, `openai`, `claude`, `groq`, `openrouter`, `ollama`), `SummaryProviderConfig`, `SummaryProviderStatus`, `ProviderValidationError`, `ProviderSaveInput`, `SummaryProvider.validate`, and `SummaryProvider.statusOf`.
- Added `Trait("Task", "T001")` unit tests in `tests/LexScholar.Domain.Tests/SummaryRulesTests.fs` and `tests/LexScholar.Domain.Tests/SummaryProviderTests.fs`.

## Verification

### RED (stubs in place, failing assertions)
- Build: `dotnet build tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj -c Release --no-restore -warnaserror -nologo -v q -tl:off` → `0 warnings, 0 errors`.
- Tests: `dotnet test --project tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T001'` → `total: 32, failed: 26, passed: 6, skipped: 0` (exit code 2).

### GREEN (implementation complete)
- Build: `dotnet build LexScholar.sln -c Release --no-restore -warnaserror -nologo -v q -tl:off` → `0 warnings, 0 errors`.
- Tests (`Task=T001`): `dotnet test --project tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T001'` → `total: 32, failed: 0, passed: 32, skipped: 0`.
- Full CI (`build-and-test`, `linux-x64` + `macos-arm64`) and `gpt-review`: recorded on the PR for T001 (`$16r`).
