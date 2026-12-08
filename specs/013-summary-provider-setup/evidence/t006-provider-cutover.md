# Evidence: T006 — Atomic Cutover to `SummaryProvider` + `ChatCompletions` and Complete ChatGPT OAuth Removal

## Summary
- Switched `src/LexScholar.Server/Endpoints.fs` and `src/LexScholar.Server/SummaryEndpoints.fs` from `ChatGptAccess.Vault` + `ResponsesApi` to `SummaryProviderAccess.Vault` + `ChatCompletions` (`503 summary_not_configured`, `409 confirmation_required` with `providerLabel`/`serviceHost`/`model`, `429 -> rate_limited`, `provider_changed`, `ServiceHost = config.Endpoint.Host`, and local loopback endpoints skipping off-machine confirmation).
- Updated `src/LexScholar.Application/Summarize.fs` and `SummaryJobs.fs` to remove obsolete ChatGPT-plan error cases (`UsageLimitReached`, `SignedOut`, `NoPlanAccess`) and report cancelled runs as `provider_changed`.
- Updated `src/LexScholar.Client/Summary.fs`, `SummaryStatus.fs`, `Texts.fs`, `FailureTexts.fs`, `App.fs`, and `wwwroot/app.css` to replace ChatGPT sign-in with the Portuguese in-app `Serviço de resumo` panel (top bar, onboarding step 3, unconfigured summary CTA, updated `send-dialog` with active provider/host/model and free-tier privacy notice, local regeneration without off-machine consent, and preserved historical provenance display).
- Deleted all 18 ChatGPT OAuth production files, assets, and obsolete test files (`ChatGptSignIn.fs`, `ChatGptAccess.fs`, `ChatGptCredentials.fs`, `OpenAiAuth.fs`, `ResponsesApi.fs`, `ChatGptEndpoints.fs`, `ChatGpt.fs`, `chatgpt-logo-white.svg`, `FakeOpenAi.fs`, and all obsolete ChatGPT test files across all 10 `.fsproj` files).
- Migrated `TestHarness.fs` (`seedProvider`/`seedUnconfirmedProvider`/`seedLocalProvider`), all server contract/race/security tests, Elmish state tests, `Ui.fs`, and Playwright browser journeys to `FakeChatService` and in-app provider setup.

## Verification
- Build: `dotnet build LexScholar.sln -c Release --no-restore -warnaserror -nologo -v q -tl:off` → `0 warnings, 0 errors`.
- Local unit test suites:
  - `LexScholar.Domain.Tests` → `99/99 passed, 0 failed, 0 skipped`.
  - `LexScholar.Application.Tests` → `53/53 passed, 0 failed, 0 skipped`.
  - `LexScholar.Infrastructure.Tests` → `189/189 passed, 0 failed, 0 skipped`.
- Stray-reference check: `grep -rni "chatgpt\|siwc\|oai-" src/` returns only `SummaryProviderStore.cleanupLegacyChatGpt`.
- Full dual-lane CI (`build-and-test`, `linux-x64` + `macos-arm64`, including `Server.Tests` + Chromium/Firefox `Browser.Tests`) and `gpt-review`: verified on the `T006` PR (`$16x`).
