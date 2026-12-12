# Verification Evidence — F008 T008 (Server SummaryEndpoints SelectedPages & Large-PDF Contract Tests)

- **Branch**: `feat/f008-large-pdf-summary-server`
- **Scope**: `src/LexScholar.Server/SummaryEndpoints.fs`, `tests/LexScholar.Server.Tests/LargePdfSummaryContractTests.fs`, `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`.

## GREEN

Command (SDK 10.0.116, which ships the `Microsoft.AspNetCore.App` shared framework):
```sh
dotnet build tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release -warnaserror
XDG_DATA_HOME=/tmp/xdg dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --no-build --filter-trait 'Task=T008'
```

Result:
- Build: 0 warnings, 0 errors.
- `Aprovado! total: 9, falhou: 0, ignorados: 0` (14 s).

## Notes

- `FakeChatService` numbers calls from 1 (`Interlocked.Increment`), but the new
  test scripted the hallucinated answer for call `0`, so the first request
  received the regeneration answer instead: the saved summary then had one
  point and zero omitted points, and the `omittedPoints = 1` assertion failed.
  The script now answers `answerV1` on call `1`. The production path was
  unaffected; the assertion that the hallucinated page-1 citation is dropped
  now actually runs.
- This branch is stacked on `feat/f008-retrieval-server` (T005) and was merged
  with its tip before opening the PR.
