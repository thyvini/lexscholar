# Evidence: T007 — Startup Legacy ChatGPT Cleanup & Upgrade Verification

## Scope

- Wired `SummaryProviderStore.cleanupLegacyChatGpt` into `StorageCleanup.run` (`src/LexScholar.Infrastructure/StorageCleanup.fs`) and exposed `LegacyCredentialCleanupIncomplete: bool` on `CleanupReport`.
- Reordered `SummaryProviderStore.fs` ahead of `StorageCleanup.fs` in `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj` and guarded `cleanupLegacyChatGpt` against non-file legacy entries without deleting directories.
- Logged a sanitized startup warning in `src/LexScholar.Server/Program.fs` when `cleanup.LegacyCredentialCleanupIncomplete` is true (never blocking startup, never logging paths or secrets) and replaced the obsolete `/auth/callback` logging comment.
- Added `T007` tests in `tests/LexScholar.Infrastructure.Tests/StorageCleanupTests.fs` and `tests/LexScholar.Server.Tests/SummaryProviderContractTests.fs` verifying startup deletion, sanitized warning without blocking startup, `404` on all five removed F005 routes (`/api/summary/destinations`, `/api/chatgpt/sign-in`, `/auth/callback`, `/api/chatgpt/sign-out`, `/api/chatgpt/welcome/dismiss`), and historical `"ChatGPT plan"` summaries remaining readable and exported in ZIP archives.

## RED

- Command: `dotnet build tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release --no-restore -warnaserror -nologo -v q -tl:off && XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T007'`
- Result: **2 failed / 2 total** — `startup cleanup deletes legacy ChatGPT sign-in files and preserves summary-provider.json` failed with `Assert.False() Failure (Expected: False, Actual: True)` because `StorageCleanup.run` had not yet wired `SummaryProviderStore.cleanupLegacyChatGpt`.

## GREEN

- Command: `dotnet build LexScholar.sln -c Release --no-restore -warnaserror -nologo -v q -tl:off && XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T007'`
- Result: **0 warnings, 0 errors** across `LexScholar.sln`; `LexScholar.Infrastructure.Tests` (`Task=T007`): **2 passed, 0 failed, 0 skipped**.
- Regression check (`Task=T003` in `LexScholar.Infrastructure.Tests`): verified all `SummaryProviderStore` tests remain green.

## Full Suite (CI)

- Server tests (`SummaryProviderContractTests` `T007` upgrade/404/historical-export tests) and the full dual-lane `linux-x64` + `macos-arm64` test suite run on the `T007` PR CI check (`build-and-test`).
