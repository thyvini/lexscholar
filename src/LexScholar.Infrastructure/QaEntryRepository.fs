/// SQLite persistence for grounded Q&A entries (F011 T003): the `QaEntries`
/// table, a fail-closed `version: 1` JSON codec for the stored answer
/// payload, and the `LexScholar.Application.Questions.QaStore` capability
/// record. Entries carry no foreign key to library documents, so a cited PDF
/// can be deleted from the library without touching saved Q&A rows; only
/// `ProjectId` cascades, when a project itself is deleted.
module LexScholar.Infrastructure.QaEntryRepository

open System
open System.IO
open System.Linq
open System.Text
open System.Text.Encodings.Web
open System.Text.Json
open Microsoft.EntityFrameworkCore
open LexScholar.Application
open LexScholar.Domain

/// The immutable answer payload stored in `QaEntries.PayloadJson`, without
/// the row-level identity, scope and question columns.
type QaPayload =
    { InsufficientEvidence: bool
      DroppedCitationsCount: int
      Points: StoredAnswerPoint list
      Coverage: QaCoverageSnapshot
      Provenance: QaProvenance }

let private payloadVersion = 1

let private invalidPayload () : 'a =
    raise (InvalidDataException("The stored Q&A entry has a version, shape or scope this build does not support."))

/// Serializes the answer payload as the `{"version":1,...}` envelope.
let serializePayload (payload: QaPayload) : string =
    use stream = new MemoryStream()
    use writer = new Utf8JsonWriter(stream, JsonWriterOptions(Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping))

    writer.WriteStartObject()
    writer.WriteNumber("version", payloadVersion)
    writer.WriteBoolean("insufficientEvidence", payload.InsufficientEvidence)
    writer.WriteNumber("droppedCitationsCount", payload.DroppedCitationsCount)

    writer.WritePropertyName("points")
    writer.WriteStartArray()

    for point in payload.Points do
        writer.WriteStartObject()
        writer.WriteString("text", point.Text)
        writer.WritePropertyName("citations")
        writer.WriteStartArray()

        for citation in point.Citations do
            writer.WriteStartObject()
            writer.WriteString("documentId", citation.DocumentId.ToString("D"))
            writer.WriteString("originalFileName", citation.OriginalFileName)
            writer.WriteNumber("pageNumber", citation.PageNumber)
            writer.WriteEndObject()

        writer.WriteEndArray()
        writer.WriteEndObject()

    writer.WriteEndArray()

    writer.WritePropertyName("coverage")
    writer.WriteStartObject()
    writer.WriteNumber("totalDocuments", payload.Coverage.TotalDocuments)
    writer.WriteNumber("indexedDocuments", payload.Coverage.IndexedDocuments)
    writer.WriteNumber("pendingDocuments", payload.Coverage.PendingDocuments)
    writer.WriteNumber("failedDocuments", payload.Coverage.FailedDocuments)
    writer.WriteNumber("unreadablePages", payload.Coverage.UnreadablePages)
    writer.WriteEndObject()

    writer.WritePropertyName("provenance")
    writer.WriteStartObject()
    writer.WriteString("providerLabel", payload.Provenance.ProviderLabel)
    writer.WriteString("serviceHost", payload.Provenance.ServiceHost)
    writer.WriteString("model", payload.Provenance.Model)
    writer.WriteNumber("inspectedPassageCount", payload.Provenance.InspectedPassageCount)
    writer.WriteNumber("inspectedDocumentCount", payload.Provenance.InspectedDocumentCount)
    writer.WriteEndObject()

    writer.WriteEndObject()
    writer.Flush()
    Encoding.UTF8.GetString(stream.ToArray())

let private requiredObject (element: JsonElement) (name: string) : JsonElement =
    match element.TryGetProperty(name) with
    | true, value when value.ValueKind = JsonValueKind.Object -> value
    | _ -> invalidPayload ()

let private requiredString (element: JsonElement) (name: string) : string =
    match element.TryGetProperty(name) with
    | true, value when value.ValueKind = JsonValueKind.String -> value.GetString()
    | _ -> invalidPayload ()

let private requiredNonBlankString (element: JsonElement) (name: string) : string =
    let text = requiredString element name
    if String.IsNullOrWhiteSpace(text) || text.Contains('\u0000') then
        invalidPayload ()
    else
        text

let private requiredNonNegativeInt (element: JsonElement) (name: string) : int =
    match element.TryGetProperty(name) with
    | true, value when value.ValueKind = JsonValueKind.Number ->
        match value.TryGetInt32() with
        | true, number when number >= 0 -> number
        | _ -> invalidPayload ()
    | _ -> invalidPayload ()

let private citationOf (element: JsonElement) : StoredAnswerCitation =
    if element.ValueKind <> JsonValueKind.Object then
        invalidPayload ()

    let documentId =
        match Guid.TryParseExact(requiredString element "documentId", "D") with
        | true, parsed when parsed <> Guid.Empty -> parsed
        | _ -> invalidPayload ()

    let pageNumber =
        match element.TryGetProperty("pageNumber") with
        | true, value when value.ValueKind = JsonValueKind.Number ->
            match value.TryGetInt32() with
            | true, page when page >= 1 -> page
            | _ -> invalidPayload ()
        | _ -> invalidPayload ()

    { DocumentId = documentId
      OriginalFileName = requiredNonBlankString element "originalFileName"
      PageNumber = pageNumber }

let private pointOf (element: JsonElement) : StoredAnswerPoint =
    if element.ValueKind <> JsonValueKind.Object then
        invalidPayload ()

    let citations =
        match element.TryGetProperty("citations") with
        | true, value when value.ValueKind = JsonValueKind.Array ->
            [ for citation in value.EnumerateArray() -> citationOf citation ]
        | _ -> invalidPayload ()

    { Text = requiredNonBlankString element "text"
      Citations = citations }

/// Reads the `version: 1` payload envelope. Unknown versions, missing
/// required fields and malformed payloads fail closed with
/// `InvalidDataException` rather than being guessed at or defaulted.
let deserializePayload (content: string) : QaPayload =
    if isNull content then
        invalidPayload ()

    let document =
        try
            JsonDocument.Parse(content)
        with :? JsonException as error ->
            raise (InvalidDataException("The stored Q&A payload is not valid JSON.", error))

    use document = document
    let root = document.RootElement

    if root.ValueKind <> JsonValueKind.Object then
        invalidPayload ()

    let versionIsSupported =
        match root.TryGetProperty("version") with
        | true, value when value.ValueKind = JsonValueKind.Number ->
            match value.TryGetInt32() with
            | true, version -> version = payloadVersion
            | false, _ -> false
        | _ -> false

    if not versionIsSupported then
        invalidPayload ()

    let insufficientEvidence =
        match root.TryGetProperty("insufficientEvidence") with
        | true, value when value.ValueKind = JsonValueKind.True -> true
        | true, value when value.ValueKind = JsonValueKind.False -> false
        | _ -> invalidPayload ()

    let points =
        match root.TryGetProperty("points") with
        | true, value when value.ValueKind = JsonValueKind.Array ->
            [ for point in value.EnumerateArray() -> pointOf point ]
        | _ -> invalidPayload ()

    if not insufficientEvidence && points.IsEmpty then
        invalidPayload ()

    let coverageElement = requiredObject root "coverage"

    let coverage : QaCoverageSnapshot =
        { TotalDocuments = requiredNonNegativeInt coverageElement "totalDocuments"
          IndexedDocuments = requiredNonNegativeInt coverageElement "indexedDocuments"
          PendingDocuments = requiredNonNegativeInt coverageElement "pendingDocuments"
          FailedDocuments = requiredNonNegativeInt coverageElement "failedDocuments"
          UnreadablePages = requiredNonNegativeInt coverageElement "unreadablePages" }

    let provenanceElement = requiredObject root "provenance"

    let inspectedPassageCount = requiredNonNegativeInt provenanceElement "inspectedPassageCount"
    let inspectedDocumentCount = requiredNonNegativeInt provenanceElement "inspectedDocumentCount"
    if inspectedPassageCount < 1 || inspectedDocumentCount < 1 then
        invalidPayload ()

    let provenance : QaProvenance =
        { ProviderLabel = requiredNonBlankString provenanceElement "providerLabel"
          ServiceHost = requiredNonBlankString provenanceElement "serviceHost"
          Model = requiredNonBlankString provenanceElement "model"
          InspectedPassageCount = inspectedPassageCount
          InspectedDocumentCount = inspectedDocumentCount }

    { InsufficientEvidence = insufficientEvidence
      DroppedCitationsCount = requiredNonNegativeInt root "droppedCitationsCount"
      Points = points
      Coverage = coverage
      Provenance = provenance }

let private payloadOf (entry: StoredQaEntry) : QaPayload =
    { InsufficientEvidence = entry.InsufficientEvidence
      DroppedCitationsCount = entry.DroppedCitationsCount
      Points = entry.Points
      Coverage = entry.Coverage
      Provenance = entry.Provenance }

let private scopeFileNameOf (entry: StoredQaEntry) : string option =
    match entry.Scope with
    | RetrievalScope.Document _ ->
        match entry.ScopeDocumentFileName with
        | Some name when not (String.IsNullOrWhiteSpace name) && not (name.Contains('\u0000')) -> Some name
        | _ -> invalidPayload ()
    | _ ->
        match entry.ScopeDocumentFileName with
        | None -> None
        | Some _ -> invalidPayload ()

/// Decodes one stored row, applying the exact fail-closed codec above plus
/// the scope-column invariants (`"library"`/`"project"`/`"document"` against
/// `ProjectId`/`DocumentId`/`ScopeDocumentFileName`) and question validation.
/// Library export reuses this inside its single WAL read transaction, so an
/// unsupported stored entry fails the whole export instead of being dropped.
let decodeRow (row: QaEntryRow) : StoredQaEntry =
    if row.Id = Guid.Empty then
        invalidPayload ()

    if row.CreatedUtc = DateTimeOffset.MinValue || row.CreatedUtc.Offset <> TimeSpan.Zero then
        invalidPayload ()

    let question =
        match QuestionText.create row.Question with
        | Ok validated when validated.Value = row.Question -> validated.Value
        | _ -> invalidPayload ()

    let scopeDocumentFileName =
        if isNull row.ScopeDocumentFileName then
            None
        elif String.IsNullOrWhiteSpace(row.ScopeDocumentFileName) || row.ScopeDocumentFileName.Contains('\u0000') then
            invalidPayload ()
        else
            Some row.ScopeDocumentFileName

    let nonEmptyId (value: Nullable<Guid>) : Guid option =
        if value.HasValue && value.Value <> Guid.Empty then
            Some value.Value
        elif value.HasValue then
            invalidPayload ()
        else
            None

    let scope =
        match row.ScopeKind with
        | "library" ->
            if nonEmptyId row.ProjectId |> Option.isSome || nonEmptyId row.DocumentId |> Option.isSome || scopeDocumentFileName.IsSome then
                invalidPayload ()
            else
                RetrievalScope.Library
        | "project" ->
            match nonEmptyId row.ProjectId with
            | Some projectId when nonEmptyId row.DocumentId |> Option.isNone && scopeDocumentFileName.IsNone ->
                RetrievalScope.Project projectId
            | _ -> invalidPayload ()
        | "document" ->
            match nonEmptyId row.DocumentId with
            | Some documentId when nonEmptyId row.ProjectId |> Option.isNone && scopeDocumentFileName.IsSome ->
                RetrievalScope.Document documentId
            | _ -> invalidPayload ()
        | _ -> invalidPayload ()

    let payload = deserializePayload row.PayloadJson

    { Id = row.Id
      Scope = scope
      ScopeDocumentFileName = scopeDocumentFileName
      Question = question
      InsufficientEvidence = payload.InsufficientEvidence
      Points = payload.Points
      DroppedCitationsCount = payload.DroppedCitationsCount
      Coverage = payload.Coverage
      Provenance = payload.Provenance
      CreatedUtc = row.CreatedUtc }

let private rowOf (entry: StoredQaEntry) : QaEntryRow =
    // Fail closed before writing: the row we are about to store must decode
    // back through the exact codec readers will use.
    let scopeKind, projectId, documentId =
        match entry.Scope with
        | RetrievalScope.Library -> "library", Nullable(), Nullable()
        | RetrievalScope.Project projectId -> "project", Nullable(projectId), Nullable()
        | RetrievalScope.Document documentId -> "document", Nullable(), Nullable(documentId)

    let row =
        QaEntryRow(
            Id = entry.Id,
            ScopeKind = scopeKind,
            ProjectId = projectId,
            DocumentId = documentId,
            ScopeDocumentFileName = (scopeFileNameOf entry |> Option.toObj),
            Question = entry.Question,
            PayloadJson = serializePayload (payloadOf entry),
            CreatedUtc = entry.CreatedUtc)

    decodeRow row |> ignore
    row

let private sortEntries (entries: StoredQaEntry list) : StoredQaEntry list =
    entries
    |> List.sortWith (fun a b ->
        let byCreated = compare b.CreatedUtc a.CreatedUtc
        if byCreated <> 0 then byCreated else compare a.Id b.Id)

/// All entries, optionally filtered by scope, `CreatedUtc` descending then
/// `Id` ascending.
let listEntries (dataDirectory: string) (scopeFilter: RetrievalScope option) : StoredQaEntry list =
    use db = WorkspaceDb.create dataDirectory
    let rows = db.Set<QaEntryRow>().AsNoTracking()

    let scoped =
        match scopeFilter with
        | None -> rows
        | Some RetrievalScope.Library -> rows.Where(fun row -> row.ScopeKind = "library")
        | Some (RetrievalScope.Project projectId) ->
            let wanted = Nullable(projectId)
            rows.Where(fun row -> row.ScopeKind = "project" && row.ProjectId = wanted)
        | Some (RetrievalScope.Document documentId) ->
            let wanted = Nullable(documentId)
            rows.Where(fun row -> row.ScopeKind = "document" && row.DocumentId = wanted)

    scoped |> Seq.map decodeRow |> Seq.toList |> sortEntries

let findEntry (dataDirectory: string) (entryId: Guid) : StoredQaEntry option =
    use db = WorkspaceDb.create dataDirectory

    query {
        for row in db.Set<QaEntryRow>().AsNoTracking() do
        where (row.Id = entryId)
        select row
    }
    |> Seq.tryHead
    |> Option.map decodeRow

let insertEntry (dataDirectory: string) (entry: StoredQaEntry) : unit =
    use db = WorkspaceDb.create dataDirectory
    db.Add(rowOf entry) |> ignore
    db.SaveChanges() |> ignore

let deleteEntry (dataDirectory: string) (entryId: Guid) : bool =
    use db = WorkspaceDb.create dataDirectory

    query {
        for row in db.Set<QaEntryRow>() do
        where (row.Id = entryId)
        select row
    }
    |> fun rows -> rows.ExecuteDelete()
    |> fun deleted -> deleted = 1

let private projectDocuments (dataDirectory: string) (projectId: Guid) : Set<Guid> =
    match LibraryRepository.listForProject dataDirectory projectId with
    | Ok pairs -> pairs |> List.map (fun (association, _) -> association.DocumentId) |> Set.ofList
    | Error _ -> Set.empty

let private libraryDocuments (dataDirectory: string) : Map<Guid, LibraryDocument> =
    LibraryRepository.list dataDirectory
    |> List.map (fun document -> document.Id, document)
    |> Map.ofList

/// The Q&A storage capabilities for the application workflows.
let storeFor (dataDirectory: string) : Questions.QaStore =
    { ListEntries = listEntries dataDirectory
      FindEntry = findEntry dataDirectory
      InsertEntry = insertEntry dataDirectory
      DeleteEntry = deleteEntry dataDirectory
      ProjectDocuments = projectDocuments dataDirectory
      LibraryDocuments = fun () -> libraryDocuments dataDirectory
      IsPendingDeletion = LibraryRepository.isPending dataDirectory }
