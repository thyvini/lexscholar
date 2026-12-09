# Verification Evidence — F008 T004 (SQLite FTS5 RetrievalRepository & PdfText Full/Subset Extraction)

- **Branch**: `feat/f008-retrieval-infra`
- **Scope**: `src/LexScholar.Infrastructure/RetrievalRepository.fs`, `src/LexScholar.Infrastructure/PdfText.fs`, `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj`, `tests/LexScholar.Infrastructure.Tests/RetrievalRepositoryTests.fs`, `tests/LexScholar.Infrastructure.Tests/PdfTextTests.fs`, `tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj`.

## RED

Command:
```sh
XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T004'
```

Result:
- `Falhou! total: 8, falhou: 4, concluído com êxito: 4, ignorados: 0` (all 4 new `T004` tests in `RetrievalRepositoryTests` and `PdfTextTests` failed against stubs).

## GREEN

Command:
```sh
XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T004' --filter-trait 'Task=T002'
```

Result:
- `Aprovado! total: 32, falhou: 0, concluído com êxito: 32, ignorados: 0`.
- Verified BM25 ranking + deterministic tie-breakers, safe `SnippetSegment` parsing via ASCII RS/US markers, scope isolation (`Library | Project | Document`), pending-deletion exclusion, sanitized error codes, F011 `GetPageTexts` grounding loader, and `PdfText.extractAllPages` / `extractSelectedPages` on the real 101-page `too-long.pdf` fixture.

## Full Suite

- Verified via GitHub Actions dual-lane native CI (`linux-x64` + `macos-arm64`) on the `T004` PR.
