# Evidence: T011 — Documentation Reconciliation & Quickstart Validation (F013)

## Documentation Reconciled

- [`docs/local-workspace.md`](../../../docs/local-workspace.md): replaced ChatGPT sign-in instructions and data-directory rows with `summary-provider.json` (`0600`), automatic startup deletion of legacy ChatGPT files, the six curated presets + **Outro serviço compatível**, cloud off-machine confirmation with free-tier reminder, local Ollama loopback isolation without consent prompts, fail-fast HTTP `429` handling, and **Remover configuração** behavior.
- [`docs/specification-index.md`](../../../docs/specification-index.md): added F013 delivery entry on `release/0.5.4`, marked F005 superseded/removed by F013 while keeping historical `"ChatGPT plan"` summaries readable and exportable, and updated explicit precedence rules.
- [`docs/agents/codebase.md`](../../../docs/agents/codebase.md): updated the architecture map, F013 summary note, and test harness guide (`SummaryProvider*`, `ChatCompletions.fs`, `FakeChatService.fs`, `SummaryJobsAccess.seed*`, `Ui.configure*`, `SummaryProviderJourneyTests.fs`) and removed obsolete F005 ChatGPT references.

## Quickstart Verification Matrix (`specs/013-summary-provider-setup/quickstart.md`)

All four quickstart validation scenarios and success criteria (`SC-001`–`SC-005`) are backed by automated tests passing on dual-lane `linux-x64` (`ubuntu-24.04`) and `macos-arm64` (`macos-15`) CI with zero skips:

| Quickstart Scenario | Criteria | Verification Evidence & PRs |
|---|---|---|
| 1. Preset cloud setup, off-machine consent cadence, restart persistence, and secret hygiene | SC-001, SC-003, SC-005 | `T001` (PR #233), `T002` (PR #234), `T003` (PR #235), `T004` (PR #236), `T005` (PR #237), `T006` (PR #238, CI `47906522351`), `T008` (PR #240, CI `47918973385`: Chromium + Firefox Groq setup, reload, DOM/`localStorage`/`sessionStorage` hygiene, cancel/confirm/remember/regen cadence) |
| 2. Local Ollama setup with zero API key, loopback isolation, and zero off-machine prompts | SC-004 | `T001` (`ServiceLocation.classify`), `T002` (`ChatCompletions.connectLoopbackOnly` + `UseProxy = false`), `T003`/`T004`/`T006`, `T008` (PR #240, CI `47918973385`: Chromium + Firefox Ollama summarize + regenerate with zero `alertdialog` prompts) |
| 3. Custom compatible service (`Outro serviço compatível`), insecure remote HTTP rejection, model-only key retention, live cancellation, and credential removal | SC-004, SC-005 | `T009` (PR #241, CI `47932054317`: Elmish + Server custom HTTPS/loopback, `clearApiKey`, insecure HTTP rejection without overwrite, model-only key retention with consent reset, host-change key drop), `T010` (PR #242, CI `47948827099`: live `PUT`/`DELETE` cancellation of held summary/regeneration, `provider_changed`, `summary-provider.json` deletion, preserved SQLite summary, `CapturingProvider` log & browser storage secret canaries) |
| 4. Upgrade from v0.5.3, legacy ChatGPT startup cleanup, `404` on removed routes, and historical `"ChatGPT plan"` summary readability & ZIP export | SC-002 | `T007` (PR #239, CI `47911961393`: `StorageCleanup` + `Program.fs` startup deletion & sanitized incomplete warning, `404` on all 5 removed F005 routes, historical `"ChatGPT plan"` read + ZIP export), `T008` (PR #240: Chromium + Firefox historical `"ChatGPT plan"` provenance rendering) |

## Codebase Cleanliness Check

- Verified zero remaining active ChatGPT OAuth code or UI assets under `src/` (`grep -rni "chatgpt\|siwc\|oai-" src/` matches only `SummaryProviderStore.cleanupLegacyChatGpt` and its startup call in `StorageCleanup.fs`).
- Docs-only PR for `T011` validates the CI `changes` fast path while keeping `build-and-test` required.
- Note: Automated Chromium/Firefox verification against `FakeChatService` establishes full in-app setup, consent, isolation, cancellation, and hygiene behavior; live third-party provider API-key smoke testing with a real researcher account remains an optional owner check outside CI.
