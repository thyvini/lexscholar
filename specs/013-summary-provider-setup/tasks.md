---

description: "Dependency-ordered vertical-slice task list for F013 — In-App Summary Provider Setup"
---

# Tasks: In-App Summary Provider Setup

**Input**: Design documents from `specs/013-summary-provider-setup/`

**Prerequisites**: [plan.md](plan.md), [spec.md](spec.md), [research.md](research.md), [data-model.md](data-model.md), [contracts/provider-api.md](contracts/provider-api.md), [quickstart.md](quickstart.md)

**Tests**: Test-first (RED → GREEN) per `AGENTS.md`. Every task delivers one cohesive vertical slice with tests tagged `Trait("Task", "Txxx")` so every PR builds with `-warnaserror` and passes full dual-lane CI with zero skips.

**Organization**: Organized by foundational slices, then User Story 1 (P1 MVP), User Story 2 (P2), and Polish, sequenced so no intermediate PR breaks existing server or browser tests before the atomic switchover in `T006`.

## Format: `[ID] [P?] [Story] Description`

- **[P]**: Can run in parallel (disjoint files, no incomplete dependencies)
- **[Story]**: Maps to user stories in `spec.md` (`[US1]`, `[US2]`)

---

## Phase 1 & 2: Foundational (Blocking Prerequisites)

**Purpose**: Pure domain rules, recovered OpenAI-compatible HTTP client, and owner-only atomic persistence + vault coordination (all additive — zero breakage to existing code).

- [x] T001 Restore `ServiceLocation` (`Local | Elsewhere` and `ServiceLocation.classify` accepting `localhost` case-insensitively and loopback IP literals `127.0.0.0/8`, `::1`, bracketed IPv6, classifying private IPs and `0.0.0.0` as `Elsewhere`) in `src/LexScholar.Domain/Summaries.fs`, add `src/LexScholar.Domain/SummaryProvider.fs` (defining `ProviderId` `Gemini | OpenAi | Claude | Groq | OpenRouter | Ollama | Custom` with wire codes `"gemini"`, `"openai"`, `"claude"`, `"groq"`, `"openrouter"`, `"ollama"`, `"custom"`; the 6 curated `ProviderPreset` definitions with fixed trusted endpoints and editable default models; `SummaryProviderConfig`, `SummaryProviderStatus`, `ProviderValidationError`, and `SummaryProvider.validate` taking `clearApiKey: bool` and enforcing trimmed non-empty `Model` `<= 200` chars with no control chars, trimmed non-empty `ApiKey` `<= 4096` chars with no control/newline chars required for the 5 cloud presets unless updating the same preset/host, `None` for Ollama, optional for Custom with `clearApiKey = true` clearing any saved optional key, custom `Endpoint` requiring scheme `https` or loopback `http` with no userinfo/query/fragment, and preserving `Confirmed` only when `Provider`, `Endpoint`, and `Model` are unchanged), register in `src/LexScholar.Domain/LexScholar.Domain.fsproj`, and add unit tests in `tests/LexScholar.Domain.Tests/SummaryRulesTests.fs` and `tests/LexScholar.Domain.Tests/SummaryProviderTests.fs` (registered in `tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj`). ([evidence](evidence/t001-domain-summary-provider.md))

- [x] T002 Recover `src/LexScholar.Infrastructure/ChatCompletions.fs` from commit `2891fe0` (preserving `AllowAutoRedirect = false`, `connectLoopbackOnly` + `UseProxy = false` for `ServiceLocation.Local`, 1 MB `maximumResponseBytes` cap, header+body timeout enforcement, sanitized 300-char `errorMessage` redacting `apiKey` as `"[key]"`, and zero-content logging), add `ServiceError.RateLimited of message: string option` to `src/LexScholar.Application/Summarize.fs` mapping HTTP `429` fail-fast without automatic retries, register in `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj`, and recover/extend tests in `tests/LexScholar.Infrastructure.Tests/ChatCompletionsTests.fs` (registered in `tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj`) and `tests/LexScholar.Application.Tests/SummarizeTests.fs`. ([evidence](evidence/t002-chat-completions-rate-limit.md))

- [x] T003 Implement atomic owner-only (`0600`) `<DataDirectory>/summary-provider.json` (`version: 1`) read/save/delete with malformed-file deletion and `cleanupLegacyChatGpt` (`chatgpt-signin.json`, `chatgpt-signin.json.*.tmp`, `chatgpt-welcome-shown`) in `src/LexScholar.Infrastructure/SummaryProviderStore.fs` (registered in `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj`), implement single-lock `SummaryProviderAccess.Vault` (`getStatus`, `save`, `remove`, `prepareSend`, `SendRun` linked cancellation tokens cancelling active runs on provider change/removal, persisting `Confirmed = true` once per cloud `(Endpoint, Model)` for ordinary summaries, requiring `confirmSend = true` on every cloud regeneration, and skipping confirmation for `Local` endpoints) in `src/LexScholar.Application/SummaryProviderAccess.fs` (registered in `src/LexScholar.Application/LexScholar.Application.fsproj`), and add unit/integration tests in `tests/LexScholar.Infrastructure.Tests/SummaryProviderStoreTests.fs` and `tests/LexScholar.Application.Tests/SummaryProviderAccessTests.fs` (registered in their `.fsproj` files). ([evidence](evidence/t003-provider-store-vault.md))

**Checkpoint**: Domain rules, `ChatCompletions` client (including fail-fast HTTP `429`), atomic `0600` store, and `Vault` coordination are verified with `Domain.Tests`, `Application.Tests`, and `Infrastructure.Tests`.

---

## Phase 3: User Story 1 - Choose a preset summary provider and generate a summary (Priority: P1) 🎯 MVP

**Goal**: Replace ChatGPT OAuth completely with in-app preset provider setup (Google Gemini, OpenAI (GPT), Anthropic Claude, Groq, OpenRouter, Ollama), explicit off-machine confirmation naming active provider/host/model, local Ollama isolation without consent prompts, startup cleanup of legacy ChatGPT files, and preservation of historical stored summaries.

**Independent Test**: On a fresh workspace, configure any cloud preset in-app with an API key (and editable default model), confirm sending text to the named service, and receive a Brazilian Portuguese summary with validated citations that persists across restart; configure local Ollama with no key and summarize with zero off-machine prompts; verify legacy ChatGPT files are deleted at startup and historical `"ChatGPT plan"` summaries remain readable and exportable.

- [x] T004 [P] [US1] Implement `GET /api/summary/provider`, `PUT /api/summary/provider` (16 KiB body cap, local validation only with zero external network calls, parsing optional `clearApiKey: bool` for custom providers, returning `400 invalid_provider_config` with typed `reason` and never echoing `apiKey`), and `DELETE /api/summary/provider` (`204 No Content`) in `src/LexScholar.Server/SummaryProviderEndpoints.fs` (enforcing Host/Origin + CSRF on `PUT`/`DELETE`, never returning `apiKey` in any response), map in `src/LexScholar.Server/Endpoints.fs` and `src/LexScholar.Server/LexScholar.Server.fsproj`, recover `tests/LexScholar.Server.Tests/FakeChatService.fs` (with `Reply`, `Status`, `WaitUntilCancelled`, `Hold`), and add HTTP contract tests in `tests/LexScholar.Server.Tests/SummaryProviderContractTests.fs` (registered in `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`). ([evidence](evidence/t004-provider-endpoints.md))

- [x] T005 [P] [US1] Implement pure Elmish provider-setup state machine in `src/LexScholar.Client/SummaryProvider.fs` (presets catalog, active status, open/closed panel, form draft pre-filling `DefaultModel` on preset selection, `ApiKey` hidden for Ollama and optional when updating the same cloud preset, `Busy` guards, local/server validation messages), add Portuguese provider-setup and rate-limit copy in `src/LexScholar.Client/Texts.fs` and error mappings (`rate_limited`, `provider_changed`, `summary_not_configured`, provider setup errors) in `src/LexScholar.Client/FailureTexts.fs`, register in `src/LexScholar.Client/LexScholar.Client.fsproj`, and add fast Elmish state tests in `tests/LexScholar.Browser.Tests/SummaryProviderStateTests.fs` (registered in `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`). ([evidence](evidence/t005-client-provider-state.md))

- [x] T006 [US1] Perform atomic cutover from ChatGPT OAuth to `SummaryProvider` + `ChatCompletions`: wire `src/LexScholar.Server/SummaryEndpoints.fs` and `src/LexScholar.Server/Endpoints.fs` to `SummaryProviderAccess.Vault` and `ChatCompletions` (`503 summary_not_configured`, `409 confirmation_required` carrying `providerLabel`/`serviceHost`/`model`, `429 -> rate_limited`, `provider_changed`, `ServiceHost = config.Endpoint.Host`); update `src/LexScholar.Client/Summary.fs`, `src/LexScholar.Client/SummaryStatus.fs`, `src/LexScholar.Client/App.fs`, and `src/LexScholar.Client/wwwroot/app.css` (top-bar `Serviço de resumo` panel, onboarding step 3 inline setup, unconfigured summary CTA, updated `send-dialog` naming active provider/host/model with free-tier reminder, historical stored-summary provenance display); delete ChatGPT OAuth files/assets (`src/LexScholar.Domain/ChatGptSignIn.fs`, `src/LexScholar.Application/ChatGptAccess.fs`, `src/LexScholar.Infrastructure/ChatGptCredentials.fs`, `src/LexScholar.Infrastructure/OpenAiAuth.fs`, `src/LexScholar.Infrastructure/ResponsesApi.fs`, `src/LexScholar.Server/ChatGptEndpoints.fs`, `src/LexScholar.Client/ChatGpt.fs`, `src/LexScholar.Client/wwwroot/chatgpt-logo-white.svg`, `tests/LexScholar.Server.Tests/FakeOpenAi.fs`, and obsolete ChatGPT test files across all test `.fsproj`s); and migrate `tests/LexScholar.Server.Tests/TestHarness.fs` (`seedProvider`), server summary tests (`SummaryContractTests.fs`, `BackgroundSummaryContractTests.fs`, `RegenerationReviewTests.fs`, `LibraryDeletionSummaryRaceTests.fs`, `LibraryControlsSecurityTests.fs`, `LibraryExportContractTests.fs`), Elmish tests (`SummaryStateTests.fs`, `SummaryStatusStateTests.fs`, `TextsTests.fs`), `tests/LexScholar.Browser.Tests/Ui.fs`, and existing browser journeys (`OnboardingJourneyTests.fs`, `SharedPiecesJourneyTests.fs`, `SummaryJourneyTests.fs`, `BackgroundSummaryJourneyTests.fs`, `PreSendJourneyTests.fs`, `WorkspaceJourneyTests.fs`) to `FakeChatService` and provider setup. ([evidence](evidence/t006-provider-cutover.md))

- [x] T007 [P] [US1] Wire startup cleanup of legacy ChatGPT files (`chatgpt-signin.json`, `chatgpt-signin.json.*.tmp`, `chatgpt-welcome-shown`) in `src/LexScholar.Infrastructure/StorageCleanup.fs` (adding `LegacyCredentialCleanupIncomplete: bool` to `CleanupReport`) and log a sanitized warning without blocking startup in `src/LexScholar.Server/Program.fs` (also removing the obsolete `/auth/callback` logging comment); add tests in `tests/LexScholar.Infrastructure.Tests/StorageCleanupTests.fs` and `tests/LexScholar.Server.Tests/SummaryProviderContractTests.fs` verifying startup deletion, sanitized warning on deletion failure, `404` on all removed F005 routes (`/api/summary/destinations`, `/api/chatgpt/sign-in`, `/auth/callback`, `/api/chatgpt/sign-out`, `/api/chatgpt/welcome/dismiss`), and historical `"ChatGPT plan"` summaries remaining readable and exported in ZIP archives. ([evidence](evidence/t007-startup-legacy-cleanup.md))

- [x] T008 [P] [US1] Add real-browser Chromium and Firefox journeys in `tests/LexScholar.Browser.Tests/SummaryProviderJourneyTests.fs` (registered in `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`) verifying: (1) zero ChatGPT sign-in buttons in onboarding or top bar, (2) preset cloud setup (paste key, edit default model, reload persistence, API key absent from UI and browser storage), (3) explicit off-machine consent naming active provider/host/model with Cancel sending nothing, Confirm remembering ordinary consent for that `(host, model)`, and regeneration requiring fresh consent, (4) local Ollama setup requiring no key and summarizing without off-machine consent prompts, and (5) historical `"ChatGPT plan"` summary provenance remaining visible. ([evidence](evidence/t008-us1-browser-journeys.md))

**Checkpoint**: User Story 1 (MVP) is complete and independently verifiable end-to-end across all 6 presets and both browsers.

---

## Phase 4: User Story 2 - Configure a custom compatible service, switch providers, or remove credentials (Priority: P2)

**Goal**: Enable the flexible **Outro serviço compatível** option (HTTPS remote or loopback local address, optional key with explicit clear, editable model), key retention on model-only edits, and safe live cancellation + secret cleanup when switching or removing providers.

**Independent Test**: Configure a custom HTTPS/loopback service in-app, verify unencrypted remote addresses are rejected with a Portuguese explanation without overwriting existing config, update only the model on a cloud preset without re-pasting the key (confirming consent resets), and remove/switch the provider while a summary is running to verify job cancellation, disk deletion, zero secret leakage, and preserved saved summaries.

- [x] T009 [US2] Complete **Outro serviço compatível** (`Custom`) UI and server validation flow (conditional base URL input, optional API key input + explicit `clearApiKey` option, Portuguese validation errors for `invalid_endpoint` / `insecure_remote_endpoint` / `missing_model` / `missing_api_key`, retaining existing saved key when updating only the model of the same cloud preset or custom host, and resetting ordinary consent whenever host or model changes) in `src/LexScholar.Client/SummaryProvider.fs`, `src/LexScholar.Client/App.fs`, and `src/LexScholar.Server/SummaryProviderEndpoints.fs`, with contract tests in `tests/LexScholar.Server.Tests/SummaryProviderContractTests.fs` and fast Elmish state tests in `tests/LexScholar.Browser.Tests/SummaryProviderStateTests.fs`. ([evidence](evidence/t009-custom-provider.md))

- [x] T010 [US2] Verify and harden live provider switch/removal and secret hygiene: ensure `PUT`/`DELETE /api/summary/provider` while an ordinary summary or regeneration is held cancels the active `SendRun` cleanly (`provider_changed`, never overwriting a saved SQLite summary on regeneration), deletes `summary-provider.json` on removal, and never leaks `apiKey`, document text, or prompts into HTTP responses, host logs (`ILoggerFactory.AddProvider` canary), or browser storage, with server tests in `tests/LexScholar.Server.Tests/SummaryProviderContractTests.fs` and a Chromium/Firefox journey in `tests/LexScholar.Browser.Tests/SummaryProviderJourneyTests.fs`. ([evidence](evidence/t010-cancellation-secret-hygiene.md))

**Checkpoint**: Both User Story 1 and User Story 2 are complete, independently verified, and CI-green.

---

## Phase 5: Polish & Cross-Cutting Concerns

**Purpose**: Documentation reconciliation and end-to-end release readiness verification.

- [x] T011 Reconcile user and agent documentation in `docs/local-workspace.md`, `docs/specification-index.md`, and `docs/agents/codebase.md` (removing ChatGPT OAuth instructions, documenting the 6 presets + custom compatible option, local Ollama loopback isolation, free-tier privacy notice, and recovered `ChatCompletions.fs` / `SummaryProvider*` modules), and run final validation against `specs/013-summary-provider-setup/quickstart.md` recording evidence in `specs/013-summary-provider-setup/evidence/`. ([evidence](evidence/t011-docs-quickstart.md))

---

## Dependencies & Execution Order

### Phase Dependencies

- **Foundational (T001 → T002 → T003)**: Sequential because `T002` and `T003` both edit `LexScholar.Infrastructure.fsproj` and `LexScholar.Infrastructure.Tests.fsproj`.
- **User Story 1 (T004, T005 → T006 → T007, T008)**:
  - `T004` (server provider endpoints) and `T005` (client `SummaryProvider` state machine) run in parallel (`[P]`) once `T003` finishes.
  - `T006` (atomic ChatGPT → `SummaryProvider` switchover) depends on `T002`, `T004`, and `T005`.
  - `T007` (startup legacy ChatGPT cleanup & upgrade verification) and `T008` (US1 Chromium/Firefox browser journeys) run in parallel (`[P]`) once `T006` merges.
- **User Story 2 (T009 → T010)**: Depends on `T006` (and `T008` for `SummaryProviderJourneyTests.fs`); `T009` before `T010`.
- **Polish (T011)**: Depends on `T007`–`T010`; docs-only PR validating the fast CI path.

### Parallel Opportunities

```text
T001 (Domain)
 └── T002 (ChatCompletions + Summarize 429)
      └── T003 (SummaryProviderStore + SummaryProviderAccess)
            ├── T004 [P] [US1] (SummaryProviderEndpoints + FakeChatService)
            └── T005 [P] [US1] (Client SummaryProvider Elmish + Texts/FailureTexts)
                  └── T006 [US1] (Atomic cutover + delete ChatGPT OAuth + migrate tests)
                        ├── T007 [P] [US1] (Startup legacy ChatGPT cleanup + upgrade tests)
                        └── T008 [P] [US1] (US1 Browser journeys)
                              └── T009 [US2] (Custom compatible service + model-only key retention)
                                    └── T010 [US2] (Live switch/removal cancellation + secret hygiene)
                                          └── T011 (Docs reconciliation + quickstart evidence)
```

## Implementation Strategy

- **MVP First (`T001`–`T008`)**: Completes User Story 1 end-to-end (ChatGPT removed, 6 presets working with cloud consent + local Ollama isolation + upgrade cleanup + historical summaries intact).
- **Incremental US2 (`T009`–`T010`)**: Layers the custom compatible option, key retention/clear semantics, and live cancellation/hygiene verification cleanly on top of the MVP.
- **Per-PR CI discipline**: Every task branches from and targets `release/0.5.4`, builds with `-warnaserror`, passes `scripts/check.sh <Txxx>`, dual-lane CI (`linux-x64` + `macos-arm64`), and `gpt-review` before merging.
