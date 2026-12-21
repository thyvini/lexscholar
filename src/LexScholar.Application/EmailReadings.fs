/// Application workflows for self-contained email readings (F009 T005):
/// on-demand compose-and-send, per-project schedule CRUD, metadata-only
/// delivery history, the disconnect seam, and the pure-decision scheduler
/// tick. Capability-based and storage-agnostic: callers (the Server edge in
/// T006/T009) supply the store functions, both vaults, the AI completion and
/// the single Gmail submission. Uncertain sends are recorded once and never
/// auto-retried; pre-send failures record no delivery row.
module LexScholar.Application.EmailReadings

open System
open System.Collections.Generic
open System.Globalization
open System.Threading
open System.Threading.Tasks
open LexScholar.Domain

[<Literal>]
let maximumSources = 12

[<Literal>]
let maximumSourceCharacters = 24_000

/// Upper bound for one composed reading. The 1,500-2,250 word target is
/// prompt guidance (~10-15 minutes), not a hard reject; only empty or
/// oversized output is rejected as unusable.
[<Literal>]
let maximumReadingCharacters = 50_000

/// Exactly one source filename as shown in a confirmation preview.
type SourcePreview = { DocumentId: Guid; FileName: string }

/// Everything an off-machine confirmation preview may disclose: provider
/// identity, exact source filenames, and the masked recipient only.
type ConfirmationPreview =
    { ProviderLabel: string
      ServiceHost: string option
      Model: string
      RecipientMasked: string option
      Sources: SourcePreview list }

[<RequireQualifiedAccess>]
type EmailReadingError =
    | ProjectNotFound
    | NoSources
    | EmailNotConnected
    | EmailDisconnected
    | EmailAuthExpired
    | EmailServiceUnavailable
    | AiNotConfigured
    | ConfirmationRequired of ConfirmationPreview
    | ProviderChanged
    | AiServiceFailure of Summarize.ServiceError
    | AiUnusableResponse
    | Cancelled
    | InvalidSchedule

/// The persisted outcome of one explicit send action. A certain Gmail
/// rejection is a recorded `Failed` delivery, not a pre-send error.
[<RequireQualifiedAccess>]
type SendNowResult =
    | Accepted of delivery: EmailReadingDelivery
    | Uncertain of delivery: EmailReadingDelivery
    | Failed of delivery: EmailReadingDelivery

/// Closed outcome of the single Gmail submission, supplied by the caller's
/// Gmail capability (Infrastructure's client, mapped at the edge). `None`
/// semantics live in `CancelledBeforeSend`: nothing was dispatched, so no
/// delivery row may be recorded.
[<RequireQualifiedAccess>]
type GmailSubmitOutcome =
    | Accepted of messageId: string option
    | CertainRejection of statusCode: int
    | Ambiguous
    | CancelledBeforeSend

/// Capabilities supplied by Infrastructure, one function per storage need,
/// mirroring `EmailReadingRepository` exactly so T006 can bind the repository
/// functions directly. `LoadReadingSources` returns the project's sources
/// (saved summaries first, then bounded readable page text; pending-deletion
/// excluded; Google Docs never consulted); this workflow re-validates
/// project membership/pending/readability and re-applies the
/// 12-source / 24,000-character budget defensively.
type SendStore =
    { ProjectExists: Guid -> bool
      ProjectName: Guid -> string option
      ProjectDocuments: Guid -> Set<Guid>
      IsPendingDeletion: Guid -> bool
      LoadReadingSources: Guid -> ReadingSource list
      FindSchedule: Guid -> EmailReadingSchedule option
      UpsertSchedule: EmailReadingSchedule -> unit
      DeleteSchedule: Guid -> unit
      TryClaimScheduleDate: Guid -> string -> DateTimeOffset -> bool
      SetLastSkipReason: Guid -> ScheduleSkipReason option -> DateTimeOffset -> bool
      ListEnabledSchedules: unit -> EmailReadingSchedule list
      DisableAllSchedules: DateTimeOffset -> int
      SaveDelivery: EmailReadingDelivery -> unit
      ListDeliveries: Guid -> EmailReadingDelivery list
      DeleteDelivery: Guid -> Guid -> bool }

/// Everything a send/tick needs from the configured vaults and services.
/// `Complete` takes the prepared provider config (the edge binds
/// `ChatCompletions.complete` with that config's settings); `SendGmail`
/// submits the already-built base64url `raw` message exactly once.
type SendContext =
    { EmailVault: EmailReadingAccess.Vault
      EmailOAuth: EmailReadingAccess.EmailOAuthClient
      SummaryVault: SummaryProviderAccess.Vault
      Complete: SummaryProviderConfig -> Summarize.ChatMessage list -> CancellationToken -> Task<Result<string, Summarize.ServiceError>>
      SendGmail: string -> string -> CancellationToken -> Task<GmailSubmitOutcome>
      NewId: unit -> Guid
      Now: unit -> DateTimeOffset
      NewBoundary: unit -> string
      ReadManuscript: Guid -> CancellationToken -> Task<string option>
      RenderPdf: string -> string -> ReadingSource list -> byte array option }

type ScheduleUpsertInput =
    { Enabled: bool
      TimeOfDay: string
      TimeZoneId: string
      ConfirmRecurringAi: bool }

type DisconnectResult =
    { RevocationConfirmed: bool
      DisabledSchedules: int }

[<RequireQualifiedAccess>]
type TickResult =
    | Delivered of SendNowResult
    | Skipped of ScheduleSkipReason
    | FailedBeforeSend of EmailReadingError
    | AlreadyClaimed

type TickOutcome =
    { ProjectId: Guid
      Result: TickResult }

// --- Helpers ----------------------------------------------------------------

let private cancelSafely (source: CancellationTokenSource) : unit =
    try source.Cancel()
    with _ -> ()

let private readableText (text: string) : bool =
    not (String.IsNullOrWhiteSpace text) && text |> Seq.exists Char.IsLetterOrDigit

/// Project-scoped, pending-excluded, deduped and budget-bounded sources.
let private selectSources (store: SendStore) (projectId: Guid) : ReadingSource list =
    let projectDocuments = store.ProjectDocuments projectId
    let seen = HashSet<Guid>()

    let valid =
        store.LoadReadingSources projectId
        |> List.filter (fun s ->
            projectDocuments.Contains s.DocumentId
            && not (store.IsPendingDeletion s.DocumentId)
            && readableText s.Text
            && not (String.IsNullOrWhiteSpace s.FileName)
            && seen.Add s.DocumentId)

    let rec take (remaining: ReadingSource list) (budget: int) (selectedRev: ReadingSource list) =
        match remaining with
        | [] -> List.rev selectedRev
        | _ when selectedRev.Length >= maximumSources -> List.rev selectedRev
        | _ when budget <= 0 -> List.rev selectedRev
        | source :: rest ->
            let text = source.Text.Trim()
            let truncated =
                if text.Length <= budget then text
                else
                    let cut = text.Substring(0, budget)
                    if cut.Length > 0 && Char.IsHighSurrogate(cut[cut.Length - 1]) then cut.Substring(0, cut.Length - 1) else cut
            take rest (budget - truncated.Length) ({ source with Text = truncated } :: selectedRev)

    take valid maximumSourceCharacters []

let private readSummaryConfig (vault: SummaryProviderAccess.Vault) : Task<SummaryProviderConfig option> =
    vault.Locked(fun store -> Task.FromResult(store.Read()))

let private snapshotMatchesStatus (schedule: EmailReadingSchedule) (status: SummaryProviderStatus) : bool =
    match schedule.RecurringAiProviderLabel, schedule.RecurringAiServiceHost, schedule.RecurringAiModel with
    | Some label, Some host, Some model ->
        label = status.Label
        && String.Equals(host, status.Host, StringComparison.OrdinalIgnoreCase)
        && model = status.Model
    | _ -> false

/// A stored snapshot is valid for `config` when loopback AI needs none
/// (all-`None`) or when a cloud snapshot still matches label/host/model.
let private snapshotValidFor (schedule: EmailReadingSchedule) (config: SummaryProviderConfig) : bool =
    let status = SummaryProvider.statusOf config

    match schedule.RecurringAiProviderLabel, schedule.RecurringAiServiceHost, schedule.RecurringAiModel with
    | None, None, None -> ServiceLocation.classify config.Endpoint.Host = ServiceLocation.Local
    | Some _, Some _, Some _ -> snapshotMatchesStatus schedule status
    | _ -> false

let private cancelledError (outer: CancellationToken) (emailEnded: bool) (summaryEnded: bool) : EmailReadingError =
    if outer.IsCancellationRequested then
        EmailReadingError.Cancelled
    elif emailEnded then
        EmailReadingError.EmailDisconnected
    else
        // Any remaining cancellation of the combined send token without the
        // caller's token being cancelled is a provider-side abort.
        let _ = summaryEnded
        if summaryEnded then EmailReadingError.ProviderChanged else EmailReadingError.Cancelled

// --- Send core (manual + scheduled) -----------------------------------------

type private SendMode =
    | ManualSend of confirmSend: bool
    | ScheduledSend of schedule: EmailReadingSchedule

let private sendCore
    (store: SendStore)
    (ctx: SendContext)
    (mode: SendMode)
    (projectId: Guid)
    (trigger: DeliveryTrigger)
    (cancellation: CancellationToken)
    : Task<Result<SendNowResult, EmailReadingError>> =
    task {
        if not (store.ProjectExists projectId) then
            return Error EmailReadingError.ProjectNotFound
        else
            let sources = selectSources store projectId

            if sources.IsEmpty then
                return Error EmailReadingError.NoSources
            elif cancellation.IsCancellationRequested then
                return Error EmailReadingError.Cancelled
            else
                let! emailStatus = EmailReadingAccess.getStatus ctx.EmailVault

                if not emailStatus.Connected then
                    return Error EmailReadingError.EmailNotConnected
                else
                    // Register a cancellation run on the email vault before any
                    // AI work: cancelling the combined token from the email run
                    // propagates into the summary run (linked to it), so a
                    // disconnect during AI composition aborts cleanly pre-send.
                    use combined = CancellationTokenSource.CreateLinkedTokenSource cancellation
                    let emailEarlyRun = ctx.EmailVault.BeginRun cancellation
                    use emailEarlyRun = emailEarlyRun

                    use _emailRegistration =
                        emailEarlyRun.Token.Register(Action(fun () -> cancelSafely combined))

                    let! preparation =
                        match mode with
                        | ManualSend confirmSend ->
                            task {
                                let! prep = SummaryProviderAccess.prepareSend ctx.SummaryVault true confirmSend combined.Token

                                return
                                    match prep with
                                    | SummaryProviderAccess.SendPreparation.NotConfigured -> Error EmailReadingError.AiNotConfigured
                                    | SummaryProviderAccess.SendPreparation.AwaitingConfirmation status ->
                                        Error(
                                            EmailReadingError.ConfirmationRequired
                                                { ProviderLabel = status.Label
                                                  ServiceHost = Some status.Host
                                                  Model = status.Model
                                                  RecipientMasked = emailStatus.RecipientMasked
                                                  Sources =
                                                    sources
                                                    |> List.map (fun s -> { DocumentId = s.DocumentId; FileName = s.FileName }) })
                                    | SummaryProviderAccess.SendPreparation.Prepared (config, run) -> Ok(config, run) }
                        | ScheduledSend _ ->
                            // Recurring consent was validated against the snapshot
                            // by the tick; register a summary run without the
                            // per-send confirmation semantics of `prepareSend`.
                            ctx.SummaryVault.Locked(fun summaryStore -> task {
                                match summaryStore.Read() with
                                | None -> return Error EmailReadingError.AiNotConfigured
                                | Some config -> return Ok(config, ctx.SummaryVault.BeginRun combined.Token) })

                    return!
                        task {
                            match preparation with
                            | Error err -> return Error err
                            | Ok (config, summaryRun) ->
                                use summaryRun = summaryRun

                                use _summaryRegistration =
                                    summaryRun.Token.Register(Action(fun () -> cancelSafely combined))

                                let emailEnded () = emailEarlyRun.EndedByVault
                                let summaryEnded () = summaryRun.Token.IsCancellationRequested

                                let cancelledHere () =
                                    cancelledError cancellation (emailEnded()) (summaryEnded())

                                // Scheduled snapshot re-check (the tick checks first;
                                // this guards a provider change between check and fire).
                                let snapshotProblem =
                                    match mode with
                                    | ScheduledSend schedule when not (snapshotValidFor schedule config) ->
                                        Some EmailReadingError.ProviderChanged
                                    | _ -> None

                                if summaryRun.Token.IsCancellationRequested || emailEnded() then
                                    return Error(cancelledHere ())
                                else
                                    match snapshotProblem with
                                    | Some err -> return Error err
                                    | None ->
                                        let! manuscript =
                                            task {
                                                try return! ctx.ReadManuscript projectId combined.Token
                                                with _ -> return None }

                                        let messages =
                                            ReadingPrompt.buildMessagesWithManuscript manuscript sources
                                            |> List.map (fun (role, content) -> { Role = role; Content = content } : Summarize.ChatMessage)

                                        let! completion =
                                            task {
                                                try
                                                    let! result = ctx.Complete config messages summaryRun.Token
                                                    return Ok result
                                                with :? OperationCanceledException ->
                                                    return Error(cancelledHere ()) }

                                        match completion with
                                        | Error cancelled -> return Error cancelled
                                        | Ok _ when cancellation.IsCancellationRequested || summaryRun.Token.IsCancellationRequested || emailEnded() ->
                                            return Error(cancelledHere ())
                                        | Ok (Error serviceError) ->
                                            return Error(EmailReadingError.AiServiceFailure serviceError)
                                        | Ok (Ok rawOutput) ->
                                            let body = if isNull rawOutput then "" else rawOutput.Trim()

                                            if body.Length = 0 || body.Length > maximumReadingCharacters then
                                                return Error EmailReadingError.AiUnusableResponse
                                            else
                                                // Pre-submit refresh happens now, after
                                                // composition and before the one submission.
                                                let! emailPreparation =
                                                    EmailReadingAccess.prepareSend ctx.EmailVault ctx.EmailOAuth combined.Token

                                                match emailPreparation with
                                                | Error EmailReadingAccess.PrepareSendError.NotConnected ->
                                                    return Error EmailReadingError.EmailNotConnected
                                                | Error EmailReadingAccess.PrepareSendError.AuthorizationExpired ->
                                                    return Error EmailReadingError.EmailAuthExpired
                                                | Error EmailReadingAccess.PrepareSendError.ServiceUnavailable ->
                                                    return Error EmailReadingError.EmailServiceUnavailable
                                                | Error EmailReadingAccess.PrepareSendError.Disconnected ->
                                                    return Error EmailReadingError.EmailDisconnected
                                                | Ok prepared ->
                                                    use preparedRun = prepared.Run

                                                    use submission =
                                                        CancellationTokenSource.CreateLinkedTokenSource(
                                                            combined.Token,
                                                            summaryRun.Token,
                                                            preparedRun.Token,
                                                            emailEarlyRun.Token)

                                                    if submission.IsCancellationRequested then
                                                        return Error(cancelledHere ())
                                                    else
                                                        let projectName = store.ProjectName projectId |> Option.defaultValue ""
                                                        let pdfBytes =
                                                            try ctx.RenderPdf projectName body sources
                                                            with _ -> None
                                                        let pdfFileName =
                                                            let datePart = ctx.Now().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                                                            $"leitura-lexscholar-{datePart}.pdf"
                                                        let raw =
                                                            Mime.base64UrlEncodeUtf8 (
                                                                Mime.buildMessageWithPdf (ctx.NewBoundary()) prepared.Recipient projectName body sources pdfBytes pdfFileName)

                                                        let! outcome =
                                                            task {
                                                                try
                                                                    let! result = ctx.SendGmail prepared.AccessToken raw submission.Token
                                                                    return result
                                                                with :? OperationCanceledException ->
                                                                    // The capability contract returns
                                                                    // CancelledBeforeSend pre-dispatch; a
                                                                    // thrown cancellation here is treated
                                                                    // as post-dispatch ambiguity, exactly
                                                                    // like the Gmail client classifies it.
                                                                    return GmailSubmitOutcome.Ambiguous }

                                                        match outcome with
                                                        | GmailSubmitOutcome.CancelledBeforeSend ->
                                                            return Error(cancelledHere ())
                                                        | GmailSubmitOutcome.Accepted messageId ->
                                                            let status, errorCode =
                                                                SendOutcome.classify (SendOutcome.AcceptedResponse messageId)

                                                            let delivery : EmailReadingDelivery =
                                                                { Id = ctx.NewId()
                                                                  ProjectId = projectId
                                                                  Status = status
                                                                  Trigger = trigger
                                                                  AttemptedUtc = ctx.Now()
                                                                  RecipientMasked = RecipientEmail.mask prepared.Recipient
                                                                  SourceDocumentCount = sources.Length
                                                                  ProviderLabel = Some((SummaryProvider.statusOf config).Label)
                                                                  ServiceHost = Some config.Endpoint.Host
                                                                  Model = Some config.Model
                                                                  GmailMessageId =
                                                                    match messageId with
                                                                    | Some id when not (String.IsNullOrWhiteSpace id) -> Some id
                                                                    | _ -> None
                                                                  ErrorCode = errorCode }

                                                            store.SaveDelivery delivery
                                                            return
                                                                Ok(
                                                                    match status with
                                                                    | DeliveryStatus.Accepted -> SendNowResult.Accepted delivery
                                                                    | DeliveryStatus.Uncertain -> SendNowResult.Uncertain delivery
                                                                    | DeliveryStatus.Failed -> SendNowResult.Failed delivery)
                                                        | GmailSubmitOutcome.CertainRejection _
                                                        | GmailSubmitOutcome.Ambiguous ->
                                                            let domainOutcome =
                                                                match outcome with
                                                                | GmailSubmitOutcome.CertainRejection code -> SendOutcome.CertainRejection code
                                                                | _ -> SendOutcome.Ambiguous

                                                            let status, errorCode = SendOutcome.classify domainOutcome

                                                            let delivery : EmailReadingDelivery =
                                                                { Id = ctx.NewId()
                                                                  ProjectId = projectId
                                                                  Status = status
                                                                  Trigger = trigger
                                                                  AttemptedUtc = ctx.Now()
                                                                  RecipientMasked = RecipientEmail.mask prepared.Recipient
                                                                  SourceDocumentCount = sources.Length
                                                                  ProviderLabel = Some((SummaryProvider.statusOf config).Label)
                                                                  ServiceHost = Some config.Endpoint.Host
                                                                  Model = Some config.Model
                                                                  GmailMessageId = None
                                                                  ErrorCode = errorCode }

                                                            store.SaveDelivery delivery
                                                            return
                                                                Ok(
                                                                    match status with
                                                                    | DeliveryStatus.Accepted -> SendNowResult.Accepted delivery
                                                                    | DeliveryStatus.Uncertain -> SendNowResult.Uncertain delivery
                                                                    | DeliveryStatus.Failed -> SendNowResult.Failed delivery) } }

// --- Public send workflow -----------------------------------------------------

/// Composes one PT-BR reading from the project's sources and submits it
/// exactly once via Gmail. Cloud AI requires `confirmSend` (per-send, via
/// `SummaryProviderAccess.prepareSend` with `isRegeneration = true`);
/// loopback AI proceeds without it. Pre-send failures (no sources, not
/// connected, AI not configured/failed, unusable output, cancellation,
/// provider change, auth expiry on refresh) record no delivery; an
/// accepted/uncertain/certain-rejection submission records exactly one.
let sendNow
    (store: SendStore)
    (ctx: SendContext)
    (projectId: Guid)
    (confirmSend: bool)
    (cancellation: CancellationToken)
    : Task<Result<SendNowResult, EmailReadingError>> =
    sendCore store ctx (ManualSend confirmSend) projectId DeliveryTrigger.Manual cancellation

/// Task-named alias of `sendNow`.
let sendReadingNow
    (store: SendStore)
    (ctx: SendContext)
    (projectId: Guid)
    (confirmSend: bool)
    (cancellation: CancellationToken)
    : Task<Result<SendNowResult, EmailReadingError>> =
    sendNow store ctx projectId confirmSend cancellation

// --- Schedule CRUD ------------------------------------------------------------

let private tryZone (zoneId: string) : TimeZoneInfo option =
    try Some(TimeZoneInfo.FindSystemTimeZoneById zoneId)
    with _ -> None

let private localDateString (local: DateTimeOffset) : string =
    local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)

let private localDateFor (now: DateTimeOffset) (schedule: EmailReadingSchedule) : string option =
    tryZone schedule.TimeZoneId
    |> Option.map (fun zone -> localDateString (TimeZoneInfo.ConvertTime(now, zone)))

/// The project's schedule, `None` when never configured.
let getSchedule (store: SendStore) (projectId: Guid) : Result<EmailReadingSchedule option, EmailReadingError> =
    if store.ProjectExists projectId then
        Ok(store.FindSchedule projectId)
    else
        Error EmailReadingError.ProjectNotFound

/// Creates or updates the project's daily schedule. Strict time/zone
/// validation first; `email_not_connected` and AI requirements apply ONLY
/// when `enabled = true` (disabling while disconnected/unconfigured is
/// always allowed and clears the consent snapshot). Cloud enablement
/// requires `ConfirmRecurringAi` unless an existing snapshot still matches
/// the current provider; loopback stores a `null` snapshot. A valid
/// upsert clears `LastSkipReason` and retains `LastFiredLocalDate`.
let upsertSchedule
    (store: SendStore)
    (emailVault: EmailReadingAccess.Vault)
    (summaryVault: SummaryProviderAccess.Vault)
    (projectId: Guid)
    (input: ScheduleUpsertInput)
    (now: DateTimeOffset)
    : Task<Result<EmailReadingSchedule, EmailReadingError>> =
    let validated: Result<string * string, EmailReadingError> =
        match ReadingTimeOfDay.create input.TimeOfDay, ReadingTimeZoneId.create input.TimeZoneId with
        | Error _, _
        | _, Error _ -> Error EmailReadingError.InvalidSchedule
        | Ok timeOfDay, Ok timeZone ->
            match tryZone timeZone.Value with
            | None -> Error EmailReadingError.InvalidSchedule
            | Some _ ->
                if store.ProjectExists projectId then Ok(timeOfDay.Value, timeZone.Value)
                else Error EmailReadingError.ProjectNotFound

    task {
        // Flat state machine (FS3511): fetch the two vault reads up front,
        // only when an enabled, valid upsert actually needs them.
        let! emailStatus =
            if validated.IsOk && input.Enabled then
                EmailReadingAccess.getStatus emailVault
            else
                Task.FromResult
                    { ClientConfigured = false
                      ClientId = None
                      Connected = false
                      RecipientMasked = None }

        let! configOpt =
            if validated.IsOk && input.Enabled && emailStatus.Connected then
                readSummaryConfig summaryVault
            else
                Task.FromResult None

        return
            match validated with
            | Error err -> Error err
            | Ok (timeOfDayValue, timeZoneValue) ->
                let existing = store.FindSchedule projectId

                let baseSchedule =
                    match existing with
                    | Some s -> s
                    | None ->
                        { ProjectId = projectId
                          Enabled = false
                          TimeOfDay = timeOfDayValue
                          TimeZoneId = timeZoneValue
                          RecurringAiConsentUtc = None
                          RecurringAiProviderLabel = None
                          RecurringAiServiceHost = None
                          RecurringAiModel = None
                          LastFiredLocalDate = None
                          LastSkipReason = None
                          CreatedUtc = now
                          UpdatedUtc = now }

                if not input.Enabled then
                    let updated =
                        { baseSchedule with
                            Enabled = false
                            TimeOfDay = timeOfDayValue
                            TimeZoneId = timeZoneValue
                            RecurringAiConsentUtc = None
                            RecurringAiProviderLabel = None
                            RecurringAiServiceHost = None
                            RecurringAiModel = None
                            LastSkipReason = None
                            UpdatedUtc = now }

                    store.UpsertSchedule updated
                    Ok updated
                elif not emailStatus.Connected then
                    Error EmailReadingError.EmailNotConnected
                else
                    match configOpt with
                    | None -> Error EmailReadingError.AiNotConfigured
                    | Some config ->
                        if ServiceLocation.classify config.Endpoint.Host = ServiceLocation.Local then
                            let updated =
                                { baseSchedule with
                                    Enabled = true
                                    TimeOfDay = timeOfDayValue
                                    TimeZoneId = timeZoneValue
                                    RecurringAiConsentUtc = None
                                    RecurringAiProviderLabel = None
                                    RecurringAiServiceHost = None
                                    RecurringAiModel = None
                                    LastSkipReason = None
                                    UpdatedUtc = now }

                            store.UpsertSchedule updated
                            Ok updated
                        else
                            let status = SummaryProvider.statusOf config

                            let retaining =
                                match existing with
                                | Some s when snapshotMatchesStatus s status -> Some s
                                | _ -> None

                            match retaining with
                            | Some retained ->
                                let updated =
                                    { retained with
                                        Enabled = true
                                        TimeOfDay = timeOfDayValue
                                        TimeZoneId = timeZoneValue
                                        LastSkipReason = None
                                        UpdatedUtc = now }

                                store.UpsertSchedule updated
                                Ok updated
                            | None ->
                                if not input.ConfirmRecurringAi then
                                    Error(
                                        EmailReadingError.ConfirmationRequired
                                            { ProviderLabel = status.Label
                                              ServiceHost = Some status.Host
                                              Model = config.Model
                                              RecipientMasked = emailStatus.RecipientMasked
                                              Sources = [] })
                                else
                                    let updated =
                                        { baseSchedule with
                                            Enabled = true
                                            TimeOfDay = timeOfDayValue
                                            TimeZoneId = timeZoneValue
                                            RecurringAiConsentUtc = Some now
                                            RecurringAiProviderLabel = Some status.Label
                                            RecurringAiServiceHost = Some status.Host
                                            RecurringAiModel = Some config.Model
                                            LastSkipReason = None
                                            UpdatedUtc = now }

                                    store.UpsertSchedule updated
                                    Ok updated }

/// Deletes the project's schedule (idempotent when absent).
let deleteSchedule (store: SendStore) (projectId: Guid) : Result<unit, EmailReadingError> =
    if store.ProjectExists projectId then
        store.DeleteSchedule projectId
        Ok()
    else
        Error EmailReadingError.ProjectNotFound

// --- Delivery history ---------------------------------------------------------

/// Delivery history of one project, `AttemptedUtc` descending then `Id`
/// ascending. Metadata only — fields never carry bodies or full recipients.
let listDeliveries (store: SendStore) (projectId: Guid) : Result<EmailReadingDelivery list, EmailReadingError> =
    if store.ProjectExists projectId then
        store.ListDeliveries projectId
        |> List.filter (fun d -> d.ProjectId = projectId)
        |> List.sortWith (fun a b ->
            let byAttempted = compare b.AttemptedUtc a.AttemptedUtc
            if byAttempted <> 0 then byAttempted else compare a.Id b.Id)
        |> Ok
    else
        Error EmailReadingError.ProjectNotFound

/// Deletes exactly one delivery row of the project; an absent row for this
/// project is still `Ok` (the contract answers 204 either way).
let deleteDelivery
    (store: SendStore)
    (projectId: Guid)
    (deliveryId: Guid)
    : Result<unit, EmailReadingError> =
    if store.ProjectExists projectId then
        store.DeleteDelivery projectId deliveryId |> ignore
        Ok()
    else
        Error EmailReadingError.ProjectNotFound

// --- Scheduler tick -----------------------------------------------------------

let private timeOfDaySpan (value: string) : TimeSpan option =
    match ReadingTimeOfDay.create value with
    | Ok tod ->
        let hour = Int32.Parse(tod.Value.Substring(0, 2))
        let minute = Int32.Parse(tod.Value.Substring(3, 2))
        Some(TimeSpan(hour, minute, 0))
    | Error _ -> None

/// Pure tick decision: enabled schedules whose local (in-zone) time has
/// reached `TimeOfDay` today and whose `LastFiredLocalDate` is not today.
/// Past dates are never enumerated, so host-off days produce zero backlog.
/// Unknown zones are not due.
let dueSchedules (now: DateTimeOffset) (schedules: EmailReadingSchedule list) : EmailReadingSchedule list =
    schedules
    |> List.filter (fun schedule ->
        schedule.Enabled
        && match tryZone schedule.TimeZoneId, timeOfDaySpan schedule.TimeOfDay with
           | Some zone, Some timeOfDay ->
               let local = TimeZoneInfo.ConvertTime(now, zone)
               schedule.LastFiredLocalDate <> Some(localDateString local) && local.TimeOfDay >= timeOfDay
           | _ -> false)

let private setSkipReason (store: SendStore) (ctx: SendContext) (projectId: Guid) (reason: ScheduleSkipReason option) : unit =
    store.SetLastSkipReason projectId reason (ctx.Now()) |> ignore

let private fireScheduled
    (store: SendStore)
    (ctx: SendContext)
    (schedule: EmailReadingSchedule)
    (cancellation: CancellationToken)
    : Task<TickOutcome> =
    task {
        let projectId = schedule.ProjectId
        let! emailStatus = EmailReadingAccess.getStatus ctx.EmailVault

        if not emailStatus.Connected then
            setSkipReason store ctx projectId (Some ScheduleSkipReason.EmailNotConnected)

            return
                { ProjectId = projectId
                  Result = TickResult.Skipped ScheduleSkipReason.EmailNotConnected }
        else
            let! configOpt = readSummaryConfig ctx.SummaryVault

            match configOpt with
            | None ->
                setSkipReason store ctx projectId (Some ScheduleSkipReason.AiNotConfigured)

                return
                    { ProjectId = projectId
                      Result = TickResult.Skipped ScheduleSkipReason.AiNotConfigured }
            | Some config when not (snapshotValidFor schedule config) ->
                setSkipReason store ctx projectId (Some ScheduleSkipReason.ConsentChanged)

                return
                    { ProjectId = projectId
                      Result = TickResult.Skipped ScheduleSkipReason.ConsentChanged }
            | Some _ ->
                if (selectSources store projectId).IsEmpty then
                    setSkipReason store ctx projectId (Some ScheduleSkipReason.NoSources)

                    return
                        { ProjectId = projectId
                          Result = TickResult.Skipped ScheduleSkipReason.NoSources }
                else
                    let! result =
                        sendCore store ctx (ScheduledSend schedule) projectId DeliveryTrigger.Scheduled cancellation

                    return
                        match result with
                        | Ok sendResult ->
                            setSkipReason store ctx projectId None

                            { ProjectId = projectId
                              Result = TickResult.Delivered sendResult }
                        | Error(EmailReadingError.EmailNotConnected | EmailReadingError.EmailDisconnected) ->
                            setSkipReason store ctx projectId (Some ScheduleSkipReason.EmailNotConnected)

                            { ProjectId = projectId
                              Result = TickResult.Skipped ScheduleSkipReason.EmailNotConnected }
                        | Error EmailReadingError.AiNotConfigured ->
                            setSkipReason store ctx projectId (Some ScheduleSkipReason.AiNotConfigured)

                            { ProjectId = projectId
                              Result = TickResult.Skipped ScheduleSkipReason.AiNotConfigured }
                        | Error EmailReadingError.NoSources ->
                            setSkipReason store ctx projectId (Some ScheduleSkipReason.NoSources)

                            { ProjectId = projectId
                              Result = TickResult.Skipped ScheduleSkipReason.NoSources }
                        | Error err ->
                            { ProjectId = projectId
                              Result = TickResult.FailedBeforeSend err } }

/// One scheduler tick at `now`: for each due schedule, atomically claim
/// today's local date, then fire at most once. A claimed date is never
/// re-fired the same local day (including after a skipped or uncertain
/// fire); missed prior days are skipped entirely. Guard failures persist
/// the sanitized `LastSkipReason`; a persisted delivery clears it.
let evaluateDueSchedules
    (store: SendStore)
    (ctx: SendContext)
    (now: DateTimeOffset)
    (cancellation: CancellationToken)
    : Task<TickOutcome list> =
    task {
        let due = dueSchedules now (store.ListEnabledSchedules())
        let outcomes = ResizeArray<TickOutcome>()

        for schedule in due do
            if not cancellation.IsCancellationRequested then
                match localDateFor now schedule with
                | None -> ()
                | Some localDate ->
                    if store.TryClaimScheduleDate schedule.ProjectId localDate now then
                        let! outcome = fireScheduled store ctx schedule cancellation
                        outcomes.Add outcome
                    else
                        outcomes.Add { ProjectId = schedule.ProjectId; Result = TickResult.AlreadyClaimed }

        return List.ofSeq outcomes }

/// Task-named alias of `evaluateDueSchedules`.
let tickAsync
    (store: SendStore)
    (ctx: SendContext)
    (now: DateTimeOffset)
    (cancellation: CancellationToken)
    : Task<TickOutcome list> =
    evaluateDueSchedules store ctx now cancellation

// --- Disconnect seam ------------------------------------------------------------

/// Disables every enabled schedule (consent snapshots cleared,
/// `LastFiredLocalDate` retained) and returns how many were disabled.
let disableAllSchedules (store: SendStore) (now: DateTimeOffset) : int =
    store.DisableAllSchedules now

/// Disconnects Gmail sending: delegates to the email vault (cancels
/// in-flight runs, best-effort revoke, deletes local credentials), then
/// disables all active schedules. Local credentials are gone even when
/// `RevocationConfirmed` is `false`.
let disconnectEmail
    (store: SendStore)
    (emailVault: EmailReadingAccess.Vault)
    (emailOAuth: EmailReadingAccess.EmailOAuthClient)
    (now: DateTimeOffset)
    (cancellation: CancellationToken)
    : Task<DisconnectResult> =
    task {
        let! revocationConfirmed = EmailReadingAccess.disconnect emailVault emailOAuth cancellation
        let disabledSchedules = disableAllSchedules store now

        return
            { RevocationConfirmed = revocationConfirmed
              DisabledSchedules = disabledSchedules } }
