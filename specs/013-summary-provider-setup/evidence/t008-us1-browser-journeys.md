# Evidence: T008 — US1 Real-Browser Chromium & Firefox Journeys

## Scope

- Added real-browser Chromium and Firefox journeys in `tests/LexScholar.Browser.Tests/SummaryProviderJourneyTests.fs` (registered in `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`), tagged `Trait("Task", "T008")` and `Trait("Category", "Browser")`, reusing `Ui.withBrowser` and `FakeChatService`.
- Verifies end-to-end across both browsers:
  1. Zero ChatGPT sign-in buttons (`button[data-oai-siwc-button]`) or ChatGPT copy in first-run onboarding and top bar, plus the unconfigured summary card CTA opening `.provider-panel`.
  2. Preset cloud setup (`Groq`): default model pre-fill (`qwen/qwen3.8-27b`), model override (`llama-3.3-70b-versatile`), API key entry, save with zero external requests, reload persistence, and zero API key leakage in DOM, `localStorage`, `sessionStorage`, or reopened panel input.
  3. Explicit off-machine consent naming active provider/host/model + free-tier privacy notice: Cancel sends nothing, Confirm succeeds and remembers ordinary consent for a second document (`article-pt.pdf`) with the same `(host, model)`, while regeneration still requires fresh consent.
  4. Local `Ollama (local)` setup hiding the API key field, saving with no key, and summarizing + regenerating with zero off-machine consent dialogs.
  5. Historical `"ChatGPT plan"` stored summary provenance remaining visible in `.summary-context` even before configuring a new provider.

## Build Verification

- Command: `dotnet build tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --no-restore -warnaserror -nologo -v q -tl:off`
- Result: **0 warnings, 0 errors**.

## Full Suite (CI)

- Real-browser Chromium and Firefox execution of `SummaryProviderJourneyTests` (`Task=T008`) and the full dual-lane `linux-x64` + `macos-arm64` suite run on the `T008` PR CI check (`build-and-test`) with zero skips.
