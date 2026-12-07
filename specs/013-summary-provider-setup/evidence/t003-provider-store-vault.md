# Evidence: T003 — Atomic Owner-Only `SummaryProviderStore` and `SummaryProviderAccess.Vault`

## Summary
- Implemented `src/LexScholar.Infrastructure/SummaryProviderStore.fs` storing `<DataDirectory>/summary-provider.json` (`version: 1`) atomically via `0600` (`UnixFileMode.UserRead ||| UnixFileMode.UserWrite`) temporary files, flushing to disk before `File.Move(..., true)`, deleting malformed/tampered files and `.tmp` leftovers, and providing best-effort `cleanupLegacyChatGpt` for `chatgpt-signin.json`, `chatgpt-signin.json.*.tmp`, and `chatgpt-welcome-shown`.
- Implemented `src/LexScholar.Application/SummaryProviderAccess.fs` with a single-lock `Vault`, linked `SendRun` cancellation tokens, `getStatus`, `save` (validating via `SummaryProvider.validate`, preserving store and runs on error, cancelling active runs on config change), `remove` (cancelling runs and deleting store), and `prepareSend` (persisting `Confirmed = true` once per cloud `(Endpoint, Model)` for ordinary summaries, requiring `confirmSend = true` on every cloud regeneration, and skipping confirmation for local loopback endpoints).
- Added unit/integration tests (`Trait("Task", "T003")`) in `tests/LexScholar.Infrastructure.Tests/SummaryProviderStoreTests.fs` and `tests/LexScholar.Application.Tests/SummaryProviderAccessTests.fs`.

## Security & Storage Notes
- Verified POSIX file mode `0600` on `summary-provider.json` across initial writes and atomic overwrites (`SummaryProviderStoreTests`).
- Verified failed writes against a read-only data directory preserve the previous valid `summary-provider.json` untouched.
- Verified tampered preset endpoints, wrong schema versions, missing required cloud keys, and non-loopback HTTP custom URLs are rejected and deleted on read.
- Verified `cleanupLegacyChatGpt` never throws on read-only directories and reports `false` so startup can log a sanitized warning without blocking.

## Verification

### RED (stubs in place, failing assertions)
- Build: `dotnet build` for `Application.Tests` and `Infrastructure.Tests` with `-warnaserror` → `0 warnings, 0 errors`.
- Tests (`Task=T003`):
  - `LexScholar.Application.Tests` → `total: 17, failed: 4, passed: 13, skipped: 0` (exit code 2).
  - `LexScholar.Infrastructure.Tests` → `total: 38, failed: 6, passed: 32, skipped: 0` (exit code 2).

### GREEN (implementation complete)
- Build: `dotnet build LexScholar.sln -c Release --no-restore -warnaserror -nologo -v q -tl:off` → `0 warnings, 0 errors`.
- Tests (`Task=T003`):
  - `LexScholar.Application.Tests` → `total: 17, failed: 0, passed: 17, skipped: 0`.
  - `LexScholar.Infrastructure.Tests` → `total: 38, failed: 0, passed: 38, skipped: 0`.
- Full CI (`build-and-test`, `linux-x64` + `macos-arm64`) and `gpt-review`: recorded on the PR for T003 (`$16u`).
