module LexScholar.Application.Tests.NotebookWorkflowTests

open System
open LexScholar.Domain
open Xunit

module NotebookApp = LexScholar.Application.Notebook

// --- Test fixtures ---------------------------------------------------------

let private t0 = DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero)
let private t1 = DateTimeOffset(2026, 12, 9, 11, 0, 0, TimeSpan.Zero)
let private t2 = DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero)
let private t3 = DateTimeOffset(2026, 12, 9, 13, 0, 0, TimeSpan.Zero)

let private projectA = Guid("11111111-1111-1111-1111-111111111111")
let private projectB = Guid("22222222-2222-2222-2222-222222222222")
let private unknownProject = Guid("99999999-9999-9999-9999-999999999999")

let private docA = Guid("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")
let private docB = Guid("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")
let private docC = Guid("cccccccc-cccc-cccc-cccc-cccccccccccc")
let private unknownDoc = Guid("dddddddd-dddd-dddd-dddd-dddddddddddd")
let private unknownNote = Guid("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee")

let private libraryDocument id name pageCount : LibraryDocument =
    { Id = id
      Sha256 = String('a', 64)
      StorageKey = $"{id:D}.pdf"
      OriginalFileName = name
      ByteLength = 100L
      PageCount = pageCount
      ImportedUtc = t0 }

let private citation id page label : CitationInput = { DocumentId = id; PageNumber = page; Label = label }

let private storedCitation id name page label : StoredNoteCitation =
    { DocumentId = id; DocumentFileName = name; PageNumber = page; Label = label }

let private storedNote id projectId title citations created updated : NotebookApp.StoredProjectNote =
    { Id = id
      ProjectId = projectId
      Title = title
      Body = "body"
      Citations = citations
      CreatedUtc = created
      UpdatedUtc = updated }

type private Fake =
    { mutable Projects: Set<Guid>
      mutable Notes: NotebookApp.StoredProjectNote list
      mutable ProjectDocs: Map<Guid, LibraryDocument list>
      mutable LibraryDocs: LibraryDocument list
      mutable Pending: Set<Guid>
      mutable Inserted: NotebookApp.StoredProjectNote list
      mutable Updated: NotebookApp.StoredProjectNote list
      mutable Deleted: (Guid * Guid) list
      mutable ProjectExistsCalls: int
      mutable ProjectDocumentsCalls: int }

let private makeFake projects notes projectDocs libraryDocs pending : Fake * NotebookApp.Store =
    let fake =
        { Projects = projects
          Notes = notes
          ProjectDocs = projectDocs
          LibraryDocs = libraryDocs
          Pending = pending
          Inserted = []
          Updated = []
          Deleted = []
          ProjectExistsCalls = 0
          ProjectDocumentsCalls = 0 }

    let store : NotebookApp.Store =
        { ProjectExists =
            fun id ->
                fake.ProjectExistsCalls <- fake.ProjectExistsCalls + 1
                fake.Projects.Contains id
          ListNotes = fun projectId -> fake.Notes |> List.filter (fun n -> n.ProjectId = projectId)
          FindNote =
            fun projectId noteId ->
                fake.Notes |> List.tryFind (fun n -> n.ProjectId = projectId && n.Id = noteId)
          InsertNote =
            fun note ->
                fake.Inserted <- fake.Inserted @ [ note ]
                fake.Notes <- fake.Notes @ [ note ]
          UpdateNote =
            fun note ->
                fake.Updated <- fake.Updated @ [ note ]
                fake.Notes <- fake.Notes |> List.map (fun n -> if n.Id = note.Id then note else n)
          DeleteNote =
            fun projectId noteId ->
                fake.Deleted <- fake.Deleted @ [ (projectId, noteId) ]
                fake.Notes <- fake.Notes |> List.filter (fun n -> not (n.ProjectId = projectId && n.Id = noteId))
          ProjectDocuments =
            fun projectId ->
                fake.ProjectDocumentsCalls <- fake.ProjectDocumentsCalls + 1
                fake.ProjectDocs |> Map.tryFind projectId |> Option.defaultValue []
          LibraryDocuments = fun () -> fake.LibraryDocs
          IsPendingDeletion = fun id -> fake.Pending.Contains id }

    fake, store

let private unwrap result =
    match result with
    | Ok value -> value
    | Error err -> failwith $"Expected Ok, got Error {err}"

let private docAObj = libraryDocument docA "artigo-a.pdf" 10
let private docBObj = libraryDocument docB "artigo-b.pdf" 5
let private docCObj = libraryDocument docC "artigo-c.pdf" 3

// --- CRUD and project isolation -------------------------------------------

[<Fact; Trait("Task", "T002")>]
let ``Notebook.list orders by UpdatedUtc DESC, Id ASC, isolates projects, and rejects unknown projects`` () =
    let nId1 = Guid("00000000-0000-0000-0000-000000000001")
    let nId2 = Guid("00000000-0000-0000-0000-000000000002")
    let nId3 = Guid("00000000-0000-0000-0000-000000000003")
    let otherProjectNote = Guid("00000000-0000-0000-0000-000000000009")

    let notes =
        [ storedNote nId2 projectA "second-id" [] t0 t1
          storedNote otherProjectNote projectB "other project" [] t0 t3
          storedNote nId3 projectA "newest" [] t0 t2
          storedNote nId1 projectA "first-id" [] t0 t1 ]

    let _, store =
        makeFake (Set.ofList [ projectA; projectB ]) notes Map.empty [] Set.empty

    let listed = unwrap (NotebookApp.list store projectA)
    Assert.Equal<Guid list>([ nId3; nId1; nId2 ], listed |> List.map (fun n -> n.Id))
    Assert.Equal(Error NotebookApp.NotebookError.ProjectNotFound, NotebookApp.list store unknownProject)

[<Fact; Trait("Task", "T002")>]
let ``Notebook.get returns the note, and cross-project notes are NoteNotFound`` () =
    let noteId = Guid.NewGuid()
    let notes = [ storedNote noteId projectA "mine" [] t0 t1 ]
    let _, store = makeFake (Set.ofList [ projectA; projectB ]) notes Map.empty [] Set.empty

    Assert.Equal(noteId, (unwrap (NotebookApp.get store projectA noteId)).Id)
    Assert.Equal(Error NotebookApp.NotebookError.NoteNotFound, NotebookApp.get store projectB noteId)
    Assert.Equal(Error NotebookApp.NotebookError.NoteNotFound, NotebookApp.get store projectA unknownNote)
    Assert.Equal(
        Error NotebookApp.NotebookError.ProjectNotFound,
        NotebookApp.get store unknownProject noteId)

[<Fact; Trait("Task", "T002")>]
let ``Notebook.create validates, snapshots the file name, normalizes input, and stamps creation/update`` () =
    let noteId = Guid.NewGuid()
    let fake, store =
        makeFake
            (Set.singleton projectA)
            []
            (Map.ofList [ projectA, [ docAObj ] ])
            [ docAObj ]
            Set.empty

    let created =
        unwrap (
            NotebookApp.create
                store
                projectA
                noteId
                t1
                "  Título  "
                "linha\r\noutra"
                [ citation docA 10 (Some "  rótulo  "); citation docA 1 (Some "   ") ])

    Assert.Equal(noteId, created.Id)
    Assert.Equal("Título", created.Title)
    Assert.Equal("linha\noutra", created.Body)
    Assert.Equal(t1, created.CreatedUtc)
    Assert.Equal(t1, created.UpdatedUtc)
    Assert.Equal(2, created.Citations.Length)
    Assert.Equal(CitationStatus.Available, created.Citations[0].Status)
    Assert.Equal(Some "artigo-a.pdf", Some created.Citations[0].DocumentFileName)
    Assert.Equal(Some "rótulo", created.Citations[0].Label)
    Assert.Equal(Some $"/api/documents/{docA:D}/content#page=10", created.Citations[0].ContentUrl)
    Assert.Equal(None, created.Citations[1].Label)
    // The stored record carries the snapshot, not a resolved status.
    Assert.Equal(1, fake.Inserted.Length)
    Assert.Equal("artigo-a.pdf", fake.Inserted[0].Citations[0].DocumentFileName)

[<Fact; Trait("Task", "T002")>]
let ``Notebook.create enforces 3-step precedence: domain, project, then citation membership`` () =
    let fake, store =
        makeFake
            (Set.singleton projectA)
            []
            (Map.ofList [ projectA, [ docAObj ] ])
            [ docAObj; docCObj ]
            (Set.ofList [ docC ]) // docC is in the library but not associated / is pending below

    // (1) Invalid domain input fails before any project lookup or write.
    Assert.Equal(
        Error (NotebookApp.NotebookError.InvalidNote NoteValidationError.MissingTitle),
        NotebookApp.create store unknownProject (Guid.NewGuid()) t1 "  " "" [])
    Assert.Equal(0, fake.ProjectExistsCalls)
    Assert.Empty(fake.Inserted)

    // Duplicate (DocumentId, PageNumber) is a domain error, before membership.
    Assert.Equal(
        Error (NotebookApp.NotebookError.InvalidNote NoteValidationError.DuplicateCitation),
        NotebookApp.create store projectA (Guid.NewGuid()) t1 "Ok" "" [ citation docA 1 None; citation docA 1 None ])
    Assert.Empty(fake.Inserted)

    // (2) Valid input against an unknown project fails before citation membership.
    let callsBefore = fake.ProjectDocumentsCalls
    Assert.Equal(
        Error NotebookApp.NotebookError.ProjectNotFound,
        NotebookApp.create store unknownProject (Guid.NewGuid()) t1 "Ok" "" [ citation unknownDoc 1 None ])
    Assert.Equal(callsBefore, fake.ProjectDocumentsCalls)

    // (3) Membership / pending / page-range checks against associated documents.
    Assert.Equal(
        Error (NotebookApp.NotebookError.InvalidNote NoteValidationError.CitationDocumentNotInProject),
        NotebookApp.create store projectA (Guid.NewGuid()) t1 "Ok" "" [ citation unknownDoc 1 None ])
    Assert.Equal(
        Error (NotebookApp.NotebookError.InvalidNote NoteValidationError.CitationDocumentNotInProject),
        NotebookApp.create store projectA (Guid.NewGuid()) t1 "Ok" "" [ citation docC 1 None ])

    Assert.Equal(
        Error (NotebookApp.NotebookError.InvalidNote NoteValidationError.CitationPageOutOfRange),
        NotebookApp.create store projectA (Guid.NewGuid()) t1 "Ok" "" [ citation docA 11 None ])
    Assert.Empty(fake.Inserted)

    // A pending document that *is* associated is still rejected for new citations.
    let _, pendingStore =
        makeFake
            (Set.singleton projectA)
            []
            (Map.ofList [ projectA, [ docCObj ] ])
            [ docCObj ]
            (Set.singleton docC)

    Assert.Equal(
        Error (NotebookApp.NotebookError.InvalidNote NoteValidationError.CitationDocumentNotInProject),
        NotebookApp.create pendingStore projectA (Guid.NewGuid()) t1 "Ok" "" [ citation docC 1 None ])

[<Fact; Trait("Task", "T002")>]
let ``Notebook.delete removes only the scoped note and rejects unknown project or note`` () =
    let noteId = Guid.NewGuid()
    let otherId = Guid.NewGuid()
    let notes =
        [ storedNote noteId projectA "mine" [] t0 t1
          storedNote otherId projectB "other" [] t0 t1 ]

    let fake, store = makeFake (Set.ofList [ projectA; projectB ]) notes Map.empty [] Set.empty

    Assert.Equal(Error NotebookApp.NotebookError.ProjectNotFound, NotebookApp.delete store unknownProject noteId)
    Assert.Equal(Error NotebookApp.NotebookError.NoteNotFound, NotebookApp.delete store projectB noteId)
    Assert.Equal(Error NotebookApp.NotebookError.NoteNotFound, NotebookApp.delete store projectA unknownNote)
    Assert.Empty(fake.Deleted)

    Assert.Equal(Ok (), NotebookApp.delete store projectA noteId)
    Assert.Equal<(Guid * Guid) list>([ (projectA, noteId) ], fake.Deleted)
    Assert.Equal(Error NotebookApp.NotebookError.NoteNotFound, NotebookApp.get store projectA noteId)
    Assert.Equal(otherId, (unwrap (NotebookApp.get store projectB otherId)).Id)

// --- Dynamic citation resolution -------------------------------------------

[<Fact; Trait("Task", "T002")>]
let ``Notebook resolution marks Available, Unassociated and DocumentDeleted by library and project membership`` () =
    let noteId = Guid.NewGuid()

    let stored =
        storedNote
            noteId
            projectA
            "mixed"
            [ storedCitation docA "snapshot-a.pdf" 2 None
              storedCitation docB "snapshot-b.pdf" 3 None
              storedCitation docC "snapshot-c.pdf" 1 (Some "histórico")
              storedCitation unknownDoc "gone.pdf" 4 None ]
            t0
            t1

    // docA: associated + library                -> Available
    // docB: library only                        -> Unassociated
    // docC: library + associated (even pending) -> Available while still in LibraryDocuments
    // unknownDoc: missing from library          -> DocumentDeleted
    let _, store =
        makeFake
            (Set.singleton projectA)
            [ stored ]
            (Map.ofList [ projectA, [ docAObj; docCObj ] ])
            [ docAObj; docBObj; docCObj ]
            (Set.singleton docC)

    let resolved = unwrap (NotebookApp.get store projectA noteId)
    Assert.Equal<CitationStatus list>(
        [ CitationStatus.Available; CitationStatus.Unassociated; CitationStatus.Available; CitationStatus.DocumentDeleted ],
        resolved.Citations |> List.map (fun c -> c.Status))
    Assert.Equal(Some $"/api/documents/{docA:D}/content#page=2", resolved.Citations[0].ContentUrl)
    Assert.Equal(Some $"/api/documents/{docB:D}/content#page=3", resolved.Citations[1].ContentUrl)
    Assert.Equal(Some $"/api/documents/{docC:D}/content#page=1", resolved.Citations[2].ContentUrl)
    Assert.Equal(None, resolved.Citations[3].ContentUrl)
    // Snapshotted file names are preserved regardless of current library state.
    Assert.Equal<string list>(
        [ "snapshot-a.pdf"; "snapshot-b.pdf"; "snapshot-c.pdf"; "gone.pdf" ],
        resolved.Citations |> List.map (fun c -> c.DocumentFileName))

// --- Update: timestamps, precedence, historical retention -------------------

[<Fact; Trait("Task", "T002")>]
let ``Notebook.update preserves CreatedUtc, refreshes UpdatedUtc, and snapshots new citations`` () =
    let noteId = Guid.NewGuid()
    let original = storedNote noteId projectA "old" [] t0 t1

    let fake, store =
        makeFake
            (Set.singleton projectA)
            [ original ]
            (Map.ofList [ projectA, [ docAObj ] ])
            [ docAObj ]
            Set.empty

    let updated =
        unwrap (
            NotebookApp.update store projectA noteId t2 "new title" "new body" [ citation docA 4 (Some "p. 4") ])

    Assert.Equal("new title", updated.Title)
    Assert.Equal(t0, updated.CreatedUtc)
    Assert.Equal(t2, updated.UpdatedUtc)
    Assert.Equal(CitationStatus.Available, updated.Citations[0].Status)
    Assert.Equal("artigo-a.pdf", fake.Updated[0].Citations[0].DocumentFileName)
    Assert.Equal(t0, fake.Updated[0].CreatedUtc)
    Assert.Equal(t2, fake.Updated[0].UpdatedUtc)

[<Fact; Trait("Task", "T002")>]
let ``Notebook.update enforces 3-step precedence: domain, project/note, then citation membership`` () =
    let noteId = Guid.NewGuid()
    let original = storedNote noteId projectA "old" [] t0 t1

    let fake, store =
        makeFake
            (Set.singleton projectA)
            [ original ]
            (Map.ofList [ projectA, [ docAObj ] ])
            [ docAObj ]
            Set.empty

    // Domain error beats unknown project and unknown note.
    Assert.Equal(
        Error (NotebookApp.NotebookError.InvalidNote NoteValidationError.MissingTitle),
        NotebookApp.update store unknownProject unknownNote t2 "" "" [])

    // Unknown project beats unknown note and citation membership.
    Assert.Equal(
        Error NotebookApp.NotebookError.ProjectNotFound,
        NotebookApp.update store unknownProject unknownNote t2 "Ok" "" [ citation unknownDoc 1 None ])

    // Unknown / cross-project note beats citation membership.
    Assert.Equal(
        Error NotebookApp.NotebookError.NoteNotFound,
        NotebookApp.update store projectA unknownNote t2 "Ok" "" [ citation unknownDoc 1 None ])
    Assert.Equal(
        Error NotebookApp.NotebookError.NoteNotFound,
        NotebookApp.update store projectA unknownNote t2 "Ok" "" [ citation docA 1 None ])
    Assert.Empty(fake.Updated)

[<Fact; Trait("Task", "T002")>]
let ``Notebook.update retains unchanged historical citations, allows label edits/removal, and handles new citations`` () =
    let noteId = Guid.NewGuid()

    let original =
        storedNote
            noteId
            projectA
            "old"
            [ storedCitation docB "original-b.pdf" 2 (Some "antes") // docB: unassociated now
              storedCitation docC "original-c.pdf" 1 (Some "antes") // docC: deleted/pending now
              storedCitation docA "snapshot-a.pdf" 5 None ] // docA: still associated
            t0
            t1

    // Library file name for docA differs from the snapshot to prove the snapshot is kept.
    let renamedDocA = { docAObj with OriginalFileName = "renamed-a.pdf" }

    let fake, store =
        makeFake
            (Set.singleton projectA)
            [ original ]
            (Map.ofList [ projectA, [ renamedDocA; docCObj ] ])
            [ renamedDocA; docBObj; docCObj ]
            (Set.singleton docC)

    // Retain docB (label edited) and docC (label removed), drop docA explicitly,
    // and keep the docA pointer via a *new* page 7 citation.
    let updated =
        unwrap (
            NotebookApp.update
                store
                projectA
                noteId
                t3
                "edited"
                "body"
                [ citation docB 2 (Some "depois")
                  citation docC 1 None
                  citation docA 7 None ])

    Assert.Equal(t0, updated.CreatedUtc)
    Assert.Equal(t3, updated.UpdatedUtc)
    Assert.Equal(3, updated.Citations.Length)
    // Historical citations keep their snapshotted names and resolve dynamically.
    Assert.Equal("original-b.pdf", updated.Citations[0].DocumentFileName)
    Assert.Equal(Some "depois", updated.Citations[0].Label)
    Assert.Equal(CitationStatus.Unassociated, updated.Citations[0].Status)
    Assert.Equal("original-c.pdf", updated.Citations[1].DocumentFileName)
    Assert.Equal(None, updated.Citations[1].Label)
    Assert.Equal(CitationStatus.Available, updated.Citations[1].Status)
    // The new citation snapshots the *current* original file name.
    Assert.Equal("renamed-a.pdf", updated.Citations[2].DocumentFileName)
    Assert.Equal(CitationStatus.Available, updated.Citations[2].Status)
    // The persisted record carries the same snapshot decisions.
    Assert.Equal<string list>(
        [ "original-b.pdf"; "original-c.pdf"; "renamed-a.pdf" ],
        fake.Updated[0].Citations |> List.map (fun c -> c.DocumentFileName))

    // Explicit removal of every historical citation is allowed.
    let cleared = unwrap (NotebookApp.update store projectA noteId t3 "edited" "body" [])
    Assert.Empty(cleared.Citations)

[<Fact; Trait("Task", "T002")>]
let ``Notebook.update rejects new or page-changed citations to unassociated, deleted, pending, or out-of-range documents`` () =
    let noteId = Guid.NewGuid()

    let original =
        storedNote
            noteId
            projectA
            "old"
            [ storedCitation docB "original-b.pdf" 2 None
              storedCitation docA "snapshot-a.pdf" 5 None ]
            t0
            t1

    let fake, store =
        makeFake
            (Set.singleton projectA)
            [ original ]
            (Map.ofList [ projectA, [ docAObj; docCObj ] ])
            [ docAObj; docBObj; docCObj ]
            (Set.singleton docC)

    // New citation to an unassociated document.
    Assert.Equal(
        Error (NotebookApp.NotebookError.InvalidNote NoteValidationError.CitationDocumentNotInProject),
        NotebookApp.update store projectA noteId t2 "Ok" "" [ citation docB 3 None ])

    // Page-changed citation to an unassociated document (same doc, new page).
    Assert.Equal(
        Error (NotebookApp.NotebookError.InvalidNote NoteValidationError.CitationDocumentNotInProject),
        NotebookApp.update store projectA noteId t2 "Ok" "" [ citation docB 3 None; citation docB 2 None ])

    // New citation to a missing-from-library document.
    Assert.Equal(
        Error (NotebookApp.NotebookError.InvalidNote NoteValidationError.CitationDocumentNotInProject),
        NotebookApp.update store projectA noteId t2 "Ok" "" [ citation unknownDoc 1 None ])

    // New citation to a pending-deletion document (associated, but pending).
    Assert.Equal(
        Error (NotebookApp.NotebookError.InvalidNote NoteValidationError.CitationDocumentNotInProject),
        NotebookApp.update store projectA noteId t2 "Ok" "" [ citation docC 1 None ])

    // Page-changed citation beyond the associated document's page count.
    Assert.Equal(
        Error (NotebookApp.NotebookError.InvalidNote NoteValidationError.CitationPageOutOfRange),
        NotebookApp.update store projectA noteId t2 "Ok" "" [ citation docA 11 None ])

    Assert.Empty(fake.Updated)
