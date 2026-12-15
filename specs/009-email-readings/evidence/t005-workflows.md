# T005 Evidence — Application workflows: send-now, schedule CRUD, delivery history, scheduler tick

## Scope delivered

- `src/LexScholar.Application/EmailReadings.fs` (registered after `EmailReadingAccess.fs`):
  - `SendStore` capability record mirroring `EmailReadingRepository` exactly
    (`ProjectExists`/`ProjectName`/`ProjectDocuments`/`IsPendingDeletion`/
    `LoadReadingSources`, schedule find/upsert/delete/claim-date/set-skip-reason/
    list-enabled/disable-all, delivery save/list/delete), so T006 binds the
    repository functions directly. `sendNow` (alias `sendReadingNow`) re-validates
    sources defensively: project membership, pending-deletion exclusion,
    readable text, dedupe by document (saved summaries first), ≤12 sources /
    24,000 chars.
  - `sendNow`: project → no-sources short-circuit (zero AI/Gmail calls) →
    Gmail-connected check → registers a cancellation run on **both** vaults
    (early email-vault run whose cancellation propagates into the combined
    token and the summary run, plus `SummaryProviderAccess.prepareSend`
    with `isRegeneration = true` / `confirmSend` per-send cloud confirmation;
    loopback auto-proceeds) → one `Complete` call with the Domain PT-BR
    `ReadingPrompt` (10–15 min / ~1,500–2,250-word guidance) → non-empty/
    ≤50,000-char validation → Domain `Mime.buildMessage` + base64url →
    `EmailReadingAccess.prepareSend` pre-submit refresh → exactly one Gmail
    submission via the `SendGmail` capability → Domain `classifySendOutcome`
    → exactly one metadata-only delivery for Accepted/Uncertain/certain
    rejection. Pre-send failures (no sources, not connected, AI
    missing/failed/unusable, auth-expired on refresh, provider change,
    email disconnect, cancellation) record no delivery and never reach
    Gmail; uncertain outcomes are terminal and never auto-retried.
  - `getSchedule` / `upsertSchedule` / `deleteSchedule`: strict `HH:MM` +
    OS-zone validation; `email_not_connected` only when `enabled = true`
    (disable while disconnected/unconfigured is allowed and clears the
    snapshot); cloud enable requires recurring consent and snapshots
    label/host/model + UTC, a still-matching snapshot needs no
    re-confirmation, a mismatched snapshot requires fresh
    `confirmRecurringAi`; loopback stores a `null` snapshot; a valid upsert
    clears `LastSkipReason` and retains `LastFiredLocalDate`.
  - `listDeliveries` / `deleteDelivery`: project-scoped, `AttemptedUtc DESC,
    Id ASC`, single-row delete (absent-for-project is still `Ok`, matching
    the contract's 204).
  - `dueSchedules(now, schedules)` pure decision + `evaluateDueSchedules`
    (alias `tickAsync`): today-only evaluation in each schedule's zone
    (missed host-off days are never enumerated — zero backlog), atomic
    `tryClaimScheduleDate` before firing (claimed dates never re-fire,
    including skipped/uncertain fires), skip-with-claim persisting
    `LastSkipReason` (`email_not_connected` / `ai_not_configured` /
    `consent_changed` / `no_sources`) when Gmail is disconnected, the AI
    provider is missing or its origin no longer matches the recurring
    snapshot, or no readable sources remain; a persisted delivery clears
    the skip reason. Scheduled fires register a summary run under the
    vault lock (recurring consent already given, so no per-send
    confirmation) and a mismatched snapshot is re-checked before composing.
  - `disconnectEmail`: delegates to `EmailReadingAccess.disconnect`
    (cancel runs, best-effort revoke, delete credentials), then
    `disableAllSchedules`, returning `{ RevocationConfirmed; DisabledSchedules }`.
- `tests/LexScholar.Application.Tests/EmailReadingsWorkflowTests.fs`
  (`Trait("Task", "T005")`, 20 tests) registered in the Application.Tests
  project. Real `Vault`s over in-memory stores; fake AI/Gmail capabilities
  count calls and capture messages/raw MIME.

## RED

```
timeout 60 dotnet test --project tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj -c Release --filter-class '*EmailReadingsWorkflowTests*'
```

Result before implementation: compile failure — `LexScholar.Application.EmailReadings`
module not defined (tests written first, registered in the test fsproj).

Rebase onto `release/0.10.0` (PR #301 added `recipient: RecipientEmail` to
`Mime.buildMessage`): RED was the FS0001 type mismatch at the
`Mime.buildMessage` call site in `EmailReadings.fs`; fixed by passing
`prepared.Recipient`, with the happy-path workflow test asserting the decoded
raw MIME handed to the Gmail capability contains `To: pesquisador@exemplo.org`.

## GREEN

```
timeout 60 dotnet test --project tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj -c Release --filter-class '*EmailReadingsWorkflowTests*'
# total: 20, passed: 20, failed: 0

timeout 60 dotnet test --no-build --project tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj -c Release
# total: 115, passed: 115, failed: 0

dotnet build LexScholar.sln -c Release -warnaserror -m:1
# Compilação com êxito: 0 Aviso(s), 0 Erro(s)
```

(First full-build attempt failed only on a full `/tmp` tmpfs — `No space left
on device` copying PDBs, from stale `bin`/`obj` in sibling worktrees; after
removing those regenerable artifacts the same command passed 0/0.)

Sensitivity check: temporarily dropping the `LastFiredLocalDate` guard in
`dueSchedules` (uncommitted mutation) made the filtered suite fail 4 tests
(once-per-day, no-backlog, claimed-skip and uncertain-no-retry cases);
the mutation was reverted and the suite re-ran GREEN (20/20, 115/115).

Coverage: cloud happy path with confirmation + loopback without;
confirmation preview (provider/host/model, masked recipient, exact source
filenames, zero outbound calls); unknown project / disconnected email /
unconfigured AI zero-call guards; empty, cross-project, pending-deletion
and unreadable sources filtered to `NoSources`; 12-source budget; AI
failure/unusable/oversized output with no Gmail call and no delivery;
certain rejection → `Failed`/`gmail_rejected` and ambiguous → `Uncertain`/
`gmail_ambiguous`, each with exactly one submission; pre-send cancellation
(outer token before/during AI), email-vault disconnect during AI and
provider change during AI aborting with zero Gmail calls/deliveries;
auth-expired refresh sending nothing; schedule enable consent/snapshot,
matching-edit retention, mismatched-snapshot reconfirmation, loopback
null snapshot, skip-reason clearing on re-enable, disable-while-
disconnected, invalid time/zone/project; delivery ordering and scoped
single delete; tick once-per-local-day, missed-day no-backlog, next-day
refire, all four skip reasons with claimed dates, uncertain never
retried; disconnect disabling all active schedules with both revocation
outcomes.

## Limitations

- Fake capabilities only; no real Gmail/AI provider was contacted. HTTP
  composition (ProblemDetails mapping per contract, `EmailHttpHandler`,
  binding `SendStore` to `EmailReadingRepository` including the
  saved-summaries-first `LoadReadingSources`, and mapping
  `GmailSendClient.GmailSendOutcome` onto `GmailSubmitOutcome`) is T006;
  the host timer wrapping `evaluateDueSchedules` is T009.
- Source selection is capability-supplied in T006; this slice defensively
  re-validates membership/pending/readability and the size budget, but the
  saved-summary-vs-page-text ordering itself is the binding's job.
- AI output word count (1,500–2,250) is prompt guidance only, per research
  R6; validation is non-empty + bounded length.
