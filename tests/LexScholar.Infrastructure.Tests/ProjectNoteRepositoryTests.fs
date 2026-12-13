module LexScholar.Infrastructure.Tests.ProjectNoteRepositoryTests

open System
open System.IO
open Microsoft.Data.Sqlite
open Microsoft.EntityFrameworkCore
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure
open LexScholar.Infrastructure.Tests.SchemaTestSupport
open Xunit

let private sha = "0fcd00dc1ad92711575dfde326cda6c56b8fd83b0a01462cab6bfd012dcbe93b"

let private now = DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero)

let private storedCitation (documentId: Guid) : StoredNoteCitation =
    { DocumentId = documentId
      DocumentFileName = "artigo.pdf"
      PageNumber = 4
      Label = Some "Definição principal" }

let private storedNote (projectId: Guid) (noteId: Guid) (documentId: Guid) (updatedUtc: DateTimeOffset) : Notebook.StoredProjectNote =
    { Id = noteId
      ProjectId = projectId
      Title = "Revisão metodológica"
      Body = "## Hipótese\nTexto da nota."
      Citations = [ storedCitation documentId ]
      CreatedUtc = now
      UpdatedUtc = updatedUtc }

let private seedProject (directory: string) (projectId: Guid) =
    let workspaceId = Guid.NewGuid()

    do
        use db = WorkspaceDb.create directory
        db.Add(WorkspaceRow(Id = workspaceId, CreatedUtc = now)) |> ignore
        db.SaveChanges() |> ignore
        db.Add(ResearchProjectRow(Id = projectId, WorkspaceId = workspaceId, Name = $"Projeto {projectId:N}", NormalizedName = $"PROJETO-{projectId:N}".ToUpperInvariant(), CreatedUtc = now)) |> ignore
        db.SaveChanges() |> ignore

let private seedAssociatedDocument (connection: SqliteConnection) (projectId: Guid) (documentId: Guid) =
    execute connection $"INSERT INTO LibraryDocuments (Id, Sha256, StorageKey, OriginalFileName, ByteLength, PageCount, ImportedUtc) VALUES ('{documentId:D}', '{sha}', 'key-note-{documentId:N}', 'artigo.pdf', 1024, 10, '2026-12-10T12:00:00.0000000Z')"
    execute connection $"INSERT INTO ProjectDocuments (ProjectId, DocumentId, Role, AddedUtc) VALUES ('{projectId:D}', '{documentId:D}', 'FocusedSource', '2026-12-10T12:00:00.0000000Z')"

let private count (connection: SqliteConnection) sql =
    scalar connection sql :?> int64

let private pragmaStrings (connection: SqliteConnection) sql index =
    use command = connection.CreateCommand()
    command.CommandText <- sql
    use reader = command.ExecuteReader()
    [ while reader.Read() do yield reader.GetString(index) ]

[<Fact; Trait("Task", "T003")>]
let ``migration creates ProjectNotes with cascade FK, title check and listing index, matching the snapshot`` () =
    use directory = new TemporaryDirectory()
    WorkspaceDb.initialize directory.Path
    use connection = openConnection directory.Path

    Assert.True(tableExists connection "ProjectNotes", "Expected the ProjectNotes table.")
    Assert.Equal<string list>(
        [ "Id"; "ProjectId"; "Title"; "Body"; "Citations"; "CreatedUtc"; "UpdatedUtc" ],
        pragmaStrings connection "PRAGMA table_info(ProjectNotes)" 1)

    // Exactly one foreign key: ProjectId -> ResearchProjects(Id) ON DELETE CASCADE.
    // In particular there is no FK to LibraryDocuments or ProjectDocuments.
    use command = connection.CreateCommand()
    command.CommandText <- "PRAGMA foreign_key_list(ProjectNotes)"
    use reader = command.ExecuteReader()
    let mutable foreignKeys = 0
    let mutable foreignKeyTable = ""
    let mutable foreignKeyFrom = ""
    let mutable foreignKeyTo = ""
    let mutable onDelete = ""

    while reader.Read() do
        foreignKeys <- foreignKeys + 1
        foreignKeyTable <- reader.GetString(2)
        foreignKeyFrom <- reader.GetString(3)
        foreignKeyTo <- reader.GetString(4)
        onDelete <- reader.GetString(6)

    Assert.Equal(1, foreignKeys)
    Assert.Equal("ResearchProjects", foreignKeyTable)
    Assert.Equal("ProjectId", foreignKeyFrom)
    Assert.Equal("Id", foreignKeyTo)
    Assert.Equal("CASCADE", onDelete)

    Assert.Equal<string list>(
        [ "ProjectId"; "UpdatedUtc"; "Id" ],
        pragmaStrings connection "PRAGMA index_info(IX_ProjectNotes_ProjectId_UpdatedUtc)" 2)

    let projectId = Guid.NewGuid()
    seedProject directory.Path projectId
    let noteId = Guid.NewGuid()

    // Blank titles are rejected by the CHECK constraint.
    assertConstraint (fun () ->
        execute connection $"INSERT INTO ProjectNotes (Id, ProjectId, Title, Body, Citations, CreatedUtc, UpdatedUtc) VALUES ('{noteId:D}', '{projectId:D}', '   ', '', '{{\"version\":1,\"citations\":[]}}', '2026-12-10T12:00:00.0000000Z', '2026-12-10T12:00:00.0000000Z')")
    // A note cannot point at a missing project.
    assertConstraint (fun () ->
        execute connection $"INSERT INTO ProjectNotes (Id, ProjectId, Title, Body, Citations, CreatedUtc, UpdatedUtc) VALUES ('{Guid.NewGuid():D}', '{Guid.NewGuid():D}', 'Nota', '', '{{\"version\":1,\"citations\":[]}}', '2026-12-10T12:00:00.0000000Z', '2026-12-10T12:00:00.0000000Z')")
    Assert.Equal(0L, count connection "SELECT count(*) FROM ProjectNotes")

    use db = WorkspaceDb.create directory.Path
    Assert.Contains("20261210000000_ProjectNotes", db.Database.GetAppliedMigrations())
    Assert.Empty(db.Database.GetPendingMigrations())
    Assert.False(db.Database.HasPendingModelChanges())

[<Fact; Trait("Task", "T003")>]
let ``notes survive document unassociation and library deletion but cascade with their project`` () =
    use directory = new TemporaryDirectory()
    WorkspaceDb.initialize directory.Path
    let projectId, documentId, noteId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
    seedProject directory.Path projectId

    use connection = openConnection directory.Path
    seedAssociatedDocument connection projectId documentId

    let note = storedNote projectId noteId documentId now
    ProjectNoteRepository.insert directory.Path note
    Assert.Equal(Some note, ProjectNoteRepository.find directory.Path projectId noteId)

    // Removing the cited PDF from the project leaves the note (and its snapshot) intact.
    execute connection $"DELETE FROM ProjectDocuments WHERE ProjectId = '{projectId:D}' AND DocumentId = '{documentId:D}'"
    Assert.Equal(Some note, ProjectNoteRepository.find directory.Path projectId noteId)

    // Deleting the cited PDF from the library also leaves the note intact.
    execute connection $"DELETE FROM LibraryDocuments WHERE Id = '{documentId:D}'"
    Assert.Equal(Some note, ProjectNoteRepository.find directory.Path projectId noteId)
    Assert.Equal(1L, count connection "SELECT count(*) FROM ProjectNotes")

    // Deleting the owning project cascades to its notes.
    execute connection $"DELETE FROM ResearchProjects WHERE Id = '{projectId:D}'"
    Assert.Equal(None, ProjectNoteRepository.find directory.Path projectId noteId)
    Assert.Equal(0L, count connection "SELECT count(*) FROM ProjectNotes")

[<Fact; Trait("Task", "T003")>]
let ``citation serialization round trips the version 1 envelope`` () =
    let documentId = Guid.NewGuid()
    let citations: StoredNoteCitation list =
        [ storedCitation documentId
          { DocumentId = Guid.NewGuid()
            DocumentFileName = "outro.pdf"
            PageNumber = 1
            Label = None } ]

    let serialized = ProjectNoteRepository.serializeCitations citations
    Assert.Contains("\"version\":1", serialized)
    Assert.Contains("\"citations\":[", serialized)
    Assert.Contains(documentId.ToString("D"), serialized)
    Assert.Equal<StoredNoteCitation list>(citations, ProjectNoteRepository.deserializeCitations serialized)
    Assert.Equal<StoredNoteCitation list>([], ProjectNoteRepository.deserializeCitations (ProjectNoteRepository.serializeCitations []))

[<Fact; Trait("Task", "T003")>]
let ``citation deserialization fails closed on unknown versions and malformed payloads`` () =
    let documentId = Guid.NewGuid().ToString("D")

    let malformed =
        [ "not json"
          "[]"
          "{}"
          "{\"version\":2,\"citations\":[]}"
          "{\"version\":\"1\",\"citations\":[]}"
          "{\"version\":1}"
          "{\"version\":1,\"citations\":{}}"
          "{\"version\":1,\"citations\":[1]}"
          $"{{\"version\":1,\"citations\":[{{\"documentId\":\"not-a-guid\",\"documentFileName\":\"a.pdf\",\"pageNumber\":1,\"label\":null}}]}}"
          $"{{\"version\":1,\"citations\":[{{\"documentId\":\"{Guid.Empty:D}\",\"documentFileName\":\"a.pdf\",\"pageNumber\":1,\"label\":null}}]}}"
          $"{{\"version\":1,\"citations\":[{{\"documentId\":\"{documentId}\",\"documentFileName\":\"\",\"pageNumber\":1,\"label\":null}}]}}"
          $"{{\"version\":1,\"citations\":[{{\"documentId\":\"{documentId}\",\"documentFileName\":\"a.pdf\",\"pageNumber\":0,\"label\":null}}]}}"
          $"{{\"version\":1,\"citations\":[{{\"documentId\":\"{documentId}\",\"documentFileName\":\"a.pdf\",\"pageNumber\":1.5,\"label\":null}}]}}"
          $"{{\"version\":1,\"citations\":[{{\"documentId\":\"{documentId}\",\"documentFileName\":\"a.pdf\",\"pageNumber\":1,\"label\":7}}]}}" ]

    for payload in malformed do
        Assert.Throws<InvalidDataException>(fun () -> ProjectNoteRepository.deserializeCitations payload |> ignore) |> ignore

[<Fact; Trait("Task", "T003")>]
let ``repository CRUD scopes notes to their project and orders by updated time then id`` () =
    use directory = new TemporaryDirectory()
    WorkspaceDb.initialize directory.Path
    let projectId, otherProjectId, documentId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
    seedProject directory.Path projectId
    seedProject directory.Path otherProjectId

    use connection = openConnection directory.Path
    seedAssociatedDocument connection projectId documentId

    let lowId = Guid.Parse("10000000-0000-0000-0000-000000000001")
    let highId = Guid.Parse("10000000-0000-0000-0000-000000000002")
    let newestId = Guid.Parse("10000000-0000-0000-0000-000000000003")
    let otherNote = storedNote otherProjectId (Guid.NewGuid()) documentId now

    // Insert newest last and the tie pair in reverse id order.
    ProjectNoteRepository.insert directory.Path (storedNote projectId highId documentId now)
    ProjectNoteRepository.insert directory.Path (storedNote projectId lowId documentId now)
    ProjectNoteRepository.insert directory.Path (storedNote projectId newestId documentId (now.AddMinutes(5.0)))
    ProjectNoteRepository.insert directory.Path otherNote

    Assert.Equal<Guid list>([ newestId; lowId; highId ], ProjectNoteRepository.listByProject directory.Path projectId |> List.map _.Id)
    Assert.Equal<Guid list>([ otherNote.Id ], ProjectNoteRepository.listByProject directory.Path otherProjectId |> List.map _.Id)
    Assert.Equal(None, ProjectNoteRepository.find directory.Path otherProjectId lowId)

    let updated = { storedNote projectId lowId documentId now with Title = "Título editado"; Body = "Corpo editado"; UpdatedUtc = now.AddMinutes(10.0); Citations = [] }
    ProjectNoteRepository.update directory.Path updated
    Assert.Equal(Some updated, ProjectNoteRepository.find directory.Path projectId lowId)
    Assert.Equal(lowId, ProjectNoteRepository.listByProject directory.Path projectId |> List.head |> _.Id)

    ProjectNoteRepository.delete directory.Path projectId lowId
    Assert.Equal(None, ProjectNoteRepository.find directory.Path projectId lowId)
    // Deleting again (or under the wrong project) is a no-op, never an error.
    ProjectNoteRepository.delete directory.Path projectId lowId
    ProjectNoteRepository.delete directory.Path otherProjectId highId
    Assert.Equal<Guid list>([ newestId; highId ], ProjectNoteRepository.listByProject directory.Path projectId |> List.map _.Id)

[<Fact; Trait("Task", "T003")>]
let ``storeFor drives the application notebook workflow end to end`` () =
    use directory = new TemporaryDirectory()
    WorkspaceDb.initialize directory.Path
    let projectId, documentId, noteId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
    seedProject directory.Path projectId

    use connection = openConnection directory.Path
    seedAssociatedDocument connection projectId documentId

    let store = ProjectNoteRepository.storeFor directory.Path
    Assert.True(store.ProjectExists projectId)
    Assert.False(store.ProjectExists (Guid.NewGuid()))
    Assert.False(store.IsPendingDeletion documentId)
    Assert.Equal<Guid list>([ documentId ], store.ProjectDocuments projectId |> List.map _.Id)
    Assert.Equal<Guid list>([ documentId ], store.LibraryDocuments() |> List.map _.Id)

    let citation: CitationInput = { DocumentId = documentId; PageNumber = 4; Label = Some "Definição principal" }

    let created =
        match LexScholar.Application.Notebook.create store projectId noteId now "Revisão" "Texto" [ citation ] with
        | Ok note -> note
        | Error err -> failwithf "Expected creation to succeed, got %A." err

    Assert.Equal(noteId, created.Id)
    Assert.Equal(LexScholar.Domain.CitationStatus.Available, created.Citations.Head.Status)
    Assert.Equal(Some "artigo.pdf", Some created.Citations.Head.DocumentFileName)

    let updatedAt = now.AddMinutes(15.0)

    let updated =
        match LexScholar.Application.Notebook.update store projectId noteId updatedAt "Revisão II" "Texto II" [ citation ] with
        | Ok note -> note
        | Error err -> failwithf "Expected update to succeed, got %A." err

    Assert.Equal("Revisão II", updated.Title)
    Assert.Equal(now, updated.CreatedUtc)
    Assert.Equal(updatedAt, updated.UpdatedUtc)
    Assert.Equal<Guid list>([ noteId ], LexScholar.Application.Notebook.list store projectId |> (function Ok notes -> notes | Error _ -> []) |> List.map _.Id)

    match LexScholar.Application.Notebook.delete store projectId noteId with
    | Ok () -> ()
    | Error err -> failwithf "Expected deletion to succeed, got %A." err

    Assert.Equal(None, store.FindNote projectId noteId)
    Assert.Equal(Error Notebook.NotebookError.NoteNotFound, LexScholar.Application.Notebook.get store projectId noteId)
