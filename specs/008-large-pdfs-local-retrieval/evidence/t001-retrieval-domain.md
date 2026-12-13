# Verification Evidence — F008 T001 (Pure Retrieval & Page Selection Domain)

- **Branch**: `feat/f008-retrieval-domain`
- **Scope**: `src/LexScholar.Domain/Retrieval.fs`, `src/LexScholar.Domain/LexScholar.Domain.fsproj`, `tests/LexScholar.Domain.Tests/RetrievalDomainTests.fs`, `tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj`.

## RED

Command:
```sh
XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T001'
```

Result:
- `Falhou! total: 42, falhou: 5, concluído com êxito: 37, ignorados: 0` (all 5 new `RetrievalDomainTests` failed with assertion errors against the stubbed `RetrievalQuery.parse` and `PageSelection`).

## GREEN

Command:
```sh
XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T001'
```

Result:
- `Aprovado! total: 42, falhou: 0, concluído com êxito: 42, ignorados: 0`.
- Full solution Release build (`dotnet build LexScholar.sln -c Release --no-restore -warnaserror`) succeeded with 0 warnings and 0 errors.

## Full Suite

- Verified via GitHub Actions dual-lane native CI (`linux-x64` + `macos-arm64`) on the `T001` PR.
