/// HTTP routes for project notes (F010): CRUD over
/// `/api/projects/{projectId:guid}/notes`, with a 256 KiB body cap,
/// `Cache-Control: no-store` on every response, and mutation coordination
/// on writes. Note titles, bodies, and citation labels are never logged.
module LexScholar.Server.NotebookEndpoints

open System
open System.IO
open System.Text.Json
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure

let private maximumBodyBytes = LexScholar.Domain.Notebook.maximumRequestBodyBytes

type private ParsedInput =
    { Title: string
      Body: string
      Citations: CitationInput list }

let private reasonOf (error: NoteValidationError) : string =
    match error with
    | NoteValidationError.MissingTitle -> "missing_title"
    | NoteValidationError.TitleTooLong -> "title_too_long"
    | NoteValidationError.BodyTooLong -> "body_too_long"
    | NoteValidationError.TooManyCitations -> "too_many_citations"
    | NoteValidationError.DuplicateCitation -> "duplicate_citation"
    | NoteValidationError.InvalidCitationDocument -> "invalid_citation_document"
    | NoteValidationError.InvalidCitationPage -> "invalid_citation_page"
    | NoteValidationError.CitationLabelTooLong -> "citation_label_too_long"
    | NoteValidationError.CitationDocumentNotInProject -> "citation_document_not_in_project"
    | NoteValidationError.CitationPageOutOfRange -> "citation_page_out_of_range"
    | NoteValidationError.InvalidRequest -> "invalid_request"
    | NoteValidationError.RequestTooLarge -> "request_too_large"

let private problem (status: int) (code: string) (title: string) (reason: string option) : IResult =
    let extensions =
        match reason with
        | Some value -> dict [ "code", box code; "reason", box value ]
        | None -> dict [ "code", box code ]
    Results.Problem(statusCode = Nullable(status), title = title, extensions = extensions)

let private invalidNote (error: NoteValidationError) : IResult =
    problem 400 "invalid_note" "The note is invalid." (Some (reasonOf error))

let private mapError (error: LexScholar.Application.Notebook.NotebookError) : IResult =
    match error with
    | LexScholar.Application.Notebook.NotebookError.ProjectNotFound ->
        problem 404 "project_not_found" "Project not found." None
    | LexScholar.Application.Notebook.NotebookError.NoteNotFound ->
        problem 404 "note_not_found" "Note not found." None
    | LexScholar.Application.Notebook.NotebookError.InvalidNote validation ->
        invalidNote validation

let private statusText (status: CitationStatus) : string =
    match status with
    | CitationStatus.Available -> "available"
    | CitationStatus.Unassociated -> "unassociated"
    | CitationStatus.DocumentDeleted -> "document_deleted"

let private citationDto (citation: ResolvedNoteCitation) =
    {| documentId = citation.DocumentId
       documentFileName = citation.DocumentFileName
       pageNumber = citation.PageNumber
       label = match citation.Label with | Some value -> value | None -> null
       status = statusText citation.Status
       contentUrl = match citation.ContentUrl with | Some value -> value | None -> null |}

let private noteDto (note: ProjectNote) =
    {| id = note.Id
       projectId = note.ProjectId
       title = note.Title
       body = note.Body
       createdUtc = note.CreatedUtc
       updatedUtc = note.UpdatedUtc
       citations = note.Citations |> List.map citationDto |}

let private noStore (context: HttpContext) =
    context.Response.Headers.CacheControl <- "no-store"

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

/// Parses a create/update payload. Wrong JSON types are `invalid_request`;
/// unparseable document ids and non-integer pages become sentinels
/// (`Guid.Empty` / `0`) so the domain validation in the workflow reports
/// them in its own precedence order. Client-supplied `documentFileName`,
/// `status`, and `contentUrl` fields are simply never read.
let private parseInput (bytes: byte array) : Result<ParsedInput, NoteValidationError> =
    try
        use document = JsonDocument.Parse(bytes)
        let root = document.RootElement
        if root.ValueKind <> JsonValueKind.Object then
            Error NoteValidationError.InvalidRequest
        else
            let property (name: string) (element: JsonElement) =
                let mutable value = Unchecked.defaultof<JsonElement>
                if element.TryGetProperty(name, &value) then Some value else None

            let readTitle () : Result<string, NoteValidationError> =
                match property "title" root with
                | None -> Ok null
                | Some value when value.ValueKind = JsonValueKind.Null -> Ok null
                | Some value when value.ValueKind = JsonValueKind.String -> Ok (value.GetString())
                | Some _ -> Error NoteValidationError.InvalidRequest

            let readBody () : Result<string, NoteValidationError> =
                match property "body" root with
                | None -> Ok ""
                | Some value when value.ValueKind = JsonValueKind.Null -> Ok ""
                | Some value when value.ValueKind = JsonValueKind.String -> Ok (value.GetString())
                | Some _ -> Error NoteValidationError.InvalidRequest

            let documentIdOf (element: JsonElement) : Guid =
                match property "documentId" element with
                | Some value when value.ValueKind = JsonValueKind.String ->
                    match Guid.TryParse(value.GetString()) with
                    | true, parsed -> parsed
                    | false, _ -> Guid.Empty
                | _ -> Guid.Empty

            let pageNumberOf (element: JsonElement) : int =
                match property "pageNumber" element with
                | Some value when value.ValueKind = JsonValueKind.Number ->
                    match value.TryGetInt32() with
                    | true, parsed -> parsed
                    | false, _ -> 0
                | _ -> 0

            let labelOf (element: JsonElement) : Result<string option, NoteValidationError> =
                match property "label" element with
                | None -> Ok None
                | Some value when value.ValueKind = JsonValueKind.Null -> Ok None
                | Some value when value.ValueKind = JsonValueKind.String -> Ok (Some (value.GetString()))
                | Some _ -> Error NoteValidationError.InvalidRequest

            let readCitations () : Result<CitationInput list, NoteValidationError> =
                match property "citations" root with
                | None -> Ok []
                | Some value when value.ValueKind = JsonValueKind.Null -> Ok []
                | Some value when value.ValueKind = JsonValueKind.Array ->
                    let rec build (remaining: JsonElement list) builtRev =
                        match remaining with
                        | [] -> Ok (List.rev builtRev)
                        | element :: rest ->
                            if element.ValueKind <> JsonValueKind.Object then
                                Error NoteValidationError.InvalidRequest
                            else
                                match labelOf element with
                                | Error err -> Error err
                                | Ok label ->
                                    build
                                        rest
                                        ({ DocumentId = documentIdOf element
                                           PageNumber = pageNumberOf element
                                           Label = label } :: builtRev)

                    build [ for element in value.EnumerateArray() -> element ] []
                | Some _ -> Error NoteValidationError.InvalidRequest

            match readTitle (), readBody (), readCitations () with
            | Ok title, Ok body, Ok citations -> Ok { Title = title; Body = body; Citations = citations }
            | Error err, _, _
            | _, Error err, _
            | _, _, Error err -> Error err
    with :? JsonException ->
        Error NoteValidationError.InvalidRequest

let map (app: WebApplication) (directory: string) (coordination: LibraryCoordination) =
    let store = ProjectNoteRepository.storeFor directory

    app.MapGet("/api/projects/{projectId:guid}/notes", Func<Guid, HttpContext, IResult>(fun projectId context ->
        noStore context
        match LexScholar.Application.Notebook.list store projectId with
        | Error err -> mapError err
        | Ok notes -> Results.Ok({| notes = notes |> List.map noteDto |}))) |> ignore

    app.MapGet("/api/projects/{projectId:guid}/notes/{noteId:guid}", Func<Guid, Guid, HttpContext, IResult>(fun projectId noteId context ->
        noStore context
        match LexScholar.Application.Notebook.get store projectId noteId with
        | Error err -> mapError err
        | Ok note -> Results.Ok(noteDto note))) |> ignore

    app.MapPost("/api/projects/{projectId:guid}/notes", Func<Guid, HttpContext, Task<IResult>>(fun projectId context -> task {
        noStore context
        match! readBoundedBody context with
        | None -> return invalidNote NoteValidationError.RequestTooLarge
        | Some bytes ->
            match parseInput bytes with
            | Error err -> return invalidNote err
            | Ok input ->
                return
                    match coordination.Mutation(fun () ->
                        LexScholar.Application.Notebook.create store projectId (Guid.NewGuid()) DateTimeOffset.UtcNow input.Title input.Body input.Citations) with
                    | Error err -> mapError err
                    | Ok note -> Results.Created($"/api/projects/{projectId:D}/notes/{note.Id:D}", noteDto note) })) |> ignore

    app.MapPut("/api/projects/{projectId:guid}/notes/{noteId:guid}", Func<Guid, Guid, HttpContext, Task<IResult>>(fun projectId noteId context -> task {
        noStore context
        match! readBoundedBody context with
        | None -> return invalidNote NoteValidationError.RequestTooLarge
        | Some bytes ->
            match parseInput bytes with
            | Error err -> return invalidNote err
            | Ok input ->
                return
                    match coordination.Mutation(fun () ->
                        LexScholar.Application.Notebook.update store projectId noteId DateTimeOffset.UtcNow input.Title input.Body input.Citations) with
                    | Error err -> mapError err
                    | Ok note -> Results.Ok(noteDto note) })) |> ignore

    app.MapDelete("/api/projects/{projectId:guid}/notes/{noteId:guid}", Func<Guid, Guid, HttpContext, IResult>(fun projectId noteId context ->
        noStore context
        match coordination.Mutation(fun () -> LexScholar.Application.Notebook.delete store projectId noteId) with
        | Error err -> mapError err
        | Ok () -> Results.NoContent())) |> ignore
