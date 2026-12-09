# Evidence: T003 — SQLite ProjectGoogleDocs Table & Owner-Only GoogleDocsAuthStore

## Scope

- Added EF Core migration `src/LexScholar.Infrastructure/Migrations/ProjectGoogleDocs.fs` (`Migration("20261208000000_ProjectGoogleDocs")`) creating `ProjectGoogleDocs (ProjectId TEXT NOT NULL PRIMARY KEY, DocumentId TEXT NOT NULL, LinkedUtc TEXT NOT NULL)` with `FOREIGN KEY (ProjectId) REFERENCES ResearchProjects (Id) ON DELETE CASCADE` (metadata only, zero document text), and updated `WorkspaceDb.fs` (`ProjectGoogleDocRow`) and `WorkspaceDbModelSnapshot.fs`.
- Implemented `src/LexScholar.Infrastructure/ProjectGoogleDocRepository.fs` (`projectExists`, `find`, `save` upsert by `ProjectId`, idempotent `delete`, `storeFor`).
- Implemented atomic owner-only (`0600`) `<DataDirectory>/google-docs-auth.json` (`version: 1`) persistence in `src/LexScholar.Infrastructure/GoogleDocsAuthStore.fs` (`read`, `save`, `delete`, `storeFor`) with malformed/invalid-scope deletion and stale `.tmp` cleanup.
- Added schema, repository, and store tests in `tests/LexScholar.Infrastructure.Tests/ProjectGoogleDocRepositoryTests.fs` and `tests/LexScholar.Infrastructure.Tests/GoogleDocsAuthStoreTests.fs`.

## RED

- Command: `dotnet build tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release --no-restore -warnaserror -nologo -v q -tl:off && XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T003'`
- Result: **4 failed, 7 passed / 11 total** (all 4 new `T003` tests failed against stubs and missing table).

## GREEN

- Command: `dotnet build tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release --no-restore -warnaserror -nologo -v q -tl:off && XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T003'`
- Result: **0 warnings, 0 errors**; `LexScholar.Infrastructure.Tests` (`Task=T003`): **11 passed, 0 failed, 0 skipped**.
- Verified `WorkspaceDbTests` passes with the updated `WorkspaceDbModelSnapshot`.

## Full Suite (CI)

- Full solution build and dual-lane `linux-x64` + `macos-arm64` CI run on the `T003` PR (`build-and-test`).
