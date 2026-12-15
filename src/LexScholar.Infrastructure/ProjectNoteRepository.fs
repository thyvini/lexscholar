/// SQLite persistence for project notes (F010 T003): the `ProjectNotes` table,
/// a fail-closed `version: 1` JSON codec for stored citations, and the
/// `LexScholar.Application.Notebook.Store` capability record. Notes carry no
/// foreign key to library documents, so a cited PDF can be removed from a
/// project or deleted from the library without touching the note row.
module LexScholar.Infrastructure.ProjectNoteRepository

open System
open System.IO
open System.Text
open System.Text.Json
open Microsoft.EntityFrameworkCore
open LexScholar.Application
open LexScholar.Domain

let private citationsVersion = 1

let private invalidCitations () : 'a =
    raise (InvalidDataException("The stored note citations have a version or shape this build does not support."))

/// Serializes stored citations as the `{"version":1,"citations":[...]}` envelope.
let serializeCitations (citations: StoredNoteCitation list) : string =
    use stream = new MemoryStream()
    use writer = new Utf8JsonWriter(stream)

    writer.WriteStartObject()
    writer.WriteNumber("version", citationsVersion)
    writer.WritePropertyName("citations")
    writer.WriteStartArray()

    for citation in citations do
        writer.WriteStartObject()
        writer.WriteString("documentId", citation.DocumentId.ToString("D"))
        writer.WriteString("documentFileName", citation.DocumentFileName)
        writer.WriteNumber("pageNumber", citation.PageNumber)

        match citation.Label with
        | Some label -> writer.WriteString("label", label)
        | None -> writer.WriteNull("label")

        writer.WriteEndObject()

    writer.WriteEndArray()
    writer.WriteEndObject()
    writer.Flush()
    Encoding.UTF8.GetString(stream.ToArray())

let private requiredString (element: JsonElement) (name: string) : string =
    match element.TryGetProperty(name) with
    | true, value when value.ValueKind = JsonValueKind.String -> value.GetString()
    | _ -> invalidCitations ()

let private citationOf (element: JsonElement) : StoredNoteCitation =
    if element.ValueKind <> JsonValueKind.Object then
        invalidCitations ()

    let documentIdText = requiredString element "documentId"

    let documentId =
        match Guid.TryParseExact(documentIdText, "D") with
        | true, parsed when parsed <> Guid.Empty -> parsed
        | _ -> invalidCitations ()

    let documentFileName = requiredString element "documentFileName"

    if String.IsNullOrWhiteSpace(documentFileName) then
        invalidCitations ()

    let pageNumber =
        match element.TryGetProperty("pageNumber") with
        | true, value when value.ValueKind = JsonValueKind.Number ->
            match value.TryGetInt32() with
            | true, page when page >= 1 -> page
            | _ -> invalidCitations ()
        | _ -> invalidCitations ()

    let label =
        match element.TryGetProperty("label") with
        | false, _ -> None
        | true, value when value.ValueKind = JsonValueKind.Null -> None
        | true, value when value.ValueKind = JsonValueKind.String ->
            let text = value.GetString()
            if String.IsNullOrWhiteSpace(text) then None else Some text
        | _ -> invalidCitations ()

    { DocumentId = documentId
      DocumentFileName = documentFileName
      PageNumber = pageNumber
      Label = label }

/// Reads the `version: 1` citations envelope. Unknown versions and malformed
/// payloads fail closed with `InvalidDataException` rather than being guessed at.
let deserializeCitations (content: string) : StoredNoteCitation list =
    let document =
        try
            JsonDocument.Parse(content)
        with :? JsonException as error ->
            raise (InvalidDataException("The stored note citations are not valid JSON.", error))

    use document = document
    let root = document.RootElement

    if root.ValueKind <> JsonValueKind.Object then
        invalidCitations ()

    let versionIsSupported =
        match root.TryGetProperty("version") with
        | true, value when value.ValueKind = JsonValueKind.Number ->
            match value.TryGetInt32() with
            | true, version -> version = citationsVersion
            | false, _ -> false
        | _ -> false

    if not versionIsSupported then
        invalidCitations ()

    match root.TryGetProperty("citations") with
    | true, citations when citations.ValueKind = JsonValueKind.Array && citations.GetArrayLength() <= LexScholar.Domain.Notebook.maximumCitations ->
        [ for citation in citations.EnumerateArray() -> citationOf citation ]
    | _ -> invalidCitations ()

let private domain (row: ProjectNoteRow) : Notebook.StoredProjectNote =
    { Id = row.Id
      ProjectId = row.ProjectId
      Title = row.Title
      Body = row.Body
      Citations = deserializeCitations row.Citations
      CreatedUtc = row.CreatedUtc
      UpdatedUtc = row.UpdatedUtc }

let private rowOf (note: Notebook.StoredProjectNote) : ProjectNoteRow =
    ProjectNoteRow(
        Id = note.Id,
        ProjectId = note.ProjectId,
        Title = note.Title,
        Body = note.Body,
        Citations = serializeCitations note.Citations,
        CreatedUtc = note.CreatedUtc,
        UpdatedUtc = note.UpdatedUtc)

let private rowsOf (db: WorkspaceDb) (projectId: Guid) =
    query {
        for row in db.Set<ProjectNoteRow>() do
        where (row.ProjectId = projectId)
        select row
    }

/// Notes of one project, `UpdatedUtc` descending then `Id` ascending.
let listByProject (dataDirectory: string) (projectId: Guid) : Notebook.StoredProjectNote list =
    use db = WorkspaceDb.create dataDirectory

    rowsOf db projectId
    |> Seq.map domain
    |> Seq.toList
    |> List.sortWith (fun a b ->
        let byUpdated = compare b.UpdatedUtc a.UpdatedUtc
        if byUpdated <> 0 then byUpdated else compare a.Id b.Id)

let find (dataDirectory: string) (projectId: Guid) (noteId: Guid) : Notebook.StoredProjectNote option =
    use db = WorkspaceDb.create dataDirectory

    query {
        for row in db.Set<ProjectNoteRow>().AsNoTracking() do
        where (row.ProjectId = projectId && row.Id = noteId)
        select row
    }
    |> Seq.tryHead
    |> Option.map domain

let insert (dataDirectory: string) (note: Notebook.StoredProjectNote) : unit =
    use db = WorkspaceDb.create dataDirectory
    db.Add(rowOf note) |> ignore
    db.SaveChanges() |> ignore

/// Rewrites title, body, citations and `UpdatedUtc` of an existing note.
let update (dataDirectory: string) (note: Notebook.StoredProjectNote) : unit =
    use db = WorkspaceDb.create dataDirectory
    let row = db.Set<ProjectNoteRow>().Find(note.Id)

    if obj.ReferenceEquals(row, null) || row.ProjectId <> note.ProjectId then
        raise (InvalidOperationException("The note to update does not exist in the project."))

    row.Title <- note.Title
    row.Body <- note.Body
    row.Citations <- serializeCitations note.Citations
    row.CreatedUtc <- note.CreatedUtc
    row.UpdatedUtc <- note.UpdatedUtc
    db.SaveChanges() |> ignore

let delete (dataDirectory: string) (projectId: Guid) (noteId: Guid) : unit =
    use db = WorkspaceDb.create dataDirectory

    query {
        for row in db.Set<ProjectNoteRow>() do
        where (row.ProjectId = projectId && row.Id = noteId)
        select row
    }
    |> fun rows -> rows.ExecuteDelete()
    |> ignore

let private projectExists (dataDirectory: string) (projectId: Guid) : bool =
    ProjectGoogleDocRepository.projectExists dataDirectory projectId

let private projectDocuments (dataDirectory: string) (projectId: Guid) : LibraryDocument list =
    match LibraryRepository.listForProject dataDirectory projectId with
    | Ok pairs -> pairs |> List.map snd
    | Error _ -> []

/// The notebook storage capabilities for the application workflows.
let storeFor (dataDirectory: string) : Notebook.Store =
    { ProjectExists = projectExists dataDirectory
      ListNotes = listByProject dataDirectory
      FindNote = find dataDirectory
      InsertNote = insert dataDirectory
      UpdateNote = update dataDirectory
      DeleteNote = delete dataDirectory
      ProjectDocuments = projectDocuments dataDirectory
      LibraryDocuments = fun () -> LibraryRepository.list dataDirectory
      IsPendingDeletion = LibraryRepository.isPending dataDirectory }
