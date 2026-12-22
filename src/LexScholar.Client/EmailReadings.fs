/// Pure Elmish state machine for self-contained email readings (F009 T007):
/// Gmail send-only connection, client+recipient setup, on-demand send with
/// per-send cloud confirmation, daily schedule, and delivery history.
/// Effects are data only — this module performs no HTTP or JS interop, so
/// `EmailReadingsView.fs`/`App.fs` own the impure seam (T008).
module LexScholar.Client.EmailReadings

open System
open LexScholar.Domain

type ConnectionStatus =
    { ClientConfigured: bool
      ClientId: string option
      Connected: bool
      RecipientMasked: string option }

type LoadStatus =
    | Unknown
    | Unavailable
    | Ready of ConnectionStatus

type ClientDraft =
    { ClientId: string
      ClientSecret: string
      RecipientEmail: string }

type ClientSaveRequest =
    { ClientId: string
      ClientSecret: string option
      RecipientEmail: string }

[<RequireQualifiedAccess>]
type ClientProblem =
    | MissingClientId
    | InvalidClientId
    | MissingClientSecret
    | InvalidClientSecret
    | BlankRecipient
    | RecipientTooLong
    | InvalidRecipient
    | RequestTooLarge
    | RequestFailed

[<RequireQualifiedAccess>]
type ConnectionNotice =
    | ClientSaved
    | ReturnConnected
    | ReturnDenied
    | ReturnFailed
    | Disconnected of revocationConfirmed: bool * disabledSchedules: int
    | ConnectFailed
    | DisconnectFailed
    | LoadFailed
    | ClientValidationFailed of ClientProblem

type DisconnectOutcome =
    { RevocationConfirmed: bool
      DisabledSchedules: int }

type SourcePreview =
    { DocumentId: Guid
      FileName: string }

/// Cloud confirmation preview: provider identity, exact source filenames and
/// the masked recipient. Nothing has been sent when this is shown.
type SendPreview =
    { ProviderLabel: string
      ServiceHost: string
      Model: string
      Sources: SourcePreview list
      RecipientMasked: string option }

/// Lightweight delivery metadata as returned by the server. Never holds the
/// full recipient, the email/reading body, or provider error text.
type SendDelivery =
    { Id: Guid
      ProjectId: Guid
      Status: DeliveryStatus
      Trigger: DeliveryTrigger
      AttemptedUtc: DateTimeOffset
      RecipientMasked: string
      SourceDocumentCount: int
      ProviderLabel: string option
      ServiceHost: string option
      Model: string option
      GmailMessageId: string option
      ErrorCode: string option }

[<RequireQualifiedAccess>]
type SendState =
    | Idle
    | AwaitingCloudConfirmation of SendPreview
    | Sending
    | Accepted of SendDelivery
    | Uncertain of SendDelivery
    | Failed of message: string * delivery: SendDelivery option

/// Outcome of one send request, already translated by the App seam;
/// `Failed` carries a Portuguese-ready message (see `FailureTexts.emailCode`).
[<RequireQualifiedAccess>]
type SendOutcome =
    | Accepted of SendDelivery
    | Uncertain of SendDelivery
    | NeedsConfirmation of SendPreview
    | Failed of message: string * delivery: SendDelivery option
    | Cancelled

type ScheduleState =
    { ProjectId: Guid
      Enabled: bool
      TimeOfDay: string option
      TimezoneId: string option
      RecurringAiConsentUtc: DateTimeOffset option
      RecurringAiProviderLabel: string option
      RecurringAiServiceHost: string option
      RecurringAiModel: string option
      LastFiredLocalDate: string option
      LastSkipReason: ScheduleSkipReason option }

type ScheduleDraft =
    { Enabled: bool
      TimeOfDay: string
      TimezoneId: string }

type RecurringPreview =
    { ProviderLabel: string
      ServiceHost: string
      Model: string }

[<RequireQualifiedAccess>]
type ScheduleOutcome =
    | Saved of ScheduleState
    | NeedsRecurringConfirmation of RecurringPreview
    | Failed of string

[<RequireQualifiedAccess>]
type ScheduleProblem =
    | InvalidTimeOfDay
    | BlankTimezone
    | TimezoneTooLong
    | InvalidTimezone
    | RequestTooLarge
    | RequestFailed

type Model =
    { ActiveProjectId: Guid option
      Connection: LoadStatus
      PanelOpen: bool
      ClientDraft: ClientDraft
      ConnectionBusy: bool
      ConnectionNotice: ConnectionNotice option
      ConfirmingDisconnect: bool
      Send: SendState
      Schedule: ScheduleState option
      ScheduleDraft: ScheduleDraft
      LoadingSchedule: bool
      SavingSchedule: bool
      PendingRecurringConfirmation: RecurringPreview option
      ScheduleError: string option
      Deliveries: SendDelivery list
      LoadingDeliveries: bool
      ConfirmingDeleteDeliveryId: Guid option
      DeletingDeliveryId: Guid option
      DeliveryError: string option
      ConnectionRequest: int
      ScheduleRequest: int
      DeliveryRequest: int
      SendRequest: int }

type Message =
    | LoadConnection
    | ConnectionLoaded of request: int * Result<ConnectionStatus, string>
    | ApplyReturnOutcome of outcome: string
    | OpenPanel
    | ClosePanel
    | EditClientId of string
    | EditClientSecret of string
    | EditRecipientEmail of string
    | SubmitClient
    | ClientSavedResult of Result<ConnectionStatus, ClientProblem>
    | StartConnect
    | ConnectStarted of Result<string, string>
    | RequestDisconnect
    | CancelDisconnect
    | ConfirmDisconnect
    | DisconnectedResult of Result<DisconnectOutcome, string>
    | DismissConnectionNotice
    | SetActiveProject of Guid option
    | Refresh
    | ScheduleLoaded of request: int * projectId: Guid * Result<ScheduleState, string>
    | EditScheduleEnabled of bool
    | EditScheduleTimeOfDay of string
    | EditScheduleTimezone of string
    | SubmitSchedule
    | ConfirmRecurringAi
    | CancelRecurringConfirmation
    | ScheduleSaveCompleted of request: int * ScheduleOutcome
    | DeleteSchedule
    | ScheduleDeleted of request: int * Result<unit, string>
    | DeliveriesLoaded of request: int * projectId: Guid * Result<SendDelivery list, string>
    | SubmitSend
    | ConfirmSend
    | CancelSendConfirmation
    | CancelInFlightSend
    | DismissSendOutcome
    | SendCompleted of request: int * SendOutcome
    | ProviderConfigChanged
    | RequestDeleteDelivery of Guid
    | CancelDeleteDelivery
    | ConfirmDeleteDelivery
    | DeliveryDeleted of request: int * projectId: Guid * deliveryId: Guid * Result<unit, string>

type Effect =
    | FetchConnection of request: int
    | SaveClient of ClientSaveRequest
    | RequestAuthorizationUrl
    | NavigateToAuthorization of url: string
    | DisconnectEmail
    | LoadProjectData of projectId: Guid * scheduleRequest: int * deliveryRequest: int
    | SaveSchedule of projectId: Guid * request: int * draft: ScheduleDraft * confirmRecurringAi: bool
    | DeleteSchedule of projectId: Guid * request: int
    | SendReading of projectId: Guid * request: int * confirmSend: bool
    | CancelSend of request: int
    | DeleteDelivery of projectId: Guid * request: int * deliveryId: Guid

let private emptyDraft : ClientDraft =
    { ClientId = ""; ClientSecret = ""; RecipientEmail = "" }

let private defaultTimezoneId () : string =
    try
        let offset = DateTimeOffset.Now.Offset
        let hours = int (Math.Round(offset.TotalHours))
        if hours = 0 then "Etc/GMT"
        elif hours > 0 && hours <= 14 then $"Etc/GMT-{hours}"
        elif hours < 0 && hours >= -12 then $"Etc/GMT+{-hours}"
        else "Etc/GMT"
    with _ -> "Etc/GMT"

let private emptyScheduleDraft : ScheduleDraft =
    { Enabled = false; TimeOfDay = ""; TimezoneId = defaultTimezoneId () }

let initial : Model =
    { ActiveProjectId = None
      Connection = Unknown
      PanelOpen = false
      ClientDraft = emptyDraft
      ConnectionBusy = false
      ConnectionNotice = None
      ConfirmingDisconnect = false
      Send = SendState.Idle
      Schedule = None
      ScheduleDraft = emptyScheduleDraft
      LoadingSchedule = false
      SavingSchedule = false
      PendingRecurringConfirmation = None
      ScheduleError = None
      Deliveries = []
      LoadingDeliveries = false
      ConfirmingDeleteDeliveryId = None
      DeletingDeliveryId = None
      DeliveryError = None
      ConnectionRequest = 0
      ScheduleRequest = 0
      DeliveryRequest = 0
      SendRequest = 0 }

let statusOf (model: Model) : ConnectionStatus option =
    match model.Connection with
    | Ready status -> Some status
    | Unknown | Unavailable -> None

let isClientConfigured (model: Model) : bool =
    statusOf model |> Option.exists _.ClientConfigured

let isConnected (model: Model) : bool =
    statusOf model |> Option.exists _.Connected

let maskedRecipient (model: Model) : string option =
    statusOf model |> Option.bind _.RecipientMasked

let retainsExistingClientSecret (model: Model) : bool =
    match statusOf model with
    | Some { ClientConfigured = true; ClientId = Some savedId } ->
        String.Equals(model.ClientDraft.ClientId.Trim(), savedId, StringComparison.Ordinal)
    | _ -> false

let requiresClientSecret (model: Model) : bool =
    not (retainsExistingClientSecret model)

let isBusy (model: Model) : bool =
    model.ConnectionBusy
    || model.SavingSchedule
    || model.DeletingDeliveryId.IsSome
    || model.Send = SendState.Sending

/// Portuguese label for a sanitized `lastSkipReason` (empty when none).
let skipReasonText (reason: ScheduleSkipReason option) : string =
    match reason with
    | None -> ""
    | Some ScheduleSkipReason.EmailNotConnected -> Texts.emailReadingSkipEmailNotConnected
    | Some ScheduleSkipReason.AiNotConfigured -> Texts.emailReadingSkipAiNotConfigured
    | Some ScheduleSkipReason.ConsentChanged -> Texts.emailReadingSkipConsentChanged
    | Some ScheduleSkipReason.NoSources -> Texts.emailReadingSkipNoSources

let deliveryStatusText (status: DeliveryStatus) : string =
    match status with
    | DeliveryStatus.Accepted -> Texts.emailReadingDeliveryStatusAccepted
    | DeliveryStatus.Uncertain -> Texts.emailReadingDeliveryStatusUncertain
    | DeliveryStatus.Failed -> Texts.emailReadingDeliveryStatusFailed

let deliveryTriggerText (trigger: DeliveryTrigger) : string =
    match trigger with
    | DeliveryTrigger.Manual -> Texts.emailReadingDeliveryTriggerManual
    | DeliveryTrigger.Scheduled -> Texts.emailReadingDeliveryTriggerScheduled

let private errorOrGeneric (message: string) : string =
    if String.IsNullOrWhiteSpace message then Texts.genericFailure else message

let private draftFromStatus (status: ConnectionStatus option) : ClientDraft =
    { ClientId = status |> Option.bind _.ClientId |> Option.defaultValue ""
      ClientSecret = ""
      RecipientEmail = "" }

let private draftFromSchedule (schedule: ScheduleState) : ScheduleDraft =
    { Enabled = schedule.Enabled
      TimeOfDay = schedule.TimeOfDay |> Option.defaultValue ""
      TimezoneId = schedule.TimezoneId |> Option.defaultValue (defaultTimezoneId ()) }

let private mapClientDomainError = function
    | GoogleClientValidationError.MissingClientId -> ClientProblem.MissingClientId
    | GoogleClientValidationError.InvalidClientId -> ClientProblem.InvalidClientId
    | GoogleClientValidationError.MissingClientSecret -> ClientProblem.MissingClientSecret
    | GoogleClientValidationError.InvalidClientSecret -> ClientProblem.InvalidClientSecret

let private mapRecipientError = function
    | RecipientValidationError.BlankRecipient -> ClientProblem.BlankRecipient
    | RecipientValidationError.RecipientTooLong -> ClientProblem.RecipientTooLong
    | RecipientValidationError.InvalidRecipient -> ClientProblem.InvalidRecipient

let private validateClientDraft (model: Model) : Result<ClientSaveRequest, ClientProblem> =
    let existing : GoogleOAuthClientConfig option =
        match statusOf model with
        | Some { ClientConfigured = true; ClientId = Some savedId } ->
            // Placeholder used solely for local secret-retention validation; never transmitted.
            Some { ClientId = savedId; ClientSecret = "retained-on-server" }
        | _ -> None
    let rawSecret =
        if String.IsNullOrWhiteSpace model.ClientDraft.ClientSecret
           && not (model.ClientDraft.ClientSecret |> String.exists Char.IsControl) then
            None
        else
            Some model.ClientDraft.ClientSecret
    let input : GoogleClientSaveInput =
        { ClientId = model.ClientDraft.ClientId
          ClientSecret = rawSecret }
    match GoogleOAuthClientRules.validate existing input with
    | Error err -> Error (mapClientDomainError err)
    | Ok (validated, _) ->
        match RecipientEmail.create model.ClientDraft.RecipientEmail with
        | Error err -> Error (mapRecipientError err)
        | Ok recipient ->
            Ok
                { ClientId = validated.ClientId
                  ClientSecret = rawSecret |> Option.map (fun s -> s.Trim())
                  RecipientEmail = recipient.Value }

let private validateScheduleDraft (draft: ScheduleDraft) : Result<ScheduleDraft, ScheduleProblem> =
    match ReadingTimeOfDay.create draft.TimeOfDay with
    | Error _ -> Error ScheduleProblem.InvalidTimeOfDay
    | Ok _ ->
        match ReadingTimeZoneId.create draft.TimezoneId with
        | Error ReadingTimeZoneError.BlankTimeZoneId -> Error ScheduleProblem.BlankTimezone
        | Error ReadingTimeZoneError.TimeZoneIdTooLong -> Error ScheduleProblem.TimezoneTooLong
        | Error ReadingTimeZoneError.InvalidTimeZoneId -> Error ScheduleProblem.InvalidTimezone
        | Ok timezone -> Ok { draft with TimezoneId = timezone.Value }

let private scheduleProblemText (problem: ScheduleProblem) : string =
    match problem with
    | ScheduleProblem.InvalidTimeOfDay -> Texts.emailReadingErrorInvalidTimeOfDay
    | ScheduleProblem.BlankTimezone -> Texts.emailReadingErrorBlankTimezone
    | ScheduleProblem.TimezoneTooLong -> Texts.emailReadingErrorTimezoneTooLong
    | ScheduleProblem.InvalidTimezone -> Texts.emailReadingErrorInvalidTimezone
    | ScheduleProblem.RequestTooLarge -> Texts.emailReadingErrorPayloadTooLarge
    | ScheduleProblem.RequestFailed -> Texts.genericFailure

let private prependDelivery (delivery: SendDelivery) (deliveries: SendDelivery list) : SendDelivery list =
    delivery :: (deliveries |> List.filter (fun d -> d.Id <> delivery.Id))

let private startSend (model: Model) (confirmSend: bool) : Model * Effect option =
    match model.ActiveProjectId with
    | None -> model, None
    | Some projectId ->
        let req = model.SendRequest + 1
        { model with SendRequest = req; Send = SendState.Sending },
        Some (Effect.SendReading (projectId, req, confirmSend))

let private startProjectLoad (model: Model) : Model * Effect option =
    match model.ActiveProjectId with
    | None -> model, None
    | Some projectId ->
        let scheduleReq = model.ScheduleRequest + 1
        let deliveryReq = model.DeliveryRequest + 1
        { model with
            ScheduleRequest = scheduleReq
            DeliveryRequest = deliveryReq
            LoadingSchedule = true
            LoadingDeliveries = true
            ScheduleError = None
            DeliveryError = None },
        Some (Effect.LoadProjectData (projectId, scheduleReq, deliveryReq))

let update (message: Message) (model: Model) : Model * Effect option =
    match message with
    | Message.LoadConnection ->
        let req = model.ConnectionRequest + 1
        { model with ConnectionRequest = req }, Some (Effect.FetchConnection req)

    | Message.ConnectionLoaded (req, result) when req = model.ConnectionRequest ->
        match result with
        | Ok status ->
            let draft =
                if model.PanelOpen && not (String.IsNullOrWhiteSpace model.ClientDraft.ClientId) then
                    model.ClientDraft
                else
                    draftFromStatus (Some status)
            { model with
                Connection = Ready status
                ClientDraft = draft
                ConnectionNotice =
                    if model.ConnectionNotice = Some ConnectionNotice.LoadFailed then None
                    else model.ConnectionNotice },
            None
        | Error _ ->
            { model with
                Connection = Unavailable
                ConnectionNotice = Some ConnectionNotice.LoadFailed },
            None
    | Message.ConnectionLoaded _ -> model, None

    | Message.ApplyReturnOutcome outcome ->
        let notice =
            match outcome with
            | "connected" -> Some ConnectionNotice.ReturnConnected
            | "denied" -> Some ConnectionNotice.ReturnDenied
            | "failed" -> Some ConnectionNotice.ReturnFailed
            | _ -> None
        match notice with
        | Some n -> { model with ConnectionNotice = Some n }, None
        | None -> model, None

    | Message.OpenPanel when not model.ConnectionBusy ->
        { model with
            PanelOpen = true
            ConfirmingDisconnect = false
            ClientDraft = draftFromStatus (statusOf model)
            ConnectionNotice = None },
        None
    | Message.OpenPanel -> model, None

    | Message.ClosePanel when not model.ConnectionBusy ->
        { model with
            PanelOpen = false
            ConfirmingDisconnect = false
            ClientDraft = { model.ClientDraft with ClientSecret = "" } },
        None
    | Message.ClosePanel -> model, None

    | Message.EditClientId value when not model.ConnectionBusy ->
        let value = if isNull value then "" else value
        { model with
            ClientDraft = { model.ClientDraft with ClientId = value }
            ConnectionNotice = None },
        None
    | Message.EditClientId _ -> model, None

    | Message.EditClientSecret value when not model.ConnectionBusy ->
        let value = if isNull value then "" else value
        { model with
            ClientDraft = { model.ClientDraft with ClientSecret = value }
            ConnectionNotice = None },
        None
    | Message.EditClientSecret _ -> model, None

    | Message.EditRecipientEmail value when not model.ConnectionBusy ->
        let value = if isNull value then "" else value
        { model with
            ClientDraft = { model.ClientDraft with RecipientEmail = value }
            ConnectionNotice = None },
        None
    | Message.EditRecipientEmail _ -> model, None

    | Message.SubmitClient when not model.ConnectionBusy ->
        match validateClientDraft model with
        | Error problem ->
            { model with ConnectionNotice = Some (ConnectionNotice.ClientValidationFailed problem) }, None
        | Ok request ->
            { model with ConnectionBusy = true; ConnectionNotice = None }, Some (Effect.SaveClient request)
    | Message.SubmitClient -> model, None

    | Message.ClientSavedResult result when model.ConnectionBusy ->
        match result with
        | Ok status ->
            // A save that ends disconnected (new Client ID) fences any in-flight send.
            let sendRequest, send =
                if status.Connected then
                    model.SendRequest, model.Send
                else
                    model.SendRequest + 1, SendState.Idle
            { model with
                Connection = Ready status
                ConnectionBusy = false
                ClientDraft =
                    { draftFromStatus (Some status) with
                        RecipientEmail = model.ClientDraft.RecipientEmail.Trim() }
                ConnectionNotice = Some ConnectionNotice.ClientSaved
                SendRequest = sendRequest
                Send = send },
            None
        | Error problem ->
            { model with
                ConnectionBusy = false
                ConnectionNotice = Some (ConnectionNotice.ClientValidationFailed problem) },
            None
    | Message.ClientSavedResult _ -> model, None

    | Message.StartConnect when not model.ConnectionBusy && isClientConfigured model ->
        { model with ConnectionBusy = true; ConnectionNotice = None }, Some Effect.RequestAuthorizationUrl
    | Message.StartConnect -> model, None

    | Message.ConnectStarted result when model.ConnectionBusy ->
        match result with
        | Ok url ->
            { model with ConnectionBusy = false }, Some (Effect.NavigateToAuthorization url)
        | Error _ ->
            { model with ConnectionBusy = false; ConnectionNotice = Some ConnectionNotice.ConnectFailed }, None
    | Message.ConnectStarted _ -> model, None

    | Message.RequestDisconnect when not model.ConnectionBusy && (isConnected model || isClientConfigured model) ->
        { model with ConfirmingDisconnect = true; ConnectionNotice = None }, None
    | Message.RequestDisconnect -> model, None

    | Message.CancelDisconnect when not model.ConnectionBusy ->
        { model with ConfirmingDisconnect = false }, None
    | Message.CancelDisconnect -> model, None

    | Message.ConfirmDisconnect when not model.ConnectionBusy && model.ConfirmingDisconnect ->
        { model with
            ConnectionBusy = true
            ConfirmingDisconnect = false
            ConnectionNotice = None
            SendRequest = model.SendRequest + 1
            Send = SendState.Idle },
        Some Effect.DisconnectEmail
    | Message.ConfirmDisconnect -> model, None

    | Message.DisconnectedResult result when model.ConnectionBusy ->
        match result with
        | Ok outcome ->
            let schedule =
                model.Schedule
                |> Option.map (fun s ->
                    { s with
                        Enabled = false
                        RecurringAiConsentUtc = None
                        RecurringAiProviderLabel = None
                        RecurringAiServiceHost = None
                        RecurringAiModel = None })
            { model with
                Connection =
                    Ready
                        { ClientConfigured = false
                          ClientId = None
                          Connected = false
                          RecipientMasked = None }
                ConnectionBusy = false
                PanelOpen = false
                ConfirmingDisconnect = false
                ClientDraft = emptyDraft
                ConnectionNotice = Some (ConnectionNotice.Disconnected(outcome.RevocationConfirmed, outcome.DisabledSchedules))
                SendRequest = model.SendRequest + 1
                Send = SendState.Idle
                Schedule = schedule
                ScheduleDraft = { model.ScheduleDraft with Enabled = false }
                // Bump + clear loading so a pre-disconnect schedule load cannot
                // overwrite the locally disabled schedule when it lands late.
                ScheduleRequest = model.ScheduleRequest + 1
                LoadingSchedule = false
                PendingRecurringConfirmation = None
                SavingSchedule = false },
            None
        | Error _ ->
            { model with
                ConnectionBusy = false
                ConnectionNotice = Some ConnectionNotice.DisconnectFailed },
            None
    | Message.DisconnectedResult _ -> model, None

    | Message.DismissConnectionNotice ->
        { model with ConnectionNotice = None }, None

    | Message.SetActiveProject activeProjectId ->
        if activeProjectId = model.ActiveProjectId then
            model, None
        else
            // A project switch fences every per-project request (late responses
            // become stale) and clears send/schedule/history state. The
            // workspace-global Gmail connection and setup draft survive.
            let scheduleReq = model.ScheduleRequest + 1
            let deliveryReq = model.DeliveryRequest + 1
            let cleared =
                { model with
                    ActiveProjectId = activeProjectId
                    Send = SendState.Idle
                    SendRequest = model.SendRequest + 1
                    ConfirmingDisconnect = false
                    Schedule = None
                    ScheduleDraft = emptyScheduleDraft
                    ScheduleRequest = scheduleReq
                    LoadingSchedule = activeProjectId.IsSome
                    SavingSchedule = false
                    PendingRecurringConfirmation = None
                    ScheduleError = None
                    Deliveries = []
                    DeliveryRequest = deliveryReq
                    LoadingDeliveries = activeProjectId.IsSome
                    ConfirmingDeleteDeliveryId = None
                    DeletingDeliveryId = None
                    DeliveryError = None }
            match activeProjectId with
            | Some projectId ->
                cleared, Some (Effect.LoadProjectData (projectId, scheduleReq, deliveryReq))
            | None -> cleared, None

    | Message.Refresh ->
        // Guarded by every busy flag whose fenced result a reload would
        // strand: loading, an in-flight schedule save/delete
        // (`SavingSchedule`, whose responses require the pre-refresh
        // `ScheduleRequest`) and an in-flight delivery delete.
        if model.ActiveProjectId.IsNone
           || model.LoadingSchedule
           || model.LoadingDeliveries
           || model.SavingSchedule
           || model.DeletingDeliveryId.IsSome then
            model, None
        else
            startProjectLoad model

    | Message.ScheduleLoaded (req, projectId, result)
        when req = model.ScheduleRequest && model.ActiveProjectId = Some projectId ->
        match result with
        | Ok schedule ->
            { model with
                LoadingSchedule = false
                Schedule = Some schedule
                ScheduleDraft = draftFromSchedule schedule
                ScheduleError = None },
            None
        | Error message ->
            { model with
                LoadingSchedule = false
                ScheduleError = Some (errorOrGeneric message) },
            None
    | Message.ScheduleLoaded _ -> model, None

    | Message.EditScheduleEnabled enabled when not model.SavingSchedule ->
        { model with
            ScheduleDraft = { model.ScheduleDraft with Enabled = enabled }
            ScheduleError = None
            PendingRecurringConfirmation = None },
        None
    | Message.EditScheduleEnabled _ -> model, None

    | Message.EditScheduleTimeOfDay value when not model.SavingSchedule ->
        let value = if isNull value then "" else value
        { model with
            ScheduleDraft = { model.ScheduleDraft with TimeOfDay = value }
            ScheduleError = None
            PendingRecurringConfirmation = None },
        None
    | Message.EditScheduleTimeOfDay _ -> model, None

    | Message.EditScheduleTimezone value when not model.SavingSchedule ->
        let value = if isNull value then "" else value
        { model with
            ScheduleDraft = { model.ScheduleDraft with TimezoneId = value }
            ScheduleError = None
            PendingRecurringConfirmation = None },
        None
    | Message.EditScheduleTimezone _ -> model, None

    | Message.SubmitSchedule when not model.SavingSchedule ->
        match model.ActiveProjectId with
        | None -> model, None
        | Some projectId ->
            match validateScheduleDraft model.ScheduleDraft with
            | Error problem ->
                { model with ScheduleError = Some (scheduleProblemText problem) }, None
            | Ok draft ->
                let req = model.ScheduleRequest + 1
                { model with
                    ScheduleRequest = req
                    SavingSchedule = true
                    LoadingSchedule = false
                    PendingRecurringConfirmation = None
                    ScheduleError = None },
                Some (Effect.SaveSchedule (projectId, req, draft, false))
    | Message.SubmitSchedule -> model, None

    | Message.ConfirmRecurringAi
        when not model.SavingSchedule && model.PendingRecurringConfirmation.IsSome ->
        match model.ActiveProjectId with
        | None -> model, None
        | Some projectId ->
            match validateScheduleDraft model.ScheduleDraft with
            | Error problem ->
                { model with ScheduleError = Some (scheduleProblemText problem) }, None
            | Ok draft ->
                let req = model.ScheduleRequest + 1
                { model with
                    ScheduleRequest = req
                    SavingSchedule = true
                    LoadingSchedule = false
                    PendingRecurringConfirmation = None
                    ScheduleError = None },
                Some (Effect.SaveSchedule (projectId, req, draft, true))
    | Message.ConfirmRecurringAi -> model, None

    | Message.CancelRecurringConfirmation ->
        { model with PendingRecurringConfirmation = None }, None

    | Message.ScheduleSaveCompleted (req, outcome) when req = model.ScheduleRequest && model.SavingSchedule ->
        match outcome with
        | ScheduleOutcome.Saved schedule ->
            { model with
                SavingSchedule = false
                Schedule = Some schedule
                ScheduleDraft = draftFromSchedule schedule
                PendingRecurringConfirmation = None
                ScheduleError = None },
            None
        | ScheduleOutcome.NeedsRecurringConfirmation preview ->
            { model with
                SavingSchedule = false
                PendingRecurringConfirmation = Some preview
                ScheduleError = None },
            None
        | ScheduleOutcome.Failed message ->
            { model with
                SavingSchedule = false
                ScheduleError = Some (errorOrGeneric message) },
            None
    | Message.ScheduleSaveCompleted _ -> model, None

    | Message.DeleteSchedule when not model.SavingSchedule ->
        match model.ActiveProjectId with
        | None -> model, None
        | Some projectId ->
            let req = model.ScheduleRequest + 1
            { model with
                ScheduleRequest = req
                SavingSchedule = true
                LoadingSchedule = false
                PendingRecurringConfirmation = None
                ScheduleError = None },
            Some (Effect.DeleteSchedule (projectId, req))
    | Message.DeleteSchedule -> model, None

    | Message.ScheduleDeleted (req, result) when req = model.ScheduleRequest && model.SavingSchedule ->
        match result with
        | Ok () ->
            { model with
                SavingSchedule = false
                Schedule = None
                ScheduleDraft = emptyScheduleDraft
                PendingRecurringConfirmation = None
                ScheduleError = None },
            None
        | Error message ->
            { model with
                SavingSchedule = false
                ScheduleError = Some (errorOrGeneric message) },
            None
    | Message.ScheduleDeleted _ -> model, None

    | Message.DeliveriesLoaded (req, projectId, result)
        when req = model.DeliveryRequest && model.ActiveProjectId = Some projectId ->
        match result with
        | Ok deliveries ->
            { model with
                LoadingDeliveries = false
                Deliveries = deliveries
                DeliveryError = None },
            None
        | Error message ->
            { model with
                LoadingDeliveries = false
                DeliveryError = Some (errorOrGeneric message) },
            None
    | Message.DeliveriesLoaded _ -> model, None

    | Message.SubmitSend ->
        match model.Send, model.ActiveProjectId with
        | SendState.Idle, Some _ when not (isBusy model) -> startSend model false
        | _ -> model, None

    | Message.ConfirmSend ->
        match model.Send, model.ActiveProjectId with
        | SendState.AwaitingCloudConfirmation _, Some _ when not (isBusy model) -> startSend model true
        | _ -> model, None

    | Message.CancelSendConfirmation ->
        match model.Send with
        | SendState.AwaitingCloudConfirmation _ ->
            { model with
                Send = SendState.Idle
                SendRequest = model.SendRequest + 1 },
            None
        | _ -> model, None

    | Message.CancelInFlightSend ->
        match model.Send with
        | SendState.Sending ->
            let inFlight = model.SendRequest
            { model with
                SendRequest = inFlight + 1
                Send = SendState.Idle },
            Some (Effect.CancelSend inFlight)
        | _ -> model, None

    | Message.DismissSendOutcome ->
        match model.Send with
        | SendState.Accepted _ | SendState.Uncertain _ | SendState.Failed _ ->
            { model with
                Send = SendState.Idle
                SendRequest = model.SendRequest + 1 },
            None
        | _ -> model, None

    // Only the in-flight send may complete: a duplicate/late completion for
    // the same counter after the outcome was dismissed (or the preview
    // cancelled, both of which bump the counter) must not change state.
    | Message.SendCompleted (request, outcome)
        when request = model.SendRequest && model.Send = SendState.Sending ->
        match outcome with
        | SendOutcome.Accepted delivery ->
            { model with
                Send = SendState.Accepted delivery
                Deliveries = prependDelivery delivery model.Deliveries },
            None
        | SendOutcome.Uncertain delivery ->
            { model with
                Send = SendState.Uncertain delivery
                Deliveries = prependDelivery delivery model.Deliveries },
            None
        | SendOutcome.NeedsConfirmation preview ->
            { model with Send = SendState.AwaitingCloudConfirmation preview }, None
        | SendOutcome.Failed(message, delivery) ->
            let message = errorOrGeneric message
            let deliveries =
                match delivery with
                | Some d -> prependDelivery d model.Deliveries
                | None -> model.Deliveries
            { model with
                Send = SendState.Failed(message, delivery)
                Deliveries = deliveries },
            None
        | SendOutcome.Cancelled ->
            { model with Send = SendState.Idle }, None
    | Message.SendCompleted _ -> model, None

    | Message.ProviderConfigChanged ->
        // Provider change fences consent tied to the old provider: an in-flight
        // send is cancelled, a cloud preview and a recurring-AI preview are
        // discarded, and an in-flight schedule save becomes stale. Finished
        // outcomes (Accepted/Uncertain/Failed) are preserved.
        let sendRequest, send, sendEffect =
            match model.Send with
            | SendState.Sending ->
                model.SendRequest + 1, SendState.Idle, Some (Effect.CancelSend model.SendRequest)
            | SendState.AwaitingCloudConfirmation _ ->
                model.SendRequest + 1, SendState.Idle, None
            | other ->
                model.SendRequest, other, None
        let scheduleRequest, savingSchedule =
            if model.SavingSchedule then
                model.ScheduleRequest + 1, false
            else
                model.ScheduleRequest, model.SavingSchedule
        let next =
            { model with
                SendRequest = sendRequest
                Send = send
                ScheduleRequest = scheduleRequest
                SavingSchedule = savingSchedule
                PendingRecurringConfirmation = None }
        if next = model then model, None else next, sendEffect

    | Message.RequestDeleteDelivery deliveryId ->
        if model.DeletingDeliveryId.IsNone
           && model.Deliveries |> List.exists (fun d -> d.Id = deliveryId) then
            { model with
                ConfirmingDeleteDeliveryId = Some deliveryId
                DeliveryError = None },
            None
        else
            model, None

    | Message.CancelDeleteDelivery ->
        { model with ConfirmingDeleteDeliveryId = None }, None

    | Message.ConfirmDeleteDelivery ->
        match model.ConfirmingDeleteDeliveryId, model.DeletingDeliveryId, model.ActiveProjectId with
        | Some deliveryId, None, Some projectId
            when model.Deliveries |> List.exists (fun d -> d.Id = deliveryId) ->
            let req = model.DeliveryRequest + 1
            { model with
                DeliveryRequest = req
                LoadingDeliveries = false
                DeletingDeliveryId = Some deliveryId
                ConfirmingDeleteDeliveryId = None
                DeliveryError = None },
            Some (Effect.DeleteDelivery (projectId, req, deliveryId))
        | _ -> model, None

    // Fenced like `DeliveriesLoaded`: a late delete result after a project
    // switch (or a reload) carries a stale request/project and is discarded
    // instead of mutating `DeliveryError` on the now-active project.
    | Message.DeliveryDeleted (req, projectId, deliveryId, result)
        when req = model.DeliveryRequest
             && model.ActiveProjectId = Some projectId
             && model.DeletingDeliveryId = Some deliveryId ->
        match result with
        | Ok () ->
            { model with
                Deliveries = model.Deliveries |> List.filter (fun d -> d.Id <> deliveryId)
                DeletingDeliveryId =
                    if model.DeletingDeliveryId = Some deliveryId then None else model.DeletingDeliveryId
                ConfirmingDeleteDeliveryId =
                    if model.ConfirmingDeleteDeliveryId = Some deliveryId then None
                    else model.ConfirmingDeleteDeliveryId
                DeliveryError = None },
            None
        | Error message ->
            { model with
                DeletingDeliveryId =
                    if model.DeletingDeliveryId = Some deliveryId then None else model.DeletingDeliveryId
                DeliveryError = Some (errorOrGeneric message) },
            None
    | Message.DeliveryDeleted _ -> model, None
