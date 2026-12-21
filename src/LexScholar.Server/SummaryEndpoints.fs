/// Summary of a document through the researcher's configured summary provider (F013).
/// Local checks run in contract order, then off-machine confirmation (for cloud services);
/// only after that does text leave the local machine.
module LexScholar.Server.SummaryEndpoints

open System
open System.Net.Http
open System.Text.Json
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure

/// Page extraction capability; the default is the verified PDF adapter.
type PageExtraction =
    { Extract: Guid -> System.Threading.CancellationToken -> Task<Result<PageText list, Summarize.ExtractionError>> }

let private problem status code title detail : IResult =
    Results.Problem(statusCode = Nullable(status), title = title, detail = detail, extensions = dict [ "code", box code ])

let private associatedDocument directory projectId documentId =
    match LibraryRepository.listForProject directory projectId with
    | Ok associations ->
        associations
        |> List.tryPick (fun (item, doc) -> if item.DocumentId = documentId then Some doc else None)
    | Error _ -> None

let private notAssociated directory projectId documentId =
    (associatedDocument directory projectId documentId).IsNone

let private failureCode : Summarize.ServiceError -> string = function
    | Summarize.ServiceError.RateLimited _ -> "rate_limited"
    | _ -> "service_failed"

let private providerChangedDetail =
    "The summary stopped because the summary provider configuration changed or was removed."

let private summaryLogger (context: HttpContext) =
    context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger "LexScholar.Summary"

/// `SummaryState` of the contract for a job's state.
let private stateJson (state: JobState) : obj =
    match state with
    | JobState.Running None -> box {| status = "running" |}
    | JobState.Running (Some Progress.Queued) -> box {| status = "running"; queued = true |}
    | JobState.Running (Some (Progress.Pages (processed, total))) -> box {| status = "running"; pagesProcessed = processed; totalPages = total |}
    | JobState.Running (Some Progress.Combining) -> box {| status = "running"; combining = true |}
    | JobState.Finished summary ->
        box {| status = "finished"
               summary =
                {| documentId = summary.DocumentId
                   points = summary.Points |> List.map (fun point -> {| text = point.Text; pages = point.Pages |})
                   pagesCovered = summary.PagesCovered
                   unreadablePages = summary.UnreadablePages
                   omittedPoints = summary.OmittedPoints
                   generatedAt = summary.GeneratedAt
                   serviceHost = summary.ServiceHost
                   model = summary.Model |} |}
    | JobState.Failed (code, detail, omitted) ->
        box {| status = "failed"; code = code; detail = detail; omittedPoints = (match omitted with Some count -> Nullable count | None -> Nullable()) |}

let private stateResult (status: int) (state: JobState) : IResult = Results.Json(stateJson state, statusCode = Nullable status)

/// The job's body: runs the summary on the job's own token and reports into the registry.
/// Nothing here touches the request, which is long gone. A change of state is ignored when the job was replaced or stopped.
let private runJob (logger: ILogger) (jobs: SummaryJobs) (key: SummaryKey) (job: JobHandle) (maxChunkCharacters: int) (complete: Summarize.ChatMessage list -> System.Threading.CancellationToken -> Task<Result<string, Summarize.ServiceError>>) (serviceHost: string) (model: string) (pages: ReadablePages) (instruction: string option) : Task<unit> = task {
    let capabilities : Summarize.Capabilities =
        { ExtractPages = fun _ -> failwith "pages are extracted by the endpoint"
          Complete = Summarize.retryRateLimited 2 (fun wait token -> Task.Delay(wait, token)) complete
          Report = fun progress ->
              let progress =
                  match progress with
                  | Summarize.Progress.PagesProcessed (processed, total) -> Progress.Pages (processed, total)
                  | Summarize.Progress.Combining -> Progress.Combining
              jobs.Progress(key, job.Id, progress) |> ignore
              Task.FromResult() }
    logger.LogInformation("Summarizing document {DocumentId}: {Readable} readable pages, {Unreadable} unreadable",
                          box key.Document, pages.Readable.Length, pages.Unreadable.Length)
    try
        let! result = Summarize.summarizeWithInstruction capabilities maxChunkCharacters pages instruction job.Token
        if job.Token.IsCancellationRequested then
            jobs.Fail(key, job.Id, "provider_changed", providerChangedDetail, None) |> ignore
        else
            match result with
            | Ok validated ->
                let summary : StoredSummary =
                    { DocumentId = key.Document
                      Points = validated.Points
                      PagesCovered = pages.Readable |> List.map (fun page -> page.Number)
                      UnreadablePages = pages.Unreadable
                      OmittedPoints = validated.Omitted
                      GeneratedAt = DateTimeOffset.UtcNow
                      ServiceHost = serviceHost
                      Model = model }
                jobs.Complete(key, job.Id, summary) |> ignore
            | Error (Summarize.SummaryFailure.NotEnoughText omitted) ->
                jobs.Fail(key, job.Id, "not_enough_text", "The service returned no point with valid citations.", Some omitted) |> ignore
            | Error (Summarize.SummaryFailure.ServiceFailed error) ->
                jobs.Fail(key, job.Id, failureCode error, Summarize.failureDetail error, None) |> ignore
    with
    | :? OperationCanceledException when job.Token.IsCancellationRequested ->
        logger.LogInformation("Summary of document {DocumentId} ended by cancellation", box key.Document)
        jobs.Fail(key, job.Id, "provider_changed", providerChangedDetail, None) |> ignore
    | error ->
        logger.LogError("Summary of document {DocumentId} failed unexpectedly: {Error}", box key.Document, error.GetType().Name)
        jobs.Fail(key, job.Id, "service_failed", Summarize.failureDetail Summarize.ServiceError.UnusableOutput, None) |> ignore }

/// The request body when it is at most `limit` bytes, else None (an oversized body is never parsed).
let private readBoundedBody (context: HttpContext) (limit: int) : Task<ReadOnlyMemory<byte> option> = task {
    let buffer = Array.zeroCreate<byte> (limit + 1)
    let mutable total = 0
    let mutable finished = false
    while not finished && total < buffer.Length do
        let! read = context.Request.Body.ReadAsync(buffer.AsMemory(total), context.RequestAborted)
        if read = 0 then finished <- true else total <- total + read
    return if finished then Some (ReadOnlyMemory(buffer, 0, total)) else None }

/// Validation result for optional `selectedPages` on summary/regenerate POST bodies (F008 US2).
[<RequireQualifiedAccess>]
type private PageSelectionInput =
    | Omitted
    | Valid of int list
    | Invalid of reason: string

/// The request body as far as it is understood: anything missing, malformed, oversized or of
/// another type cannot confirm anything. Invalid instructions, invalid page selections, and
/// oversized bodies are rejected.
type private Body =
    { ConfirmSend: bool
      Instruction: string option
      InvalidInstruction: bool
      SelectedPages: PageSelectionInput }

let private emptyBody =
    { ConfirmSend = false
      Instruction = None
      InvalidInstruction = false
      SelectedPages = PageSelectionInput.Omitted }

let private parseSelectedPages (root: JsonElement) : PageSelectionInput =
    match root.TryGetProperty "selectedPages" with
    | false, _ -> PageSelectionInput.Omitted
    | true, value when value.ValueKind = JsonValueKind.Null -> PageSelectionInput.Omitted
    | true, value when value.ValueKind <> JsonValueKind.Array -> PageSelectionInput.Invalid "invalid_selection_format"
    | true, value ->
        let pages = ResizeArray<int>()
        let mutable formatError = false
        for element in value.EnumerateArray() do
            if not formatError then
                let mutable number = 0
                if element.ValueKind = JsonValueKind.Number && element.TryGetInt32(&number) then
                    pages.Add number
                else
                    formatError <- true
        // The contract checks the JSON shape, emptiness and the unique-page
        // count here, before the running-job, provider and association checks
        // (step 2); only the range against `document.PageCount` waits for
        // `PageSelection.validate` (step 4). Deduplication happens there.
        let raw = Seq.toList pages
        if formatError then
            PageSelectionInput.Invalid "invalid_selection_format"
        elif raw.IsEmpty then
            PageSelectionInput.Invalid "empty_selection"
        elif (raw |> List.distinct).Length > PageSelection.maximumPages then
            PageSelectionInput.Invalid "too_many_selected_pages"
        else
            PageSelectionInput.Valid raw

let private parseBody (root: JsonElement) : Body =
    let confirmSend =
        match root.TryGetProperty "confirmSend" with
        | true, flag -> flag.ValueKind = JsonValueKind.True
        | _ -> false
    let instruction, invalid =
        match root.TryGetProperty "instruction" with
        | false, _ -> None, false
        | true, value when value.ValueKind = JsonValueKind.String ->
            let text = value.GetString()
            if text.Length > SummaryInstruction.maximumCharacters then None, true
            else SummaryInstruction.normalize text, false
        | _ -> None, true
    { ConfirmSend = confirmSend
      Instruction = instruction
      InvalidInstruction = invalid
      SelectedPages = parseSelectedPages root }

let private readBody (context: HttpContext) : Task<Body> = task {
    match! readBoundedBody context 16384 with
    | None -> return { emptyBody with InvalidInstruction = true }
    | Some body ->
        try
            use document = JsonDocument.Parse body
            let root = document.RootElement
            return if root.ValueKind = JsonValueKind.Object then parseBody root else emptyBody
        with :? JsonException -> return emptyBody }

let private extractionProblem : Summarize.ExtractionError -> IResult = function
    | Summarize.ExtractionError.DocumentNotFound -> problem 404 "document_not_found" "Document not found" null
    | Summarize.ExtractionError.DocumentUnavailable ->
        problem 503 "document_unavailable" "The document's stored file is missing, unreadable or not the recorded size."
            "Its library record and associations are unchanged."
    | Summarize.ExtractionError.TooManyPages ->
        problem 422 "too_many_pages" "The document has too many pages"
            $"Only documents of up to {PdfText.maximumPages} pages can be summarized."

let private readabilityProblem : NoTextReason -> IResult = function
    | NoReadableText ->
        problem 422 "no_text" "The document has no readable text"
            "No page has a text layer, so there is nothing to summarize. Nothing was sent."
    | NotEnoughText ->
        problem 422 "not_enough_text" "The document has too little text"
            "The readable text is too short to summarize. Nothing was sent."

let private invalidPageSelection (reason: string) : IResult =
    let detail =
        match reason with
        | "empty_selection" -> "Selecione ao menos uma página para resumir. Nada foi enviado."
        | "too_many_selected_pages" -> $"Selecione no máximo {PageSelection.maximumPages} páginas por resumo. Nada foi enviado."
        | "page_out_of_range" -> "A seleção contém páginas fora do intervalo deste documento. Nada foi enviado."
        | _ -> "Formato inválido para as páginas selecionadas. Nada foi enviado."
    Results.Problem(
        statusCode = Nullable 400,
        title = "Invalid page selection",
        detail = detail,
        extensions = dict [ "code", box "invalid_page_selection"; "reason", box reason ])

let private confirmationRequired (status: SummaryProviderStatus) (selectedPageCount: int option) : IResult =
    let extensions =
        match selectedPageCount with
        | Some count ->
            dict [ "code", box "confirmation_required"
                   "providerLabel", box status.Label
                   "serviceHost", box status.Host
                   "model", box status.Model
                   "selectedPageCount", box count ]
        | None ->
            dict [ "code", box "confirmation_required"
                   "providerLabel", box status.Label
                   "serviceHost", box status.Host
                   "model", box status.Model ]
    Results.Problem(
        statusCode = Nullable 409,
        title = "Confirmation needed",
        detail = $"Document text and any optional instruction will be sent to {status.Label} ({status.Host}) using model {status.Model}. Nothing was sent.",
        extensions = extensions)

let private notConfigured () =
    problem 503 "summary_not_configured" "Summary service not configured"
        "Configure a summary provider before summarizing documents. Nothing was sent."

let private defaultChunkCharacters = 12_000

let private serviceClient (injected: HttpMessageHandler) (real: unit -> HttpMessageHandler) =
    match injected with
    | null -> new HttpClient(real (), true)
    | handler -> new HttpClient(handler, false)

/// The answer to a `Start`: the new job's state (202), or the one that already exists (200).
let startAnswer regenerate (jobs: SummaryJobs) (key: SummaryKey) (outcome: StartOutcome) : IResult =
    match outcome with
    | Started | AlreadyRunning | AlreadyFinished ->
        let status = if outcome = Started then 202 else 200
        stateResult status (jobs.State(key, includeReplacement = regenerate) |> Option.defaultValue (JobState.Running None))
    | NotAssociated -> problem 404 "not_found" "Association not found" null
    | NoSavedSummary -> problem 404 "no_summary" "No saved summary to replace" null
    | StartOutcome.Cancelled -> problem 409 "cancelled" "Replacement cancelled" "The saved summary is unchanged."

let private replacementConfirmation (jobs: SummaryJobs) (key: SummaryKey) (admission: System.Threading.CancellationToken) (answer: IResult) =
    jobs.Locked(fun () ->
        if admission.IsCancellationRequested then startAnswer true jobs key StartOutcome.Cancelled
        elif not (jobs.Capabilities.AssociationExists key) then startAnswer true jobs key NotAssociated
        else
            match jobs.State key with
            | Some (JobState.Running _ as state) -> stateResult 200 state
            | _ -> answer)

let private summarizeWithProvider regenerate (admission: System.Threading.CancellationToken) (context: HttpContext) (vault: SummaryProviderAccess.Vault) (jobs: SummaryJobs) (body: Body) projectId documentId (pages: ReadablePages) : Task<IResult> = task {
    let logger = summaryLogger context
    let injected = context.RequestServices.GetService<HttpMessageHandler>()
    let stopping = context.RequestServices.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>().ApplicationStopping
    let key = { Project = projectId; Document = documentId }
    let source = System.Threading.CancellationTokenSource.CreateLinkedTokenSource stopping
    let mutable handedOver = false
    try
        let! prepared = SummaryProviderAccess.prepareSend vault regenerate body.ConfirmSend source.Token
        if admission.IsCancellationRequested then
            match prepared with
            | SummaryProviderAccess.SendPreparation.Prepared (_, run) -> (run :> IDisposable).Dispose()
            | _ -> ()
            return startAnswer regenerate jobs key StartOutcome.Cancelled
        else
            match prepared with
            | SummaryProviderAccess.SendPreparation.NotConfigured ->
                return if regenerate then replacementConfirmation jobs key admission (notConfigured ()) else notConfigured ()
            | SummaryProviderAccess.SendPreparation.AwaitingConfirmation status ->
                logger.LogInformation("Summary needs confirmation for {Host}, model {Model}", status.Host, status.Model)
                let selectedPageCount =
                    match body.SelectedPages with
                    | PageSelectionInput.Valid _ -> Some pages.Readable.Length
                    | _ -> None
                let answer = confirmationRequired status selectedPageCount
                return if regenerate then replacementConfirmation jobs key admission answer else answer
            | SummaryProviderAccess.SendPreparation.Prepared (config, run) ->
                let settings : ChatCompletions.Settings =
                    { Endpoint = config.Endpoint
                      Model = config.Model
                      ApiKey = config.ApiKey
                      Temperature = None
                      MaxOutputTokens = None }
                let work (job: JobHandle) : Task<unit> = task {
                    use _ = run
                    use client = serviceClient injected (fun () -> ChatCompletions.createHandler config.Endpoint)
                    do! runJob logger jobs key job defaultChunkCharacters (ChatCompletions.complete logger client settings) config.Endpoint.Host config.Model pages body.Instruction }
                match jobs.StartWith(key, source, run.Token, work, regenerate = regenerate, admission = admission) with
                | Started ->
                    handedOver <- true
                    return startAnswer regenerate jobs key Started
                | refused ->
                    (run :> IDisposable).Dispose()
                    return startAnswer regenerate jobs key refused
    finally
        if not handedOver then source.Dispose() }

let private mapBackground (app: WebApplication) (jobs: SummaryJobs) (listStored: unit -> SummaryKey list) =
    let path = "/api/projects/{projectId:guid}/documents/{documentId:guid}/summary"
    app.MapGet(path, Func<Guid, Guid, IResult>(fun projectId documentId ->
        match jobs.State({ Project = projectId; Document = documentId }, includeReplacement = false) with
        | Some state -> stateResult 200 state
        | None -> problem 404 "no_summary" "No summary" "Nothing is running, finished or failed for this document in this project.")) |> ignore
    app.MapGet(path + "/regenerate", Func<Guid, Guid, IResult>(fun projectId documentId ->
        match jobs.State { Project = projectId; Document = documentId } with
        | Some state -> stateResult 200 state
        | None -> problem 404 "no_summary" "No summary" null)) |> ignore
    app.MapDelete(path, Func<Guid, Guid, IResult>(fun projectId documentId ->
        jobs.Stop { Project = projectId; Document = documentId }
        Results.NoContent())) |> ignore
    app.MapPost(path + "/cancel", Func<Guid, Guid, IResult>(fun projectId documentId ->
        jobs.Cancel { Project = projectId; Document = documentId }
        Results.NoContent())) |> ignore
    app.MapGet(path + "/saved", Func<Guid, Guid, IResult>(fun projectId documentId ->
        jobs.Locked(fun () ->
            match jobs.Capabilities.Find { Project = projectId; Document = documentId } with
            | Some summary -> stateResult 200 (JobState.Finished summary)
            | None -> problem 404 "no_summary" "No saved summary" null))) |> ignore
    app.MapGet("/api/summaries", Func<IResult>(fun () ->
        let statusName (status: SummaryStatus) =
            match status with
            | SummaryStatus.Running -> "running"
            | SummaryStatus.Finished -> "finished"
            | SummaryStatus.Failed -> "failed"
        let entries =
            jobs.Snapshot listStored
            |> List.map (fun (key, status) -> {| projectId = key.Project; documentId = key.Document; status = statusName status |})
        Results.Json entries)) |> ignore

let map (app: WebApplication) (configuration: WorkspaceConfiguration) (vault: SummaryProviderAccess.Vault) (jobs: SummaryJobs) =
    let directory = configuration.DataDirectory
    mapBackground app jobs (fun () -> SummaryRepository.listKeys directory)
    (app :> IApplicationBuilder).Properties["LexScholar.SummaryJobs"] <- box jobs
    let extractAndSummarize regenerate directory (admission: System.Threading.CancellationToken) (preparation: System.Threading.CancellationToken) (context: HttpContext) (vault: SummaryProviderAccess.Vault) (jobs: SummaryJobs) (body: Body) projectId documentId (selectedPagesOpt: int list option) = task {
        let! extracted = task {
            try
                match selectedPagesOpt with
                | None ->
                    let extract =
                        let capability = context.RequestServices.GetService<PageExtraction>()
                        if isNull (box capability) then PdfText.extractPages directory else capability.Extract
                    return! extract documentId preparation
                | Some validPages ->
                    return! PdfText.extractSelectedPages directory documentId validPages preparation
            with :? OperationCanceledException when admission.IsCancellationRequested ->
                return Error Summarize.ExtractionError.DocumentNotFound }
        let key = { Project = projectId; Document = documentId }
        match extracted with
        | _ when admission.IsCancellationRequested -> return startAnswer regenerate jobs key StartOutcome.Cancelled
        | Error error -> return extractionProblem error
        | Ok pages ->
            match Summaries.readability pages with
            | Error failure -> return readabilityProblem failure
            | Ok readable ->
                return! summarizeWithProvider regenerate admission context vault jobs body projectId documentId readable }

    let resolveTargetSelection directory projectId documentId (selection: PageSelectionInput) : Result<int list option, IResult> =
        match associatedDocument directory projectId documentId with
        | None ->
            if LibraryRepository.list directory |> List.exists (fun document -> document.Id = documentId) then
                Error (problem 404 "not_found" "Association not found" null)
            else
                Error (problem 404 "document_not_found" "Document not found" null)
        | Some doc ->
            match selection with
            | PageSelectionInput.Omitted -> Ok None
            | PageSelectionInput.Valid pages ->
                match PageSelection.validate doc.PageCount pages with
                | Ok valid -> Ok (Some valid)
                | Error (PageSelectionError.PageOutOfRange _) -> Error (invalidPageSelection "page_out_of_range")
                | Error (PageSelectionError.TooManySelectedPages _) -> Error (invalidPageSelection "too_many_selected_pages")
                | Error PageSelectionError.EmptySelection -> Error (invalidPageSelection "empty_selection")
                | Error PageSelectionError.InvalidSyntax -> Error (invalidPageSelection "invalid_selection_format")
            | PageSelectionInput.Invalid reason -> Error (invalidPageSelection reason)

    let handleAuthorizedRequest regenerate directory (admission: System.Threading.CancellationToken) (preparation: System.Threading.CancellationToken) (context: HttpContext) (vault: SummaryProviderAccess.Vault) (jobs: SummaryJobs) (body: Body) projectId documentId = task {
        let key = { Project = projectId; Document = documentId }
        let! status = SummaryProviderAccess.getStatus vault
        if admission.IsCancellationRequested then
            return startAnswer regenerate jobs key StartOutcome.Cancelled
        elif status.IsNone then
            return notConfigured ()
        else
            match resolveTargetSelection directory projectId documentId body.SelectedPages with
            | Error errResult -> return errResult
            | Ok selectedPagesOpt ->
                return! extractAndSummarize regenerate directory admission preparation context vault jobs body projectId documentId selectedPagesOpt }

    let mapRequest regenerate path =
      app.MapPost(path,
                Func<Guid, Guid, HttpContext, Task<IResult>>(fun projectId documentId context -> task {
        let key = { Project = projectId; Document = documentId }
        let admission, lease = jobs.Prepare key
        use _ = lease
        use preparation = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, admission)
        let! body = readBody context
        let existing =
            match jobs.State(key, includeReplacement = regenerate) with
            | Some (JobState.Running _ as state) when not (notAssociated directory projectId documentId) -> Some state
            | Some (JobState.Finished _ as state) when not regenerate && not (notAssociated directory projectId documentId) -> Some state
            | _ -> None
        if body.InvalidInstruction then
            return problem 400 "invalid_instruction" "Invalid instruction" "Use an optional instruction of at most 2000 characters. Nothing was sent."
        else
            match body.SelectedPages, existing with
            | PageSelectionInput.Invalid reason, _ -> return invalidPageSelection reason
            | _, Some state -> return stateResult 200 state
            | _, None when admission.IsCancellationRequested -> return startAnswer regenerate jobs key StartOutcome.Cancelled
            | _, None ->
                return! handleAuthorizedRequest regenerate directory admission preparation.Token context vault jobs body projectId documentId })) |> ignore
    let path = "/api/projects/{projectId:guid}/documents/{documentId:guid}/summary"
    mapRequest false path
    mapRequest true (path + "/regenerate")
