/// Local SQLite FTS5 retrieval and background reindexing endpoints (F008 US1).
module LexScholar.Server.RetrievalEndpoints

open System
open System.Globalization
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure

[<Literal>]
let private maxReindexBodyBytes = 4096

/// Isolated test seam matching SummaryEndpoints.PageExtraction for deterministic indexing/race tests.
type IndexExtraction = delegate of string * Guid * CancellationToken -> Task<Result<PageText list, IndexExtractionError>>

let private problem (status: int) (code: string) (title: string) (reason: string option) : IResult =
    let extensions =
        match reason with
        | Some r -> dict [ "code", box code; "reason", box r ]
        | None -> dict [ "code", box code ]
    Results.Problem(statusCode = Nullable(status), title = title, extensions = extensions)

let private coverageDto (coverage: ScopeIndexCoverage) =
    {| totalDocuments = coverage.TotalDocuments
       indexedDocuments = coverage.IndexedDocuments
       pendingDocuments = coverage.PendingDocuments
       failedDocuments = coverage.FailedDocuments
       unreadablePages = coverage.UnreadablePages
       documentsWithUnreadablePages = coverage.DocumentsWithUnreadablePages
       fullyUnreadableDocuments = coverage.FullyUnreadableDocuments |}

let private parseGuidParam (query: IQueryCollection) (name: string) =
    if not (query.ContainsKey name) then
        None
    else
        let raw = string query[name]
        match Guid.TryParse(raw) with
        | true, id when id <> Guid.Empty -> Some id
        | _ -> None

let private parseScope (query: IQueryCollection) =
    let scopeRaw =
        if query.ContainsKey "scope" then
            (string query["scope"]).Trim()
        else
            "library"
    let scopeName = if String.IsNullOrEmpty scopeRaw then "library" else scopeRaw.ToLowerInvariant()
    match scopeName with
    | "library" -> Ok (RetrievalScope.Library, "library", None, None)
    | "project" ->
        match parseGuidParam query "projectId" with
        | Some projectId -> Ok (RetrievalScope.Project projectId, "project", Some projectId, None)
        | None -> Error (problem 400 "invalid_scope" "Informe um identificador de projeto válido." None)
    | "document" ->
        match parseGuidParam query "documentId" with
        | Some documentId -> Ok (RetrievalScope.Document documentId, "document", None, Some documentId)
        | None -> Error (problem 400 "invalid_scope" "Informe um identificador de documento válido." None)
    | _ -> Error (problem 400 "invalid_scope" "Escopo de busca inválido. Use library, project ou document." None)

let private parseOptionalInt (query: IQueryCollection) (name: string) =
    if not (query.ContainsKey name) then
        Ok None
    else
        let raw = (string query[name]).Trim()
        if String.IsNullOrEmpty raw then
            Ok None
        else
            match Int32.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture) with
            | true, value -> Ok (Some value)
            | false, _ -> Error ()

let private mapQueryError =
    function
    | QueryError.EmptyQuery -> problem 400 "invalid_query" "Informe um termo de busca." (Some "empty_query")
    | QueryError.QueryTooLong _ -> problem 400 "invalid_query" "A consulta excede o limite máximo de 500 caracteres." (Some "query_too_long")
    | QueryError.NoSearchableTerms -> problem 400 "invalid_query" "A consulta precisa conter ao menos uma palavra ou número." (Some "no_searchable_terms")
    | QueryError.TooManyClauses _ -> problem 400 "invalid_query" "A consulta excede o limite máximo de 20 termos." (Some "too_many_clauses")

let private mapRetrievalError =
    function
    | RetrievalError.InvalidQuery err -> mapQueryError err
    | RetrievalError.InvalidPagination -> problem 400 "invalid_pagination" "Parâmetros de paginação inválidos." None
    | RetrievalError.ProjectNotFound -> problem 404 "project_not_found" "Projeto não encontrado." None
    | RetrievalError.DocumentNotFound -> problem 404 "document_not_found" "Documento não encontrado." None

let private readBoundedText (request: HttpRequest) (maxBytes: int) =
    task {
        use buffer = new MemoryStream()
        let chunk = Array.zeroCreate<byte> 1024
        let mutable total = 0
        let mutable exceeded = false
        let mutable finished = false
        while not finished && not exceeded do
            let! read = request.Body.ReadAsync(chunk, 0, chunk.Length, request.HttpContext.RequestAborted)
            if read = 0 then
                finished <- true
            else
                total <- total + read
                if total > maxBytes then
                    exceeded <- true
                else
                    buffer.Write(chunk, 0, read)
        if exceeded then
            return Error ()
        else
            return Ok (Encoding.UTF8.GetString(buffer.ToArray()))
    }

let private parseReindexRequest (request: HttpRequest) =
    task {
        match! readBoundedText request maxReindexBodyBytes with
        | Error () -> return Error ()
        | Ok bodyText ->
            if String.IsNullOrWhiteSpace bodyText then
                return Ok None
            else
                try
                    use doc = JsonDocument.Parse(bodyText)
                    let root = doc.RootElement
                    if root.ValueKind <> JsonValueKind.Object then
                        return Error ()
                    else
                        let mutable prop = Unchecked.defaultof<JsonElement>
                        if not (root.TryGetProperty("documentId", &prop)) || prop.ValueKind = JsonValueKind.Null then
                            return Ok None
                        elif prop.ValueKind <> JsonValueKind.String then
                            return Error ()
                        else
                            match Guid.TryParse(prop.GetString()) with
                            | true, id when id <> Guid.Empty -> return Ok (Some id)
                            | _ -> return Error ()
                with :? JsonException ->
                    return Error ()
    }

let map (app: WebApplication) (directory: string) (coordination: LibraryCoordination) (indexer: RetrievalIndexer) =
    let store = RetrievalRepository.storeFor directory

    app.MapGet("/api/retrieval/search", Func<HttpRequest, IResult>(fun request ->
        match parseScope request.Query with
        | Error err -> err
        | Ok (scope, scopeName, projectId, documentId) ->
            match parseOptionalInt request.Query "limit", parseOptionalInt request.Query "offset" with
            | Error (), _ | _, Error () ->
                problem 400 "invalid_pagination" "Parâmetros de paginação inválidos." None
            | Ok limit, Ok offset ->
                let rawQuery = if request.Query.ContainsKey "q" then string request.Query["q"] else ""
                match Retrieval.search store scope rawQuery limit offset with
                | Error err -> mapRetrievalError err
                | Ok page ->
                    Results.Ok
                        {| query = rawQuery.Trim()
                           scope = scopeName
                           projectId = projectId |> Option.map (fun id -> id.ToString("D")) |> Option.defaultValue null
                           documentId = documentId |> Option.map (fun id -> id.ToString("D")) |> Option.defaultValue null
                           totalHits = page.TotalHits
                           limit = page.Limit
                           offset = page.Offset
                           hits =
                               page.Hits
                               |> List.map (fun hit ->
                                   let contentUrl = $"/api/documents/{hit.DocumentId:D}/content"
                                   {| documentId = hit.DocumentId
                                      originalFileName = hit.OriginalFileName
                                      pageCount = hit.PageCount
                                      pageNumber = hit.PageNumber
                                      contentUrl = contentUrl
                                      pageUrl = $"{contentUrl}#page={hit.PageNumber}"
                                      score = hit.Score
                                      snippet =
                                          hit.Snippet
                                          |> List.map (fun seg -> {| text = seg.Text; isMatch = seg.IsMatch |}) |})
                           coverage = coverageDto page.Coverage |}))
    |> ignore

    app.MapGet("/api/retrieval/status", Func<HttpRequest, IResult>(fun request ->
        match parseScope request.Query with
        | Error err -> err
        | Ok (scope, scopeName, projectId, documentId) ->
            match Retrieval.scopeCoverage store scope with
            | Error err -> mapRetrievalError err
            | Ok coverage ->
                Results.Ok
                    {| scope = scopeName
                       projectId = projectId |> Option.map (fun id -> id.ToString("D")) |> Option.defaultValue null
                       documentId = documentId |> Option.map (fun id -> id.ToString("D")) |> Option.defaultValue null
                       coverage = coverageDto coverage |}))
    |> ignore

    app.MapGet("/api/documents/{documentId:guid}/index", Func<Guid, IResult>(fun documentId ->
        match Retrieval.documentIndex store documentId with
        | Error err -> mapRetrievalError err
        | Ok info ->
            let statusText, errorCode =
                match info.Status with
                | IndexStatus.Pending -> "pending", null
                | IndexStatus.Indexed -> "indexed", null
                | IndexStatus.Failed code -> "failed", code
            Results.Ok
                {| documentId = info.DocumentId
                   status = statusText
                   errorCode = errorCode
                   totalPages = info.TotalPages
                   indexedPages = info.IndexedPages
                   readablePages = info.ReadablePages
                   unreadablePages = info.UnreadablePages
                   unreadablePageNumbers = info.UnreadablePageNumbers
                   updatedUtc = info.UpdatedUtc |> Option.map box |> Option.defaultValue null |}))
    |> ignore

    app.MapPost("/api/retrieval/reindex", Func<HttpRequest, Task<IResult>>(fun request -> task {
        match! parseReindexRequest request with
        | Error () -> return problem 400 "invalid_request" "Solicitação de reindexação inválida." None
        | Ok (Some documentId) ->
            if not (store.DocumentExists documentId) then
                return problem 404 "document_not_found" "Documento não encontrado." None
            else
                let targets = RetrievalRepository.listReindexable directory (Some documentId)
                for id in targets do
                    RetrievalRepository.markPending coordination directory id
                let enqueued = indexer.EnqueueMany targets
                return Results.Accepted(value = {| enqueued = enqueued |})
        | Ok None ->
            let targets = RetrievalRepository.listReindexable directory None
            for id in targets do
                RetrievalRepository.markPending coordination directory id
            let enqueued = indexer.EnqueueMany targets
            return Results.Accepted(value = {| enqueued = enqueued |}) }))
    |> ignore
