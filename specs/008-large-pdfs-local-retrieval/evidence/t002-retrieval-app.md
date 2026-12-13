# Verification Evidence — F008 T002 (F011-Ready Retrieval Port & Background Indexer)

- **Branch**: `feat/f008-retrieval-app`
- **Scope**: `src/LexScholar.Application/Retrieval.fs`, `src/LexScholar.Application/RetrievalIndexer.fs`, `src/LexScholar.Application/LexScholar.Application.fsproj`, `tests/LexScholar.Application.Tests/RetrievalTests.fs`, `tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj`.

## RED

Command:
```sh
XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T002'
```

Result:
- `Falhou! total: 16, falhou: 4, concluído com êxito: 12, ignorados: 0` (all 4 new `RetrievalTests` failed against stubbed `Retrieval` and `RetrievalIndexer`).

## GREEN

Command:
```sh
XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T002'
```

Result:
- `Aprovado! total: 16, falhou: 0, concluído com êxito: 16, ignorados: 0`.

## Full Suite

- Verified via GitHub Actions dual-lane native CI (`linux-x64` + `macos-arm64`) on the `T002` PR.
