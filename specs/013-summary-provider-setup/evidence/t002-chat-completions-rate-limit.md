# Evidence: T002 — Recovered `ChatCompletions.fs` and Fail-Fast HTTP 429 (`RateLimited`)

## Summary
- Recovered `src/LexScholar.Infrastructure/ChatCompletions.fs` from commit `2891fe0` (preserving `AllowAutoRedirect = false`, `connectLoopbackOnly` + `UseProxy = false` for `ServiceLocation.Local`, 1 MB `maximumResponseBytes` cap, header+body timeout enforcement, sanitized 300-char `errorMessage` redacting `apiKey` as `"[key]"`, and zero-content logging).
- Added `Summarize.ServiceError.RateLimited of message: string option` to `src/LexScholar.Application/Summarize.fs`, mapping HTTP `429` in `ChatCompletions.fs` fail-fast with zero automatic retries, providing distinct `failureDetail` wording, and stripping service prose on `RateLimited` when a researcher instruction was supplied.
- Recovered and extended `tests/LexScholar.Infrastructure.Tests/ChatCompletionsTests.fs` and extended `tests/LexScholar.Application.Tests/SummarizeTests.fs` with `Trait("Task", "T002")` coverage.

## Verification

### RED (429 / RateLimited tests before mapping)
- Build: `dotnet build tests/LexScholar.Application.Tests/...` and `tests/LexScholar.Infrastructure.Tests/...` with `-warnaserror` → `0 warnings, 0 errors`.
- Tests (`Task=T002`):
  - `LexScholar.Application.Tests` → `total: 7, failed: 1, passed: 6, skipped: 0` (exit code 2).
  - `LexScholar.Infrastructure.Tests` → `total: 35, failed: 2, passed: 33, skipped: 0` (exit code 2).

### GREEN (implementation complete)
- Build: `dotnet build LexScholar.sln -c Release --no-restore -warnaserror -nologo -v q -tl:off` → `0 warnings, 0 errors`.
- Tests (`Task=T002`):
  - `LexScholar.Application.Tests` → `total: 7, failed: 0, passed: 7, skipped: 0`.
  - `LexScholar.Infrastructure.Tests` → `total: 35, failed: 0, passed: 35, skipped: 0`.
- Full CI (`build-and-test`, `linux-x64` + `macos-arm64`) and `gpt-review`: recorded on the PR for T002 (`$16s`).
