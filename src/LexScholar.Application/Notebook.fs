/// Application workflows for project notes (F010): capability record, CRUD with
/// exact 3-step validation precedence, and dynamic citation status resolution.
/// Pure and storage-agnostic: Infrastructure supplies the `Store` functions.
module LexScholar.Application.Notebook

open System
open LexScholar.Domain

/// A note as persisted: citations keep their snapshotted file name and carry no
/// resolved status (that is computed dynamically against current state).
type StoredProjectNote =
    { Id: Guid
      ProjectId: Guid
      Title: string
      Body: string
      Citations: StoredNoteCitation list
      CreatedUtc: DateTimeOffset
      UpdatedUtc: DateTimeOffset }

/// Why a notebook operation failed.
[<RequireQualifiedAccess>]
type NotebookError =
    | ProjectNotFound
    | NoteNotFound
    | InvalidNote of NoteValidationError

/// Capabilities supplied by Infrastructure, one function per storage need so
/// workflows take only what they call.
type Store =
    { ProjectExists: Guid -> bool
      ListNotes: Guid -> StoredProjectNote list
      FindNote: Guid -> Guid -> StoredProjectNote option
      InsertNote: StoredProjectNote -> unit
      UpdateNote: StoredProjectNote -> unit
      DeleteNote: Guid -> Guid -> unit
      ProjectDocuments: Guid -> LibraryDocument list
      LibraryDocuments: unit -> LibraryDocument list
      IsPendingDeletion: Guid -> bool }

/// Dynamic status of a cited document: `DocumentDeleted` when it is pending
/// library deletion or missing from the library, `Available` when it is in the
/// library and associated with the project, otherwise `Unassociated`.
let citationStatus
    (projectDocuments: LibraryDocument list)
    (libraryDocuments: LibraryDocument list)
    (isPendingDeletion: Guid -> bool)
    (documentId: Guid)
    : CitationStatus =
    let inLibrary = libraryDocuments |> List.exists (fun d -> d.Id = documentId)
    let inProject = projectDocuments |> List.exists (fun d -> d.Id = documentId)

    if isPendingDeletion documentId || not inLibrary then
        CitationStatus.DocumentDeleted
    elif inProject then
        CitationStatus.Available
    else
        CitationStatus.Unassociated

/// Resolves a stored note against current document state, preserving the
/// snapshotted file name, page, and label of every citation.
let resolveNote
    (projectDocuments: LibraryDocument list)
    (libraryDocuments: LibraryDocument list)
    (isPendingDeletion: Guid -> bool)
    (stored: StoredProjectNote)
    : ProjectNote =
    { Id = stored.Id
      ProjectId = stored.ProjectId
      Title = stored.Title
      Body = stored.Body
      Citations =
        stored.Citations
        |> List.map (fun citation ->
            let status = citationStatus projectDocuments libraryDocuments isPendingDeletion citation.DocumentId
            LexScholar.Domain.Notebook.resolve citation status)
      CreatedUtc = stored.CreatedUtc
      UpdatedUtc = stored.UpdatedUtc }

let private verifyProject (store: Store) (projectId: Guid) : Result<unit, NotebookError> =
    if store.ProjectExists projectId then Ok () else Error NotebookError.ProjectNotFound

let private findScopedNote (store: Store) (projectId: Guid) (noteId: Guid) : Result<StoredProjectNote, NotebookError> =
    match store.FindNote projectId noteId with
    | Some note when note.ProjectId = projectId -> Ok note
    | Some _
    | None -> Error NotebookError.NoteNotFound

let private resolveStored (store: Store) (projectId: Guid) (stored: StoredProjectNote) : ProjectNote =
    resolveNote (store.ProjectDocuments projectId) (store.LibraryDocuments ()) store.IsPendingDeletion stored

/// Notes of a project, ordered by `UpdatedUtc` descending then `Id` ascending,
/// with citations resolved against current document state.
let list (store: Store) (projectId: Guid) : Result<ProjectNote list, NotebookError> =
    match verifyProject store projectId with
    | Error err -> Error err
    | Ok () ->
        let projectDocuments = store.ProjectDocuments projectId
        let libraryDocuments = store.LibraryDocuments ()

        store.ListNotes projectId
        |> List.filter (fun note -> note.ProjectId = projectId)
        |> List.sortWith (fun a b ->
            let byUpdated = compare b.UpdatedUtc a.UpdatedUtc
            if byUpdated <> 0 then byUpdated else compare a.Id b.Id)
        |> List.map (fun note -> resolveNote projectDocuments libraryDocuments store.IsPendingDeletion note)
        |> Ok

/// One note of a project with dynamically resolved citations.
let get (store: Store) (projectId: Guid) (noteId: Guid) : Result<ProjectNote, NotebookError> =
    match verifyProject store projectId with
    | Error err -> Error err
    | Ok () ->
        match findScopedNote store projectId noteId with
        | Error err -> Error err
        | Ok stored -> Ok (resolveStored store projectId stored)

/// Builds the stored citations for `validated`, in input order, failing on the
/// first invalid citation. Citations whose `(DocumentId, PageNumber)` pair
/// already exists in `historical` keep their snapshotted file name (with the
/// newly validated label); every other citation must reference a currently
/// associated, non-pending project document within its page range and
/// snapshots its current `OriginalFileName`.
let private storedCitationsFor
    (store: Store)
    (projectDocuments: LibraryDocument list)
    (historical: StoredNoteCitation list)
    (citations: CitationInput list)
    : Result<StoredNoteCitation list, NotebookError> =
    let storedFor (citation: CitationInput) : Result<StoredNoteCitation, NotebookError> =
        match historical |> List.tryFind (fun h -> h.DocumentId = citation.DocumentId && h.PageNumber = citation.PageNumber) with
        | Some existing -> Ok { existing with Label = citation.Label }
        | None ->
            match projectDocuments |> List.tryFind (fun d -> d.Id = citation.DocumentId) with
            | Some document when store.IsPendingDeletion document.Id ->
                Error (NotebookError.InvalidNote NoteValidationError.CitationDocumentNotInProject)
            | Some document ->
                if citation.PageNumber < 1 || citation.PageNumber > document.PageCount then
                    Error (NotebookError.InvalidNote NoteValidationError.CitationPageOutOfRange)
                else
                    Ok
                        { DocumentId = citation.DocumentId
                          DocumentFileName = document.OriginalFileName
                          PageNumber = citation.PageNumber
                          Label = citation.Label }
            | None ->
                Error (NotebookError.InvalidNote NoteValidationError.CitationDocumentNotInProject)

    let rec build remaining builtRev =
        match remaining with
        | [] -> Ok (List.rev builtRev)
        | citation :: rest ->
            match storedFor citation with
            | Error err -> Error err
            | Ok stored -> build rest (stored :: builtRev)

    build citations []

/// Creates a note. Validation precedence: (1) pure domain validation,
/// (2) project existence, (3) citation membership/page-range against currently
/// associated non-pending project documents. `noteId` and `now` are generated
/// by the caller (the application boundary) so the workflow stays pure.
let create
    (store: Store)
    (projectId: Guid)
    (noteId: Guid)
    (now: DateTimeOffset)
    (title: string)
    (body: string)
    (citations: CitationInput list)
    : Result<ProjectNote, NotebookError> =
    match LexScholar.Domain.Notebook.validateInput title body citations with
    | Error err -> Error (NotebookError.InvalidNote err)
    | Ok validated ->
        match verifyProject store projectId with
        | Error err -> Error err
        | Ok () ->
            let projectDocuments = store.ProjectDocuments projectId

            match storedCitationsFor store projectDocuments [] validated.Citations with
            | Error err -> Error err
            | Ok storedCitations ->
                let stored : StoredProjectNote =
                    { Id = noteId
                      ProjectId = projectId
                      Title = validated.Title
                      Body = validated.Body
                      Citations = storedCitations
                      CreatedUtc = now
                      UpdatedUtc = now }

                store.InsertNote stored
                Ok (resolveNote projectDocuments (store.LibraryDocuments ()) store.IsPendingDeletion stored)

/// Updates a note, preserving `CreatedUtc` and refreshing `UpdatedUtc`.
/// Validation precedence mirrors `create`, with the note-ownership check in
/// step 2 and historical-citation retention in step 3 (see `storedCitationsFor`).
let update
    (store: Store)
    (projectId: Guid)
    (noteId: Guid)
    (now: DateTimeOffset)
    (title: string)
    (body: string)
    (citations: CitationInput list)
    : Result<ProjectNote, NotebookError> =
    match LexScholar.Domain.Notebook.validateInput title body citations with
    | Error err -> Error (NotebookError.InvalidNote err)
    | Ok validated ->
        match verifyProject store projectId with
        | Error err -> Error err
        | Ok () ->
            match findScopedNote store projectId noteId with
            | Error err -> Error err
            | Ok existing ->
                let projectDocuments = store.ProjectDocuments projectId

                match storedCitationsFor store projectDocuments existing.Citations validated.Citations with
                | Error err -> Error err
                | Ok storedCitations ->
                    let stored : StoredProjectNote =
                        { existing with
                            Title = validated.Title
                            Body = validated.Body
                            Citations = storedCitations
                            UpdatedUtc = now }

                    store.UpdateNote stored
                    Ok (resolveNote projectDocuments (store.LibraryDocuments ()) store.IsPendingDeletion stored)

/// Deletes one note of a project; touches nothing else.
let delete (store: Store) (projectId: Guid) (noteId: Guid) : Result<unit, NotebookError> =
    match verifyProject store projectId with
    | Error err -> Error err
    | Ok () ->
        match findScopedNote store projectId noteId with
        | Error err -> Error err
        | Ok _ ->
            store.DeleteNote projectId noteId
            Ok ()
