/// Fast Elmish state tests for F009 email-readings client state and Brazilian Portuguese texts (T007).
module LexScholar.Client.Tests.EmailReadingsStateTests

open System
open Xunit
open LexScholar.Client
open LexScholar.Client.EmailReadings
open LexScholar.Domain

let private attempted = DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero)

let private connectedStatus : ConnectionStatus =
    { ClientConfigured = true
      ClientId = Some "client-id-1"
      Connected = true
      RecipientMasked = Some "p***@exemplo.org" }

let private delivery (id: Guid) (projectId: Guid) (status: DeliveryStatus) : SendDelivery =
    { Id = id
      ProjectId = projectId
      Status = status
      Trigger = DeliveryTrigger.Manual
      AttemptedUtc = attempted
      RecipientMasked = "p***@exemplo.org"
      SourceDocumentCount = 2
      ProviderLabel = Some "OpenAI (GPT)"
      ServiceHost = Some "api.openai.com"
      Model = Some "gpt-test"
      GmailMessageId = if status = DeliveryStatus.Accepted then Some "msg-1" else None
      ErrorCode = if status = DeliveryStatus.Accepted then None else Some "gmail_ambiguous" }

let private preview : SendPreview =
    { ProviderLabel = "OpenAI (GPT)"
      ServiceHost = "api.openai.com"
      Model = "gpt-test"
      Sources =
        [ { DocumentId = Guid.NewGuid(); FileName = "artigo.pdf" }
          { DocumentId = Guid.NewGuid(); FileName = "livro.pdf" } ]
      RecipientMasked = Some "p***@exemplo.org" }

let private schedule (projectId: Guid) : ScheduleState =
    { ProjectId = projectId
      Enabled = true
      TimeOfDay = Some "08:00"
      TimezoneId = Some "America/Sao_Paulo"
      RecurringAiConsentUtc = Some attempted
      RecurringAiProviderLabel = Some "OpenAI (GPT)"
      RecurringAiServiceHost = Some "api.openai.com"
      RecurringAiModel = Some "gpt-test"
      LastFiredLocalDate = Some "2026-12-14"
      LastSkipReason = Some ScheduleSkipReason.NoSources }

let private connectedModel (projectId: Guid) : Model =
    { initial with
        ActiveProjectId = Some projectId
        Connection = Ready connectedStatus
        PanelOpen = true
        ClientDraft = { ClientId = "client-id-1"; ClientSecret = ""; RecipientEmail = "" } }

let private sendingModel (projectId: Guid) : Model * int =
    let model, _ = update Message.SubmitSend (connectedModel projectId)
    model, model.SendRequest

[<Fact; Trait("Task", "T007")>]
let ``initial defaults are idle, unconfigured and empty`` () =
    Assert.Equal(None, initial.ActiveProjectId)
    Assert.Equal(Unknown, initial.Connection)
    Assert.Equal(SendState.Idle, initial.Send)
    Assert.False(initial.PanelOpen)
    Assert.False(initial.ConnectionBusy)
    Assert.False(initial.ConfirmingDisconnect)
    Assert.Equal(0, initial.ConnectionRequest)
    Assert.Equal(0, initial.ScheduleRequest)
    Assert.Equal(0, initial.DeliveryRequest)
    Assert.Equal(0, initial.SendRequest)
    Assert.Equal("", initial.ClientDraft.ClientId)
    Assert.Equal("", initial.ClientDraft.ClientSecret)
    Assert.Equal("", initial.ClientDraft.RecipientEmail)
    Assert.False(initial.ScheduleDraft.Enabled)
    Assert.Equal("", initial.ScheduleDraft.TimeOfDay)
    Assert.False(String.IsNullOrWhiteSpace initial.ScheduleDraft.TimezoneId)
    Assert.True(initial.Deliveries.IsEmpty)
    Assert.Equal(None, initial.Schedule)
    Assert.False(isBusy initial)
    Assert.False(isConnected initial)
    Assert.False(isClientConfigured initial)
    Assert.Equal(None, maskedRecipient initial)

[<Fact; Trait("Task", "T007")>]
let ``ConnectionLoaded applies status and masked recipient, discards stale, surfaces load failure`` () =
    let loading, eff = update Message.LoadConnection initial
    Assert.Equal(Some (Effect.FetchConnection 1), eff)
    Assert.Equal(1, loading.ConnectionRequest)

    // Stale responses are dropped.
    let stale, staleEff = update (Message.ConnectionLoaded (0, Ok connectedStatus)) loading
    Assert.Equal(None, staleEff)
    Assert.Equal(Unknown, stale.Connection)

    let loaded, loadedEff = update (Message.ConnectionLoaded (1, Ok connectedStatus)) loading
    Assert.Equal(None, loadedEff)
    Assert.Equal(Ready connectedStatus, loaded.Connection)
    Assert.True(isConnected loaded)
    Assert.True(isClientConfigured loaded)
    Assert.Equal(Some "p***@exemplo.org", maskedRecipient loaded)
    Assert.Equal("client-id-1", loaded.ClientDraft.ClientId)
    Assert.Equal("", loaded.ClientDraft.ClientSecret)

    // A failed load becomes Unavailable with the Portuguese load notice.
    let failed, _ = update (Message.ConnectionLoaded (1, Error "boom")) loading
    Assert.Equal(Unavailable, failed.Connection)
    Assert.Equal(Some ConnectionNotice.LoadFailed, failed.ConnectionNotice)
    Assert.Contains("carregar", FailureTexts.emailConnectionNotice ConnectionNotice.LoadFailed)

[<Fact; Trait("Task", "T007")>]
let ``client draft editing is guarded while busy and panel close clears the write-only secret`` () =
    let model = connectedModel (Guid.NewGuid())
    let edited, _ = update (Message.EditClientSecret "segredo-digitado") model
    Assert.Equal("segredo-digitado", edited.ClientDraft.ClientSecret)
    let closed, _ = update Message.ClosePanel edited
    Assert.False(closed.PanelOpen)
    Assert.Equal("", closed.ClientDraft.ClientSecret)

    let busy = { model with ConnectionBusy = true }
    let ignored, eff = update (Message.EditClientId "outro-id") busy
    Assert.Equal(None, eff)
    Assert.Equal(model.ClientDraft.ClientId, ignored.ClientDraft.ClientId)
    let ignoredSecret, _ = update (Message.EditClientSecret "x") busy
    Assert.Equal(model.ClientDraft.ClientSecret, ignoredSecret.ClientDraft.ClientSecret)

    // Reopening prefills the public Client ID from the status, never the secret.
    let reopened, _ = update Message.OpenPanel closed
    Assert.True(reopened.PanelOpen)
    Assert.Equal("client-id-1", reopened.ClientDraft.ClientId)
    Assert.Equal("", reopened.ClientDraft.ClientSecret)

[<Fact; Trait("Task", "T007")>]
let ``SubmitClient validates client id, secret retention and recipient locally preserving the draft`` () =
    let projectId = Guid.NewGuid()

    // Missing recipient (client itself valid, same ID retaining the secret).
    let model, _ = update (Message.EditClientId "client-id-1") (connectedModel projectId)
    let rejected, eff = update Message.SubmitClient model
    Assert.Equal(None, eff)
    Assert.False(rejected.ConnectionBusy)
    Assert.Equal(
        Some (ConnectionNotice.ClientValidationFailed ClientProblem.BlankRecipient),
        rejected.ConnectionNotice)
    Assert.Contains("destinatário", FailureTexts.emailClientProblem ClientProblem.BlankRecipient)

    // Invalid recipient shape.
    let model2, _ = update (Message.EditRecipientEmail "nao-e-email") model
    let rejected2, eff2 = update Message.SubmitClient model2
    Assert.Equal(None, eff2)
    Assert.Equal(
        Some (ConnectionNotice.ClientValidationFailed ClientProblem.InvalidRecipient),
        rejected2.ConnectionNotice)

    // Recipient too long (>254 chars).
    let longRecipient = String('a', 250) + "@exemplo.org"
    let model3, _ = update (Message.EditRecipientEmail longRecipient) model
    let rejected3, _ = update Message.SubmitClient model3
    Assert.Equal(
        Some (ConnectionNotice.ClientValidationFailed ClientProblem.RecipientTooLong),
        rejected3.ConnectionNotice)

    // New Client ID without a secret is rejected; with a secret it is saved.
    let model4, _ = update (Message.EditClientId "novo-client-id") (connectedModel projectId)
    let model4, _ = update (Message.EditRecipientEmail "pesquisador@exemplo.org") model4
    let rejected4, eff4 = update Message.SubmitClient model4
    Assert.Equal(None, eff4)
    Assert.Equal(
        Some (ConnectionNotice.ClientValidationFailed ClientProblem.MissingClientSecret),
        rejected4.ConnectionNotice)

    // Blank Client ID.
    let model5, _ = update (Message.EditClientId "   ") (connectedModel projectId)
    let model5, _ = update (Message.EditRecipientEmail "pesquisador@exemplo.org") model5
    let rejected5, _ = update Message.SubmitClient model5
    Assert.Equal(
        Some (ConnectionNotice.ClientValidationFailed ClientProblem.MissingClientId),
        rejected5.ConnectionNotice)

[<Fact; Trait("Task", "T007")>]
let ``SubmitClient with same Client ID and blank secret retains it; save clears only the secret draft`` () =
    let projectId = Guid.NewGuid()
    let model, _ = update (Message.EditRecipientEmail "  pesquisador@exemplo.org  ") (connectedModel projectId)
    let saving, eff = update Message.SubmitClient model
    Assert.True(saving.ConnectionBusy)
    Assert.Equal(None, saving.ConnectionNotice)
    match eff with
    | Some (Effect.SaveClient request) ->
        Assert.Equal("client-id-1", request.ClientId)
        Assert.Equal(None, request.ClientSecret)
        Assert.Equal("pesquisador@exemplo.org", request.RecipientEmail)
    | other -> failwith $"expected SaveClient, got {other}"

    // A second submit while busy emits nothing.
    let again, againEff = update Message.SubmitClient saving
    Assert.Equal(None, againEff)
    Assert.True(again.ConnectionBusy)

    // Success clears the write-only secret (even one typed this round), keeps the recipient draft.
    let typedSecret = { saving with ClientDraft = { saving.ClientDraft with ClientSecret = "segredo-novo" } }
    let saved, savedEff =
        update (Message.ClientSavedResult (Ok connectedStatus)) typedSecret
    Assert.Equal(None, savedEff)
    Assert.False(saved.ConnectionBusy)
    Assert.Equal("", saved.ClientDraft.ClientSecret)
    Assert.Equal("pesquisador@exemplo.org", saved.ClientDraft.RecipientEmail)
    Assert.Equal(Some ConnectionNotice.ClientSaved, saved.ConnectionNotice)

    // A server rejection preserves the typed secret for correction.
    let failedSaving, _ = update Message.SubmitClient typedSecret
    let failed = { failedSaving with ClientDraft = { failedSaving.ClientDraft with ClientSecret = "mantido" } }
    let rejected, _ =
        update (Message.ClientSavedResult (Error ClientProblem.InvalidRecipient)) failed
    Assert.False(rejected.ConnectionBusy)
    Assert.Equal("mantido", rejected.ClientDraft.ClientSecret)
    Assert.Equal(
        Some (ConnectionNotice.ClientValidationFailed ClientProblem.InvalidRecipient),
        rejected.ConnectionNotice)

    // A result arriving while not busy is ignored.
    let idle, idleEff = update (Message.ClientSavedResult (Ok connectedStatus)) saved
    Assert.Equal(None, idleEff)
    Assert.Equal(saved.ConnectionBusy, idle.ConnectionBusy)

[<Fact; Trait("Task", "T007")>]
let ``ApplyReturnOutcome maps connected denied and failed and dismiss clears notices`` () =
    for outcome, expected in
        [ "connected", ConnectionNotice.ReturnConnected
          "denied", ConnectionNotice.ReturnDenied
          "failed", ConnectionNotice.ReturnFailed ] do
        let model, eff = update (Message.ApplyReturnOutcome outcome) initial
        Assert.Equal(None, eff)
        Assert.Equal(Some expected, model.ConnectionNotice)

    let unknown, unknownEff = update (Message.ApplyReturnOutcome "outra-coisa") initial
    Assert.Equal(None, unknownEff)
    Assert.Equal(None, unknown.ConnectionNotice)

    let withNotice = { initial with ConnectionNotice = Some ConnectionNotice.ReturnConnected }
    let dismissed, _ = update Message.DismissConnectionNotice withNotice
    Assert.Equal(None, dismissed.ConnectionNotice)

[<Fact; Trait("Task", "T007")>]
let ``connect requires a configured client and navigates only on a started authorization`` () =
    // Unconfigured: no-op.
    let unconfigured, eff0 = update Message.StartConnect initial
    Assert.Equal(None, eff0)
    Assert.False(unconfigured.ConnectionBusy)

    let configured = connectedModel (Guid.NewGuid())
    let connecting, eff = update Message.StartConnect configured
    Assert.True(connecting.ConnectionBusy)
    Assert.Equal(Some Effect.RequestAuthorizationUrl, eff)

    let again, againEff = update Message.StartConnect connecting
    Assert.Equal(None, againEff)

    let navigated, navEff =
        update (Message.ConnectStarted (Ok "https://accounts.google.com/o/oauth2/v2/auth?x=1")) connecting
    Assert.False(navigated.ConnectionBusy)
    Assert.Equal(
        Some (Effect.NavigateToAuthorization "https://accounts.google.com/o/oauth2/v2/auth?x=1"),
        navEff)

    let failed, failedEff = update (Message.ConnectStarted (Error "boom")) connecting
    Assert.Equal(None, failedEff)
    Assert.False(failed.ConnectionBusy)
    Assert.Equal(Some ConnectionNotice.ConnectFailed, failed.ConnectionNotice)

[<Fact; Trait("Task", "T007")>]
let ``disconnect confirmation preserves revocationConfirmed false manual guidance and disables the schedule`` () =
    let projectId = Guid.NewGuid()
    let model =
        { connectedModel projectId with
            Schedule = Some (schedule projectId)
            ScheduleDraft = { Enabled = true; TimeOfDay = "08:00"; TimezoneId = "America/Sao_Paulo" }
            Deliveries = [ delivery (Guid.NewGuid()) projectId DeliveryStatus.Accepted ] }
    let sending, _ = sendingModel projectId
    let model = { model with Send = sending.Send; SendRequest = sending.SendRequest }

    // Requesting shows the inline confirmation; cancelling emits nothing.
    let confirming, reqEff = update Message.RequestDisconnect model
    Assert.Equal(None, reqEff)
    Assert.True(confirming.ConfirmingDisconnect)
    let cancelled, cancelEff = update Message.CancelDisconnect confirming
    Assert.Equal(None, cancelEff)
    Assert.False(cancelled.ConfirmingDisconnect)

    // Confirming (after requesting again) disconnects, fences the in-flight
    // send and emits one effect.
    let reconfirming, _ = update Message.RequestDisconnect cancelled
    Assert.True(reconfirming.ConfirmingDisconnect)
    let disconnecting, eff = update Message.ConfirmDisconnect reconfirming
    Assert.True(disconnecting.ConnectionBusy)
    Assert.False(disconnecting.ConfirmingDisconnect)
    Assert.Equal(SendState.Idle, disconnecting.Send)
    Assert.True(disconnecting.SendRequest > cancelled.SendRequest)
    Assert.Equal(Some Effect.DisconnectEmail, eff)

    // revocationConfirmed = false: local credentials gone, manual guidance shown.
    let doneModel, doneEff =
        update
            (Message.DisconnectedResult
                (Ok { RevocationConfirmed = false; DisabledSchedules = 1 }))
            disconnecting
    Assert.Equal(None, doneEff)
    Assert.False(doneModel.ConnectionBusy)
    Assert.False(isConnected doneModel)
    Assert.False(isClientConfigured doneModel)
    Assert.Equal("", doneModel.ClientDraft.ClientId)
    Assert.Equal("", doneModel.ClientDraft.ClientSecret)
    Assert.Equal(
        Some (ConnectionNotice.Disconnected(false, 1)),
        doneModel.ConnectionNotice)
    let guidance = FailureTexts.emailConnectionNotice (ConnectionNotice.Disconnected(false, 1))
    Assert.Contains("manualmente", guidance)
    Assert.Contains("permissões", guidance)
    Assert.Equal(
        Texts.emailReadingDisconnectedUnconfirmed,
        FailureTexts.emailConnectionNotice (ConnectionNotice.Disconnected(false, 0)))
    // The schedule is disabled locally and its consent snapshot cleared; history is retained.
    Assert.False(doneModel.Schedule.Value.Enabled)
    Assert.Equal(None, doneModel.Schedule.Value.RecurringAiProviderLabel)
    Assert.False(doneModel.ScheduleDraft.Enabled)
    Assert.Equal(1, doneModel.Deliveries.Length)

    // A schedule load started before disconnect cannot overwrite the locally
    // disabled schedule when it answers after disconnect: the success bumps
    // ScheduleRequest and clears LoadingSchedule, fencing the late load.
    let loadReq = disconnecting.ScheduleRequest + 5
    let loadingDisconnecting = { disconnecting with LoadingSchedule = true; ScheduleRequest = loadReq }
    let doneLoading, _ =
        update
            (Message.DisconnectedResult
                (Ok { RevocationConfirmed = true; DisabledSchedules = 1 }))
            loadingDisconnecting
    Assert.False(doneLoading.LoadingSchedule)
    Assert.Equal(loadReq + 1, doneLoading.ScheduleRequest)
    let lateLoad, lateLoadEff =
        update (Message.ScheduleLoaded (loadReq, projectId, Ok (schedule projectId))) doneLoading
    Assert.Equal(None, lateLoadEff)
    Assert.False(lateLoad.Schedule.Value.Enabled)
    Assert.Equal(None, lateLoad.Schedule.Value.RecurringAiProviderLabel)

    // Confirmed revocation says so instead.
    let revokedText = FailureTexts.emailConnectionNotice (ConnectionNotice.Disconnected(true, 2))
    Assert.Equal(Texts.emailReadingDisconnectedRevoked, revokedText)

    // A failed disconnect keeps the connection and surfaces the failure notice.
    let failed, _ = update (Message.DisconnectedResult (Error "boom")) disconnecting
    Assert.False(failed.ConnectionBusy)
    Assert.True(isConnected failed)
    Assert.Equal(Some ConnectionNotice.DisconnectFailed, failed.ConnectionNotice)

    // Disconnect without a configured client is a no-op.
    let idle, idleEff = update Message.RequestDisconnect initial
    Assert.Equal(None, idleEff)
    Assert.False(idle.ConfirmingDisconnect)

[<Fact; Trait("Task", "T007")>]
let ``SubmitSend from Idle emits one confirmed-false send and Busy guards every repeat`` () =
    let projectId = Guid.NewGuid()
    let model = connectedModel projectId
    let sending, eff = update Message.SubmitSend model
    Assert.Equal(SendState.Sending, sending.Send)
    Assert.True(isBusy sending)
    Assert.Equal(model.SendRequest + 1, sending.SendRequest)
    match eff with
    | Some (Effect.SendReading (pid, req, confirmSend)) ->
        Assert.Equal(projectId, pid)
        Assert.Equal(sending.SendRequest, req)
        Assert.False(confirmSend)
    | other -> failwith $"expected SendReading, got {other}"

    // No second submission while sending (no automatic retry either).
    let again, againEff = update Message.SubmitSend sending
    Assert.Equal(None, againEff)
    Assert.Equal(sending.SendRequest, again.SendRequest)

    // No project: no-op.
    let noProject, noProjectEff = update Message.SubmitSend initial
    Assert.Equal(None, noProjectEff)
    Assert.Equal(SendState.Idle, noProject.Send)

[<Fact; Trait("Task", "T007")>]
let ``Accepted prepends the delivery and discards stale send responses`` () =
    let projectId = Guid.NewGuid()
    let sending, req = sendingModel projectId
    let accepted = delivery (Guid.NewGuid()) projectId DeliveryStatus.Accepted
    let old = delivery (Guid.NewGuid()) projectId DeliveryStatus.Failed
    let sending = { sending with Deliveries = [ old ] }

    // Stale (older request) accepted is dropped entirely.
    let stale, staleEff = update (Message.SendCompleted (req - 1, SendOutcome.Accepted accepted)) sending
    Assert.Equal(None, staleEff)
    Assert.Equal(SendState.Sending, stale.Send)
    Assert.Equal<Guid list>([ old.Id ], stale.Deliveries |> List.map _.Id)

    let doneModel, eff = update (Message.SendCompleted (req, SendOutcome.Accepted accepted)) sending
    Assert.Equal(None, eff)
    Assert.Equal(SendState.Accepted accepted, doneModel.Send)
    Assert.False(isBusy doneModel)
    Assert.Equal<Guid list>([ accepted.Id; old.Id ], doneModel.Deliveries |> List.map _.Id)

    // The acceptance-is-not-delivery disclosure is the Accepted copy.
    Assert.Contains("não garante entrega", Texts.emailReadingAccepted)

    // A duplicate completion for the same request is discarded entirely: the
    // send is no longer `Sending`, so it cannot duplicate history or replace
    // the finished outcome.
    let duplicate = delivery (Guid.NewGuid()) projectId DeliveryStatus.Accepted
    let redone, redoneEff = update (Message.SendCompleted (req, SendOutcome.Accepted duplicate)) doneModel
    Assert.Equal(None, redoneEff)
    Assert.Equal(SendState.Accepted accepted, redone.Send)
    Assert.Equal<Guid list>([ accepted.Id; old.Id ], redone.Deliveries |> List.map _.Id)

[<Fact; Trait("Task", "T007")>]
let ``Uncertain discloses check-inbox-before-retrying, never auto-retries, and requires explicit dismissal`` () =
    let projectId = Guid.NewGuid()
    let sending, req = sendingModel projectId
    let uncertain = delivery (Guid.NewGuid()) projectId DeliveryStatus.Uncertain
    let doneModel, eff = update (Message.SendCompleted (req, SendOutcome.Uncertain uncertain)) sending
    Assert.Equal(None, eff)
    Assert.Equal(SendState.Uncertain uncertain, doneModel.Send)
    Assert.Equal<Guid list>([ uncertain.Id ], doneModel.Deliveries |> List.map _.Id)

    Assert.Contains("caixa de entrada", Texts.emailReadingUncertain)
    Assert.Contains("antes de tentar novamente", Texts.emailReadingUncertain)
    Assert.Contains("automaticamente", Texts.emailReadingUncertain)

    // From Uncertain, SubmitSend does nothing: the researcher must first
    // explicitly dismiss back to Idle, then press send again as a new send.
    let blocked, blockedEff = update Message.SubmitSend doneModel
    Assert.Equal(None, blockedEff)
    Assert.Equal(SendState.Uncertain uncertain, blocked.Send)

    let idle, idleEff = update Message.DismissSendOutcome doneModel
    Assert.Equal(None, idleEff)
    Assert.Equal(SendState.Idle, idle.Send)
    // Dismissing bumps the request counter, so a duplicate completion for the
    // dismissed request cannot resurrect the outcome.
    Assert.Equal(doneModel.SendRequest + 1, idle.SendRequest)
    let late, lateEff =
        update
            (Message.SendCompleted (doneModel.SendRequest, SendOutcome.Uncertain uncertain))
            idle
    Assert.Equal(None, lateEff)
    Assert.Equal(SendState.Idle, late.Send)
    Assert.Equal<Guid list>([ uncertain.Id ], late.Deliveries |> List.map _.Id)

    let resending, resendEff = update Message.SubmitSend idle
    Assert.Equal(SendState.Sending, resending.Send)
    Assert.True(resendEff.IsSome)

    // Dismissing while idle/sending is a no-op.
    let stillSending, stillEff = update Message.DismissSendOutcome resending
    Assert.Equal(None, stillEff)
    Assert.Equal(SendState.Sending, stillSending.Send)

[<Fact; Trait("Task", "T007")>]
let ``NeedsConfirmation shows the cloud preview; ConfirmSend resends confirmed and cancel returns to Idle`` () =
    let projectId = Guid.NewGuid()
    let sending, req = sendingModel projectId
    let awaiting, eff = update (Message.SendCompleted (req, SendOutcome.NeedsConfirmation preview)) sending
    Assert.Equal(None, eff)
    Assert.Equal(SendState.AwaitingCloudConfirmation preview, awaiting.Send)
    Assert.False(isBusy awaiting)

    // The preview carries provider/host/model, exact sources and masked recipient.
    match awaiting.Send with
    | SendState.AwaitingCloudConfirmation p ->
        Assert.Equal("OpenAI (GPT)", p.ProviderLabel)
        Assert.Equal("api.openai.com", p.ServiceHost)
        Assert.Equal("gpt-test", p.Model)
        Assert.Equal(Some "p***@exemplo.org", p.RecipientMasked)
        Assert.Equal<string list>([ "artigo.pdf"; "livro.pdf" ], p.Sources |> List.map _.FileName)
    | other -> failwith $"expected AwaitingCloudConfirmation, got {other}"

    // Submitting again while awaiting emits nothing (confirmation is the only path).
    let blocked, blockedEff = update Message.SubmitSend awaiting
    Assert.Equal(None, blockedEff)
    Assert.Equal(awaiting.Send, blocked.Send)

    // Cancelling returns to Idle with no effect and no send, and bumps the
    // request counter so a duplicate completion cannot resurrect the preview.
    let cancelled, cancelEff = update Message.CancelSendConfirmation awaiting
    Assert.Equal(None, cancelEff)
    Assert.Equal(SendState.Idle, cancelled.Send)
    Assert.Equal(awaiting.SendRequest + 1, cancelled.SendRequest)
    let latePreview, latePreviewEff =
        update (Message.SendCompleted (req, SendOutcome.NeedsConfirmation preview)) cancelled
    Assert.Equal(None, latePreviewEff)
    Assert.Equal(SendState.Idle, latePreview.Send)

    // Confirming sends exactly one confirmed request with a fresh counter.
    let confirming, confirmEff = update Message.ConfirmSend awaiting
    Assert.Equal(SendState.Sending, confirming.Send)
    Assert.Equal(req + 1, confirming.SendRequest)
    match confirmEff with
    | Some (Effect.SendReading (pid, r, confirmSend)) ->
        Assert.Equal(projectId, pid)
        Assert.Equal(req + 1, r)
        Assert.True(confirmSend)
    | other -> failwith $"expected confirmed SendReading, got {other}"

    // ConfirmSend without a preview is a no-op.
    let idleConfirm, idleEff = update Message.ConfirmSend initial
    Assert.Equal(None, idleEff)
    Assert.Equal(initial.SendRequest, idleConfirm.SendRequest)

[<Fact; Trait("Task", "T007")>]
let ``Failed carries the Portuguese message and optional delivery; blank messages fall back to generic`` () =
    let projectId = Guid.NewGuid()
    let sending, req = sendingModel projectId
    let failedDelivery = delivery (Guid.NewGuid()) projectId DeliveryStatus.Failed
    let message = FailureTexts.emailCode "gmail_rejected"
    let failed, eff =
        update (Message.SendCompleted (req, SendOutcome.Failed(message, Some failedDelivery))) sending
    Assert.Equal(None, eff)
    Assert.Equal(SendState.Failed(message, Some failedDelivery), failed.Send)
    Assert.Equal<Guid list>([ failedDelivery.Id ], failed.Deliveries |> List.map _.Id)

    let sending2, req2 = sendingModel projectId
    let generic, _ = update (Message.SendCompleted (req2, SendOutcome.Failed("   ", None))) sending2
    Assert.Equal(SendState.Failed(Texts.genericFailure, None), generic.Send)
    Assert.True(generic.Deliveries.IsEmpty)

    // Cancelled returns to Idle without an error.
    let sending3, req3 = sendingModel projectId
    let cancelled, _ = update (Message.SendCompleted (req3, SendOutcome.Cancelled)) sending3
    Assert.Equal(SendState.Idle, cancelled.Send)

[<Fact; Trait("Task", "T007")>]
let ``CancelInFlightSend fences the late response and is a no-op while idle`` () =
    let projectId = Guid.NewGuid()
    let sending, req = sendingModel projectId
    let cancelled, eff = update Message.CancelInFlightSend sending
    Assert.Equal(SendState.Idle, cancelled.Send)
    Assert.Equal(req + 1, cancelled.SendRequest)
    Assert.Equal(Some (Effect.CancelSend req), eff)

    let late, lateEff =
        update
            (Message.SendCompleted (req, SendOutcome.Accepted (delivery (Guid.NewGuid()) projectId DeliveryStatus.Accepted)))
            cancelled
    Assert.Equal(None, lateEff)
    Assert.Equal(SendState.Idle, late.Send)
    Assert.True(late.Deliveries.IsEmpty)

    let idleAgain, idleEff = update Message.CancelInFlightSend cancelled
    Assert.Equal(None, idleEff)
    Assert.Equal(cancelled.SendRequest, idleAgain.SendRequest)

[<Fact; Trait("Task", "T007")>]
let ``ProviderConfigChanged cancels sending, discards previews and recurring confirmation, preserves terminal outcomes`` () =
    let projectId = Guid.NewGuid()

    // In-flight send: cancelled with an effect.
    let sending, req = sendingModel projectId
    let cancelled, eff = update Message.ProviderConfigChanged sending
    Assert.Equal(SendState.Idle, cancelled.Send)
    Assert.Equal(req + 1, cancelled.SendRequest)
    Assert.Equal(Some (Effect.CancelSend req), eff)

    // Awaiting cloud confirmation: discarded without an effect.
    let awaiting = { sending with Send = SendState.AwaitingCloudConfirmation preview }
    let cleared, clearedEff = update Message.ProviderConfigChanged awaiting
    Assert.Equal(None, clearedEff)
    Assert.Equal(SendState.Idle, cleared.Send)
    Assert.True(cleared.SendRequest > awaiting.SendRequest)

    // A pending recurring-AI confirmation is also discarded.
    let withRecurring =
        { awaiting with
            Send = SendState.Idle
            PendingRecurringConfirmation =
                Some
                    { ProviderLabel = "OpenAI (GPT)"
                      ServiceHost = "api.openai.com"
                      Model = "gpt-test" } }
    let clearedRecurring, _ = update Message.ProviderConfigChanged withRecurring
    Assert.Equal(None, clearedRecurring.PendingRecurringConfirmation)

    // A finished outcome is preserved (not an in-flight consent).
    let accepted = delivery (Guid.NewGuid()) projectId DeliveryStatus.Accepted
    let finished = { sending with Send = SendState.Accepted accepted }
    let preserved, preservedEff = update Message.ProviderConfigChanged finished
    Assert.Equal(None, preservedEff)
    Assert.Equal(SendState.Accepted accepted, preserved.Send)

[<Fact; Trait("Task", "T007")>]
let ``SetActiveProject resets send schedule and history, bumps every counter and loads project data`` () =
    let projectA = Guid.NewGuid()
    let projectB = Guid.NewGuid()
    let sending, _ = sendingModel projectA
    let dirty =
        { sending with
            Schedule = Some (schedule projectA)
            ScheduleDraft = { Enabled = true; TimeOfDay = "08:00"; TimezoneId = "America/Sao_Paulo" }
            PendingRecurringConfirmation =
                Some { ProviderLabel = "OpenAI (GPT)"; ServiceHost = "api.openai.com"; Model = "gpt-test" }
            Deliveries = [ delivery (Guid.NewGuid()) projectA DeliveryStatus.Accepted ]
            ConfirmingDeleteDeliveryId = Some (Guid.NewGuid())
            ScheduleError = Some "erro anterior" }

    let modelB, effB = update (Message.SetActiveProject (Some projectB)) dirty
    Assert.Equal(Some projectB, modelB.ActiveProjectId)
    Assert.Equal(SendState.Idle, modelB.Send)
    Assert.Equal(None, modelB.Schedule)
    Assert.False(modelB.ScheduleDraft.Enabled)
    Assert.Equal("", modelB.ScheduleDraft.TimeOfDay)
    Assert.Equal(None, modelB.PendingRecurringConfirmation)
    Assert.Equal(None, modelB.ScheduleError)
    Assert.True(modelB.Deliveries.IsEmpty)
    Assert.Equal(None, modelB.ConfirmingDeleteDeliveryId)
    Assert.Equal(None, modelB.DeletingDeliveryId)
    Assert.True(modelB.LoadingSchedule)
    Assert.True(modelB.LoadingDeliveries)
    Assert.True(modelB.ScheduleRequest > dirty.ScheduleRequest)
    Assert.True(modelB.DeliveryRequest > dirty.DeliveryRequest)
    Assert.True(modelB.SendRequest > dirty.SendRequest)
    // The workspace-global Gmail connection survives a project switch.
    Assert.True(isConnected modelB)
    match effB with
    | Some (Effect.LoadProjectData (pid, scheduleReq, deliveryReq)) ->
        Assert.Equal(projectB, pid)
        Assert.Equal(modelB.ScheduleRequest, scheduleReq)
        Assert.Equal(modelB.DeliveryRequest, deliveryReq)
    | other -> failwith $"expected LoadProjectData, got {other}"

    // Re-selecting the same project is a no-op.
    let same, sameEff = update (Message.SetActiveProject (Some projectB)) modelB
    Assert.Equal(None, sameEff)
    Assert.Equal(modelB.ScheduleRequest, same.ScheduleRequest)

    // Clearing the project resets without loading anything.
    let cleared, clearedEff = update (Message.SetActiveProject None) modelB
    Assert.Equal(None, clearedEff)
    Assert.Equal(None, cleared.ActiveProjectId)
    Assert.False(cleared.LoadingSchedule)
    Assert.False(cleared.LoadingDeliveries)

    // A late schedule load for the previous project is stale and dropped.
    let late, lateEff =
        update (Message.ScheduleLoaded (dirty.ScheduleRequest, projectA, Ok (schedule projectA))) modelB
    Assert.Equal(None, lateEff)
    Assert.Equal(None, late.Schedule)

[<Fact; Trait("Task", "T007")>]
let ``Refresh reloads schedule and deliveries for the active project and is guarded while loading`` () =
    let idle, idleEff = update Message.Refresh initial
    Assert.Equal(None, idleEff)

    let projectId = Guid.NewGuid()
    let model = connectedModel projectId
    let refreshing, eff = update Message.Refresh model
    Assert.True(refreshing.LoadingSchedule)
    Assert.True(refreshing.LoadingDeliveries)
    match eff with
    | Some (Effect.LoadProjectData (pid, scheduleReq, deliveryReq)) ->
        Assert.Equal(projectId, pid)
        Assert.Equal(refreshing.ScheduleRequest, scheduleReq)
        Assert.Equal(refreshing.DeliveryRequest, deliveryReq)
    | other -> failwith $"expected LoadProjectData on Refresh, got {other}"

    let again, againEff = update Message.Refresh refreshing
    Assert.Equal(None, againEff)
    Assert.Equal(refreshing.ScheduleRequest, again.ScheduleRequest)

[<Fact; Trait("Task", "T007")>]
let ``Refresh during an in-flight schedule save is a no-op and does not strand SavingSchedule`` () =
    let projectId = Guid.NewGuid()
    let model = connectedModel projectId
    let model, _ = update (Message.EditScheduleTimeOfDay "08:00") model
    let model, _ = update (Message.EditScheduleTimezone "America/Sao_Paulo") model
    let model, _ = update (Message.EditScheduleEnabled true) model
    let saving, saveEff = update Message.SubmitSchedule model
    Assert.True(saving.SavingSchedule)
    Assert.True(saveEff.IsSome)

    // Refresh must not bump ScheduleRequest while the save is in flight:
    // otherwise the guarded ScheduleSaveCompleted response would be fenced
    // and SavingSchedule would stay true forever.
    let refreshed, refreshEff = update Message.Refresh saving
    Assert.Equal(None, refreshEff)
    Assert.Equal(saving.ScheduleRequest, refreshed.ScheduleRequest)
    Assert.Equal(saving.DeliveryRequest, refreshed.DeliveryRequest)
    Assert.True(refreshed.SavingSchedule)

    // The in-flight save still completes normally after the ignored Refresh.
    let saved = { schedule projectId with Enabled = true }
    let doneModel, doneEff =
        update (Message.ScheduleSaveCompleted (saving.ScheduleRequest, ScheduleOutcome.Saved saved)) refreshed
    Assert.Equal(None, doneEff)
    Assert.False(doneModel.SavingSchedule)
    Assert.Equal(Some saved, doneModel.Schedule)

[<Fact; Trait("Task", "T007")>]
let ``ScheduleLoaded applies the schedule draft and lastSkipReason, stale loads are dropped`` () =
    let projectId = Guid.NewGuid()
    let model, _ = update (Message.SetActiveProject (Some projectId)) initial
    let req = model.ScheduleRequest

    let stale, staleEff =
        update (Message.ScheduleLoaded (req - 1, projectId, Ok (schedule projectId))) model
    Assert.Equal(None, staleEff)
    Assert.Equal(None, stale.Schedule)

    let loaded, _ = update (Message.ScheduleLoaded (req, projectId, Ok (schedule projectId))) model
    Assert.False(loaded.LoadingSchedule)
    Assert.Equal(Some (schedule projectId), loaded.Schedule)
    Assert.True(loaded.ScheduleDraft.Enabled)
    Assert.Equal("08:00", loaded.ScheduleDraft.TimeOfDay)
    Assert.Equal("America/Sao_Paulo", loaded.ScheduleDraft.TimezoneId)
    Assert.Contains("sem fontes", skipReasonText (Some ScheduleSkipReason.NoSources))

    // A load error surfaces in ScheduleError and keeps prior state.
    let refreshing, _ = update (Message.Refresh) loaded
    let req2 = refreshing.ScheduleRequest
    let failed, _ =
        update
            (Message.ScheduleLoaded (req2, projectId, Error "Não foi possível carregar."))
            refreshing
    Assert.False(failed.LoadingSchedule)
    Assert.Equal(Some "Não foi possível carregar.", failed.ScheduleError)
    Assert.Equal(Some (schedule projectId), failed.Schedule)

[<Fact; Trait("Task", "T007")>]
let ``schedule draft validation rejects bad HH:MM and timezone locally preserving the draft`` () =
    let projectId = Guid.NewGuid()
    let baseModel = connectedModel projectId

    for timeOfDay in [ ""; "8:00"; "24:00"; "12:60"; "ab:cd"; "08:00:00" ] do
        let model, _ = update (Message.EditScheduleTimeOfDay timeOfDay) baseModel
        let model, _ = update (Message.EditScheduleTimezone "America/Sao_Paulo") model
        let rejected, eff = update Message.SubmitSchedule model
        Assert.Equal(None, eff)
        Assert.False(rejected.SavingSchedule)
        Assert.Equal(timeOfDay, rejected.ScheduleDraft.TimeOfDay)
        Assert.Equal(
            Some (FailureTexts.emailScheduleProblem ScheduleProblem.InvalidTimeOfDay),
            rejected.ScheduleError)

    // Blank / over-long timezone.
    for timezoneId, expected in
        [ "", ScheduleProblem.BlankTimezone
          String('x', 101), ScheduleProblem.TimezoneTooLong ] do
        let model, _ = update (Message.EditScheduleTimeOfDay "08:00") baseModel
        let model, _ = update (Message.EditScheduleTimezone timezoneId) model
        let rejected, eff = update Message.SubmitSchedule model
        Assert.Equal(None, eff)
        Assert.Equal(Some (FailureTexts.emailScheduleProblem expected), rejected.ScheduleError)

    // Editing the draft clears the previous schedule error.
    let model, _ = update (Message.EditScheduleTimeOfDay "7h") baseModel
    let rejected, _ = update Message.SubmitSchedule model
    Assert.True(rejected.ScheduleError.IsSome)
    let edited, _ = update (Message.EditScheduleTimeOfDay "07:30") rejected
    Assert.Equal(None, edited.ScheduleError)

[<Fact; Trait("Task", "T007")>]
let ``SubmitSchedule emits an unconfirmed save; recurring confirmation resends confirmed; cancel and edits clear it`` () =
    let projectId = Guid.NewGuid()
    let model = connectedModel projectId
    let model, _ = update (Message.EditScheduleEnabled true) model
    let model, _ = update (Message.EditScheduleTimeOfDay "08:00") model
    let model, _ = update (Message.EditScheduleTimezone "America/Sao_Paulo") model

    let saving, eff = update Message.SubmitSchedule model
    Assert.True(saving.SavingSchedule)
    match eff with
    | Some (Effect.SaveSchedule (pid, req, draft, confirmRecurringAi)) ->
        Assert.Equal(projectId, pid)
        Assert.Equal(saving.ScheduleRequest, req)
        Assert.Equal({ Enabled = true; TimeOfDay = "08:00"; TimezoneId = "America/Sao_Paulo" }, draft)
        Assert.False(confirmRecurringAi)
    | other -> failwith $"expected SaveSchedule, got {other}"

    // While saving, edits and re-submits are guarded.
    let ignoredEdit, ignoredEff = update (Message.EditScheduleTimeOfDay "09:00") saving
    Assert.Equal(None, ignoredEff)
    Assert.Equal("08:00", ignoredEdit.ScheduleDraft.TimeOfDay)
    let ignoredSubmit, ignoredSubmitEff = update Message.SubmitSchedule saving
    Assert.Equal(None, ignoredSubmitEff)

    // The server asks for recurring cloud consent: nothing saved yet.
    let previewRecurring : RecurringPreview =
        { ProviderLabel = "OpenAI (GPT)"; ServiceHost = "api.openai.com"; Model = "gpt-test" }
    let awaiting, awaitingEff =
        update
            (Message.ScheduleSaveCompleted (saving.ScheduleRequest, ScheduleOutcome.NeedsRecurringConfirmation previewRecurring))
            saving
    Assert.Equal(None, awaitingEff)
    Assert.False(awaiting.SavingSchedule)
    Assert.Equal(Some previewRecurring, awaiting.PendingRecurringConfirmation)
    Assert.Equal(None, awaiting.Schedule)

    // Editing the draft discards the pending recurring consent.
    let editedAfter, _ = update (Message.EditScheduleTimeOfDay "09:30") awaiting
    Assert.Equal(None, editedAfter.PendingRecurringConfirmation)

    // Cancelling also discards it.
    let cancelled, _ = update Message.CancelRecurringConfirmation awaiting
    Assert.Equal(None, cancelled.PendingRecurringConfirmation)

    // Confirming resends the same draft with confirmRecurringAi = true.
    let confirming, confirmEff = update Message.ConfirmRecurringAi awaiting
    Assert.True(confirming.SavingSchedule)
    Assert.Equal(None, confirming.PendingRecurringConfirmation)
    match confirmEff with
    | Some (Effect.SaveSchedule (pid, _, draft, confirmRecurringAi)) ->
        Assert.Equal(projectId, pid)
        Assert.Equal("08:00", draft.TimeOfDay)
        Assert.True(confirmRecurringAi)
    | other -> failwith $"expected confirmed SaveSchedule, got {other}"

    // Confirming without a preview is a no-op.
    let idleConfirm, idleEff = update Message.ConfirmRecurringAi model
    Assert.Equal(None, idleEff)

[<Fact; Trait("Task", "T007")>]
let ``ScheduleSaveCompleted Saved applies the returned schedule; Failed preserves the draft; stale is dropped`` () =
    let projectId = Guid.NewGuid()
    let model, _ = update (Message.EditScheduleTimeOfDay "08:00") (connectedModel projectId)
    let model, _ = update (Message.EditScheduleTimezone "America/Sao_Paulo") model
    let saving, _ = update Message.SubmitSchedule model
    let req = saving.ScheduleRequest

    let stale, staleEff =
        update (Message.ScheduleSaveCompleted (req - 1, ScheduleOutcome.Saved (schedule projectId))) saving
    Assert.Equal(None, staleEff)
    Assert.True(stale.SavingSchedule)
    Assert.Equal(None, stale.Schedule)

    let saved, _ = update (Message.ScheduleSaveCompleted (req, ScheduleOutcome.Saved (schedule projectId))) saving
    Assert.False(saved.SavingSchedule)
    Assert.Equal(Some (schedule projectId), saved.Schedule)
    Assert.Equal("08:00", saved.ScheduleDraft.TimeOfDay)
    Assert.Equal(None, saved.PendingRecurringConfirmation)

    let saving2, _ = update Message.SubmitSchedule saved
    let failed, _ =
        update
            (Message.ScheduleSaveCompleted (saving2.ScheduleRequest, ScheduleOutcome.Failed "A programação é inválida."))
            saving2
    Assert.False(failed.SavingSchedule)
    Assert.Equal(Some "A programação é inválida.", failed.ScheduleError)
    Assert.Equal("08:00", failed.ScheduleDraft.TimeOfDay)

[<Fact; Trait("Task", "T007")>]
let ``DeleteSchedule emits once, clears schedule and draft, and surfaces failures`` () =
    let projectId = Guid.NewGuid()
    let model =
        { connectedModel projectId with
            Schedule = Some (schedule projectId)
            ScheduleDraft = { Enabled = true; TimeOfDay = "08:00"; TimezoneId = "America/Sao_Paulo" } }
    let deleting, eff = update Message.DeleteSchedule model
    Assert.True(deleting.SavingSchedule)
    match eff with
    | Some (Effect.DeleteSchedule (pid, req)) ->
        Assert.Equal(projectId, pid)
        Assert.Equal(deleting.ScheduleRequest, req)
    | other -> failwith $"expected DeleteSchedule effect, got {other}"

    let again, againEff = update Message.DeleteSchedule deleting
    Assert.Equal(None, againEff)

    let deleted, _ = update (Message.ScheduleDeleted (deleting.ScheduleRequest, Ok ())) deleting
    Assert.False(deleted.SavingSchedule)
    Assert.Equal(None, deleted.Schedule)
    Assert.False(deleted.ScheduleDraft.Enabled)
    Assert.Equal("", deleted.ScheduleDraft.TimeOfDay)

    let deleting2, _ = update Message.DeleteSchedule model
    let failed, _ =
        update (Message.ScheduleDeleted (deleting2.ScheduleRequest, Error "Não foi possível excluir.")) deleting2
    Assert.False(failed.SavingSchedule)
    Assert.Equal(Some (schedule projectId), failed.Schedule)
    Assert.Equal(Some "Não foi possível excluir.", failed.ScheduleError)

    // Stale delete results are dropped.
    let stale, staleEff = update (Message.ScheduleDeleted (0, Ok ())) model
    Assert.Equal(None, staleEff)
    Assert.Equal(Some (schedule projectId), stale.Schedule)

[<Fact; Trait("Task", "T007")>]
let ``DeliveriesLoaded applies history, discards stale and surfaces errors`` () =
    let projectId = Guid.NewGuid()
    let accepted = delivery (Guid.NewGuid()) projectId DeliveryStatus.Accepted
    let uncertain = delivery (Guid.NewGuid()) projectId DeliveryStatus.Uncertain
    let model, _ = update (Message.SetActiveProject (Some projectId)) initial
    let req = model.DeliveryRequest

    let stale, staleEff =
        update (Message.DeliveriesLoaded (req - 1, projectId, Ok [ uncertain ])) model
    Assert.Equal(None, staleEff)
    Assert.True(stale.Deliveries.IsEmpty)
    Assert.True(stale.LoadingDeliveries)

    let loaded, _ = update (Message.DeliveriesLoaded (req, projectId, Ok [ accepted; uncertain ])) model
    Assert.False(loaded.LoadingDeliveries)
    Assert.Equal<Guid list>([ accepted.Id; uncertain.Id ], loaded.Deliveries |> List.map _.Id)

    let refreshing, _ = update Message.Refresh loaded
    let req2 = refreshing.DeliveryRequest
    let failed, _ =
        update (Message.DeliveriesLoaded (req2, projectId, Error "Não foi possível carregar o histórico.")) refreshing
    Assert.False(failed.LoadingDeliveries)
    Assert.Equal(Some "Não foi possível carregar o histórico.", failed.DeliveryError)
    Assert.Equal(2, failed.Deliveries.Length)

[<Fact; Trait("Task", "T007")>]
let ``delivery inline delete confirmation confirms once, deletes only the target and surfaces failures`` () =
    let projectId = Guid.NewGuid()
    let first = delivery (Guid.NewGuid()) projectId DeliveryStatus.Accepted
    let second = delivery (Guid.NewGuid()) projectId DeliveryStatus.Uncertain
    let loaded =
        { connectedModel projectId with Deliveries = [ first; second ] }

    let confirming, reqEff = update (Message.RequestDeleteDelivery first.Id) loaded
    Assert.Equal(None, reqEff)
    Assert.Equal(Some first.Id, confirming.ConfirmingDeleteDeliveryId)
    Assert.Equal(2, confirming.Deliveries.Length)

    let cancelled, cancelEff = update Message.CancelDeleteDelivery confirming
    Assert.Equal(None, cancelEff)
    Assert.Equal(None, cancelled.ConfirmingDeleteDeliveryId)

    let again, _ = update (Message.RequestDeleteDelivery first.Id) cancelled
    let deleting, delEff = update Message.ConfirmDeleteDelivery again
    Assert.Equal(Some first.Id, deleting.DeletingDeliveryId)
    Assert.Equal(None, deleting.ConfirmingDeleteDeliveryId)
    Assert.Equal(loaded.DeliveryRequest + 1, deleting.DeliveryRequest)
    Assert.Equal(Some (Effect.DeleteDelivery (projectId, deleting.DeliveryRequest, first.Id)), delEff)
    Assert.True(isBusy deleting)

    // A second confirm while deleting emits nothing; requesting another is ignored.
    let stillDeleting, secondEff = update Message.ConfirmDeleteDelivery deleting
    Assert.Equal(None, secondEff)
    let ignoredReq, ignoredReqEff = update (Message.RequestDeleteDelivery second.Id) deleting
    Assert.Equal(None, ignoredReqEff)
    Assert.Equal(None, ignoredReq.ConfirmingDeleteDeliveryId)

    // A stale delete result (older request, or landing after a project
    // switch) is discarded and never mutates the active project's error.
    let staleReq, staleReqEff =
        update
            (Message.DeliveryDeleted (deleting.DeliveryRequest - 1, projectId, first.Id, Error "atrasado"))
            deleting
    Assert.Equal(None, staleReqEff)
    Assert.Equal(Some first.Id, staleReq.DeletingDeliveryId)
    Assert.Equal(None, staleReq.DeliveryError)

    let switched, _ = update (Message.SetActiveProject (Some (Guid.NewGuid()))) deleting
    let lateDelete, lateDeleteEff =
        update
            (Message.DeliveryDeleted (deleting.DeliveryRequest, projectId, first.Id, Error "atrasado"))
            switched
    Assert.Equal(None, lateDeleteEff)
    Assert.Equal(None, lateDelete.DeliveryError)
    Assert.Equal(None, lateDelete.DeletingDeliveryId)
    Assert.True(lateDelete.Deliveries.IsEmpty)

    // Failure keeps the entry and surfaces the error.
    let failed, _ =
        update
            (Message.DeliveryDeleted (deleting.DeliveryRequest, projectId, first.Id, Error "Não foi possível excluir o registro."))
            deleting
    Assert.Equal(None, failed.DeletingDeliveryId)
    Assert.Equal(2, failed.Deliveries.Length)
    Assert.Equal(Some "Não foi possível excluir o registro.", failed.DeliveryError)

    // Success removes only the targeted entry.
    let retry, _ = update (Message.RequestDeleteDelivery first.Id) failed
    let deleting2, _ = update Message.ConfirmDeleteDelivery retry
    let after, afterEff =
        update (Message.DeliveryDeleted (deleting2.DeliveryRequest, projectId, first.Id, Ok ())) deleting2
    Assert.Equal(None, afterEff)
    Assert.Equal<Guid list>([ second.Id ], after.Deliveries |> List.map _.Id)
    Assert.Equal(None, after.DeletingDeliveryId)
    Assert.Equal(None, after.DeliveryError)

    // Requesting an unknown delivery is a no-op.
    let unknown, unknownEff = update (Message.RequestDeleteDelivery (Guid.NewGuid())) loaded
    Assert.Equal(None, unknownEff)
    Assert.Equal(None, unknown.ConfirmingDeleteDeliveryId)

[<Fact; Trait("Task", "T007")>]
let ``Portuguese disclosures cover scope separation revocation caveat skip-missed and uncertain`` () =
    Assert.Equal("Leituras por e-mail", Texts.emailReadingTitle)
    Assert.Equal("Gerar e Enviar Leitura", Texts.emailReadingSend)
    Assert.Contains("gmail.send", Texts.emailReadingScopeSendOnly)
    Assert.Contains("não pode ler", Texts.emailReadingScopeSendOnly)
    Assert.Contains("mascarado", Texts.emailReadingScopeRecipient)
    Assert.Contains("separada", Texts.emailReadingScopeSeparate)
    Assert.Contains("Google Docs", Texts.emailReadingScopeSeparate)
    Assert.Contains("todas as permissões OAuth", Texts.emailReadingScopeRevocationCaveat)
    Assert.Contains("mesmo projeto do Google Cloud", Texts.emailReadingScopeRevocationCaveat)
    Assert.Contains("não garante revogação independente", Texts.emailReadingScopeRevocationCaveat)
    // The disconnect confirmation preserves the caveat.
    Assert.Contains("todas as permissões OAuth", Texts.emailReadingDisconnectNote)
    Assert.Contains("perdidos são ignorados", Texts.emailReadingScheduleSkipMissed)
    Assert.Contains("nunca há envio atrasado em lote", Texts.emailReadingScheduleSkipMissed)
    Assert.Contains("caixa de entrada", Texts.emailReadingUncertain)
    Assert.Contains("Aceita pelo Gmail", Texts.emailReadingDeliveryStatusAccepted)

    // lastSkipReason labels (all four reasons, plus empty for none).
    Assert.Equal("", skipReasonText None)
    Assert.Contains("não estava conectado", skipReasonText (Some ScheduleSkipReason.EmailNotConnected))
    Assert.Contains("nenhum serviço de IA estava configurado", skipReasonText (Some ScheduleSkipReason.AiNotConfigured))
    Assert.Contains("mudou desde a confirmação", skipReasonText (Some ScheduleSkipReason.ConsentChanged))
    Assert.Contains("sem fontes", skipReasonText (Some ScheduleSkipReason.NoSources))
    Assert.Equal(skipReasonText (Some ScheduleSkipReason.NoSources), FailureTexts.emailSkipReasonText (Some ScheduleSkipReason.NoSources))
    Assert.Equal("", FailureTexts.emailSkipReasonText None)

    // Delivery status / trigger labels.
    Assert.Equal(Texts.emailReadingDeliveryStatusAccepted, deliveryStatusText DeliveryStatus.Accepted)
    Assert.Equal(Texts.emailReadingDeliveryStatusUncertain, deliveryStatusText DeliveryStatus.Uncertain)
    Assert.Equal(Texts.emailReadingDeliveryStatusFailed, deliveryStatusText DeliveryStatus.Failed)
    Assert.Equal(Texts.emailReadingDeliveryTriggerManual, deliveryTriggerText DeliveryTrigger.Manual)
    Assert.Equal(Texts.emailReadingDeliveryTriggerScheduled, deliveryTriggerText DeliveryTrigger.Scheduled)
    Assert.Equal(Texts.emailReadingDeliveryStatusAccepted, FailureTexts.emailDeliveryStatusText DeliveryStatus.Accepted)

    // Client and schedule problem mappings.
    Assert.Equal(Texts.emailReadingClientMissingId, FailureTexts.emailClientProblem ClientProblem.MissingClientId)
    Assert.Equal(Texts.emailReadingClientInvalidId, FailureTexts.emailClientProblem ClientProblem.InvalidClientId)
    Assert.Equal(Texts.emailReadingClientMissingSecret, FailureTexts.emailClientProblem ClientProblem.MissingClientSecret)
    Assert.Equal(Texts.emailReadingClientInvalidSecret, FailureTexts.emailClientProblem ClientProblem.InvalidClientSecret)
    Assert.Equal(Texts.emailReadingRecipientBlank, FailureTexts.emailClientProblem ClientProblem.BlankRecipient)
    Assert.Contains("254", FailureTexts.emailClientProblem ClientProblem.RecipientTooLong)
    Assert.Equal(Texts.emailReadingRecipientInvalid, FailureTexts.emailClientProblem ClientProblem.InvalidRecipient)
    Assert.Equal(Texts.emailReadingErrorPayloadTooLarge, FailureTexts.emailClientProblem ClientProblem.RequestTooLarge)
    Assert.Equal(Texts.genericFailure, FailureTexts.emailClientProblem ClientProblem.RequestFailed)
    Assert.Contains("HH:MM", FailureTexts.emailScheduleProblem ScheduleProblem.InvalidTimeOfDay)
    Assert.Contains("fuso horário", FailureTexts.emailScheduleProblem ScheduleProblem.BlankTimezone)
    Assert.Contains("fuso horário", FailureTexts.emailScheduleProblem ScheduleProblem.TimezoneTooLong)
    Assert.Contains("fuso horário", FailureTexts.emailScheduleProblem ScheduleProblem.InvalidTimezone)

[<Fact; Trait("Task", "T007")>]
let ``failure mappings cover every contract problem code including invalid request and antiforgery`` () =
    let expected : (string * string) list =
        [ "confirmation_required", Texts.emailReadingErrorConfirmationRequired
          "email_not_connected", Texts.emailReadingErrorNotConnected
          "email_client_not_configured", Texts.emailReadingErrorClientNotConfigured
          "email_auth_expired", Texts.emailReadingErrorAuthExpired
          "provider_changed", Texts.emailReadingErrorProviderChanged
          "no_sources", Texts.emailReadingErrorNoSources
          "invalid_email_client", Texts.emailReadingErrorInvalidClient
          "invalid_email_reading_request", Texts.emailReadingErrorInvalidRequest
          "invalid_schedule", Texts.emailReadingErrorInvalidSchedule
          "gmail_rejected", Texts.emailReadingErrorGmailRejected
          "ai_unusable_response", Texts.emailReadingErrorAiUnusable
          "summary_not_configured", Texts.emailReadingErrorProviderNotConfigured
          "project_not_found", Texts.missingProject
          "payload_too_large", Texts.emailReadingErrorPayloadTooLarge
          "rate_limited", Texts.emailReadingErrorRateLimited
          "antiforgery_failed", Texts.emailReadingErrorAntiforgery ]

    for code, text in expected do
        Assert.Equal(text, FailureTexts.emailCode code)
        Assert.NotEqual<string>(Texts.genericFailure, FailureTexts.emailCode code)

    // Unknown codes degrade to the transport/generic text, never leaking details.
    Assert.Equal(Texts.emailReadingErrorTransport, FailureTexts.emailCode "something_else")
    Assert.Equal(Texts.emailReadingErrorTransport, FailureTexts.emailCode "")

    // Sanitized delivery error codes recorded by the server.
    Assert.Equal(Texts.emailReadingUncertain, FailureTexts.emailDeliveryErrorCode (Some "gmail_ambiguous"))
    Assert.Equal(Texts.emailReadingErrorGmailRejected, FailureTexts.emailDeliveryErrorCode (Some "gmail_rejected"))
    Assert.Equal(Texts.emailReadingErrorAuthExpired, FailureTexts.emailDeliveryErrorCode (Some "gmail_auth_expired"))
    Assert.Equal("", FailureTexts.emailDeliveryErrorCode None)
    Assert.Equal(Texts.genericFailure, FailureTexts.emailDeliveryErrorCode (Some "desconhecido"))

    // Connection notices, including revocationConfirmed = false manual guidance.
    Assert.Equal(Texts.emailReadingClientSaved, FailureTexts.emailConnectionNotice ConnectionNotice.ClientSaved)
    Assert.Equal(Texts.emailReadingReturnConnected, FailureTexts.emailConnectionNotice ConnectionNotice.ReturnConnected)
    Assert.Equal(Texts.emailReadingReturnDenied, FailureTexts.emailConnectionNotice ConnectionNotice.ReturnDenied)
    Assert.Equal(Texts.emailReadingReturnFailed, FailureTexts.emailConnectionNotice ConnectionNotice.ReturnFailed)
    Assert.Equal(Texts.emailReadingDisconnectedRevoked, FailureTexts.emailConnectionNotice (ConnectionNotice.Disconnected(true, 3)))
    Assert.Equal(Texts.emailReadingDisconnectedUnconfirmed, FailureTexts.emailConnectionNotice (ConnectionNotice.Disconnected(false, 3)))
    Assert.Contains("manualmente", Texts.emailReadingDisconnectedUnconfirmed)
    Assert.Contains("myaccount.google.com/permissions", Texts.emailReadingDisconnectedUnconfirmed)
    Assert.Equal(Texts.emailReadingConnectFailed, FailureTexts.emailConnectionNotice ConnectionNotice.ConnectFailed)
    Assert.Equal(Texts.emailReadingDisconnectFailed, FailureTexts.emailConnectionNotice ConnectionNotice.DisconnectFailed)
    Assert.Equal(Texts.emailReadingLoadFailed, FailureTexts.emailConnectionNotice ConnectionNotice.LoadFailed)
