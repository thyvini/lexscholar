/// HTTP routes for grounded questions and answers (F011):
/// `GET /api/questions`, `GET /api/questions/{entryId}`,
/// `DELETE /api/questions/{entryId}`, and `POST /api/questions/ask`
/// with a 16 KiB body cap and `Cache-Control: no-store` on every
/// response. Questions, retrieved passage text, and generated answers
/// are never logged.
module LexScholar.Server.QuestionsEndpoints

open System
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

[<Literal>]
let private maximumBodyBytes = 16_384

let private problem (status: int) (code: string) (title: string) (reason: string option) : IResult =
    let extensions =
        match reason with
        | Some value -> dict [ "code", box code; "reason", box value ]
        | None -> dict [ "code", box code ]
    Results.Problem(statusCode = Nullable(status), title = title, extensions = extensions)

let private problemDetail (status: int) (code: string) (title: string) (detail: string) : IResult =
    Results.Problem(
        statusCode = Nullable(status),
        title = title,
        detail = detail,
        extensions = dict [ "code", box code ])

let private invalidScope () : IResult =
    problem 400 "invalid_scope" "The question scope is invalid." None

let private invalidQuestion () : IResult =
    problem 400 "invalid_question" "The question is invalid." None

let private invalidQuestionReason (reason: string) : IResult =
    problem 400 "invalid_question" "The question is invalid." (Some reason)

let private mapQaError (error: Questions.QaError) : IResult =
    match error with
    | Questions.QaError.InvalidQuestion QuestionValidationError.BlankQuestion ->
        invalidQuestionReason "blank_question"
    | Questions.QaError.InvalidQuestion QuestionValidationError.QuestionTooLong ->
        invalidQuestionReason "question_too_long"
    | Questions.QaError.InvalidQuestion QuestionValidationError.InvalidQuestionCharacter ->
        invalidQuestionReason "invalid_question_character"
    | Questions.QaError.ProjectNotFound ->
        problem 404 "project_not_found" "Project not found." None
    | Questions.QaError.DocumentNotFound ->
        problem 404 "document_not_found" "Document not found." None
    | Questions.QaError.EntryNotFound ->
        problem 404 "qa_entry_not_found" "Q&A entry not found." None
    | Questions.QaError.ServiceFailure (Summarize.ServiceError.RateLimited _) ->
        problemDetail 429 "rate_limited" "The service is rate-limiting requests." "The service is rate-limiting requests right now. Wait a moment and try again."
    | Questions.QaError.ServiceFailure Summarize.ServiceError.UnusableOutput ->
        problemDetail 502 "qa_unusable_response" "The service gave an unusable response." "The service did not give a usable answer. Try again."
    | Questions.QaError.ServiceFailure serviceError ->
        let detail =
            match serviceError with
            | Summarize.ServiceError.ErrorStatus (status, _) ->
                $"The Q&A service answered with an error (status {status}). Try again."
            | _ -> "The Q&A service answered with an error. Try again."
        problemDetail 502 "qa_service_error" "The Q&A service failed." detail
    | Questions.QaError.UnusableOutput ->
        problemDetail 502 "qa_unusable_response" "The service gave an unusable response." "The service did not give a usable answer. Try again."
    | Questions.QaError.Cancelled ->
        problemDetail 499 "cancelled" "The request was cancelled." "The request was cancelled."

let private providerChanged () : IResult =
    problemDetail
        409
        "provider_changed"
        "Provider changed"
        "The question stopped because the summary provider configuration changed or was removed. Nothing was saved."

let private noStore (context: HttpContext) =
    context.Response.Headers.CacheControl <- "no-store"

let private coverageDto (coverage: QaCoverageSnapshot) =
    {| totalDocuments = coverage.TotalDocuments
       indexedDocuments = coverage.IndexedDocuments
       pendingDocuments = coverage.PendingDocuments
       failedDocuments = coverage.FailedDocuments
       unreadablePages = coverage.UnreadablePages |}

let private statusText (status: CitationStatus) : string =
    match status with
    | CitationStatus.Available -> "available"
    | CitationStatus.Unassociated -> "unassociated"
    | CitationStatus.DocumentDeleted -> "document_deleted"

let private citationDto (citation: ResolvedAnswerCitation) =
    {| documentId = citation.DocumentId
       originalFileName = citation.OriginalFileName
       pageNumber = citation.PageNumber
       status = statusText citation.Status
       contentUrl = match citation.ContentUrl with | Some value -> box value | None -> null |}

let private pointDto (point: ResolvedAnswerPoint) =
    {| text = point.Text
       citations = point.Citations |> List.map citationDto |}

let private provenanceDto (provenance: QaProvenance) =
    {| providerLabel = provenance.ProviderLabel
       serviceHost = provenance.ServiceHost
       model = provenance.Model
       inspectedPassageCount = provenance.InspectedPassageCount
       inspectedDocumentCount = provenance.InspectedDocumentCount |}

let private scopeText (scope: RetrievalScope) : string =
    match scope with
    | RetrievalScope.Library -> "library"
    | RetrievalScope.Project _ -> "project"
    | RetrievalScope.Document _ -> "document"

let private entryDto (entry: ResolvedQaEntry) =
    let projectId: obj =
        match entry.Scope with
        | RetrievalScope.Project id -> box id
        | _ -> null

    let documentId: obj =
        match entry.Scope with
        | RetrievalScope.Document id -> box id
        | _ -> null

    let scopeDocumentFileName: obj =
        match entry.ScopeDocumentFileName with
        | Some value -> box value
        | None -> null

    {| id = entry.Id
       scope = scopeText entry.Scope
       projectId = projectId
       documentId = documentId
       scopeDocumentFileName = scopeDocumentFileName
       question = entry.Question
       insufficientEvidence = entry.InsufficientEvidence
       points = entry.Points |> List.map pointDto
       droppedCitationsCount = entry.DroppedCitationsCount
       coverage = coverageDto entry.Coverage
       provenance = provenanceDto entry.Provenance
       createdUtc = entry.CreatedUtc |}

let private confirmationRequired (status: SummaryProviderStatus) (prepared: Questions.PreparedEvidence) : IResult =
    Results.Problem(
        statusCode = Nullable 409,
        title = "Confirmation needed",
        detail = $"The retrieved passages will be sent to {status.Label} ({status.Host}) using model {status.Model}. Nothing was sent.",
        extensions =
            dict [ "code", box "confirmation_required"
                   "providerLabel", box status.Label
                   "serviceHost", box status.Host
                   "model", box status.Model
                   "coverage", box (coverageDto prepared.Coverage)
                   "passages", box (EvidenceSelection.previewOf prepared.Passages
                                    |> List.map (fun passage ->
                                        {| documentId = passage.DocumentId
                                           fileName = passage.FileName
                                           pageNumber = passage.PageNumber |})) ])

/// Reads at most `maximumBodyBytes` bytes; `None` when the body is larger.
let private readBoundedBody (context: HttpContext) : Task<byte array option> = task {
    use buffer = new MemoryStream()
    let chunk = Array.zeroCreate<byte> 4096
    let mutable over = false
    let mutable finished = false
    while not over && not finished do
        let! read = context.Request.Body.ReadAsync(chunk.AsMemory(), context.RequestAborted)
        if read = 0 then finished <- true
        else
            buffer.Write(chunk, 0, read)
            if buffer.Length > int64 maximumBodyBytes then over <- true
    return if over then None else Some (buffer.ToArray()) }

let private supplied (query: IQueryCollection) (name: string) : bool =
    query.ContainsKey name

let private queryGuid (query: IQueryCollection) (name: string) : Guid option =
    if not (query.ContainsKey name) then
        None
    else
        let raw = (string query[name]).Trim()
        match Guid.TryParse(raw) with
        | true, id when id <> Guid.Empty -> Some id
        | _ -> None

let private parseListScope (query: IQueryCollection) : Result<RetrievalScope option, IResult> =
    if not (query.ContainsKey "scope") then
        if supplied query "projectId" || supplied query "documentId" then
            Error (invalidScope ())
        else
            Ok None
    else
        match (string query["scope"]).Trim().ToLowerInvariant() with
        | "library" ->
            if supplied query "projectId" || supplied query "documentId" then
                Error (invalidScope ())
            else
                Ok (Some RetrievalScope.Library)
        | "project" ->
            if supplied query "documentId" then
                Error (invalidScope ())
            else
                match queryGuid query "projectId" with
                | Some projectId -> Ok (Some (RetrievalScope.Project projectId))
                | None -> Error (invalidScope ())
        | "document" ->
            if supplied query "projectId" then
                Error (invalidScope ())
            else
                match queryGuid query "documentId" with
                | Some documentId -> Ok (Some (RetrievalScope.Document documentId))
                | None -> Error (invalidScope ())
        | _ -> Error (invalidScope ())

type private AskInput =
    { Scope: RetrievalScope
      Question: string
      ConfirmSend: bool
      ApprovedPassages: (Guid * int) list }

/// An id field as supplied by the client: absent/null, a valid non-empty
/// guid, or present-but-invalid.
type private SuppliedId =
    | Absent
    | Valid of Guid
    | Invalid

let private parseAsk (bytes: byte array) : Result<AskInput, IResult> =
    try
        use document = JsonDocument.Parse(bytes)
        let root = document.RootElement
        if root.ValueKind <> JsonValueKind.Object then
            Error (invalidQuestion ())
        else
            let property (name: string) : JsonElement option =
                let mutable value = Unchecked.defaultof<JsonElement>
                if root.TryGetProperty(name, &value) then Some value else None

            let suppliedId (name: string) : SuppliedId =
                match property name with
                | None -> Absent
                | Some value when value.ValueKind = JsonValueKind.Null -> Absent
                | Some value when value.ValueKind = JsonValueKind.String ->
                    match Guid.TryParse(value.GetString()) with
                    | true, id when id <> Guid.Empty -> Valid id
                    | _ -> Invalid
                | Some _ -> Invalid

            let scope =
                match property "scope" with
                | Some value when value.ValueKind = JsonValueKind.String ->
                    match value.GetString().Trim().ToLowerInvariant() with
                    | "library" -> Ok RetrievalScope.Library
                    | "project" ->
                        match suppliedId "projectId", suppliedId "documentId" with
                        | Valid projectId, Absent -> Ok (RetrievalScope.Project projectId)
                        | _ -> Error (invalidScope ())
                    | "document" ->
                        match suppliedId "documentId", suppliedId "projectId" with
                        | Valid documentId, Absent -> Ok (RetrievalScope.Document documentId)
                        | _ -> Error (invalidScope ())
                    | _ -> Error (invalidScope ())
                | _ -> Error (invalidScope ())

            let scope =
                match scope with
                | Ok RetrievalScope.Library ->
                    if suppliedId "projectId" = Absent && suppliedId "documentId" = Absent then
                        Ok RetrievalScope.Library
                    else
                        Error (invalidScope ())
                | other -> other

            let question =
                match property "question" with
                | Some value when value.ValueKind = JsonValueKind.String -> Ok (value.GetString())
                | _ -> Error (invalidQuestion ())

            let confirmSend =
                match property "confirmSend" with
                | None -> Ok false
                | Some value when value.ValueKind = JsonValueKind.Null -> Ok false
                | Some value when value.ValueKind = JsonValueKind.True -> Ok true
                | Some value when value.ValueKind = JsonValueKind.False -> Ok false
                | Some _ -> Error (invalidQuestion ())

            let approvedPassages =
                match property "approvedPassages" with
                | Some value when value.ValueKind = JsonValueKind.Array ->
                    [ for item in value.EnumerateArray() ->
                        let itemId =
                            let mutable documentId = Unchecked.defaultof<JsonElement>
                            if item.ValueKind = JsonValueKind.Object
                               && item.TryGetProperty("documentId", &documentId)
                               && documentId.ValueKind = JsonValueKind.String then
                                match Guid.TryParse(documentId.GetString()) with
                                | true, parsed -> parsed
                                | false, _ -> Guid.Empty
                            else
                                Guid.Empty

                        let itemPage =
                            let mutable pageNumber = Unchecked.defaultof<JsonElement>
                            if item.ValueKind = JsonValueKind.Object
                               && item.TryGetProperty("pageNumber", &pageNumber)
                               && pageNumber.ValueKind = JsonValueKind.Number then
                                match pageNumber.TryGetInt32() with
                                | true, parsed -> parsed
                                | false, _ -> 0
                            else
                                0

                        itemId, itemPage ]
                | _ -> []

            match scope, question, confirmSend with
            | Ok scope, Ok question, Ok confirmSend ->
                Ok { Scope = scope; Question = question; ConfirmSend = confirmSend; ApprovedPassages = approvedPassages }
            | Error err, _, _
            | _, Error err, _
            | _, _, Error err -> Error err
    with :? JsonException ->
        Error (invalidQuestion ())

let map (app: WebApplication) (directory: string) (coordination: LibraryCoordination) (providerVault: SummaryProviderAccess.Vault) =
    let retrievalStore = RetrievalRepository.storeFor directory
    let qaStore = QaEntryRepository.storeFor directory

    app.MapGet("/api/questions", Func<HttpRequest, HttpContext, IResult>(fun request context ->
        noStore context
        match parseListScope request.Query with
        | Error err -> err
        | Ok scopeFilter ->
            match Questions.listEntries retrievalStore qaStore scopeFilter with
            | Error err -> mapQaError err
            | Ok entries -> Results.Ok({| entries = entries |> List.map entryDto |}))) |> ignore

    app.MapGet("/api/questions/{entryId:guid}", Func<Guid, HttpContext, IResult>(fun entryId context ->
        noStore context
        match Questions.findEntry qaStore entryId with
        | Error err -> mapQaError err
        | Ok entry -> Results.Ok(entryDto entry))) |> ignore

    app.MapDelete("/api/questions/{entryId:guid}", Func<Guid, HttpContext, IResult>(fun entryId context ->
        noStore context
        match coordination.Mutation(fun () -> Questions.deleteEntry qaStore entryId) with
        | Error err -> mapQaError err
        | Ok () -> Results.NoContent())) |> ignore

    app.MapPost("/api/questions/ask", Func<HttpContext, Task<IResult>>(fun context -> task {
        noStore context
        match! readBoundedBody context with
        | None ->
            return problemDetail 413 "payload_too_large" "Payload too large" "The question request exceeds the maximum allowed size. Nothing was sent."
        | Some bytes ->
            match parseAsk bytes with
            | Error err -> return err
            | Ok input ->
                match Questions.prepareEvidence retrievalStore qaStore input.Scope input.Question with
                | Error err -> return mapQaError err
                | Ok (Questions.EvidencePreparation.NoEvidence coverage) ->
                    return Results.Ok({| outcome = "no_evidence"; coverage = coverageDto coverage |})
                | Ok (Questions.EvidencePreparation.Ready prepared) ->
                    let ct = context.RequestAborted
                    let! preparation = SummaryProviderAccess.prepareSend providerVault true input.ConfirmSend ct
                    match preparation with
                    | SummaryProviderAccess.SendPreparation.NotConfigured ->
                        return problemDetail 503 "summary_not_configured" "Summary service not configured" "Configure a summary provider before asking questions. Nothing was sent."
                    | SummaryProviderAccess.SendPreparation.AwaitingConfirmation status ->
                        return confirmationRequired status prepared
                    | SummaryProviderAccess.SendPreparation.Prepared (config, run) ->
                        use _run = run
                        let status = SummaryProvider.statusOf config

                        let approvalOk =
                            if ServiceLocation.classify config.Endpoint.Host = ServiceLocation.Local then
                                true
                            else
                                Questions.verifyApprovedPassages prepared input.ApprovedPassages |> Option.isSome

                        if not approvalOk then
                            return confirmationRequired status prepared
                        else
                            let logger =
                                context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("LexScholar.Questions")

                            let injected = context.RequestServices.GetService<HttpMessageHandler>()

                            let client =
                                match injected with
                                | null -> new HttpClient(ChatCompletions.createHandler config.Endpoint, true)
                                | handler -> new HttpClient(handler, false)

                            use _client = client

                            let settings: ChatCompletions.Settings =
                                { Endpoint = config.Endpoint
                                  Model = config.Model
                                  ApiKey = config.ApiKey
                                  Temperature = None
                                  MaxOutputTokens = None }

                            let askContext: Questions.AskContext =
                                { ProviderLabel = status.Label
                                  ServiceHost = config.Endpoint.Host
                                  Model = config.Model
                                  Complete = ChatCompletions.complete logger client settings
                                  NewId = Guid.NewGuid
                                  Now = fun () -> DateTimeOffset.UtcNow }

                            let qaStoreForAsk: Questions.QaStore =
                                { qaStore with
                                    InsertEntry =
                                        fun entry ->
                                            coordination.Mutation(fun () -> qaStore.InsertEntry entry) }

                            let! result = Questions.ask qaStoreForAsk askContext prepared run.Token

                            return
                                match result with
                                | Ok entry ->
                                    Results.Created(
                                        $"/api/questions/{entry.Id:D}",
                                        {| outcome = "answered"; entry = entryDto entry |})
                                | Error err ->
                                    if run.Token.IsCancellationRequested && not ct.IsCancellationRequested then
                                        providerChanged ()
                                    else
                                        mapQaError err })) |> ignore
