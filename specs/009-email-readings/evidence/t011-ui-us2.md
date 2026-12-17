# T011 Evidence — US2 daily schedule UI polish, history refresh/delete, disconnect flow, Chromium+Firefox journeys

## Scope delivered

- `src/LexScholar.Client/Texts.fs` (additive PT-BR copy only):
  - `emailReadingDisconnectedSchedulesDisabled count` — singular/plural/zero
    forms ("1 programação diária foi desativada." /
    "Nenhuma programação diária foi desativada." /
    "{n} programações diárias foram desativadas.").
  - `emailReadingScheduleNextFire whenText` — "Próximo disparo local: …".
- `src/LexScholar.Client/EmailReadingsView.fs`:
  - Both disconnect notices (in-panel `noticeNode` and the outside-view
    `banner`) now render the server-reported disabled-schedules count
    (`email-readings-disconnected-schedules`) alongside the existing
    revocation-confirmed/unconfirmed copy and manual-permissions guidance.
    The count was previously carried in the pure state
    (`ConnectionNotice.Disconnected(_, disabledSchedules)`) but discarded by
    `FailureTexts.emailConnectionNotice`.
  - Schedule status now surfaces the next local fire
    (`email-readings-schedule-next-fire`) for an enabled schedule: today at
    `HH:MM` in the schedule's timezone when still ahead today and not
    already fired today (`LastFiredLocalDate`), otherwise tomorrow at
    `HH:MM`, formatted `dd/MM/yyyy HH:mm (timezone)`. Unknown zones fall
    back to the stored `HH:MM (timezone)`; the server scheduler stays the
    authority on the actual fire. Existing copy already present and verified
    unchanged: skip-missed-days disclosure, last-fired date, sanitized
    `lastSkipReason`, recurring-AI cloud confirmation dialog, and the
    single-entry inline delivery-delete confirmation.
- `src/LexScholar.Client/App.fs` (thin seam only, pure transitions untouched):
  automatic schedule/history refresh (`EmailReadings.Message.Refresh`) after
  a terminal manual send (`Accepted`/`Uncertain`/`Failed`) and after a
  successful disconnect, so server-side state (a 502 certain-rejection
  delivery, schedules disabled by disconnect, a tick-claimed fire) surfaces
  without a manual reload. Stale send responses and needs-confirmation
  previews do not refresh (non-terminal `Send`); the pure `Refresh` guard
  still suppresses overlapping loads. Project-change refresh was already
  wired via `SetActiveProject` (T008) and is unchanged.
- `tests/LexScholar.Browser.Tests/EmailReadingJourneyTests.fs`: two US2
  journeys (`Trait("Task", "T011")`, `Trait("Category", "Browser")`, Chromium
  + Firefox each, shared `Ui.fs` helpers, no raw `LaunchAsync`, no sleeps):
  1. *Configure & enable daily schedule … tick … delete*: import + indexing
     handshake, cloud provider, Gmail send-only connect; enable 07:00 UTC
     schedule, refuse the cloud recurring-AI confirmation (nothing saved,
     nothing sent), confirm on re-save; assert skip-missed copy and
     next-fire display; inject clock 06:00→07:30 UTC (365-day scheduler
     interval) and fire one deterministic tick via
     `EmailSchedulerAccess.triggerTickAsync` + `waitForIdleAsync` (exactly
     one AI + one Gmail call, no duplicate on a same-day re-tick); refresh
     the UI and verify the accepted *scheduled* delivery, masked recipient,
     Gmail id, and last-fired date `2026-12-15` in history; cancel then
     confirm the single-entry inline delete and verify the entry disappears.
  2. *Disconnect Gmail …*: same setup to an enabled schedule; inline
     disconnect confirmation shows the disconnect note with the Google
     project-wide revocation caveat; cancel keeps the schedule, confirm
     revokes (one fake revoke request), shows the revoked copy plus
     "1 programação diária foi desativada.", returns the panel to the
     not-configured/reconnect-needed state (no connected status, no masked
     recipient, no disconnect button), and leaves the schedule checkbox
     unchecked with no saved/next-fire indicators.
  Both journeys assert the page never contains the client secret, the full
  recipient, or the generated reading text.

## RED

Tests were written first:

```
dotnet build tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release -m:1
# RED (compile): FS0039 'emailReadingDisconnectedSchedulesDisabled' is not defined

# After adding only the Texts helpers:
timeout 300 dotnet test --no-build --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --filter-trait 'Task=T011'
# RED (runtime): total: 6, failed: 4, passed: 2 (the 2 passes are F011
# Questions T011 cases matched by the same trait filter in this assembly;
# all 4 new US2 Chromium/Firefox cases failed, at the missing next-fire /
# disabled-count UI).
```

The first GREEN attempt passed 6/8 with the disconnect journey failing in
both browsers. Investigated rather than slept: Playwright's call log showed
the confirmation text present, but the assertion expected the scope caveat's
capital-"A" sentence start while the disconnect note embeds it after
"Atenção: " with a lowercase "a". The assertion now checks the full
disconnect note plus the caveat's exact-case core sentence
("pode remover todas as permissões OAuth concedidas ao mesmo projeto do
Google Cloud."). No timing change was needed.

## GREEN

```
dotnet build tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release -m:1
# Compilação com êxito. 0 Aviso(s), 0 Erro(s)

timeout 240 dotnet test --no-build --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --filter-class '*EmailReadingJourneyTests*'
# total: 8, passed: 8, failed: 0, skipped: 0 (1m44s)
# (T008 US1 x2 journeys + T011 US2 x2 journeys, Chromium and Firefox each)

timeout 60 dotnet test --project tests/LexScholar.Client.Tests/LexScholar.Client.Tests.fsproj -c Release
# total: 43, passed: 43, failed: 0, skipped: 0

dotnet build LexScholar.sln -c Release -warnaserror -m:1
# Compilação com êxito. 0 Aviso(s), 0 Erro(s)
```

## Limitations

- Fake AI/Gmail services only; no real Gmail, AI, or OS scheduling. The
  scheduler handshake is the injected-clock `EmailSchedulerAccess`
  trigger/idle pair from T009.
- Next-fire is a display computation in the view (stored `HH:MM` + timezone
  + `LastFiredLocalDate`); the server tick remains authoritative, and an
  unparseable stored time falls back to `HH:MM (timezone)` text.
- Automatic refresh after a terminal send/disconnect is reconciliation on
  top of the pure state's local prepend/disable; it is suppressed while a
  project load is already in flight (existing `Refresh` guard).
- `tasks.md` was deliberately not edited (lead ticks/reconciles in T012);
  no PR was opened from this worktree.
