# Evidence: T004 — Google OAuth 2.0 & Docs v1 Multi-Tab HTTP Adapters

## Scope

- Implemented `src/LexScholar.Infrastructure/GoogleOAuthClient.fs` (`AllowAutoRedirect = false`, 1 MB response cap, 30s timeout, `exchange` and `refresh` against `https://oauth2.googleapis.com/token` mapping `invalid_grant` to `InvalidGrant` and preserving `refreshToken` when omitted on refresh, best-effort `revoke` against `https://oauth2.googleapis.com/revoke`, `clientFor`, zero token/secret logging).
- Implemented `src/LexScholar.Infrastructure/GoogleDocsClient.fs` (`AllowAutoRedirect = false`, 10 MB bounded response cap, 30s timeout, `GET https://docs.googleapis.com/v1/documents/{id}?includeTabsContent=true`, recursive parser for `tabs` and nested `childTabs` with fallback to top-level `body` extracting headings `1..6`, paragraphs, list items with `nestingLevel`, and tables, typed HTTP status error mapping, `clientFor`, zero token/title/content logging).
- Added adapter and parser tests in `tests/LexScholar.Infrastructure.Tests/GoogleDocsClientsTests.fs`.

## RED

- Command: `dotnet build tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release --no-restore -warnaserror -nologo -v q -tl:off && XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T004'`
- Result: **3 failed, 1 passed / 4 total** (all 3 new `GoogleDocsClientsTests` failed against stub implementations).

## GREEN

- Command: `dotnet build tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release --no-restore -warnaserror -nologo -v q -tl:off && XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T004'`
- Result: **0 warnings, 0 errors**; `LexScholar.Infrastructure.Tests` (`Task=T004`): **4 passed, 0 failed, 0 skipped**.

## Full Suite (CI)

- Full solution build and dual-lane `linux-x64` + `macos-arm64` CI run on the `T004` PR (`build-and-test`).
