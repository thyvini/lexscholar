# T006 Evidence — HTTP endpoints, distinct EmailHttpHandler DI, TestHarness emailHandler seam, contract tests

## Scope delivered

- `src/LexScholar.Server/EmailReadingEndpoints.fs` registering ONLY the exact
  routes in `contracts/http-api.yaml` (no alias routes):
  `GET|DELETE /api/email/connection`, `PUT /api/email/client` (16 KiB),
  `POST /api/email/connect` (4 KiB), `GET /api/email/callback`,
  `POST /api/projects/{projectId:guid}/email-reading/send` (16 KiB),
  `GET|PUT|DELETE /api/projects/{projectId:guid}/email-reading/schedule`,
  `GET /api/projects/{projectId:guid}/email-reading/deliveries`,
  `DELETE .../deliveries/{deliveryId:guid}`. Former alias paths
  (`/api/email/connection/client`, `/api/email/connection/start`,
  `/api/projects/{projectId:guid}/email-readings/...`) answer 404 (asserted
  in the contract tests).
- `POST .../connect` derives `redirect_uri` strictly from
  `context.Connection.LocalPort` at `/api/email/callback` (never Host/Origin/
  Forwarded) and answers 302 to Google (contract). Callback validates the
  single-use PKCE state, exchanges the code over `EmailHttpHandler`, and
  redirects to `/?email=connected|denied|failed` (contract spelling).
  `DELETE /api/email/connection` returns
  `200 { revocationConfirmed, disabledSchedules }` and disables schedules.
- Send maps every `EmailReadings` result/error to the contract status/code:
  201 accepted / 202 uncertain / 502 `gmail_rejected` (failed delivery
  recorded) / 409 `confirmation_required` preview (providerLabel, serviceHost,
  model, recipientMasked, exact source filenames) / 409 `email_not_connected` /
  409 `no_sources` / 409 `provider_changed` / 401 `email_auth_expired` /
  404 `project_not_found` / 413 `payload_too_large` /
  400 `invalid_email_reading_request` / 429 `rate_limited` /
  503 `summary_not_configured` / 503 `gmail_unavailable` (pre-send token-refresh
  failure: nothing sent, no delivery recorded — never `gmail_rejected`, which
  is reserved for certain rejection after submission with a failed delivery) /
  502 `ai_unusable_response`. Cancellation emits no uncontracted code: an
  aborted request gets an empty 499, otherwise the contracted
  `provider_changed` (409) with nothing recorded. The recurring-schedule
  confirmation preview carries a distinct detail (enabling daily scheduled
  sends; no reading is composed or sent now), unlike the send-now preview.
  Schedule PUT returns `409 email_not_connected` only when `enabled = true`;
  disabling while disconnected is allowed. `lastSkipReason` serializes via
  `ScheduleSkipReason.toWire`.
- All email routes set `Cache-Control: no-store`. Unsafe methods rely on the
  existing host Origin/Host + antiforgery middleware (`HostSecurity`, not
  weakened): missing/invalid tokens answer its 403 `invalid_antiforgery_token`
  / `invalid_origin` problems rather than an endpoint-local
  `400 antiforgery_failed` (documented divergence: the middleware runs before
  any endpoint, as for F007/F011). No response returns secrets, tokens, the
  full recipient, reading text, or email bodies; nothing content-bearing is
  logged.
- Distinct DI wrapper `EmailReadingEndpoints.EmailHttpHandler` (separate from
  `GoogleHttpHandler` and the plain F013 `HttpMessageHandler`, which still
  serves AI completion), wired in `Endpoints.fs` next to
  `QuestionsEndpoints.map` with production fallback handlers whose redirects
  are off (`EmailOAuthClient.createHandler` / `GmailSendClient.createHandler`).
  The edge composes `EmailReadingAccess.Vault` (0600 store), the `SendStore`
  bound directly to `EmailReadingRepository` (saved summaries first, then
  bounded indexed page text only when `SummaryRepository.find` returns `None`;
  page loading stops at the 12-source / 24,000-char budget and never loads
  pages beyond the remaining budget; repository exceptions propagate rather
  than being swallowed as empty sources; pending-deletion excluded by the
  workflow),
  `EmailOAuthClient`, and `GmailSendClient` (outcome mapped onto
  `GmailSubmitOutcome`, exactly one submission per send).
- `TestHarness.Start(..., ?emailHandler: HttpMessageHandler)` registers only
  `EmailHttpHandler`; `summaryHandler`/`googleHandler` are untouched.
- `tests/LexScholar.Server.Tests/FakeEmailService.fs` (token/revoke/send
  scripting + request recording) and
  `tests/LexScholar.Server.Tests/EmailReadingContractTests.fs`
  (`[<Trait("Task", "T006")>]`, 7 tests), both registered in the test fsproj.
  Route handlers are wrapped in inline lambdas so Minimal API binds
  `{projectId}`/`{deliveryId}` by parameter name (curried F# functions lose
  the names and bind as empty 400s — found and fixed during GREEN).

## RED

Tests + fake + harness seam written first against a stub `map` (no routes):

```
timeout 90 dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --filter-class '*EmailReadingContractTests*'
# total: 6, failed: 6 (404s on the missing routes)
```

## GREEN

```
timeout 90 dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --filter-class '*EmailReadingContractTests*'
# total: 7, passed: 7, failed: 0

dotnet build LexScholar.sln -c Release -warnaserror
# Compilação com êxito. 0 Aviso(s), 0 Erro(s)

timeout 180 dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --no-build --filter-class '*GoogleDocsContractTests*'
# total: 9, passed: 9, failed: 0

timeout 180 dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --no-build --filter-class '*QuestionsContractTests*'
# total: 9, passed: 9, failed: 0
```

Coverage: unconfigured status with masked/null fields and no-store; connect
before client config (`409 email_client_not_configured`); client validation
(`400 invalid_email_client`), 16 KiB cap (`413 payload_too_large`), secret
never echoed, zero outbound calls; missing-CSRF and cross-Origin enforcement
on every unsafe email route; full OAuth flow (302 with `LocalPort`
`redirect_uri`, `gmail.send` scope, PKCE `S256`, state) → denied
`/?email=denied`, reused/invalid state `/?email=failed`, granted
`/?email=connected` with exactly one token exchange carrying the verifier;
disconnect shape `{ revocationConfirmed: true, disabledSchedules: 1 }` with
auth-file deletion, revoke request, schedule disabled, idempotent second
disconnect; cloud send preview (409, exact provider/host/model/source
filenames/masked recipient, zero AI/Gmail calls) then confirmed 201 accepted
via the contracted route with exactly one AI and one Gmail call (Bearer token,
`raw` payload) and no reading/secret/full-recipient leakage; loopback-AI
send without confirmation; uncertain send → 202 with exactly one Gmail
request and a persisted `uncertain`/`gmail_ambiguous` delivery; certain
rejection → 502 `gmail_rejected` with a persisted `failed` delivery; guards
(unknown project 404, no sources 409 with zero calls, invalid body 400,
oversized 413, AI not configured 503, rate-limited 429 with no delivery,
disconnected 409); schedule default-disabled nulls, enabled-while-disconnected
409 vs disabled-allowed 200, invalid time/zone 400, loopback null snapshot,
cloud recurring-consent preview + snapshot persistence, `lastSkipReason`
serialization, idempotent DELETE; delivery ordering (newest first) and
single delete via the contracted route; former alias paths answer 404;
a page-text-only send (document indexed, no saved summary) composes from
indexed page text over HTTP.

## Review fixes (gpt-review on PR #307: 4 P1 + 3 P2)

- Removed all 8 uncontracted alias route registrations; only the exact
  `contracts/http-api.yaml` routes remain, tests use contracted paths, and
  former alias paths are asserted 404.
- `EmailServiceUnavailable` now maps to 503 `gmail_unavailable` (added to the
  contract enum and send-operation 503 description), never `502 gmail_rejected`.
- `loadSources` no longer swallows repository exceptions (only
  `ProjectNotFound` from the association list, already excluded by the
  workflow's existence check, yields no sources) and only falls back to
  indexed page text when `SummaryRepository.find` returns `None`.
- Page-text fallback loading is bounded: it stops at the 12-source cap and
  the 24,000-char total budget and does not load pages beyond the remaining
  budget, instead of loading every page of every project PDF.
- Added a contract test for the page-text-only fallback over HTTP (document
  indexed, no saved summary, indexer waited on; AI request carries the
  indexed page text).
- Cancellation emits no uncontracted problem code (empty 499 when the request
  was aborted; contracted 409 `provider_changed` otherwise).
- The recurring-schedule confirmation preview has a distinct detail about
  enabling daily scheduled sends (asserted in tests), separate from the
  send-now preview wording.
- Contract tests: 7 total, 7 passed (updated from 6).

## Limitations

- Fake services only; no real Google/AI traffic. Browser journeys are T008;
  host scheduler wiring is T009; lifecycle/isolation/export-exclusion proofs
  are T010.
- Antiforgery/Origin failures surface as the host middleware's 403 codes
  (`invalid_antiforgery_token` / `invalid_origin`), not the contract enum's
  `antiforgery_failed`; changing `HostSecurity` was out of scope.
- Page-text fallback sources come from the F008 index (`getPageTexts`), so a
  send immediately after import may see zero page-text sources until indexing
  settles; saved summaries are always available synchronously. Most contract
  tests seed saved summaries for determinism; one dedicated test exercises
  the page-text-only fallback over HTTP (indexer waited on, no saved summary).
- `gmail_unavailable` (503) was added to the contract `EmailProblem` enum for
  pre-send token-refresh failures; the T007 client's `emailCode` mapping
  degrades unknown codes to its transport copy, so dedicated PT-BR copy for
  this code is follow-up client work (T008/T011), not this slice.
