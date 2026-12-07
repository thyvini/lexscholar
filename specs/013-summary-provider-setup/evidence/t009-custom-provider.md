# Evidence: T009 — US2 Custom Compatible Service & Model-Only Key Retention

## Scope

- Hardened the **Outro serviço compatível** (`Custom`) UI and state transitions:
  - Fixed `SummaryProvider.EditEndpoint` (`src/LexScholar.Client/SummaryProvider.fs`) to clear `Draft.ClearApiKey` when switching away from the saved custom host so the optional API key input is never left disabled after the clear-key checkbox hides.
  - Added `novalidate` on the provider setup `<form>` in `src/LexScholar.Client/App.fs` so invalid custom URLs always run `SummaryProvider.Submit` and render LexScholar's accessible Portuguese `role="alert"` validation errors rather than browser-native HTML5 tooltips.
- Added dedicated `T009` Elmish state tests in `tests/LexScholar.Browser.Tests/SummaryProviderStateTests.fs` covering custom endpoint local validation (`missing_endpoint`, `invalid_endpoint`, `insecure_remote_endpoint`), loopback HTTP submission without an API key, `clearApiKey` toggling/re-typing, and clearing `ClearApiKey` on custom host change.
- Added dedicated `T009` HTTP contract tests in `tests/LexScholar.Server.Tests/SummaryProviderContractTests.fs` verifying:
  - Updating only the model on a confirmed cloud preset retains the saved API key (`Authorization: Bearer ...`) without re-pasting it and resets ordinary consent (`confirmed = false`, triggering `409 confirmation_required`).
  - Custom HTTPS and loopback HTTP services work end-to-end, insecure remote HTTP is rejected (`400 insecure_remote_endpoint`) without overwriting active config, switching custom hosts drops the prior host's saved key and resets consent, and loopback custom HTTP summarizes without off-machine consent or an `Authorization` header.

## Build Verification

- Command: `dotnet build LexScholar.sln -c Release --no-restore -warnaserror -nologo -v q -tl:off`
- Result: **0 warnings, 0 errors**.

## Full Suite (CI)

- Server contract tests (`SummaryProviderContractTests` `Task=T009`), Elmish state tests (`SummaryProviderStateTests` `Task=T009`), and the full dual-lane `linux-x64` + `macos-arm64` suite run on the `T009` PR CI check (`build-and-test`) with zero skips.
