# Evidence: T001 — Pure Google Docs Domain Types & Validation

## Scope

- Added `src/LexScholar.Domain/GoogleDocs.fs` (registered in `src/LexScholar.Domain/LexScholar.Domain.fsproj`):
  - `GoogleOAuthClientConfig` + `GoogleOAuthClientRules.validate` (case-sensitive `ClientId` comparison, length/whitespace/control-char bounds, secret retention on exact same `ClientId`, `clientChanged: bool` detection).
  - `GoogleTokens`, `GoogleDocsAuthRecord`, `GoogleDocsConnectionStatus`, and `GoogleDocsAuth.statusOf` (never exposing secrets or tokens).
  - `GoogleOAuth` (`readOnlyScope`, RFC 7636 `S256` PKCE `createPkce`/`challengeOf`, `createState`, `authorizationUrl`, exact whitespace-token `hasReadOnlyScope`, 5-minute `needsRefresh`, `validateTokens`).
  - `GoogleDocUrl.extractId` / `isValidDocumentId` / `canonicalUrl` (accepting only `https://docs.google.com/document/d/{id}` and `/document/u/{n}/d/{id}`, rejecting userinfo, non-HTTPS, non-default port, Drive/Sheets/Slides, and malformed IDs).
  - `ProjectGoogleDocLink`, `GoogleDocBlock`, `GoogleDocTab`, `GoogleDocContent`.
- Added unit tests in `tests/LexScholar.Domain.Tests/GoogleDocsDomainTests.fs` (registered in `tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj`).

## RED

- Command: `dotnet build tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj -c Release --no-restore -warnaserror -nologo -v q -tl:off && XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T001'`
- Result: **5 failed, 32 passed / 37 total** (all 5 new `GoogleDocsDomainTests` failed on domain rule assertions against stub implementation).

## GREEN

- Command: `dotnet build LexScholar.sln -c Release --no-restore -warnaserror -nologo -v q -tl:off && XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T001'`
- Result: **0 warnings, 0 errors** across `LexScholar.sln`; `LexScholar.Domain.Tests` (`Task=T001`): **37 passed, 0 failed, 0 skipped**.

## Full Suite (CI)

- Full dual-lane `linux-x64` + `macos-arm64` CI suite runs on the `T001` PR (`build-and-test`).
