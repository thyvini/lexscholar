# Verification Evidence — F008 T008 (Server SummaryEndpoints SelectedPages & Large-PDF Contract Tests)

- **Branch**: `feat/f008-large-pdf-summary-server`
- **Scope**: `src/LexScholar.Server/SummaryEndpoints.fs`, `tests/LexScholar.Server.Tests/LargePdfSummaryContractTests.fs`, `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`.

## Verification

- Local Release compilation (`dotnet build src/LexScholar.Server/LexScholar.Server.fsproj -c Release --no-restore -warnaserror` and `LexScholar.Server.Tests`) succeeded with 0 warnings and 0 errors.
- Full `LexScholar.Server.Tests` execution (including `Trait("Task", "T008")`) verified via GitHub Actions dual-lane native CI (`linux-x64` + `macos-arm64`) on the `T008` PR.
