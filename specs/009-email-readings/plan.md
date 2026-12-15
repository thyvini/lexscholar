# Implementation Plan: Self-Contained Email Readings (F009)

**Branch**: `009-email-readings` (integrates into `release/0.10.0`) | **Date**: 2026-12-15 | **Spec**: [spec.md](spec.md)

**Input**: Feature specification from `specs/009-email-readings/spec.md`, owner decisions A1–A4, discovery `docs/discovery/s003-email-provider-research.md` ($16i).

## Summary

F009 lets the single researcher configure a **separate** Gmail send-only authorization (`gmail.send`, own Desktop OAuth client in owner-only `0600` `<DataDirectory>/email-reading-auth.json`, PKCE `S256` + single-use `state`, loopback callback from `context.Connection.LocalPort` — cloned F007 mechanics, zero shared vault/scope/state) plus an explicit recipient address, then (US1, P1) compose a self-contained 10–15-minute Brazilian Portuguese reading (~1,500–2,250 words) from the project's selected PDFs / already-saved summaries via the F013-configured AI provider (`SummaryProviderAccess.Vault` + `ChatCompletions.complete`, per-send cloud confirmation, loopback skip), build a pure-F# RFC 2822/2045 `multipart/alternative` MIME email (plain text + HTML-encoded mobile HTML, base64url), and submit it **exactly once** via `POST https://gmail.googleapis.com/gmail/v1/users/me/messages/send` under a never-auto-retry uncertain-send policy; and (US2, P2) optionally enable a per-project daily local schedule (`HH:MM` + timezone, explicit recurring-AI opt-in for cloud, host-running-only, skip-missed-days/zero-backlog, once-per-local-date claim) with inspectable/deletable delivery history, schedule edit/disable, and Gmail disconnect/revoke with the Google project-wide revocation caveat disclosed. Only lightweight metadata persists (SQLite `EmailReadingSchedules`/`EmailReadingDeliveries`, migration `20261215000000_EmailReadings`) — never the email body, reading text, PDF text, or full recipient — and all F009 credential/metadata state is excluded from `LibraryExport` ZIP archives like F007.

## Technical Context

**Language/Version**: F# on .NET 10 (pinned in `global.json`)
**Primary Dependencies**: Existing only — ASP.NET Core (Server), Bolero/Elmish WASM (Client), EF Core + SQLite (Infrastructure), F013 `SummaryProviderAccess.Vault`/`ChatCompletions.complete`, F003 `SummaryRepository`/saved summaries, F008-era `PdfText` page extraction, BCL `System.Net.WebUtility.HtmlEncode` + `Convert.ToBase64String`. **Zero new NuGet packages.**
**Storage**: SQLite `EmailReadingSchedules` + `EmailReadingDeliveries` (migration `20261215000000_EmailReadings`; FK `ON DELETE CASCADE` to `ResearchProjects`); owner-only `0600` `email-reading-auth.json` (`version: 1`). No email-body/reading-text persistence anywhere.
**Testing**: xUnit v3 (`Domain.Tests`, `Application.Tests`, `Infrastructure.Tests`, `Client.Tests`, `Server.Tests`, `Browser.Tests` Elmish `*StateTests.fs` + Playwright Chromium/Firefox `*JourneyTests.fs`), `scripts/check.sh <TaskIDs>`; deterministic fakes — `FakeEmailService` via distinct `EmailHttpHandler` DI wrapper injected **simultaneously** with F013 `summaryHandler` and F007 `googleHandler`; scheduler tested via injected-clock `TickAsync(now)` + `WaitForIdle` handshakes (no sleeps/polling).
**Target Platform**: Linux x86-64 (`ubuntu-24.04`) and macOS ARM64 (`macos-15`), Chromium & Firefox.
**Project Type**: Local single-researcher web application (loopback ASP.NET Core host + WASM client).
**Performance Goals**: Setup/disclosure/schedule edits are local and immediate (zero external calls); uncertain/accepted classification is recorded synchronously with the single Gmail submission (30s timeout, 1 MB response cap); scheduler ticks are O(enabled schedules) local SQLite reads.
**Constraints**: Loopback-only host; Host/Origin + CSRF antiforgery on all unsafe routes; `Cache-Control: no-store` on all email routes; `AllowAutoRedirect = false`, 1 MB cap, 30s timeout on Gmail sends; strict three-way consent separation (F007 never accessed; Gmail `gmail.send` only; AI per-send/recurring rules); zero logging of full recipient, secrets/tokens/codes, PDF/reading text, email body, or provider error bodies; zero raw HTML in the email HTML part (all dynamic text `HtmlEncode`d).
**Scale/Scope**: Single researcher; one Gmail connection + one recipient workspace-wide; one schedule per project; 2 user stories; **12 vertical slices (`T001`–`T012`)** within the AGENTS.md 10–15 budget.

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-checked after Phase 1 design — all PASS, zero exceptions.*

- **Principle I (Academic Integrity & Verifiable Evidence)**: PASS — The reading is composed only from selected project sources, must identify supporting filenames/pages and disclose missing/ambiguous/conflicting evidence, and ships with a deterministic AI-assistance notice + source list. Unverifiable or source-less compositions produce no email (no-sources short-circuit), never fabricated grounding.
- **Principle II (Privacy & User Control)**: PASS — F009 delivers its Principle II controls **in-feature, without deferral**: inspect delivery history + schedule (`GET deliveries`/`GET schedule`), edit/disable schedule (`PUT`/`DELETE schedule`), delete history entries (`DELETE deliveries/{id}`), disconnect/revoke Gmail (`DELETE /api/email/connection` → `200 { revocationConfirmed, disabledSchedules }`, mirroring F007 so manual-revocation guidance can be shown when `revocationConfirmed = false`), project-cascade removal of metadata. Nothing F009 adds is exported or persisted beyond owner-only `0600` credentials + masked/lightweight metadata; three consents are separately disclosed/obtained (FR-013). The never-persisted email body is disclosed as a design boundary, not represented as an export capability.
- **Principle III (Human Oversight of Generated Content)**: PASS — Readings are labeled AI-generated in the deterministic email framing and in delivery provenance (provider/host/model/counts/timestamp); manual sends require per-send cloud confirmation; scheduled sends require prior recurring opt-in that stops applying the moment the provider snapshot changes.
- **Principle IV (Testability & Reproducibility)**: PASS — Every slice has task-tagged (`Trait("Task", "Txxx")`) RED→GREEN evidence; ambiguous-interleaving coverage includes timeout-after-submission (exactly one attempt), same-day double-tick/restart dedupe, host-off missed-day skip via injected clock, tri-handler DI isolation, and export-absence assertions.
- **Principle V (Simplicity & Incremental Development)**: PASS — Zero new packages; pure-F# MIME builder + BCL base64url/HtmlEncode; smallest scheduler (local tick + date claim, no cron/OS registration, no backlog engine); 12 reviewable slices.
- **Principle VI (Requirements vs. Implementation)**: PASS — `spec.md` is technology-agnostic; Gmail/PKCE/MIME/scheduler/DI choices with alternatives live in `research.md`, `data-model.md`, and `contracts/http-api.yaml` (OpenAPI 3.1, `type: [string, "null"]` — the OpenAPI 3.0 nullable keyword is never used).

## Project Structure

### Documentation (this feature)

```text
specs/009-email-readings/
├── spec.md                     # FR-001–FR-014, SC-001–SC-005 (A1–A4 resolved)
├── plan.md                     # This implementation plan
├── research.md                 # R1 Gmail vs SMTP · R2 MIME/base64url · R3 EmailHttpHandler · R4 uncertain-send FSM · R5 skip-missed-days scheduler · R6 consents/AI seam · R7 metadata-only persistence
├── data-model.md               # Domain types · SQLite schema · email-reading-auth.json (0600)
├── contracts/
│   └── http-api.yaml           # OpenAPI 3.1 contract (7 route groups)
├── checklists/
│   └── requirements.md         # Spec quality checklist (all checked)
├── quickstart.md               # Owner validation walkthrough
├── tasks.md                    # T001–T012 vertical slices with waves
└── evidence/                   # Per-task RED/GREEN records (created during implementation)
```

### Source Code (repository root)

```text
src/
├── LexScholar.Domain/
│   └── EmailReading.fs                      # T001: RecipientEmail+mask, ReadingTimeOfDay/TimeZoneId, DeliveryStatus/Trigger, SendOutcome classifier, Mime builder+base64url, ReadingPrompt
├── LexScholar.Application/
│   ├── EmailReadingAccess.fs                # T002: Vault, PendingAuth (PKCE/state), saveClient/start/complete/disconnect, pre-submit refresh
│   └── EmailReadings.fs                     # T005: SendStore capabilities, source gathering, send (manual), schedule upsert/consent, deliveries CRUD, TickAsync scheduler decision
├── LexScholar.Infrastructure/
│   ├── WorkspaceDb.fs                       # T003: EmailReadingScheduleRow/EmailReadingDeliveryRow + model config
│   ├── Migrations/
│   │   ├── EmailReadings.fs                 # T003: 20261215000000_EmailReadings
│   │   └── WorkspaceDbModelSnapshot.fs      # T003: Updated EF snapshot (exact path)
│   ├── EmailReadingRepository.fs            # T003: schedules+deliveries scoped CRUD
│   ├── EmailReadingAuthStore.fs             # T003: atomic 0600 email-reading-auth.json read/save/delete
│   ├── EmailOAuthClient.fs                  # T004: token exchange/refresh/revoke (no redirects, redacted)
│   ├── GmailSendClient.fs                   # T004: messages.send once, 1 MB cap, 30s, outcome union, redacted
│   └── LibraryExport*.fs                    # NO change — T010 asserts F009 state absent from archives
├── LexScholar.Server/
│   ├── EmailEndpoints.fs                    # T006: EmailHttpHandler DI wrapper + /api/email/* + /api/projects/{id}/email-reading/*
│   ├── EmailReadingScheduler.fs             # T009: host timer loop, TickAsync/WaitForIdle, app.Properties["LexScholar.EmailReadingScheduler"]
│   └── Endpoints.fs                         # T006/T009: map EmailEndpoints; start/drain scheduler after DB init
└── LexScholar.Client/
    ├── Texts.fs                             # T007/T008: PT-BR disclosures (scope checklist, revocation caveat, skip-missed, uncertain) + FailureTexts.fs mappings
    ├── EmailReadings.fs                     # T007: Pure Elmish state (connection, recipient/client setup, send confirm, schedule, history, disconnect)
    ├── EmailReadingsView.fs                 # T008: Dedicated Bolero view (setup panels, confirm dialogs, history), zero-raw-HTML
    ├── App.fs                               # T008/T011: Thin EmailReadingsApi + Msg seam, /?email= stripping, refresh hooks
    └── wwwroot/app.css                      # T008: Scoped email-reading styles

tests/
├── LexScholar.Domain.Tests/EmailReadingDomainTests.fs                 # T001
├── LexScholar.Application.Tests/
│   ├── EmailReadingAccessTests.fs                                     # T002
│   └── EmailReadingsWorkflowTests.fs                                  # T005 (send FSM, consent, TickAsync skip-missed)
├── LexScholar.Infrastructure.Tests/EmailClientsTests.fs               # T004
├── LexScholar.Server.Tests/
│   ├── TestHarness.fs                                                 # T006: emailHandler DI param
│   ├── FakeEmailService.fs                                            # T006: deterministic Gmail/OAuth fake
│   ├── EmailReadingRepositoryTests.fs                                 # T003
│   ├── EmailContractTests.fs                                          # T006
│   ├── EmailSchedulerTests.fs                                         # T009
│   └── EmailLifecycleIsolationTests.fs                                # T010 (tri-handler, zero-logging, export absence, cascade, disconnect)
├── LexScholar.Client.Tests/EmailReadingsStateTests.fs                 # T007
└── LexScholar.Browser.Tests/EmailReadingJourneyTests.fs               # T008 (US1), T011 (US2)
```

**Structure Decision**: Follows the existing 5-project functional-first architecture (`Domain <- Application <- Infrastructure <- Server`, `Client -> Domain`) with no new projects/packages; F007/F013 files are cloned in shape but never modified except `TestHarness.fs` (additive `emailHandler` param) and `Endpoints.fs` (additive mapping/startup), each owned by exactly one task below.

## Complexity Tracking

No Constitution violations. The only deliberate duplication vs. F007 is justified by FR-013/SC-002: sharing the Google vault/DI handler would make send-only↔Docs isolation unverifiable and would couple revocation of two different scopes — separate `email-reading-auth.json`, `EmailReadingAccess.Vault`, `EmailOAuthClient`, and `EmailHttpHandler` are the simplest design that satisfies the approved boundary.
