# Verification Evidence — F008 T011 (Backfill, Deletion-Race, Export/Log Hygiene & F011 Port)

- **Branch**: `feat/f008-retrieval-hygiene`
- **Scope**: `tests/LexScholar.Server.Tests/RetrievalHygieneTests.fs`, `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`.

## Verification

- Local Release compilation (`dotnet build tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --no-restore -warnaserror`) succeeded with 0 warnings and 0 errors.
- Full `LexScholar.Server.Tests` execution (including `Trait("Task", "T011")`: startup backfill skipping pending deletions, mid-indexing library deletion fencing + FTS5 `integrity-check`, ZIP export exclusion of derived index data, `CapturingProvider` zero query/PDF-text log leak check, and F011 `Retrieval.search` + `Retrieval.loadPassages` grounding port) verified via GitHub Actions dual-lane native CI (`linux-x64` + `macos-arm64`) on the `T011` PR.
