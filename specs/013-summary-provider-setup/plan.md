# Implementation Plan: In-App Summary Provider Setup

**Branch**: `docs/f013-summary-provider-setup` (target release branch: `release/0.5.4`) | **Date**: 2026-12-07 | **Spec**: [spec.md](spec.md)

**Input**: Feature specification from `specs/013-summary-provider-setup/spec.md`

## Summary

Replace LexScholar's ChatGPT OAuth / Responses API integration completely with an in-app summary provider setup supporting six curated presets (**Google Gemini**, **OpenAI (GPT)**, **Anthropic Claude**, **Groq**, **OpenRouter**, and **Ollama (local)**) plus a flexible **Outro serviço compatível** custom option. The implementation recovers the proven OpenAI-compatible Chat Completions adapter (`ChatCompletions.fs`) and loopback classifier (`ServiceLocation`) from git commit `2891fe0`, pairs them with an atomic owner-only (`0600`) local configuration store (`summary-provider.json`) and a single-lock `SummaryProviderAccess.Vault` (preserving consent binding and active-job cancellation on switch/removal), deletes leftover `v0.5.3` ChatGPT OAuth token files at startup, and keeps all historical stored summaries readable and exportable unchanged.

## Technical Context

**Language/Version**: F# on .NET 10 (`global.json` pinned SDK)  
**Primary Dependencies**: ASP.NET Core Minimal APIs (`LexScholar.Server`), Bolero/Elmish WebAssembly (`LexScholar.Client`), EF Core SQLite (`LexScholar.Infrastructure`), PdfPig, Playwright + xUnit v3 (`tests/`)  
**Storage**: Existing SQLite database (`workspace.sqlite`, no schema changes) + new owner-only (`0600`) `<DataDirectory>/summary-provider.json` atomic file store  
**Testing**: xUnit v3 (`Domain.Tests`, `Application.Tests`, `Infrastructure.Tests`, `Server.Tests`, `Browser.Tests` Elmish `*StateTests.fs` + Chromium/Firefox Playwright `*JourneyTests.fs` via shared `Ui.fs`)  
**Target Platform**: Linux x86-64 and macOS ARM64 with Chromium and Firefox (dual-lane CI in `.github/workflows/ci.yml`)  
**Project Type**: Local single-researcher ASP.NET Core host + Bolero WebAssembly client  
**Performance Goals**: Interactive provider setup (<1 min end-to-end); instant local validation on Save (zero external network calls); bounded response size (1 MB) and timeouts per summary call  
**Constraints**: Loopback-only host (`127.0.0.1`), Host/Origin + CSRF enforcement on all unsafe endpoints, `AllowAutoRedirect = false`, loopback-only DNS/socket + no-proxy enforcement for local services, owner-only `0600` credential file never returned to the browser or logged, fail-fast HTTP `429` handling (no automatic retries), 10–15 task feature size budget  
**Scale/Scope**: Single researcher, single active summary provider per workspace, 2 user stories (`P1` presets + summary, `P2` custom/switch/remove), net code deletion relative to F005 ChatGPT OAuth

## Constitution Check

*GATE: Evaluated before Phase 0 and re-checked after Phase 1 design.*

| Principle | Gate Check | Post-Design Status |
|---|---|---|
| **I. Academic Integrity & Verifiable Evidence** | Summaries keep Brazilian Portuguese prompts, readable-page citation validation, and omission reporting unchanged. | **PASS** — `Summarize.fs` prompt & citation validation pipeline preserved intact. |
| **II. Privacy & User Control** | Local-first by default; explicit off-machine confirmation naming active provider/host & model (with free-tier reminder) once per `(endpoint, model)` for ordinary summaries and fresh on provider/model change or regeneration; local loopback services require no off-machine consent and enforce loopback-only connections without proxies; `0600` local credential file never returned to browser or logged; one-click credential removal cancels running jobs; startup deletes legacy `v0.5.3` ChatGPT OAuth tokens. | **PASS** — Enforced across `SummaryProvider.fs`, `SummaryProviderStore.fs`, `SummaryProviderAccess.fs`, `ChatCompletions.fs`, `StorageCleanup.fs`, `SummaryProviderEndpoints.fs`, and `App.fs`. |
| **III. Human Oversight of Generated Content** | Summaries remain researcher-reviewed assistance with source PDF/citation links, optional instruction, non-destructive regeneration, and explicit deletion confirmation. | **PASS** — All existing F006 oversight controls preserved unchanged. |
| **IV. Testability & Reproducibility** | Every rule testable with isolated `TemporaryWorkspace`, in-memory `FakeChatService` handler, fast Elmish `*StateTests.fs`, and targeted Chromium/Firefox journeys; recorded `serviceHost` and `model` preserved on stored summaries. | **PASS** — Bottom-heavy test pyramid kept; zero skipped tests across both native lanes. |
| **V. Simplicity & Incremental Development** | Single active provider, one shared `/chat/completions` protocol recovered from `2891fe0`, no OAuth/JWKS/refresh/SSE machinery, no dynamic model-fetching on save, no HTTP 429 retry loops, sized for ~10–12 vertical-slice tasks. | **PASS** — Net reduction of code and complexity compared to `v0.5.3`. |
| **VI. Requirements & Implementation Decisions** | `spec.md` remains technology-agnostic; all technology choices and tradeoffs recorded in `research.md`. | **PASS** — Verified against `checklists/requirements.md` (16/16). |

## Project Structure

### Documentation (this feature)

```text
specs/013-summary-provider-setup/
├── spec.md                      # Clarified feature specification
├── checklists/requirements.md   # Specification quality checklist (16/16)
├── plan.md                      # This file
├── research.md                  # Phase 0 technology & architecture decisions
├── data-model.md                # Phase 1 entities, persistence format & transitions
├── quickstart.md                # Phase 1 end-to-end validation guide
├── contracts/
│   └── provider-api.md          # Phase 1 HTTP contract (provider setup + summary errors)
├── tasks.md                     # Phase 2 vertical-slice task list (created by /speckit-tasks)
└── evidence/                    # Per-task verification records
```

### Source Code & Tests (affected files)

```text
src/LexScholar.Domain/
├── Summaries.fs                 # Restore ServiceLocation (Local | Elsewhere) + classify
├── SummaryProvider.fs           # NEW: ProviderId, 6 presets + Custom, validation, status view
├── ChatGptSignIn.fs             # DELETE
└── LexScholar.Domain.fsproj     # Replace ChatGptSignIn.fs with SummaryProvider.fs

src/LexScholar.Application/
├── Summarize.fs                 # Replace ChatGPT ServiceError cases with RateLimited
├── SummaryProviderAccess.fs     # NEW: Vault, SendRun cancellation, save/remove/prepareSend
├── ChatGptAccess.fs             # DELETE
└── LexScholar.Application.fsproj

src/LexScholar.Infrastructure/
├── ChatCompletions.fs           # RECOVER from 2891fe0 + HTTP 429 -> RateLimited
├── SummaryProviderStore.fs      # NEW: atomic 0600 summary-provider.json read/save/delete + legacy ChatGPT cleanup
├── StorageCleanup.fs            # Call SummaryProviderStore.cleanupLegacyChatGpt on startup
├── ChatGptCredentials.fs        # DELETE
├── OpenAiAuth.fs                # DELETE
├── ResponsesApi.fs              # DELETE
└── LexScholar.Infrastructure.fsproj

src/LexScholar.Server/
├── SummaryProviderEndpoints.fs  # NEW: GET/PUT/DELETE /api/summary/provider
├── SummaryEndpoints.fs          # Wire SummaryProviderAccess + ChatCompletions, 503/409/429 codes
├── Endpoints.fs                 # Replace ChatGptEndpoints.map with SummaryProviderEndpoints.map
├── Program.fs                   # Log warning on LegacyCredentialCleanupIncomplete; remove /auth/callback note
├── ChatGptEndpoints.fs          # DELETE
└── LexScholar.Server.fsproj

src/LexScholar.Client/
├── Texts.fs                     # Replace ChatGPT strings with Portuguese provider setup & rate-limit copy
├── SummaryProvider.fs           # NEW: Elmish state machine for presets, custom endpoint, model, key, save/remove
├── Summary.fs                   # Replace ChatGPT plan availability/errors with provider status & RateLimited/ProviderChanged
├── SummaryStatus.fs             # Update request/error serialization for provider-based confirmation & rate_limited
├── FailureTexts.fs              # Map rate_limited, provider_changed, summary_not_configured, provider setup errors
├── App.fs                       # Top-bar provider menu, setup form, onboarding step 3, updated send confirmation dialog
├── wwwroot/app.css              # Provider setup panel styles; remove .siwc-button rules
├── wwwroot/chatgpt-logo-white.svg # DELETE
├── ChatGpt.fs                   # DELETE
└── LexScholar.Client.fsproj

tests/
├── LexScholar.Domain.Tests/
│   ├── SummaryRulesTests.fs     # Restore ServiceLocation.classify tests
│   ├── SummaryProviderTests.fs  # NEW: preset catalog, validation, custom HTTPS/loopback rules, key preservation
│   └── ChatGptSignInTests.fs    # DELETE
├── LexScholar.Application.Tests/
│   ├── SummarizeTests.fs        # Update for RateLimited; remove ChatGPT error cases
│   ├── SummaryProviderAccessTests.fs # NEW: Vault save/remove/prepareSend, consent reset, SendRun cancellation
│   └── ChatGptAccessTests.fs    # DELETE
├── LexScholar.Infrastructure.Tests/
│   ├── ChatCompletionsTests.fs  # RECOVER from 2891fe0 + HTTP 429 RateLimited test
│   ├── SummaryProviderStoreTests.fs # NEW: 0600 atomic write/read/delete, malformed cleanup, legacy ChatGPT cleanup
│   ├── ChatGptCredentialsTests.fs   # DELETE
│   ├── OpenAiAuthTests.fs           # DELETE
│   └── ResponsesApiTests.fs         # DELETE
├── LexScholar.Server.Tests/
│   ├── FakeChatService.fs       # RECOVER from 2891fe0 + Hold/Status(429) support
│   ├── TestHarness.fs           # Replace SummaryJobsAccess.seedSignedIn with seedProvider (cloud/local helpers)
│   ├── SummaryProviderContractTests.fs # NEW: GET/PUT/DELETE contract, CSRF/Origin, no key echo, log hygiene, 404 on old routes
│   ├── SummaryContractTests.fs, BackgroundSummaryContractTests.fs, RegenerationReviewTests.fs,
│   │   LibraryDeletionSummaryRaceTests.fs, LibraryControlsSecurityTests.fs, LibraryExportContractTests.fs # Migrate from FakeOpenAi to FakeChatService
│   ├── FakeOpenAi.fs, ChatGptContractTests.fs, ChatGptHygieneTests.fs # DELETE
├── LexScholar.Browser.Tests/
│   ├── SummaryProviderStateTests.fs # NEW: fast Elmish state tests for presets, custom validation, save/remove, key retention
│   ├── SummaryStateTests.fs, SummaryStatusStateTests.fs, TextsTests.fs # Update for provider setup & RateLimited
│   ├── SummaryProviderJourneyTests.fs # NEW: Chromium/Firefox journey for preset setup, cloud consent, local Ollama, removal
│   ├── Ui.fs, OnboardingJourneyTests.fs, SharedPiecesJourneyTests.fs, SummaryJourneyTests.fs,
│   │   BackgroundSummaryJourneyTests.fs, PreSendJourneyTests.fs, WorkspaceJourneyTests.fs # Migrate from FakeOpenAi/signInWithChatGpt
│   └── ChatGptStateTests.fs, ChatGptJourneyTests.fs # DELETE
```

**Structure Decision**: Preserve the exact 5-project vertical layering (`Domain ← Application ← Infrastructure ← Server`, plus `Client → Domain`). Every removed ChatGPT module has a smaller, direct replacement or is deleted outright, keeping the entire feature within **10–12 vertical-slice tasks** (respecting the `AGENTS.md` 10–15 task budget and bottom-heavy test pyramid).

## Complexity Tracking

No Constitution violations — zero exceptions required.
