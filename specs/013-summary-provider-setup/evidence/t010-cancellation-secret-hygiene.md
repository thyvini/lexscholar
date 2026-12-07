# Evidence: T010 — Live Provider Switch/Removal Cancellation & Secret Hygiene Canaries

## Scope

- Hardened `SummaryEndpoints.runJob` (`src/LexScholar.Server/SummaryEndpoints.fs`) to check `job.Token.IsCancellationRequested` before committing `Ok validated`, preventing a cancelled `SendRun` from completing or overwriting a saved SQLite summary even if the upstream provider answered right as the provider changed or was removed.
- Added `T010` server contract tests in `tests/LexScholar.Server.Tests/SummaryProviderContractTests.fs` verifying:
  - `PUT /api/summary/provider` while an ordinary summary is held cancels `FakeChatService`, settles with `status = "failed"` / `code = "provider_changed"`, and leaks zero occurrences of sentinel API keys, user instructions, or document text into HTTP responses or `CapturingProvider` host logs.
  - `DELETE /api/summary/provider` while a regeneration is held deletes `summary-provider.json`, cancels `FakeChatService`, fails the regeneration with `provider_changed`, preserves the previously saved SQLite summary intact, and leaks zero sentinel secrets or feedback into HTTP responses or host logs.
- Added Chromium and Firefox real-browser journey (`Trait("Task", "T010")`) in `tests/LexScholar.Browser.Tests/SummaryProviderJourneyTests.fs` verifying live provider removal (`Remover configuração`) while regeneration is in flight cancels cleanly, removes `summary-provider.json`, preserves the saved summary in `.summary-points`, shows the Portuguese `provider_changed` alert, and leaves zero sentinel API key in DOM, `localStorage`, or `sessionStorage`.

## Build Verification

- Command: `dotnet build LexScholar.sln -c Release --no-restore -warnaserror -nologo -v q -tl:off`
- Result: **0 warnings, 0 errors**.

## Full Suite (CI)

- Server cancellation/hygiene tests, Chromium/Firefox live-removal journeys, and the full dual-lane `linux-x64` + `macos-arm64` suite run on the `T010` PR CI check (`build-and-test`) with zero skips.
