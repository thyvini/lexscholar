/// HTTP routes for self-contained email readings (F009 T006):
/// Gmail send-only connection/client/connect/callback/disconnect, per-project
/// send-now, schedule CRUD, and delivery history. ONLY the exact routes in
/// `specs/009-email-readings/contracts/http-api.yaml` are registered
/// (`/api/email/connection`, `/api/email/client`, `/api/email/connect`,
/// `/api/email/callback`,
/// `/api/projects/{projectId:guid}/email-reading/send|schedule|deliveries`); no alias routes exist.
/// Every response carries `Cache-Control: no-store`; unsafe methods are
/// protected by the host Origin/Host + antiforgery middleware. Secrets,
/// tokens, the full recipient, reading text, and email bodies are never
/// returned or logged. The OAuth `redirect_uri` is derived strictly from
/// `context.Connection.LocalPort` — Host/Origin/Forwarded headers are never
/// trusted for it.
module LexScholar.Server.EmailReadingEndpoints

open System
open System.Globalization
open System.IO
open System.Net.Http
open System.Text.Json
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure

module ER = LexScholar.Application.EmailReadings
module EA = LexScholar.Application.EmailReadingAccess

/// Distinct DI wrapper for outgoing Gmail OAuth/send HTTP traffic so tests can
/// inject FakeEmailService alongside F013's summary handler and F007's
/// GoogleHttpHandler without DI collision.
type EmailHttpHandler(handler: HttpMessageHandler) =
    member _.Handler = handler

[<Literal>]
let private maximumBodyBytes = 16_384

[<Literal>]
let private maximumConnectBodyBytes = 4_096

let private noStore (context: HttpContext) =
    context.Response.Headers.CacheControl <- "no-store"

let private json (value: obj) : IResult =
    Results.Json(value, JsonSerializerOptions.Web)

let private jsonStatus (status: int) (value: obj) : IResult =
    Results.Json(value, JsonSerializerOptions.Web, "application/json", status)

let private problem (status: int) (code: string) (title: string) (detail: string) : IResult =
    Results.Problem(statusCode = Nullable status, title = title, detail = detail, extensions = dict [ "code", box code ])

let private payloadTooLarge () : IResult =
    problem 413 "payload_too_large" "Payload too large" "The request exceeds the maximum allowed size. Nothing was sent."

let private confirmationProblem (recurringSchedule: bool) (preview: ER.ConfirmationPreview) : IResult =
    let extensions = System.Collections.Generic.Dictionary<string, obj>()
    extensions["code"] <- box "confirmation_required"
    extensions["providerLabel"] <- box preview.ProviderLabel
    extensions["serviceHost"] <- (preview.ServiceHost |> Option.toObj)
    extensions["model"] <- box preview.Model
    extensions["recipientMasked"] <- (preview.RecipientMasked |> Option.toObj)
    extensions["sources"] <-
        box (preview.Sources |> List.map (fun s -> {| documentId = s.DocumentId; fileName = s.FileName |}))
    let detail =
        if recurringSchedule then
            $"Enabling daily scheduled sends will compose readings on the schedule with {preview.ProviderLabel} using model {preview.Model} and send them to the configured recipient. This confirmation only enables the recurring schedule; no reading is composed or sent now."
        else
            $"The reading will be composed with {preview.ProviderLabel} using model {preview.Model} and sent to the configured recipient. Nothing was sent."
    Results.Problem(
        statusCode = Nullable 409,
        title = "Confirmation required",
        detail = detail,
        extensions = extensions)

let private emailLogger (context: HttpContext) =
    context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("LexScholar.EmailReadings")

let private errorCodeOf (err: ER.EmailReadingError) : int * string =
    match err with
    | ER.EmailReadingError.ProjectNotFound -> 404, "project_not_found"
    | ER.EmailReadingError.NoSources -> 409, "no_sources"
    | ER.EmailReadingError.EmailNotConnected
    | ER.EmailReadingError.EmailDisconnected -> 409, "email_not_connected"
    | ER.EmailReadingError.EmailAuthExpired -> 401, "email_auth_expired"
    | ER.EmailReadingError.EmailServiceUnavailable -> 503, "gmail_unavailable"
    | ER.EmailReadingError.AiNotConfigured -> 503, "summary_not_configured"
    | ER.EmailReadingError.ConfirmationRequired _ -> 409, "confirmation_required"
    | ER.EmailReadingError.ProviderChanged -> 409, "provider_changed"
    | ER.EmailReadingError.AiServiceFailure (Summarize.ServiceError.RateLimited _) -> 429, "rate_limited"
    | ER.EmailReadingError.AiServiceFailure _ -> 502, "ai_service_failed"
    | ER.EmailReadingError.AiUnusableResponse -> 502, "ai_unusable_response"
    | ER.EmailReadingError.Cancelled -> 409, "cancelled"
    | ER.EmailReadingError.InvalidSchedule -> 400, "invalid_schedule"

let private mapEmailError (context: HttpContext) (recurringSchedule: bool) (err: ER.EmailReadingError) : IResult =
    let logger = emailLogger context
    let statusCode, code = errorCodeOf err
    let action = if recurringSchedule then "schedule_upsert" else "email_reading"
    logger.LogWarning("Email reading {Action} returned HTTP {Status} ({Code})", action, statusCode, code)
    match err with
    | ER.EmailReadingError.ProjectNotFound ->
        problem 404 "project_not_found" "Project not found" "The project was not found."
    | ER.EmailReadingError.NoSources ->
        problem 409 "no_sources" "No sources" "The project has no usable sources for a reading. Nothing was sent."
    | ER.EmailReadingError.EmailNotConnected
    | ER.EmailReadingError.EmailDisconnected ->
        problem 409 "email_not_connected" "Email not connected" "Connect Gmail sending before sending an email reading. Nothing was sent."
    | ER.EmailReadingError.EmailAuthExpired ->
        problem 401 "email_auth_expired" "Email authorization expired" "Your Gmail authorization expired or was revoked. Reconnect before sending. Nothing was sent."
    | ER.EmailReadingError.EmailServiceUnavailable ->
        // Pre-send token-refresh failure: nothing was submitted to Gmail and
        // no delivery is recorded, so this must never use `gmail_rejected`
        // (contract: certain rejection after submission, failed delivery
        // recorded). `gmail_unavailable` is the contracted pre-send code.
        problem 503 "gmail_unavailable" "Gmail unavailable" "Gmail authorization could not be refreshed right now. Nothing was sent and no delivery was recorded."
    | ER.EmailReadingError.AiNotConfigured ->
        problem 503 "summary_not_configured" "Summary service not configured" "Configure a summary provider before sending an email reading. Nothing was sent."
    | ER.EmailReadingError.ConfirmationRequired preview ->
        confirmationProblem recurringSchedule preview
    | ER.EmailReadingError.ProviderChanged ->
        problem 409 "provider_changed" "Provider changed" "The send stopped because the summary provider configuration changed or was removed. Nothing was sent."
    | ER.EmailReadingError.AiServiceFailure (Summarize.ServiceError.RateLimited _) ->
        problem 429 "rate_limited" "Rate limited" "The summary provider is rate-limiting requests. Nothing was sent."
    | ER.EmailReadingError.AiServiceFailure _ ->
        problem 502 "ai_unusable_response" "AI service failed" "The summary provider did not give a usable reading. Nothing was sent."
    | ER.EmailReadingError.AiUnusableResponse ->
        problem 502 "ai_unusable_response" "AI service failed" "The summary provider did not give a usable reading. Nothing was sent."
    | ER.EmailReadingError.Cancelled ->
        // `cancelled` is not in the contract's closed `EmailProblem` enum.
        // When the request itself was aborted the client is gone, so answer
        // with an empty 499 and no problem code; an internal cancellation
        // that reaches here without an aborted request maps to the
        // contracted `provider_changed` (409) and records nothing.
        if context.RequestAborted.IsCancellationRequested then
            Results.StatusCode(499)
        else
            problem 409 "provider_changed" "Request cancelled" "The request was cancelled before anything was sent. Nothing was recorded."
    | ER.EmailReadingError.InvalidSchedule ->
        problem 400 "invalid_schedule" "Invalid schedule" "The schedule time or timezone is invalid."

// --- DTOs -------------------------------------------------------------------

let private optObj (value: string option) : obj =
    match value with
    | None -> null
    | Some v -> box v

let private statusDto (status: EA.EmailConnectionStatus) =
    {| clientConfigured = status.ClientConfigured
       clientId = optObj status.ClientId
       connected = status.Connected
       recipientMasked = optObj status.RecipientMasked |}

let private scheduleDto (schedule: EmailReadingSchedule option) (projectId: Guid) =
    match schedule with
    | Some s ->
        {| projectId = s.ProjectId
           enabled = s.Enabled
           timeOfDay = optObj (Some s.TimeOfDay)
           timezoneId = optObj (Some s.TimeZoneId)
           recurringAiConsentUtc = optObj (s.RecurringAiConsentUtc |> Option.map (fun v -> v.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)))
           recurringAiProviderLabel = optObj s.RecurringAiProviderLabel
           recurringAiServiceHost = optObj s.RecurringAiServiceHost
           recurringAiModel = optObj s.RecurringAiModel
           lastFiredLocalDate = optObj s.LastFiredLocalDate
           lastSkipReason = optObj (s.LastSkipReason |> Option.map ScheduleSkipReason.toWire) |} :> obj
    | None ->
        {| projectId = projectId
           enabled = false
           timeOfDay = null
           timezoneId = null
           recurringAiConsentUtc = null
           recurringAiProviderLabel = null
           recurringAiServiceHost = null
           recurringAiModel = null
           lastFiredLocalDate = null
           lastSkipReason = null |} :> obj

let private deliveryDto (delivery: EmailReadingDelivery) =
    {| id = delivery.Id
       projectId = delivery.ProjectId
       status = DeliveryStatus.toWireString delivery.Status
       trigger = DeliveryTrigger.toWireString delivery.Trigger
       attemptedUtc = delivery.AttemptedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
       recipientMasked = delivery.RecipientMasked
       sourceDocumentCount = delivery.SourceDocumentCount
       providerLabel = optObj delivery.ProviderLabel
       serviceHost = optObj delivery.ServiceHost
       model = optObj delivery.Model
       gmailMessageId = optObj delivery.GmailMessageId
       errorCode = optObj delivery.ErrorCode |}

// --- Body reading / parsing ---------------------------------------------------

let private readBoundedBody (context: HttpContext) (limit: int) : Task<byte array option> = task {
    use buffer = new MemoryStream()
    let chunk = Array.zeroCreate<byte> 4096
    let mutable over = false
    let mutable finished = false
    while not over && not finished do
        let! read = context.Request.Body.ReadAsync(chunk.AsMemory(), context.RequestAborted)
        if read = 0 then finished <- true
        else
            buffer.Write(chunk, 0, read)
            if buffer.Length > int64 limit then over <- true
    return if over then None else Some (buffer.ToArray()) }

let private tryQuery (context: HttpContext) (name: string) =
    match context.Request.Query.TryGetValue name with
    | true, values when values.Count > 0 -> Some (string values.[0])
    | _ -> None

let private parseWith (bytes: byte array) (parse: JsonElement -> Result<'a, unit>) : Result<'a, unit> =
    try
        use document = JsonDocument.Parse bytes
        if document.RootElement.ValueKind <> JsonValueKind.Object then Error ()
        else parse document.RootElement
    with :? JsonException -> Error ()

let private optionalString (root: JsonElement) (name: string) : Result<string option, unit> =
    match root.TryGetProperty name with
    | false, _ -> Ok None
    | true, value when value.ValueKind = JsonValueKind.Null -> Ok None
    | true, value when value.ValueKind = JsonValueKind.String -> Ok (Some (value.GetString()))
    | _ -> Error ()

let private optionalBool (root: JsonElement) (name: string) : Result<bool, unit> =
    match root.TryGetProperty name with
    | false, _ -> Ok false
    | true, value when value.ValueKind = JsonValueKind.Null -> Ok false
    | true, value when value.ValueKind = JsonValueKind.True -> Ok true
    | true, value when value.ValueKind = JsonValueKind.False -> Ok false
    | _ -> Error ()

let private parseClientInput (bytes: byte array) : Result<EA.EmailClientSaveInput, unit> =
    parseWith bytes (fun root ->
        match optionalString root "clientId", optionalString root "clientSecret", optionalString root "recipientEmail" with
        | Ok clientId, Ok clientSecret, Ok recipient ->
            Ok { ClientId = defaultArg clientId ""; ClientSecret = clientSecret; RecipientEmail = defaultArg recipient "" }
        | _ -> Error ())

let private parseSendInput (bytes: byte array) : Result<bool, unit> =
    if bytes.Length = 0 then Ok false
    else parseWith bytes (fun root -> optionalBool root "confirmSend")

let private parseScheduleInput (bytes: byte array) : Result<ER.ScheduleUpsertInput, unit> =
    parseWith bytes (fun root ->
        let enabled =
            match root.TryGetProperty "enabled" with
            | true, value when value.ValueKind = JsonValueKind.True -> Ok true
            | true, value when value.ValueKind = JsonValueKind.False -> Ok false
            | _ -> Error ()
        match enabled, optionalString root "timeOfDay", optionalString root "timezoneId", optionalBool root "confirmRecurringAi" with
        | Ok enabled, Ok (Some t), Ok (Some z), Ok confirm ->
            Ok { Enabled = enabled; TimeOfDay = t; TimeZoneId = z; ConfirmRecurringAi = confirm }
        | _ -> Error ())

// --- HTTP client composition --------------------------------------------------

let createEmailHttpClientFor (services: IServiceProvider) (createReal: unit -> HttpMessageHandler) =
    let injected = services.GetService<EmailHttpHandler>()
    if isNull (box injected) then new HttpClient(createReal (), true)
    else new HttpClient(injected.Handler, false)

let emailOAuthForServices (services: IServiceProvider) (clock: unit -> DateTimeOffset) : EA.EmailOAuthClient =
    { Exchange = fun cfg code verifier redirectUri ct -> task {
        use http = createEmailHttpClientFor services EmailOAuthClient.createHandler
        return! EmailOAuthClient.exchange http clock cfg code verifier redirectUri ct }
      Refresh = fun cfg refreshToken ct -> task {
        use http = createEmailHttpClientFor services EmailOAuthClient.createHandler
        return! EmailOAuthClient.refresh http clock cfg refreshToken ct }
      Revoke = fun token ct -> task {
        use http = createEmailHttpClientFor services EmailOAuthClient.createHandler
        return! EmailOAuthClient.revoke http token ct } }

let private emailOAuthFor (context: HttpContext) (clock: unit -> DateTimeOffset) : EA.EmailOAuthClient =
    emailOAuthForServices context.RequestServices clock

let private serviceClient (injected: HttpMessageHandler) (createReal: unit -> HttpMessageHandler) =
    match injected with
    | null -> new HttpClient(createReal (), true)
    | handler -> new HttpClient(handler, false)

/// The send vault over the 0600 credential store at `directory`.
let vaultFor (directory: string) (clock: unit -> DateTimeOffset) : EA.Vault =
    EA.Vault(EmailReadingAuthStore.storeFor directory, clock)

/// Composes the full send context (vaults, AI completion, single Gmail
/// submission) from a service provider — shared verbatim by the HTTP
/// endpoints (per-request services) and the hosted scheduler (app services),
/// so a scheduled send uses exactly the manual-send wiring (T009).
let sendContextFor
    (services: IServiceProvider)
    (emailVault: EA.Vault)
    (summaryVault: SummaryProviderAccess.Vault)
    (clock: unit -> DateTimeOffset)
    (dataDirectory: string option)
    (googleVault: GoogleDocsAccess.Vault option)
    : ER.SendContext =
    let logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("LexScholar.EmailReadings")
    let summaryInjected = services.GetService<HttpMessageHandler>()
    let readManuscript (projectId: Guid) (ct: System.Threading.CancellationToken) : Task<string option> = task {
        match dataDirectory, googleVault with
        | Some dir, Some gv ->
            try
                let injectedGoogle = services.GetService<GoogleDocsEndpoints.GoogleHttpHandler>()
                use oauthHttp =
                    if isNull (box injectedGoogle) then new HttpClient(GoogleOAuthClient.createHandler (), true)
                    else new HttpClient(injectedGoogle.Handler, false)
                use docsHttp =
                    if isNull (box injectedGoogle) then new HttpClient(GoogleDocsClient.createHandler (), true)
                    else new HttpClient(injectedGoogle.Handler, false)
                let oauth = GoogleOAuthClient.clientFor oauthHttp clock
                let docsApi = GoogleDocsClient.clientFor logger docsHttp clock
                let links = ProjectGoogleDocRepository.storeFor dir
                match! GoogleDocsAccess.readDocument gv oauth docsApi links projectId ct with
                | Ok doc -> return ReadingPrompt.flattenManuscript doc
                | Error _ -> return None
            with _ -> return None
        | _ -> return None }

    { EmailVault = emailVault
      EmailOAuth = emailOAuthForServices services clock
      SummaryVault = summaryVault
      Complete = fun config messages ct -> task {
          use client = serviceClient summaryInjected (fun () -> ChatCompletions.createHandler config.Endpoint)
          let settings: ChatCompletions.Settings =
              { Endpoint = config.Endpoint
                Model = config.Model
                ApiKey = config.ApiKey
                Temperature = None
                MaxOutputTokens = None }
          return! ChatCompletions.complete logger client settings messages ct }
      SendGmail = fun accessToken raw ct -> task {
          use http = createEmailHttpClientFor services GmailSendClient.createHandler
          let! outcome = GmailSendClient.send http accessToken raw ct
          return
              match outcome with
              | GmailSendClient.GmailSendOutcome.Sent messageId -> ER.GmailSubmitOutcome.Accepted (Some messageId)
              | GmailSendClient.GmailSendOutcome.DefiniteFailure code -> ER.GmailSubmitOutcome.CertainRejection code
              | GmailSendClient.GmailSendOutcome.Uncertain -> ER.GmailSubmitOutcome.Ambiguous
              | GmailSendClient.GmailSendOutcome.CancelledBeforeSend -> ER.GmailSubmitOutcome.CancelledBeforeSend }
      NewId = fun () -> Guid.NewGuid()
      Now = clock
      NewBoundary = fun () -> "LexScholar-" + Guid.NewGuid().ToString("N")
      ReadManuscript = readManuscript
      RenderPdf = fun projectName body sources ->
          try
              let bytes = ReadingPdf.render projectName body sources
              logger.LogInformation("Rendered daily reading PDF ({Bytes} bytes, sources={Sources}).", bytes.Length, sources.Length)
              Some bytes
          with ex ->
              logger.LogWarning("Failed to render daily reading PDF ({Error}); falling back to inline email body.", ex.GetType().Name)
              None }

/// The `SendStore` bound directly to the repositories at `directory` —
/// shared verbatim by the HTTP endpoints and the hosted scheduler (T009).
let storeFor (directory: string) (coordination: LibraryCoordination) : ER.SendStore =
    let projectName (projectId: Guid) : string option =
        use db = WorkspaceDb.create directory
        let row = db.Set<ResearchProjectRow>().Find(projectId)
        if obj.ReferenceEquals(row, null) then None else Some row.Name

    // Bounded source loading: saved summaries first, then indexed page text
    // only for documents with no saved summary (`find` returning `None`).
    // Genuine repository failures propagate instead of being swallowed as
    // empty sources. Page-text loading stops as soon as the 12-source cap
    // or the 24,000-character total budget is satisfied, and never loads
    // pages beyond the remaining budget for a source.
    let loadSources (projectId: Guid) : ReadingSource list =
        let truncateTo (budget: int) (text: string) : string =
            let trimmed = text.Trim()
            if trimmed.Length <= budget then trimmed
            else
                let cut = trimmed.Substring(0, budget)
                if cut.Length > 0 && Char.IsHighSurrogate(cut[cut.Length - 1]) then cut.Substring(0, cut.Length - 1) else cut

        let loadBoundedPageText (documentId: Guid) (pageCount: int) (remaining: int) : string =
            let rec loop firstPage textsRev totalChars =
                if firstPage > pageCount || totalChars >= remaining then
                    textsRev |> List.rev |> String.concat "\n"
                else
                    let lastPage = min pageCount (firstPage + 49)
                    let indexed =
                        [ firstPage .. lastPage ]
                        |> List.map (fun page -> documentId, page)
                        |> RetrievalRepository.getPageTexts directory
                        |> List.sortBy _.PageNumber
                    let nextTextsRev, nextTotalChars =
                        ((textsRev, totalChars), indexed)
                        ||> List.fold (fun (texts, count) pageText ->
                            if count >= remaining then texts, count
                            else pageText.Text :: texts, count + pageText.Text.Length + 1)
                    loop (lastPage + 1) nextTextsRev nextTotalChars
            if remaining <= 0 || pageCount <= 0 then "" else loop 1 [] 0

        match LibraryRepository.listForProject directory projectId with
        | Error Library.AssociationError.ProjectNotFound -> []
        | Error err -> failwithf "Failed to list project documents for email reading: %A" err
        | Ok associations ->
            let rec collectSaved remaining savedRev unsummarizedRev charsUsed =
                match remaining with
                | [] -> List.rev savedRev, List.rev unsummarizedRev, charsUsed
                | _ when savedRev.Length >= ER.maximumSources || charsUsed >= ER.maximumSourceCharacters ->
                    List.rev savedRev, List.rev unsummarizedRev, charsUsed
                | (item, doc) :: rest ->
                    match SummaryRepository.find directory { Project = projectId; Document = item.DocumentId } with
                    | Some summary ->
                        let raw = summary.Points |> List.map (fun p -> p.Text) |> String.concat "\n"
                        if String.IsNullOrWhiteSpace raw then
                            collectSaved rest savedRev unsummarizedRev charsUsed
                        else
                            let text = truncateTo (ER.maximumSourceCharacters - charsUsed) raw
                            if text.Length = 0 then collectSaved rest savedRev unsummarizedRev charsUsed
                            else
                                let source =
                                    { DocumentId = item.DocumentId
                                      FileName = doc.OriginalFileName
                                      Text = text
                                      Provenance = ReadingSourceProvenance.SavedSummary }
                                collectSaved rest (source :: savedRev) unsummarizedRev (charsUsed + text.Length)
                    | None ->
                        collectSaved rest savedRev ((item, doc) :: unsummarizedRev) charsUsed

            let saved, unsummarized, savedChars = collectSaved associations [] [] 0

            let rec collectFallback candidates selectedRev count charsUsed =
                match candidates with
                | [] -> List.rev selectedRev
                | _ when count >= ER.maximumSources || charsUsed >= ER.maximumSourceCharacters ->
                    List.rev selectedRev
                | (item, doc) :: rest ->
                    let remaining = ER.maximumSourceCharacters - charsUsed
                    let raw = loadBoundedPageText item.DocumentId doc.PageCount remaining
                    if String.IsNullOrWhiteSpace raw then
                        collectFallback rest selectedRev count charsUsed
                    else
                        let text = truncateTo remaining raw
                        let source =
                            { DocumentId = item.DocumentId
                              FileName = doc.OriginalFileName
                              Text = text
                              Provenance = ReadingSourceProvenance.PageText }
                        collectFallback rest (source :: selectedRev) (count + 1) (charsUsed + text.Length)

            let fallback = collectFallback unsummarized [] saved.Length savedChars
            saved @ fallback

    { ProjectExists = EmailReadingRepository.projectExists directory
      ProjectName = projectName
      ProjectDocuments =
        fun projectId ->
            match LibraryRepository.listForProject directory projectId with
            | Ok associations -> associations |> List.map (fun (item, _) -> item.DocumentId) |> Set.ofList
            | Error _ -> Set.empty
      IsPendingDeletion = LibraryDeletionRepository.isPending directory
      LoadReadingSources = loadSources
      FindSchedule = EmailReadingRepository.findSchedule directory
      UpsertSchedule = EmailReadingRepository.upsertSchedule coordination directory
      DeleteSchedule = EmailReadingRepository.deleteSchedule coordination directory
      TryClaimScheduleDate = EmailReadingRepository.tryClaimScheduleDate coordination directory
      SetLastSkipReason = EmailReadingRepository.setLastSkipReason coordination directory
      ListEnabledSchedules = fun () -> EmailReadingRepository.listEnabledSchedules directory
      DisableAllSchedules = EmailReadingRepository.disableAllSchedules coordination directory
      SaveDelivery = EmailReadingRepository.insertDelivery coordination directory
      ListDeliveries = EmailReadingRepository.listDeliveries directory
      DeleteDelivery = EmailReadingRepository.deleteDelivery coordination directory }

// --- Mapping ------------------------------------------------------------------

/// Maps the email routes over a pre-composed vault/store/clock, so the host
/// composition root can share those exact instances with the scheduler.
let mapWithServices
    (app: WebApplication)
    (summaryVault: SummaryProviderAccess.Vault)
    (emailVault: EA.Vault)
    (store: ER.SendStore)
    (clock: unit -> DateTimeOffset)
    (dataDirectory: string option)
    (sharedGoogleVault: GoogleDocsAccess.Vault option)
    =
    let callbackRedirectUri (context: HttpContext) =
        $"http://127.0.0.1:{context.Connection.LocalPort}/api/email/callback"

    let makeSendContext (context: HttpContext) : ER.SendContext =
        sendContextFor context.RequestServices emailVault summaryVault clock dataDirectory sharedGoogleVault

    // GET /api/email/connection
    app.MapGet("/api/email/connection", Func<HttpContext, Task<IResult>>(fun context -> task {
        noStore context
        let! status = EA.getStatus emailVault
        return json (statusDto status :> obj) })) |> ignore

    // DELETE /api/email/connection -> 200 { revocationConfirmed, disabledSchedules }
    app.MapDelete("/api/email/connection", Func<HttpContext, Task<IResult>>(fun context -> task {
        noStore context
        let oauth = emailOAuthFor context clock
        let! result = ER.disconnectEmail store emailVault oauth (clock ()) context.RequestAborted
        return json {| revocationConfirmed = result.RevocationConfirmed; disabledSchedules = result.DisabledSchedules |} })) |> ignore

    let putClient (context: HttpContext) : Task<IResult> = task {
        noStore context
        match! readBoundedBody context maximumBodyBytes with
        | None -> return payloadTooLarge ()
        | Some bytes ->
            match parseClientInput bytes with
            | Error () ->
                return problem 400 "invalid_email_client" "Invalid email client" "The email client request is not valid."
            | Ok input ->
                let! effectiveInput = task {
                    if String.IsNullOrWhiteSpace input.ClientId then
                        match sharedGoogleVault with
                        | Some gv ->
                            let! docsClient = GoogleDocsAccess.getClientConfig gv
                            match docsClient with
                            | Some cfg ->
                                return { input with ClientId = cfg.ClientId; ClientSecret = Some cfg.ClientSecret }
                            | None -> return input
                        | None -> return input
                    else return input }
                match! EA.saveClient emailVault effectiveInput with
                | Ok status -> return json (statusDto status :> obj)
                | Error _ ->
                    return problem 400 "invalid_email_client" "Invalid email client" "The email client or recipient address is invalid." }
    app.MapPut("/api/email/client", Func<HttpContext, Task<IResult>>(putClient)) |> ignore

    let postConnect (context: HttpContext) : Task<IResult> = task {
        noStore context
        match! readBoundedBody context maximumConnectBodyBytes with
        | None -> return payloadTooLarge ()
        | Some _ ->
            match! EA.startAuthorization emailVault (callbackRedirectUri context) with
            | Ok url when context.Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase) ->
                // XHR callers (the WASM client, mirroring F007's Google connect)
                // cannot read a cross-origin 302 Location; they navigate
                // top-level to the returned URL themselves. Default callers
                // keep the contracted 302 redirect below.
                return json {| authorizationUrl = url |}
            | Ok url -> return Results.Redirect(url, permanent = false)
            | Error EA.StartAuthorizationError.ClientNotConfigured ->
                return problem 409 "email_client_not_configured" "Email client not configured" "Configure your Gmail Desktop OAuth Client ID and Client Secret before connecting." }
    app.MapPost("/api/email/connect", Func<HttpContext, Task<IResult>>(postConnect)) |> ignore

    app.MapGet("/api/email/callback", Func<HttpContext, Task<IResult>>(fun context -> task {
        noStore context
        let state = tryQuery context "state"
        let code = tryQuery context "code"
        let error = tryQuery context "error"
        let oauth = emailOAuthFor context clock
        let! outcome = EA.completeAuthorization emailVault oauth state code error context.RequestAborted
        emailLogger context |> fun log -> log.LogInformation("Email OAuth callback completed: {Outcome}", outcome)
        let target =
            match outcome with
            | EA.CompleteAuthorizationOutcome.Connected -> "/?email=connected"
            | EA.CompleteAuthorizationOutcome.ConsentDenied -> "/?email=denied"
            | EA.CompleteAuthorizationOutcome.Failed -> "/?email=failed"
        return Results.Redirect(target, permanent = false) })) |> ignore

    let postSend (projectId: Guid) (context: HttpContext) : Task<IResult> = task {
        noStore context
        match! readBoundedBody context maximumBodyBytes with
        | None -> return payloadTooLarge ()
        | Some bytes ->
            match parseSendInput bytes with
            | Error () ->
                return problem 400 "invalid_email_reading_request" "Invalid email reading request" "The send request is not valid. Nothing was sent."
            | Ok confirmSend ->
                let ctx = makeSendContext context
                let! result = ER.sendNow store ctx projectId confirmSend context.RequestAborted
                return
                    match result with
                    | Ok (ER.SendNowResult.Accepted delivery) ->
                        (emailLogger context).LogInformation("Email reading sent for project {ProjectId}: accepted (sources={Sources}, delivery={DeliveryId})", projectId, delivery.SourceDocumentCount, delivery.Id)
                        jsonStatus 201 {| outcome = "accepted"; delivery = deliveryDto delivery |}
                    | Ok (ER.SendNowResult.Uncertain delivery) ->
                        (emailLogger context).LogWarning("Email reading sent for project {ProjectId}: uncertain (sources={Sources}, delivery={DeliveryId}, code={ErrorCode})", projectId, delivery.SourceDocumentCount, delivery.Id, delivery.ErrorCode)
                        jsonStatus 202 {| outcome = "uncertain"; delivery = deliveryDto delivery |}
                    | Ok (ER.SendNowResult.Failed delivery) ->
                        (emailLogger context).LogWarning("Email reading rejected by Gmail for project {ProjectId} (delivery={DeliveryId}, code={ErrorCode})", projectId, delivery.Id, delivery.ErrorCode)
                        problem 502 "gmail_rejected" "Gmail rejected the message" "Gmail rejected the message; a failed delivery was recorded. Nothing needs to be retried automatically."
                    | Error err -> mapEmailError context false err }
    app.MapPost("/api/projects/{projectId:guid}/email-reading/send", Func<Guid, HttpContext, Task<IResult>>(fun projectId context -> postSend projectId context)) |> ignore

    let getSchedule (projectId: Guid) (context: HttpContext) : IResult =
        noStore context
        match ER.getSchedule store projectId with
        | Ok schedule -> json (scheduleDto schedule projectId)
        | Error err -> mapEmailError context false err
    app.MapGet("/api/projects/{projectId:guid}/email-reading/schedule", Func<Guid, HttpContext, IResult>(fun projectId context -> getSchedule projectId context)) |> ignore

    let putSchedule (projectId: Guid) (context: HttpContext) : Task<IResult> = task {
        noStore context
        match! readBoundedBody context maximumBodyBytes with
        | None -> return payloadTooLarge ()
        | Some bytes ->
            match parseScheduleInput bytes with
            | Error () ->
                return problem 400 "invalid_schedule" "Invalid schedule" "The schedule request is not valid."
            | Ok input ->
                let! result = ER.upsertSchedule store emailVault summaryVault projectId input (clock ())
                return
                    match result with
                    | Ok schedule ->
                        (emailLogger context).LogInformation("Email reading schedule saved for project {ProjectId}: enabled={Enabled}, time={TimeOfDay}, tz={TimeZoneId}", projectId, schedule.Enabled, schedule.TimeOfDay, schedule.TimeZoneId)
                        json (scheduleDto (Some schedule) projectId)
                    | Error err -> mapEmailError context true err }
    app.MapPut("/api/projects/{projectId:guid}/email-reading/schedule", Func<Guid, HttpContext, Task<IResult>>(fun projectId context -> putSchedule projectId context)) |> ignore

    let deleteSchedule (projectId: Guid) (context: HttpContext) : IResult =
        noStore context
        match ER.deleteSchedule store projectId with
        | Ok () -> Results.NoContent()
        | Error err -> mapEmailError context false err
    app.MapDelete("/api/projects/{projectId:guid}/email-reading/schedule", Func<Guid, HttpContext, IResult>(fun projectId context -> deleteSchedule projectId context)) |> ignore

    let getDeliveries (projectId: Guid) (context: HttpContext) : IResult =
        noStore context
        match ER.listDeliveries store projectId with
        | Ok deliveries -> json {| deliveries = deliveries |> List.map deliveryDto |}
        | Error err -> mapEmailError context false err
    app.MapGet("/api/projects/{projectId:guid}/email-reading/deliveries", Func<Guid, HttpContext, IResult>(fun projectId context -> getDeliveries projectId context)) |> ignore

    let deleteDelivery (projectId: Guid) (deliveryId: Guid) (context: HttpContext) : IResult =
        noStore context
        match ER.deleteDelivery store projectId deliveryId with
        | Ok () -> Results.NoContent()
        | Error err -> mapEmailError context false err
    app.MapDelete("/api/projects/{projectId:guid}/email-reading/deliveries/{deliveryId:guid}", Func<Guid, Guid, HttpContext, IResult>(fun projectId deliveryId context -> deleteDelivery projectId deliveryId context)) |> ignore
/// Maps the email routes with production wiring (real clock, fresh vault/store).
let map (app: WebApplication) (directory: string) (coordination: LibraryCoordination) (summaryVault: SummaryProviderAccess.Vault) =
    let clock () = DateTimeOffset.UtcNow
    mapWithServices
        app
        summaryVault
        (vaultFor directory clock)
        (storeFor directory coordination)
        clock
        (Some directory)
        None
