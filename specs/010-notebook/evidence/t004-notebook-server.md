# Verification Evidence — F010 T004 (Notebook HTTP Endpoints & Security/Log-Canary Contract Tests)

- **Branch**: `feat/f010-notebook-server`
- **Card**: `$17r`
- **Scope**: `src/LexScholar.Server/NotebookEndpoints.fs`, `src/LexScholar.Server/Endpoints.fs`, `src/LexScholar.Server/LexScholar.Server.fsproj`, `tests/LexScholar.Server.Tests/NotebookContractTests.fs`, `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`.

## RED

Command:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --filter-class 'LexScholar.Server.Tests.NotebookContractTests'
```

Result:
- Contract tests written before mapping `NotebookEndpoints`: **7 total, 7 failed, 0 passed** (404s).

## GREEN

Commands:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet build LexScholar.sln -c Release --no-restore -warnaserror
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --no-build --filter-class 'LexScholar.Server.Tests.NotebookContractTests'
```

Result:
- Build: 0 warnings, 0 errors (`-warnaserror`).
- `NotebookContractTests`: **7 passed, 0 failed, 0 skipped** (CRUD, `201 + Location`, `204`, `Cache-Control: no-store`, 256 KiB body cap, `LibraryCoordination.Mutation`, exact `400 invalid_note` reasons, `404` isolation, Host/Origin/CSRF enforcement, and `CapturingProvider` zero-content-log verification).
- Full dual-lane native CI (`linux-x64` + `macos-arm64`) runs on this PR against `release/0.8.0`.
