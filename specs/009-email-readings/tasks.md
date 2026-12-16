# Tasks: Self-Contained Email Readings (F009)

**Input**: Design documents from `/specs/009-email-readings/`
**Prerequisites**: `plan.md`, `spec.md`, `research.md`, `data-model.md`, `contracts/http-api.yaml`, `quickstart.md`
**Active Release Branch**: `release/0.10.0`

**Conventions**:
- Vertical slices: each task delivers one behavior with its own tests tagged `Trait("Task", "Txxx")` (RED → GREEN via `scripts/check.sh Txxx`), evidence in `specs/009-email-readings/evidence/txxx-<topic>.md`, and its own PR against `release/0.10.0`. Never push to or merge `main`; never integrate your own PR.
- `[P]` marks tasks whose file lists do not overlap and can run in parallel once their listed prerequisites merge.
- Zero new NuGet packages in every task. F007/F013 production files are not modified except the additive seams named in T006 (`Endpoints.fs`, `TestHarness.fs`).

---

## Phase 1: Foundational Pure Domain (T001)

- [x] **T001** Implement pure email-reading domain rules in `src/LexScholar.Domain/EmailReading.fs` (register in `src/LexScholar.Domain/LexScholar.Domain.fsproj`): `RecipientEmail.create` + `maskRecipient`, `ReadingTimeOfDay.create` (strict `HH:MM`), `ReadingTimeZoneId.create`, `DeliveryStatus`/`DeliveryTrigger` discriminated unions, closed `SendOutcome` + `classifySendOutcome` (research R4 — accepted/uncertain/failed, never a retry), `EmailReadingSchedule`/`EmailReadingDelivery` stored shapes (schedule incl. nullable `LastSkipReason`: `email_not_connected | ai_not_configured | consent_changed | no_sources | None`, persisted so sanitized skip reasons surface in the UI), `ReadingSource`, pure `Mime.buildMessage` + `base64UrlEncodeUtf8` (RFC 2822/2045 `multipart/alternative`, base64 parts wrapped at 76, RFC 2047 subject encoding, CR/LF/control sanitization, `System.Net.WebUtility.HtmlEncode` on every dynamic/HTML string), and `ReadingPrompt.buildMessages` (PT-BR, ~1,500–2,250-word guidance, ground-only-in-sources); unit tests (`Trait("Task", "T001")`) in `tests/LexScholar.Domain.Tests/EmailReadingDomainTests.fs` (register in `tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj`) covering golden MIME output (fixed boundary), header-injection and raw-HTML fixtures, masking, time validation, and every classifier branch. *(No dependencies)* — [evidence](evidence/t001-domain.md)
  - *Covers*: FR-001, FR-002, FR-005, FR-007, FR-008 (classification), SC-001, SC-003.

**Checkpoint**: Pure rules are golden-tested; no I/O exists yet.

---

## Phase 2: Application Vault, Infrastructure Persistence + Gmail Clients

- [x] **T002** Implement the Gmail send-only application vault in `src/LexScholar.Application/EmailReadingAccess.fs` (register in `src/LexScholar.Application/LexScholar.Application.fsproj`): capability record `EmailAuthStore { Read; Save; Delete }` (implemented by T003), single-lock `Vault` fully separate from F007/F013, in-memory 10-minute single-use `PendingAuth` (PKCE `S256` verifier/challenge, `FixedTimeEquals` state check, `redirectUri` passed in by the Server from `context.Connection.LocalPort` — Application never derives it), `getStatus` (masked recipient, never secret/full address), `saveClient` (F007-cloned client-identity rules: same-ID retention, changed-ID token clear + run cancellation; recipient-only change keeps tokens), `startAuthorization`/`completeAuthorization` (verify `gmail.send` token in returned scope), generation-tracked send-run cancellation (disconnect/client-change cancels in-flight sends), pre-submission silent refresh within 5 minutes of expiry with `invalid_grant` → clear tokens only, and `disconnect` (cancel runs, caller then best-effort revokes + deletes file + disables schedules via T005 capability); unit tests (`Trait("Task", "T002")`) in `tests/LexScholar.Application.Tests/EmailReadingAccessTests.fs` (register in `tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj`) with in-memory fake store + fake token endpoint capabilities. *(Depends on T001)* — [evidence](evidence/t002-vault.md)
  - *Covers*: FR-001, FR-002, FR-003, FR-012 (vault/cancel part), FR-013, SC-002.

- [x] **T003** Add SQLite + credential-file persistence: migration `20261215000000_EmailReadings` in `src/LexScholar.Infrastructure/Migrations/EmailReadings.fs` (`EmailReadingSchedules` PK/FK cascade + consent snapshot + `LastFiredLocalDate` + nullable `LastSkipReason TEXT NULL`; `EmailReadingDeliveries` + `(ProjectId, AttemptedUtc, Id)` index), `EmailReadingScheduleRow`/`EmailReadingDeliveryRow` + model configuration in `src/LexScholar.Infrastructure/WorkspaceDb.fs`, updated EF snapshot at **`src/LexScholar.Infrastructure/Migrations/WorkspaceDbModelSnapshot.fs`** (exact path), scoped repositories in `src/LexScholar.Infrastructure/EmailReadingRepository.fs` (schedule upsert/find/claim-date/disable-all, delivery insert/list/delete, all under `LibraryCoordination.Mutation` where mutating), and atomic owner-only `0600` store in `src/LexScholar.Infrastructure/EmailReadingAuthStore.fs` (`version: 1` `email-reading-auth.json` read/save/delete, malformed-file deletion, stale-tmp cleanup — cloned atomicity, separate file/functions from F007/F013); register all in `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj`; repository/store/migration + cascade tests (`Trait("Task", "T003")`) in `tests/LexScholar.Server.Tests/EmailReadingRepositoryTests.fs` (register in `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`, incl. `0600` mode assertions on Linux/macOS). *(Depends on T001, T002)* — [evidence](evidence/t003-persistence.md)
  - *Covers*: FR-002, FR-009, FR-010, FR-011, SC-005.

- [x] **T004** Implement Gmail HTTP clients over capability-composed `HttpClient`s in `src/LexScholar.Infrastructure/EmailOAuthClient.fs` (token exchange/refresh/revoke at `oauth2.googleapis.com`, `AllowAutoRedirect = false`, 1 MB cap, 30s timeout, `invalid_grant -> InvalidGrant`, secret-redacted errors) and `src/LexScholar.Infrastructure/GmailSendClient.fs` (`POST https://gmail.googleapis.com/gmail/v1/users/me/messages/send` with `{"raw": base64url}`, exactly one submission, redirects off, 1 MB cap, 30s timeout, maps responses/exceptions to Domain `SendOutcome` — 200+id/`AcceptedResponse`, deterministic 4xx/`CertainRejection`, 5xx/3xx/timeout/transport/oversized/unparseable/`Ambiguous`; zero recipient/body/error-body logging) (register both in `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj`); client tests (`Trait("Task", "T004")`) in `tests/LexScholar.Infrastructure.Tests/EmailClientsTests.fs` (register in `tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj`) with fake handlers per outcome branch incl. timeout-after-dispatch counting exactly one request. *(Depends on T001, T002; sequential with T003 — both T003 and T004 register files in `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj`, so fsproj registration must be sequential, not parallel)* — [evidence](evidence/t004-clients.md)
  - *Covers*: FR-003, FR-007, FR-008, FR-014, SC-003.

**Checkpoint**: Metadata/credential storage and the single-submission Gmail client are verified in isolation.

---

## Phase 3: User Story 1 — On-Demand Compose + Send (Application Workflow + HTTP)

- [x] **T005** Implement capability-based application workflows in `src/LexScholar.Application/EmailReadings.fs` (register in `src/LexScholar.Application/LexScholar.Application.fsproj`): `SendStore` capability record (`ProjectExists`, `LoadReadingSources` = saved summaries first then bounded readable page text, ≤12 sources/24,000 chars, pending-deletion excluded, Google Docs never consulted, `SaveDelivery`, schedule read/upsert/claim/disable-all, `ListDeliveries`/`DeleteDelivery`), `sendReadingNow` (no-sources short-circuit with zero AI/Gmail calls → `SummaryProviderAccess.prepareSend(isRegeneration: true, confirmSend)` per-send cloud confirmation / loopback auto-proceed → `ChatCompletions.complete` with `ReadingPrompt` → validate non-empty/bounded → deterministic PT-BR framing → Domain `Mime.build` → T002 pre-submit refresh → **one** `GmailSendClient` submission → `classifySendOutcome` → persist exactly-one-delivery for Accepted/Uncertain/CertainRejection; explicit retry = new call only, provider-change cancels via `SendRun`), `getSchedule`/`upsertSchedule` (strict time/zone validation; first cloud enable requires `confirmRecurringAi` and persists label/host/model+UTC snapshot, edits retaining a still-matching snapshot need no re-confirmation, mismatched snapshot requires fresh consent; loopback stores null snapshot; disable clears snapshot and never requires a provider; `email_not_connected` applies only when `enabled: true` — disabling/editing while disconnected is allowed), `listDeliveries`/`deleteDelivery`, `disableAllSchedules` (disconnect seam), and the pure scheduler decision `dueSchedules(now, schedules)` + `TickAsync(now, ct)` claim-then-fire workflow (research R5: today-only, once-per-local-date, skip-with-claim on disconnected/no-provider/consent-mismatch/no-sources, persisting the sanitized reason in `LastSkipReason` (`email_not_connected`/`ai_not_configured`/`consent_changed`/`no_sources`) and clearing it on a successful fire); unit tests (`Trait("Task", "T005")`) in `tests/LexScholar.Application.Tests/EmailReadingsWorkflowTests.fs` (register in `tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj`) covering confirmation gating, no-sources zero-call, classifier persistence per branch, exactly-one-submission on ambiguity, consent-snapshot mismatch skip, and injected-clock missed-day/duplicate-fire cases. *(Depends on T002, T003, T004)* — [evidence](evidence/t005-workflows.md)
  - *Covers*: FR-004, FR-005, FR-006, FR-007, FR-008, FR-009, FR-010, FR-013, SC-001–SC-004.

- [x] **T006** Implement HTTP endpoints in `src/LexScholar.Server/EmailEndpoints.fs` (register in `src/LexScholar.Server/LexScholar.Server.fsproj`): distinct DI wrapper `EmailHttpHandler` (separate from F013 `HttpMessageHandler` and F007 `GoogleHttpHandler`); routes exactly per `contracts/http-api.yaml` — `GET /api/email/connection`, `DELETE /api/email/connection` (200 `{ revocationConfirmed, disabledSchedules }`), `PUT /api/email/client` (16 KiB), `POST /api/email/connect` (4 KiB, 302, `redirect_uri` strictly from `context.Connection.LocalPort` at `/api/email/callback`), `GET /api/email/callback` (302 `/?email=connected|denied|failed`), `POST /api/projects/{projectId:guid}/email-reading/send` (16 KiB; 201 accepted / 202 uncertain / 502 certain-rejection-with-failed-delivery / 409 confirmation preview / 401/404/409/413/429/503 per contract), `GET`/`PUT` (16 KiB) /`DELETE /api/projects/{projectId:guid}/email-reading/schedule`, `GET /api/projects/{projectId:guid}/email-reading/deliveries`, `DELETE .../deliveries/{deliveryId:guid}` — all with Host/Origin + CSRF, `Cache-Control: no-store`, ProblemDetails codes from the contract, zero content logging; register mapping in `src/LexScholar.Server/Endpoints.fs` composing T002/T003/T004/T005 capabilities at the edge (production `EmailHttpHandler` fallback handler with redirects off); extend `tests/LexScholar.Server.Tests/TestHarness.fs` `Start(..., emailHandler: HttpMessageHandler)` to register `EmailHttpHandler` **alongside** `summaryHandler`/`googleHandler`; add deterministic fake in `tests/LexScholar.Server.Tests/FakeEmailService.fs` and contract/security tests (`Trait("Task", "T006")`) in `tests/LexScholar.Server.Tests/EmailContractTests.fs` (register both, and the harness change, in `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`). *(Depends on T005)* — [evidence](evidence/t006-http-api.md)
  - *Covers*: FR-001–FR-014 (HTTP surface), SC-001–SC-003, SC-005.

**Checkpoint**: US1 is functional end-to-end over HTTP with all three fakes injected simultaneously.

---

## Phase 4: User Story 1 — Client State, View + Journeys

- [x] **T007** [P] [US1] Implement the pure Elmish email-readings client state machine in `src/LexScholar.Client/EmailReadings.fs` (register in `src/LexScholar.Client/LexScholar.Client.fsproj`): connection status (client-configured/connected/masked recipient), client+recipient setup draft (secret write-only, cleared after save), connect/disconnect confirmations (revocation caveat copy preserved), on-demand send flow (`Idle | AwaitingCloudConfirmation preview{provider,host,model,sources,maskedRecipient} | Sending | Accepted | Uncertain{check-inbox disclosure} | Failed`, `Busy` guard, per-send confirm only — no automatic retry state), schedule draft (enabled, `HH:MM`, timezone, recurring-AI preview/confirm for cloud), delivery history list + inline delete confirmation, request-counter stale-response discard and project/provider-change reset; Brazilian Portuguese copy in `src/LexScholar.Client/Texts.fs` (scope/revocation/skip-missed/uncertain disclosures) and failure mappings in `src/LexScholar.Client/FailureTexts.fs`; fast Elmish state tests (`Trait("Task", "T007")`) in `tests/LexScholar.Client.Tests/EmailReadingsStateTests.fs` (register in `tests/LexScholar.Client.Tests/LexScholar.Client.Tests.fsproj`). *(Depends on T001; file list disjoint from T002 — run in parallel)* — [evidence](evidence/t007-client-state.md)
  - *Covers*: FR-001, FR-002, FR-006, FR-008 (UI disclosure), FR-010, FR-011, FR-012 (UI), FR-013.

**Checkpoint**: Vault semantics and client state contracts are both locked before persistence/HTTP work.

---

## Phase 5: User Story 1 — Client View + Journeys


- [x] **T008** [US1] Implement the modular email-readings view in `src/LexScholar.Client/EmailReadingsView.fs` (register in `src/LexScholar.Client/LexScholar.Client.fsproj`): Gmail setup + recipient panel (masked display, write-only secret), scope/revocation disclosures, connect/disconnect (inline confirm with caveat), **Gerar e Enviar Leitura** flow with cloud confirmation dialog (provider/host/model, exact source filenames, masked recipient) and loopback direct-send, accepted/uncertain outcomes (uncertain shows check-inbox-before-retrying, retry only returns to idle for an explicit new press), zero-raw-HTML rendering (Bolero `text` only); wire thin `EmailReadingsApi` / `Msg.EmailReadingsMsg` seam + `/?email=` query stripping + project-switch cancel in `src/LexScholar.Client/App.fs`, extend PT-BR copy in `src/LexScholar.Client/Texts.fs` if T007 left gaps, scoped styles in `src/LexScholar.Client/wwwroot/app.css`; US1 Chromium+Firefox browser journeys (`Trait("Task", "T008")`) in `tests/LexScholar.Browser.Tests/EmailReadingJourneyTests.fs` (register in `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`) using shared `Ui.fs` helpers (never raw `LaunchAsync`, no sleeps). *(Depends on T006, T007)* — [evidence](evidence/t008-ui-us1.md)
  - *Covers*: FR-001–FR-009, FR-013, SC-001, SC-002, SC-005.

**Checkpoint**: US1 (MVP) is independently functional and verified in both browsers.

---

## Phase 6: User Story 2 — Daily Scheduler Host Wiring + Lifecycle/Isolation Proof

- [x] **T009** [US2] Wire the host scheduler in `src/LexScholar.Server/EmailReadingScheduler.fs` (register in `src/LexScholar.Server/LexScholar.Server.fsproj`): timer loop calling T005 `TickAsync` with the real clock in production and an injectable clock/`TickAsync(now)` + `WaitForIdle` handshake for tests, started after DB initialization and drained on `ApplicationStopping` (RetrievalIndexer pattern), publishing `app.Properties["LexScholar.EmailReadingScheduler"]`; register start/stop in `src/LexScholar.Server/Endpoints.fs` (after `WorkspaceDb.initialize`/cleanup, graceful `StopAsync` drain, sanitized warnings only); scheduler integration tests (`Trait("Task", "T009")`) in `tests/LexScholar.Server.Tests/EmailSchedulerTests.fs` (register in `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`): enable→advance injected clock→exactly one scheduled delivery; advance across host-off days→zero backlog; repeated same-day ticks + host restart→no duplicate; consent-mismatch/disconnected fires claim the date and send nothing; disable/delete stops future fires. *(Depends on T005, T006)* — [evidence](evidence/t009-scheduler.md)
  - *Covers*: FR-006 (recurring), FR-010, FR-013, SC-004.

- [ ] **T010** [P] [US2] Add server lifecycle, security-isolation, and export-exclusion tests (`Trait("Task", "T010")`) in `tests/LexScholar.Server.Tests/EmailLifecycleIsolationTests.fs` (register in `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`): tri-handler test injecting `summaryHandler`+`googleHandler`+`emailHandler` simultaneously proving an email send touches **only** the email fake (zero Google Docs vault/scope/link access, zero summary-fake calls beyond the composed AI call), disconnect cancels in-flight send + deletes `email-reading-auth.json` + disables all schedules + best-effort revoke attempted, project-cascade removes schedule/deliveries only, delivery delete affects one entry, uncertain outcome makes exactly one Gmail request with zero retries, and a `LibraryExport` archive (≥1 PDF) contains **no** auth file, schedule/delivery rows, full recipient, reading text, or email body (no production export changes); assert zero full-recipient/secret/body/PDF text in captured logs and responses across all flows. *(Depends on T006, T009; test-file list disjoint from T011 — run in parallel)*
  - *Covers*: FR-009, FR-011, FR-012, FR-013, FR-014, SC-002, SC-005.

---

## Phase 7: User Story 2 — Browser Journeys + Polish

- [ ] **T011** [US2] Complete US2 client integration: wire automatic schedule/history refresh on project change, send completion, and disconnect in `src/LexScholar.Client/App.fs` (extends T008 seam), surface scheduler status copy (next local fire, last-fired date, skip-missed-days note, sanitized `lastSkipReason`) in `src/LexScholar.Client/EmailReadingsView.fs` + `src/LexScholar.Client/Texts.fs`; add US2 Chromium+Firefox browser journeys (`Trait("Task", "T011")`) in `tests/LexScholar.Browser.Tests/EmailReadingJourneyTests.fs` (extend T008 file): cloud recurring opt-in refusal→confirm, schedule edit/disable/delete, history inspect + confirmed entry deletion, disconnect→reconnect-needed state, `uncertain` disclosure with manual-only retry, loopback-AI confirmation-skipping, and masked-recipient-only assertions. *(Depends on T008, T009)*
  - *Covers*: FR-006, FR-008, FR-010, FR-011, FR-012, SC-004, SC-005.

- [ ] **T012** Reconcile documentation and evidence: update `docs/agents/codebase.md` (F009 module/map/pattern entry incl. `EmailHttpHandler`, scheduler, MIME builder), `docs/local-workspace.md` (Google Cloud Desktop client + Gmail API setup, separate-project revocation caveat, schedule/skip-missed semantics), `docs/specification-index.md`, `docs/product/vision-roadmap.md`, and the `AGENTS.md` active-release-branch line to `release/0.10.0`; record quickstart/CI verification mapping in `specs/009-email-readings/evidence/t012-docs-quickstart.md` and tick T001–T012 in `specs/009-email-readings/tasks.md` as each merges. *(Depends on T011)*
  - *Covers*: Constitution Principles II, IV, VI; AGENTS.md feature-completion reconciliation.

---

## Dependencies & Execution Waves

- **Wave 1**: `T001` (Domain)
- **Wave 2 (Parallel)**: `T002` (Application Vault) || `T007` (Client Elmish State + Texts)
- **Wave 3**: `T003` (SQLite + 0600 Auth Store) → `T004` (Gmail OAuth/Send Clients) — sequential: both register files in `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj`
- **Wave 4**: `T005` (Application Send/Schedule/Deliveries/Tick Workflows)
- **Wave 5**: `T006` (Server Endpoints + `EmailHttpHandler` + TestHarness `emailHandler` + Fake)
- **Wave 6**: `T008` (Client View + US1 Journeys)
- **Wave 7**: `T009` (Host Scheduler Wiring)
- **Wave 8 (Parallel)**: `T010` (Server Lifecycle/Isolation/Export-Exclusion Tests) || `T011` (US2 Journeys + Refresh Hooks) — *T011 additionally depends on T008; both depend on T009*
- **Wave 9**: `T012` (Docs & Quickstart Reconciliation)

File-collision discipline: `Endpoints.fs` is touched by T006 then T009 (sequential waves); `App.fs` by T008 then T011; `Texts.fs` by T007 then T008/T011; `TestHarness.fs` only by T006 — no `[P]` pair shares a file.
