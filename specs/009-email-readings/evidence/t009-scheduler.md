# T009 Evidence — Hosted daily email-reading scheduler, deterministic clock/WaitForIdle, server scheduler tests

## Scope delivered

- `src/LexScholar.Server/EmailReadingScheduler.fs` (registered in
  `src/LexScholar.Server/LexScholar.Server.fsproj` before `Endpoints.fs`):
  - `EmailClock` — injectable, thread-safe settable/advanceable clock
    (`Now()`/`Set`/`Advance`); production composes it over
    `DateTimeOffset.UtcNow`, tests inject fixed instants.
  - `EmailReadingSchedulerOptions` — injectable tick interval (30 s in
    production; tests pass a 365-day interval so only manual triggers fire).
  - `EmailReadingScheduler : BackgroundService` — periodic loop calling the
    composed tick with the clock's current instant; ticks are serialized
    behind one gate; `TriggerTickAsync()` (tick at the injected clock) and
    `TickAsync(now, ct)` (explicit instant, the T005 seam) run one tick;
    `WaitForIdleAsync()` completes only when no tick is active or queued —
    the deterministic handshake replacing sleeps/polling. Tick exceptions are
    swallowed after the sanitized `onFailure` callback (nothing recipient-,
    token-, or body-bearing is ever logged); shutdown cancels in-flight
    ticks through the stopping token and `StopAsync` is idempotent, drains
    the loop, and awaits idle instead of hanging.
- `src/LexScholar.Server/EmailReadingEndpoints.fs`: extracted the shared
  composition so HTTP and scheduler use *exactly* the same wiring —
  `vaultFor`, `storeFor` (repository-bound `SendStore`, saved summaries
  first then bounded page text), `emailOAuthForServices`, and
  `sendContextFor` (EmailReadingAccess vault, SummaryProviderAccess vault,
  `ChatCompletions.complete`, single-submission `GmailSendClient` mapped to
  `GmailSubmitOutcome`, shared clock). `mapWithServices` maps the routes over
  pre-composed instances; the original `map` delegates with production wiring.
- `src/LexScholar.Server/Endpoints.fs`: resolves an optional DI
  `EmailClock`/`EmailReadingSchedulerOptions` (tests) or production defaults,
  shares one vault/store/clock between `mapWithServices` and the scheduler,
  starts the scheduler after DB initialization/cleanup (i.e. inside
  `Endpoints.map`, called after `WorkspaceDb.initialize`), publishes
  `app.Properties["LexScholar.EmailReadingScheduler"]`, and drains it on
  `ApplicationStopping`. Skip/failure outcomes log only the project id and
  the sanitized skip-reason wire value — never addresses, tokens, or bodies.
  `Program.fs` needed no change (startup order already guarantees the above).
- `tests/LexScholar.Server.Tests/TestHarness.fs`: `Start(?emailClock,
  ?emailSchedulerOptions)` registers both singletons when supplied, and
  `EmailSchedulerAccess` (`scheduler`/`triggerTickAsync`/`waitForIdleAsync`)
  reaches the published scheduler without polling.
- `tests/LexScholar.Server.Tests/EmailSchedulerTests.fs`
  (`[<Trait("Task", "T009")>]`, 10 tests, zero sleeps/polling — injected clock
  plus trigger/idle handshakes and the fake chat service's `Waiting`/
  `Cancelled` handshakes), registered in the test fsproj:
  due schedule fires once on its local day and same-day re-ticks plus a host
  restart on the same workspace never re-send; advancing across three
  host-off days fires only today (one send, zero backlog); disconnected
  Gmail / missing AI provider / changed AI provider / empty sources each
  persist the matching `lastSkipReason`
  (`email_not_connected`/`ai_not_configured`/`consent_changed`/`no_sources`)
  with the date claimed and zero AI/Gmail calls; an uncertain (HTTP 500)
  scheduled send records one `uncertain`/`gmail_ambiguous` delivery and
  later ticks never re-submit; disconnect mid-run (chat held in flight)
  cancels the run before any Gmail submission and disables schedules;
  host shutdown cancels an in-flight tick cleanly; deleting the schedule
  stops all future fires.

## RED

Tests were written first against the intended seam (`EmailClock`,
`EmailSchedulerAccess`, `TestHarness.Start(emailClock = …)`), which did not
exist yet:

```
timeout 90 dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --filter-class '*EmailSchedulerTests*'
# RED: compile errors — 'EmailReadingScheduler' / 'EmailSchedulerAccess' not
# defined, TestHarness.Start has no 'emailClock' argument (cold build also
# needed one longer 300 s run to first compile the dependency graph).
```

## GREEN

```
timeout 90 dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --filter-class '*EmailSchedulerTests*'
# total: 10, passed: 10, failed: 0 (after adding the shutdown test; 9/9 before it)

timeout 90 dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --no-build --filter-class '*EmailReadingContractTests*'
# total: 6, passed: 6, failed: 0   (T006 regression check for the shared-wiring refactor)

dotnet build LexScholar.sln -c Release -warnaserror
# Compilação com êxito. 0 Aviso(s), 0 Erro(s)
```

The scheduler suite and the full-solution `-warnaserror` build were both
re-run green after the final shutdown test and dead-code cleanup.

## Limitations

- Fake services only; no real Gmail/AI traffic and no OS-level scheduling —
  firing remains host-running-only with skip-missed-days semantics (R5).
- The background loop's first production tick happens after the first 30 s
  interval (no immediate startup burst); a schedule already due today fires
  within that first interval.
- Lifecycle/isolation/export-exclusion proofs are T010; browser journeys
  are T011; T009 is ticked in `tasks.md` with a link to this evidence, and
  remaining docs reconciliation is T012 (lead).
