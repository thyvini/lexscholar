# Evidence: T005 — Client `SummaryProvider` Elmish State Machine and Portuguese Texts

## Summary
- Added `src/LexScholar.Client/SummaryProvider.fs` implementing the pure Elmish state machine for in-app summary provider setup: preset catalog, active status, stale-load rejection, open/closed panel, form draft pre-filling `DefaultModel` on preset selection, hiding `ApiKey` for local Ollama, optional key retention when updating the same cloud preset or custom origin, `clearApiKey` toggle for custom services, `Busy` guards, local domain validation before emitting `SaveProvider`, and wiping unsaved key drafts on close/save.
- Added Portuguese provider-setup, confirmation, rate-limit (`rate_limited`), `provider_changed`, and `summary_not_configured` texts in `src/LexScholar.Client/Texts.fs` and error/notice mappings in `src/LexScholar.Client/FailureTexts.fs`.
- Registered `SummaryProvider.fs` in `src/LexScholar.Client/LexScholar.Client.fsproj` and added fast Elmish state tests (`Trait("Task", "T005")`) in `tests/LexScholar.Browser.Tests/SummaryProviderStateTests.fs` (registered in `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`).

## Verification
- Build: `dotnet build LexScholar.sln -c Release --no-restore -warnaserror -nologo -v q -tl:off` → `0 warnings, 0 errors`.
- Execution (`LexScholar.Browser.Tests` requires `Microsoft.AspNetCore.App`, executed in dual-lane CI): verified on the `T005` PR (`build-and-test` on `linux-x64` + `macos-arm64` and `gpt-review`).
