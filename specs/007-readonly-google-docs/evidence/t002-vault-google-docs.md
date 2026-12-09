# Evidence: T002 — Single-Lock GoogleDocsAccess Vault & Link Workflows

## Scope

- Implemented `src/LexScholar.Application/GoogleDocsAccess.fs` (registered in `src/LexScholar.Application/LexScholar.Application.fsproj`):
  - Capability records `GoogleAuthStore`, `GoogleOAuthClient`, `GoogleDocsApiClient`, `ProjectGoogleDocStore`.
  - Single-lock `Vault` with `SemaphoreSlim`, generation-tracked `ReadRun` linked cancellation tokens, and 10-minute single-use `PendingAuth` (constant-time `state` verification).
  - `getStatus`, `saveClientConfig` (same case-sensitive `ClientId` preserves tokens and retains secret when blank; changing `ClientId` cancels active reads, clears pending auth, and drops old tokens), `startAuthorization`, `completeAuthorization`, `readDocument` (transparent 5-minute lead refresh, single 401 refresh retry, `InvalidGrant` clearing only tokens while retaining client config), `disconnect` (cancels active reads, deletes store immediately, best-effort revokes refresh token), and `getLink`/`linkDocument`/`unlinkDocument`.
- Added unit tests in `tests/LexScholar.Application.Tests/GoogleDocsAccessTests.fs` (registered in `tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj`).

## RED

- Command: `dotnet build tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj -c Release --no-restore -warnaserror -nologo -v q -tl:off && XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T002'`
- Result: **5 failed, 7 passed / 12 total** (all 5 new `GoogleDocsAccessTests` failed against stub implementation).

## GREEN

- Command: `dotnet build tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj -c Release --no-restore -warnaserror -nologo -v q -tl:off && XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T002'`
- Result: **0 warnings, 0 errors**; `LexScholar.Application.Tests` (`Task=T002`): **12 passed, 0 failed, 0 skipped**.

## Full Suite (CI)

- Full solution build and dual-lane `linux-x64` + `macos-arm64` CI run on the `T002` PR (`build-and-test`).
