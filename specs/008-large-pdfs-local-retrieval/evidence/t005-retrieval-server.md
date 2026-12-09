# Verification Evidence — F008 T005 (Server Retrieval Endpoints, Backfill & Import/Deletion Wiring)

- **Branch**: `feat/f008-retrieval-server`
- **Scope**: `src/LexScholar.Server/RetrievalEndpoints.fs`, `src/LexScholar.Server/LexScholar.Server.fsproj`, `src/LexScholar.Server/Endpoints.fs`, `src/LexScholar.Server/LibraryEndpoints.fs`, `src/LexScholar.Server/LibraryDeletionEndpoints.fs`, `tests/LexScholar.Server.Tests/TestHarness.fs`, `tests/LexScholar.Server.Tests/RetrievalContractTests.fs`, `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`.

## Verification

- Local Release compilation (`dotnet build tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --no-restore -warnaserror`) succeeded with 0 warnings and 0 errors.
- Full `LexScholar.Server.Tests` execution (including `Trait("Task", "T005")`) verified via GitHub Actions dual-lane native CI (`linux-x64` + `macos-arm64`) on the `T005` PR (local dev machine omits `Microsoft.AspNetCore.App` shared runtime).
