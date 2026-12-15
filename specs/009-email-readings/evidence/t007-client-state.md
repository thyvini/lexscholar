# Evidence: F009 T007 — Pure Elmish Email-Readings Client State + PT-BR Copy

- **Task**: `T007` (`$18o`)
- **Branch**: `feat/f009-email-client-state` (against `release/0.10.0`)
- **Files**:
  - `src/LexScholar.Client/EmailReadings.fs` (+ `src/LexScholar.Client/LexScholar.Client.fsproj`, registered before `FailureTexts.fs`/`App.fs`)
  - `src/LexScholar.Client/Texts.fs` (PT-BR copy), `src/LexScholar.Client/FailureTexts.fs` (failure mappings)
  - `tests/LexScholar.Client.Tests/EmailReadingsStateTests.fs` (+ `tests/LexScholar.Client.Tests/LexScholar.Client.Tests.fsproj`), all tagged `[<Trait("Task", "T007")>]`

## What was delivered

Pure Elmish state machine (effects as data, mirroring `Questions.fs`/`GoogleDocs.fs`/`Notebook.fs`); no HTTP or JS interop, no `App.fs` change (T008 owns the seam):

- **Connection**: `ConnectionStatus { ClientConfigured; ClientId; Connected; RecipientMasked }` behind `LoadStatus` (`Unknown | Unavailable | Ready`); `statusOf` / `isClientConfigured` / `isConnected` / `maskedRecipient` helpers; `LoadConnection`/`ConnectionLoaded` with request-counter stale discard; `ApplyReturnOutcome` mapping `/?email=connected|denied|failed`; `ConnectionNotice` union rendered through `FailureTexts.emailConnectionNotice`.
- **Client+recipient setup**: `ClientDraft { ClientId; ClientSecret; RecipientEmail }`, secret write-only (blank on load/panel-open, cleared on panel-close and after save, retained-secret validation via the F007-cloned `GoogleOAuthClientRules.validate` plus `RecipientEmail.create`); `ClientProblem` covers missing/invalid id and secret plus blank/too-long/invalid recipient; editing is `ConnectionBusy`-guarded; `ClientSavedResult` clears only the secret and fences an in-flight send when the save ends disconnected.
- **Connect/disconnect**: `StartConnect` only when configured and not busy, `ConnectStarted` navigates only on success; inline disconnect confirmation (`RequestDisconnect`/`CancelDisconnect`/`ConfirmDisconnect`) that fences the in-flight send on confirm, and `DisconnectedResult` honoring `revocationConfirmed = false` — local credentials/draft cleared, schedules disabled with consent snapshots cleared, history retained, and the manual-revocation guidance (`emailReadingDisconnectedUnconfirmed`) shown.
- **On-demand send**: `SendState = Idle | AwaitingCloudConfirmation preview | Sending | Accepted | Uncertain | Failed(message, delivery?)` with preview `{ provider, host, model, exact sources, maskedRecipient }`; `Busy` guard via `isBusy` (send only from `Idle`, confirm only from the preview — no automatic retry state anywhere); `SendCompleted` is request-counter fenced, prepends the delivery exactly once (dedup by id), and `Uncertain` requires explicit `DismissSendOutcome` back to `Idle` before a new explicit `SubmitSend`; `CancelInFlightSend` bumps the counter so the late response is discarded.
- **Project/provider resets**: `SetActiveProject` bumps `SendRequest`/`ScheduleRequest`/`DeliveryRequest`, clears send/schedule/history/confirmations and emits one `LoadProjectData` (workspace-global connection survives); `ProviderConfigChanged` cancels an in-flight send, discards cloud/recurring previews, and fences an in-flight schedule save, while preserving finished outcomes; `Refresh` reloads schedule+deliveries only when not already loading.
- **Schedule**: per-project `ScheduleState` (incl. nullable `LastSkipReason` via Domain `ScheduleSkipReason`), draft `{ Enabled; TimeOfDay; TimezoneId }` validated locally with strict Domain `HH:MM`/timezone rules (draft preserved on error, edits clear the error and any pending recurring consent), `SaveSchedule`/`DeleteSchedule` effects fenced by `ScheduleRequest` + `SavingSchedule`, and recurring cloud opt-in as `NeedsRecurringConfirmation` → `ConfirmRecurringAi` (resends with `confirmRecurringAi = true`) / `CancelRecurringConfirmation`.
- **Delivery history**: newest-first list fed by `DeliveriesLoaded` (stale-discarded), inline delete confirmation (`RequestDeleteDelivery`/`CancelDeleteDelivery`/`ConfirmDeleteDelivery`, one `DeleteDelivery` effect), deleting only the targeted entry; PT-BR status/trigger/skip-reason label helpers (`deliveryStatusText`/`deliveryTriggerText`/`skipReasonText`).
- **PT-BR copy & failure mappings**: `Texts.fs` adds the scope disclosure (send-only `gmail.send`, no mailbox read/search/delete, explicitly configured masked-only recipient, complete separation from F007 Google Docs, project-wide revocation caveat), disconnect note preserving the caveat, uncertain check-your-inbox-before-retrying disclosure, skip-missed-days/no-backlog copy, schedule/history copy, and one text per contract failure; `FailureTexts.fs` adds `emailClientProblem`, `emailConnectionNotice`, `emailScheduleProblem`, `emailCode` covering **all 16** problem codes in `contracts/http-api.yaml` (`confirmation_required`, `email_not_connected`, `email_client_not_configured`, `email_auth_expired`, `provider_changed`, `no_sources`, `invalid_email_client`, `invalid_email_reading_request`, `invalid_schedule`, `gmail_rejected`, `ai_unusable_response`, `summary_not_configured`, `project_not_found`, `payload_too_large`, `rate_limited`, `antiforgery_failed`), plus `emailDeliveryErrorCode` for the sanitized delivery codes (`gmail_ambiguous`/`gmail_rejected`/`gmail_auth_expired`) and `emailSkipReasonText`.

`App.fs` and `tasks.md` are intentionally untouched (T008 wires the `EmailReadingsApi`/`Msg` seam and the view; the lead rebases and opens the PR).

## Verification

- **RED**: Tests were written first against a stub `EmailReadings.fs` with correct types/signatures but `update` returning the model unchanged. Command:
  `dotnet test --project tests/LexScholar.Client.Tests/LexScholar.Client.Tests.fsproj -c Release --filter-class '*EmailReadingsStateTests*'`
  Result: `total: 26, falhou: 23, concluído com êxito: 3, ignorados: 0` — meaningful failing assertions (the 3 passes were the initial-defaults and the Texts/FailureTexts-only facts the stub already satisfied via the copy additions).
- **GREEN**:
  - Command: `dotnet test --project tests/LexScholar.Client.Tests/LexScholar.Client.Tests.fsproj -c Release --filter-class '*EmailReadingsStateTests*'`
  - Result: `total: 26, falhou: 0, concluído com êxito: 26, ignorados: 0`.
  - Command: `dotnet test --project tests/LexScholar.Client.Tests/LexScholar.Client.Tests.fsproj -c Release` (whole client suite, regression check for `Texts.fs`/`FailureTexts.fs`)
  - Result: `total: 43, falhou: 0, concluído com êxito: 43, ignorados: 0`.
  - Command: `dotnet build LexScholar.sln -c Release -warnaserror`
  - Result: `Compilação com êxito. 0 Aviso(s), 0 Erro(s)`.
- **Sensitivity**: the stub RED above is the sensitivity check — with a no-op `update`, 23 of 26 tests failed on assertions. During GREEN, two fixture mistakes were found and corrected in the tests (connected-model helper now prefills the public Client ID as a real connection load would; the disconnect test re-requests confirmation after cancelling) and one implementation refinement (the recipient draft is stored trimmed after save) — no production behavior was weakened to pass.

## Not covered here (later tasks)

HTTP execution of the effects, the Bolero view, `/?email=` stripping, and project-switch wiring in `App.fs` (T008); automatic refresh on send completion/disconnect and next-fire display (T011). No browser journeys in this task: the state machine is deterministic and covered by fast Elmish tests, per the test-pyramid rule.
