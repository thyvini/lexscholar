module LexScholar.Server.Tests.QaEntryRepositoryTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open Microsoft.EntityFrameworkCore
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure
open Xunit

let private now = DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero)

let private sha = "0fcd00dc1ad92711575dfde326cda6c56b8fd83b0a01462cab6bfd012dcbe93b"

let private openConnection directory =
    let connection = new SqliteConnection(WorkspaceDb.connectionString directory)
    connection.Open()
    connection

let private execute (connection: SqliteConnection) sql =
    use command = connection.CreateCommand()
    command.CommandText <- sql
    command.ExecuteNonQuery() |> ignore

let private scalar (connection: SqliteConnection) sql =
    use command = connection.CreateCommand()
    command.CommandText <- sql
    command.ExecuteScalar()

let private count (connection: SqliteConnection) sql : int64 = scalar connection sql :?> int64

let private pragmaStrings (connection: SqliteConnection) sql index =
    use command = connection.CreateCommand()
    command.CommandText <- sql
    use reader = command.ExecuteReader()
    [ while reader.Read() do yield reader.GetString(index) ]

let private tableExists (connection: SqliteConnection) table =
    count connection $"SELECT count(*) FROM sqlite_master WHERE type='table' AND name='{table}'" = 1L

let private seedProject (directory: string) (projectId: Guid) =
    let workspaceId = Guid.NewGuid()
    use db = WorkspaceDb.create directory
    db.Add(WorkspaceRow(Id = workspaceId, CreatedUtc = now)) |> ignore
    db.SaveChanges() |> ignore
    db.Add(ResearchProjectRow(Id = projectId, WorkspaceId = workspaceId, Name = $"Projeto {projectId:N}", NormalizedName = $"PROJETO-{projectId:N}".ToUpperInvariant(), CreatedUtc = now)) |> ignore
    db.SaveChanges() |> ignore

let private seedDocument (directory: string) (documentId: Guid) =
    use connection = openConnection directory
    execute connection $"INSERT INTO LibraryDocuments (Id, Sha256, StorageKey, OriginalFileName, ByteLength, PageCount, ImportedUtc) VALUES ('{documentId:D}', '{sha}', 'key-qa-{documentId:N}', 'artigo.pdf', 1024, 10, '2026-12-14T12:00:00.0000000Z')"

let private seedAssociatedDocument (directory: string) (projectId: Guid) (documentId: Guid) =
    seedDocument directory documentId
    use connection = openConnection directory
    execute connection $"INSERT INTO ProjectDocuments (ProjectId, DocumentId, Role, AddedUtc) VALUES ('{projectId:D}', '{documentId:D}', 'FocusedSource', '2026-12-14T12:00:00.0000000Z')"

let private storedEntry (id: Guid) (scope: RetrievalScope) (createdUtc: DateTimeOffset) : StoredQaEntry =
    let citedDocumentId =
        match scope with
        | RetrievalScope.Document documentId -> documentId
        | _ -> Guid.Parse("20000000-0000-0000-0000-0000000000aa")

    { Id = id
      Scope = scope
      ScopeDocumentFileName =
        match scope with
        | RetrievalScope.Document _ -> Some "artigo.pdf"
        | _ -> None
      Question = "Qual é o prazo?"
      InsufficientEvidence = false
      Points =
        [ { Text = "O prazo é dezembro."
            Citations =
              [ { DocumentId = citedDocumentId
                  OriginalFileName = "artigo.pdf"
                  PageNumber = 4 } ] } ]
      DroppedCitationsCount = 1
      Coverage =
        { TotalDocuments = 3
          IndexedDocuments = 2
          PendingDocuments = 1
          FailedDocuments = 0
          UnreadablePages = 5 }
      Provenance =
        { ProviderLabel = "Serviço local"
          ServiceHost = "127.0.0.1"
          Model = "qwen2.5:7b"
          InspectedPassageCount = 2
          InspectedDocumentCount = 1 }
      CreatedUtc = createdUtc }

[<Fact; Trait("Task", "T003")>]
let ``migration creates QaEntries with project cascade FK, no document FK, and indexes, matching the snapshot`` () =
    use workspace = TemporaryWorkspace.Create()
    WorkspaceDb.initialize workspace.Root
    use connection = openConnection workspace.Root

    Assert.True(tableExists connection "QaEntries", "Expected the QaEntries table.")
    Assert.Equal<string list>(
        [ "Id"; "ScopeKind"; "ProjectId"; "DocumentId"; "ScopeDocumentFileName"; "Question"; "PayloadJson"; "CreatedUtc" ],
        pragmaStrings connection "PRAGMA table_info(QaEntries)" 1)

    // Exactly one foreign key: ProjectId -> ResearchProjects(Id) ON DELETE CASCADE.
    // In particular DocumentId deliberately has no FK to LibraryDocuments.
    use command = connection.CreateCommand()
    command.CommandText <- "PRAGMA foreign_key_list(QaEntries)"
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
        [ "CreatedUtc"; "Id" ],
        pragmaStrings connection "PRAGMA index_info(IX_QaEntries_CreatedUtc_Id)" 2)
    Assert.Equal<string list>(
        [ "ProjectId"; "CreatedUtc"; "Id" ],
        pragmaStrings connection "PRAGMA index_info(IX_QaEntries_ProjectId_CreatedUtc_Id)" 2)
    Assert.Equal<string list>(
        [ "DocumentId"; "CreatedUtc"; "Id" ],
        pragmaStrings connection "PRAGMA index_info(IX_QaEntries_DocumentId_CreatedUtc_Id)" 2)

    let projectId = Guid.NewGuid()
    seedProject workspace.Root projectId
    let entryId = Guid.NewGuid()

    // A Q&A entry cannot point at a missing project.
    let missingProject =
        Assert.Throws<SqliteException>(fun () ->
            execute connection $"INSERT INTO QaEntries (Id, ScopeKind, ProjectId, DocumentId, ScopeDocumentFileName, Question, PayloadJson, CreatedUtc) VALUES ('{entryId:D}', 'project', '{Guid.NewGuid():D}', NULL, NULL, 'Pergunta?', '{{\"version\":1}}', '2026-12-14T12:00:00.0000000Z')")
    Assert.Equal(19, missingProject.SqliteErrorCode)
    Assert.Equal(0L, count connection "SELECT count(*) FROM QaEntries")

    use db = WorkspaceDb.create workspace.Root
    Assert.Contains("20261214000000_QaEntries", db.Database.GetAppliedMigrations())
    Assert.Empty(db.Database.GetPendingMigrations())
    Assert.False(db.Database.HasPendingModelChanges())

[<Fact; Trait("Task", "T003")>]
let ``repository round trips entries across scopes ordered by created time then id, and delete reports existence`` () =
    use workspace = TemporaryWorkspace.Create()
    WorkspaceDb.initialize workspace.Root
    let projectId, otherProjectId, documentId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
    seedProject workspace.Root projectId
    seedProject workspace.Root otherProjectId
    seedDocument workspace.Root documentId

    let lowId = Guid.Parse("10000000-0000-0000-0000-000000000001")
    let highId = Guid.Parse("10000000-0000-0000-0000-000000000002")
    let newestId = Guid.Parse("10000000-0000-0000-0000-000000000003")
    let oldestId = Guid.Parse("10000000-0000-0000-0000-000000000004")
    let documentEntryId = Guid.Parse("10000000-0000-0000-0000-000000000005")

    let projectEntry = storedEntry lowId (RetrievalScope.Project projectId) now
    let newestEntry = storedEntry newestId (RetrievalScope.Project projectId) (now.AddMinutes(5.0))
    let otherProjectEntry = storedEntry oldestId (RetrievalScope.Project otherProjectId) (now.AddMinutes(-5.0))
    let libraryEntry = storedEntry highId RetrievalScope.Library now
    let documentEntry = storedEntry documentEntryId (RetrievalScope.Document documentId) (now.AddMinutes(-10.0))

    // Insert the tie pair and the newest entry out of order.
    QaEntryRepository.insertEntry workspace.Root projectEntry
    QaEntryRepository.insertEntry workspace.Root libraryEntry
    QaEntryRepository.insertEntry workspace.Root newestEntry
    QaEntryRepository.insertEntry workspace.Root documentEntry
    QaEntryRepository.insertEntry workspace.Root otherProjectEntry

    Assert.Equal(Some projectEntry, QaEntryRepository.findEntry workspace.Root lowId)
    Assert.Equal(Some documentEntry, QaEntryRepository.findEntry workspace.Root documentEntryId)
    Assert.Equal(None, QaEntryRepository.findEntry workspace.Root (Guid.NewGuid()))

    Assert.Equal<Guid list>(
        [ newestId; lowId; highId; oldestId; documentEntryId ],
        QaEntryRepository.listEntries workspace.Root None |> List.map _.Id)
    Assert.Equal<Guid list>(
        [ newestId; lowId ],
        QaEntryRepository.listEntries workspace.Root (Some (RetrievalScope.Project projectId)) |> List.map _.Id)
    Assert.Equal<Guid list>(
        [ highId ],
        QaEntryRepository.listEntries workspace.Root (Some RetrievalScope.Library) |> List.map _.Id)
    Assert.Equal<Guid list>(
        [ documentEntryId ],
        QaEntryRepository.listEntries workspace.Root (Some (RetrievalScope.Document documentId)) |> List.map _.Id)
    Assert.Equal<StoredQaEntry list>(
        [],
        QaEntryRepository.listEntries workspace.Root (Some (RetrievalScope.Document (Guid.NewGuid()))))

    Assert.True(QaEntryRepository.deleteEntry workspace.Root lowId)
    Assert.False(QaEntryRepository.deleteEntry workspace.Root lowId)
    Assert.Equal(None, QaEntryRepository.findEntry workspace.Root lowId)
    Assert.Equal<Guid list>(
        [ newestId ],
        QaEntryRepository.listEntries workspace.Root (Some (RetrievalScope.Project projectId)) |> List.map _.Id)

[<Fact; Trait("Task", "T003")>]
let ``deleting a project cascades only its project-scoped entries`` () =
    use workspace = TemporaryWorkspace.Create()
    WorkspaceDb.initialize workspace.Root
    let projectId, documentId = Guid.NewGuid(), Guid.NewGuid()
    seedProject workspace.Root projectId
    seedDocument workspace.Root documentId

    let projectEntry = storedEntry (Guid.NewGuid()) (RetrievalScope.Project projectId) now
    let libraryEntry = storedEntry (Guid.NewGuid()) RetrievalScope.Library now
    let documentEntry = storedEntry (Guid.NewGuid()) (RetrievalScope.Document documentId) now

    QaEntryRepository.insertEntry workspace.Root projectEntry
    QaEntryRepository.insertEntry workspace.Root libraryEntry
    QaEntryRepository.insertEntry workspace.Root documentEntry

    use connection = openConnection workspace.Root
    execute connection $"DELETE FROM ResearchProjects WHERE Id = '{projectId:D}'"

    Assert.Equal(None, QaEntryRepository.findEntry workspace.Root projectEntry.Id)
    Assert.Equal(Some libraryEntry, QaEntryRepository.findEntry workspace.Root libraryEntry.Id)
    Assert.Equal(Some documentEntry, QaEntryRepository.findEntry workspace.Root documentEntry.Id)
    Assert.Equal(2L, count connection "SELECT count(*) FROM QaEntries")

[<Fact; Trait("Task", "T003")>]
let ``deleting a library document leaves saved Q&A entries intact`` () =
    use workspace = TemporaryWorkspace.Create()
    WorkspaceDb.initialize workspace.Root
    let projectId, documentId = Guid.NewGuid(), Guid.NewGuid()
    seedProject workspace.Root projectId
    seedAssociatedDocument workspace.Root projectId documentId

    let entry = storedEntry (Guid.NewGuid()) (RetrievalScope.Project projectId) now
    QaEntryRepository.insertEntry workspace.Root entry

    use connection = openConnection workspace.Root
    // Unassociate first (ProjectDocuments FK is Restrict); QaEntries has no
    // document FK, so the library deletion itself cannot fail or cascade.
    execute connection $"DELETE FROM ProjectDocuments WHERE ProjectId = '{projectId:D}' AND DocumentId = '{documentId:D}'"
    execute connection $"DELETE FROM LibraryDocuments WHERE Id = '{documentId:D}'"

    Assert.Equal(Some entry, QaEntryRepository.findEntry workspace.Root entry.Id)
    Assert.Equal(1L, count connection "SELECT count(*) FROM QaEntries")

[<Fact; Trait("Task", "T003")>]
let ``payload serialization round trips the version 1 envelope`` () =
    let entry = storedEntry (Guid.NewGuid()) RetrievalScope.Library now
    let payload: QaEntryRepository.QaPayload =
        { InsufficientEvidence = entry.InsufficientEvidence
          DroppedCitationsCount = entry.DroppedCitationsCount
          Points = entry.Points
          Coverage = entry.Coverage
          Provenance = entry.Provenance }

    let serialized = QaEntryRepository.serializePayload payload
    Assert.Contains("\"version\":1", serialized)
    Assert.Contains("\"insufficientEvidence\":false", serialized)
    Assert.Contains("\"droppedCitationsCount\":1", serialized)
    Assert.Contains("\"points\":[", serialized)
    Assert.Contains("\"originalFileName\":\"artigo.pdf\"", serialized)
    Assert.Contains("\"totalDocuments\":3", serialized)
    Assert.Contains("\"providerLabel\":\"Serviço local\"", serialized)
    Assert.Equal(payload, QaEntryRepository.deserializePayload serialized)

[<Fact; Trait("Task", "T003")>]
let ``payload deserialization fails closed on unknown versions and malformed payloads`` () =
    let documentId = Guid.NewGuid().ToString("D")

    let validCoverage = "{\"totalDocuments\":1,\"indexedDocuments\":1,\"pendingDocuments\":0,\"failedDocuments\":0,\"unreadablePages\":0}"
    let validProvenance = "{\"providerLabel\":\"Local\",\"serviceHost\":\"127.0.0.1\",\"model\":\"m\",\"inspectedPassageCount\":1,\"inspectedDocumentCount\":1}"

    let envelope insufficient dropped points coverage provenance =
        $"{{\"version\":1,\"insufficientEvidence\":{insufficient},\"droppedCitationsCount\":{dropped},\"points\":{points},\"coverage\":{coverage},\"provenance\":{provenance}}}"

    let validPoint =
        $"{{\"text\":\"Resposta.\",\"citations\":[{{\"documentId\":\"{documentId}\",\"originalFileName\":\"a.pdf\",\"pageNumber\":1}}]}}"

    let malformed =
        [ "not json"
          "[]"
          "{}"
          "{\"version\":2,\"insufficientEvidence\":false,\"droppedCitationsCount\":0,\"points\":[],\"coverage\":" + validCoverage + ",\"provenance\":" + validProvenance + "}"
          "{\"version\":\"1\",\"insufficientEvidence\":false,\"droppedCitationsCount\":0,\"points\":[],\"coverage\":" + validCoverage + ",\"provenance\":" + validProvenance + "}"
          envelope "0" "0" "[]" validCoverage validProvenance
          envelope "\"false\"" "0" "[]" validCoverage validProvenance
          envelope "false" "-1" "[]" validCoverage validProvenance
          envelope "false" "0" "{}" validCoverage validProvenance
          envelope "false" "0" "[1]" validCoverage validProvenance
          envelope "false" "0" "[{\"citations\":[]}]" validCoverage validProvenance
          envelope "false" "0" "[{\"text\":\"  \",\"citations\":[]}]" validCoverage validProvenance
          envelope "false" "0" "[{\"text\":\"x\"}]" validCoverage validProvenance
          envelope "false" "0" $"[{{\"text\":\"x\",\"citations\":[{{\"documentId\":\"not-a-guid\",\"originalFileName\":\"a.pdf\",\"pageNumber\":1}}]}}]" validCoverage validProvenance
          envelope "false" "0" $"[{{\"text\":\"x\",\"citations\":[{{\"documentId\":\"{Guid.Empty:D}\",\"originalFileName\":\"a.pdf\",\"pageNumber\":1}}]}}]" validCoverage validProvenance
          envelope "false" "0" $"[{{\"text\":\"x\",\"citations\":[{{\"documentId\":\"{documentId}\",\"originalFileName\":\"\",\"pageNumber\":1}}]}}]" validCoverage validProvenance
          envelope "false" "0" $"[{{\"text\":\"x\",\"citations\":[{{\"documentId\":\"{documentId}\",\"originalFileName\":\"a.pdf\",\"pageNumber\":0}}]}}]" validCoverage validProvenance
          envelope "false" "0" $"[{{\"text\":\"x\",\"citations\":[{{\"documentId\":\"{documentId}\",\"originalFileName\":\"a.pdf\",\"pageNumber\":1.5}}]}}]" validCoverage validProvenance
          envelope "false" "0" "[]" "{\"indexedDocuments\":1}" validProvenance
          envelope "false" "0" "[]" (validCoverage.Replace("\"totalDocuments\":1", "\"totalDocuments\":-1")) validProvenance
          envelope "false" "0" "[]" validCoverage "{\"providerLabel\":\"Local\",\"serviceHost\":\"127.0.0.1\"}"
          envelope "false" "0" "[]" validCoverage (validProvenance.Replace("\"model\":\"m\"", "\"model\":\"  \""))
          envelope "false" "0" "[]" validCoverage (validProvenance.Replace("\"inspectedPassageCount\":1", "\"inspectedPassageCount\":-1"))
          envelope "false" "0" "[]" validCoverage validProvenance
          envelope "false" "0" $"[{validPoint}]" validCoverage (validProvenance.Replace("\"inspectedPassageCount\":1", "\"inspectedPassageCount\":0"))
          envelope "false" "0" $"[{validPoint}]" validCoverage (validProvenance.Replace("\"inspectedDocumentCount\":1", "\"inspectedDocumentCount\":0")) ]

    for payload in malformed do
        Assert.Throws<InvalidDataException>(fun () -> QaEntryRepository.deserializePayload payload |> ignore) |> ignore

    // The well-formed envelope those cases were mutated from still parses.
    Assert.Equal(1, (QaEntryRepository.deserializePayload (envelope "false" "0" $"[{validPoint}]" validCoverage validProvenance)).Points.Length)

[<Fact; Trait("Task", "T003")>]
let ``decoding rows fails closed on invalid scope data and malformed stored payloads`` () =
    use workspace = TemporaryWorkspace.Create()
    WorkspaceDb.initialize workspace.Root
    let projectId, documentId = Guid.NewGuid(), Guid.NewGuid()
    seedProject workspace.Root projectId
    seedDocument workspace.Root documentId

    let entry = storedEntry (Guid.NewGuid()) (RetrievalScope.Project projectId) now
    QaEntryRepository.insertEntry workspace.Root entry

    use connection = openConnection workspace.Root

    // UnknownScopeKind is rejected instead of being guessed at.
    execute connection $"UPDATE QaEntries SET ScopeKind = 'bogus' WHERE Id = '{entry.Id:D}'"
    Assert.Throws<InvalidDataException>(fun () -> QaEntryRepository.listEntries workspace.Root None |> ignore) |> ignore
    Assert.Throws<InvalidDataException>(fun () -> QaEntryRepository.findEntry workspace.Root entry.Id |> ignore) |> ignore

    // A project row without its ProjectId is inconsistent stored data.
    execute connection $"UPDATE QaEntries SET ScopeKind = 'project', ProjectId = NULL WHERE Id = '{entry.Id:D}'"
    Assert.Throws<InvalidDataException>(fun () -> QaEntryRepository.findEntry workspace.Root entry.Id |> ignore) |> ignore

    // A library row carrying a project or document id is inconsistent.
    execute connection $"UPDATE QaEntries SET ScopeKind = 'library', ProjectId = '{projectId:D}' WHERE Id = '{entry.Id:D}'"
    Assert.Throws<InvalidDataException>(fun () -> QaEntryRepository.findEntry workspace.Root entry.Id |> ignore) |> ignore

    // A document row without its DocumentId or without its ScopeDocumentFileName is inconsistent.
    execute connection $"UPDATE QaEntries SET ScopeKind = 'document', ProjectId = NULL, DocumentId = NULL, ScopeDocumentFileName = 'artigo.pdf' WHERE Id = '{entry.Id:D}'"
    Assert.Throws<InvalidDataException>(fun () -> QaEntryRepository.findEntry workspace.Root entry.Id |> ignore) |> ignore
    execute connection $"UPDATE QaEntries SET ScopeKind = 'document', ProjectId = NULL, DocumentId = '{documentId:D}', ScopeDocumentFileName = NULL WHERE Id = '{entry.Id:D}'"
    Assert.Throws<InvalidDataException>(fun () -> QaEntryRepository.findEntry workspace.Root entry.Id |> ignore) |> ignore
    // Inserting a non-document entry carrying a ScopeDocumentFileName fails closed instead of silently dropping it.
    let badLibrary = { storedEntry (Guid.NewGuid()) RetrievalScope.Library now with ScopeDocumentFileName = Some "extra.pdf" }
    Assert.Throws<InvalidDataException>(fun () -> QaEntryRepository.insertEntry workspace.Root badLibrary) |> ignore

    // Malformed and unknown-version payloads fail closed on read.
    execute connection $"UPDATE QaEntries SET ScopeKind = 'project', ProjectId = '{projectId:D}', DocumentId = NULL, ScopeDocumentFileName = NULL, PayloadJson = 'not json' WHERE Id = '{entry.Id:D}'"
    Assert.Throws<InvalidDataException>(fun () -> QaEntryRepository.findEntry workspace.Root entry.Id |> ignore) |> ignore

    execute connection $"UPDATE QaEntries SET PayloadJson = '{{\"version\":999,\"insufficientEvidence\":false,\"droppedCitationsCount\":0,\"points\":[],\"coverage\":{{\"totalDocuments\":0,\"indexedDocuments\":0,\"pendingDocuments\":0,\"failedDocuments\":0,\"unreadablePages\":0}},\"provenance\":{{\"providerLabel\":\"L\",\"serviceHost\":\"h\",\"model\":\"m\",\"inspectedPassageCount\":0,\"inspectedDocumentCount\":0}}}}' WHERE Id = '{entry.Id:D}'"
    Assert.Throws<InvalidDataException>(fun () -> QaEntryRepository.findEntry workspace.Root entry.Id |> ignore) |> ignore

    // A blank question is invalid stored data, never defaulted.
    let validPayload =
        QaEntryRepository.serializePayload
            { InsufficientEvidence = entry.InsufficientEvidence
              DroppedCitationsCount = entry.DroppedCitationsCount
              Points = entry.Points
              Coverage = entry.Coverage
              Provenance = entry.Provenance }
    execute connection $"UPDATE QaEntries SET PayloadJson = '{validPayload}', Question = '   ' WHERE Id = '{entry.Id:D}'"
    Assert.Throws<InvalidDataException>(fun () -> QaEntryRepository.findEntry workspace.Root entry.Id |> ignore) |> ignore

    // decodeRow (the seam LibraryExportSnapshot reuses) applies the same checks.
    let badRow =
        QaEntryRow(
            Id = entry.Id,
            ScopeKind = "document",
            ProjectId = Nullable(),
            DocumentId = Nullable(documentId),
            ScopeDocumentFileName = "  ",
            Question = entry.Question,
            PayloadJson = QaEntryRepository.serializePayload { InsufficientEvidence = entry.InsufficientEvidence; DroppedCitationsCount = entry.DroppedCitationsCount; Points = entry.Points; Coverage = entry.Coverage; Provenance = entry.Provenance },
            CreatedUtc = now)
    Assert.Throws<InvalidDataException>(fun () -> QaEntryRepository.decodeRow badRow |> ignore) |> ignore

[<Fact; Trait("Task", "T003")>]
let ``storeFor drives the application questions workflow end to end`` () =
    use workspace = TemporaryWorkspace.Create()
    WorkspaceDb.initialize workspace.Root
    let projectId, documentId = Guid.NewGuid(), Guid.NewGuid()
    seedProject workspace.Root projectId
    seedAssociatedDocument workspace.Root projectId documentId

    let store = QaEntryRepository.storeFor workspace.Root
    Assert.Equal<Set<Guid>>(Set.ofList [ documentId ], store.ProjectDocuments projectId)
    Assert.True(store.LibraryDocuments().ContainsKey documentId)
    Assert.False(store.IsPendingDeletion documentId)

    let retrievedPageText: IndexedPageContent =
        { DocumentId = documentId; OriginalFileName = "artigo.pdf"; PageNumber = 4; Text = "O prazo termina em dezembro." }

    let retrievalStore: Retrieval.Store =
        { ProjectExists = fun id -> id = projectId
          DocumentExists = fun id -> id = documentId
          Search = fun _ _ _ _ -> failwith "No retrieval search is expected in this test."
          GetDocumentIndex = fun _ -> None
          GetScopeCoverage =
            fun _ ->
                { TotalDocuments = 1; IndexedDocuments = 1; PendingDocuments = 0; FailedDocuments = 0; UnreadablePages = 0; DocumentsWithUnreadablePages = 0; FullyUnreadableDocuments = 0 }
          GetPageTexts = fun _ -> [ retrievedPageText ] }

    let questionText =
        match QuestionText.create "Qual é o prazo?" with
        | Ok value -> value
        | Error err -> failwithf "Expected a valid question, got %A." err

    let prepared: Questions.PreparedEvidence =
        { Question = questionText
          Scope = RetrievalScope.Project projectId
          ScopeDocumentFileName = None
          Passages =
            [ { DocumentId = documentId
                OriginalFileName = "artigo.pdf"
                PageNumber = 4
                Text = retrievedPageText.Text } ]
          Coverage =
            { TotalDocuments = 1; IndexedDocuments = 1; PendingDocuments = 0; FailedDocuments = 0; UnreadablePages = 0 } }

    let entryId = Guid.NewGuid()

    let ctx: Questions.AskContext =
        { ProviderLabel = "Serviço local"
          ServiceHost = "127.0.0.1"
          Model = "qwen2.5:7b"
          Complete =
            fun _ _ ->
                Task.FromResult(
                    Ok "{\"insufficientEvidence\":false,\"points\":[{\"text\":\"O prazo é dezembro.\",\"passages\":[1]}]}")
          NewId = fun () -> entryId
          Now = fun () -> now }

    let asked =
        Questions.ask store ctx prepared CancellationToken.None
        |> fun task -> task.GetAwaiter().GetResult()

    match asked with
    | Ok resolved ->
        Assert.Equal(entryId, resolved.Id)
        Assert.Equal(now, resolved.CreatedUtc)
        Assert.Equal("O prazo é dezembro.", resolved.Points.Head.Text)
        Assert.Equal(CitationStatus.Available, resolved.Points.Head.Citations.Head.Status)
        Assert.Equal(Some $"/api/documents/{documentId:D}/content#page=4", resolved.Points.Head.Citations.Head.ContentUrl)
    | Error err -> failwithf "Expected ask to succeed, got %A." err

    // Persisted through the repository, resolvable and listable per scope.
    Assert.Equal(Some entryId, QaEntryRepository.findEntry workspace.Root entryId |> Option.map _.Id)

    match Questions.listEntries retrievalStore store (Some (RetrievalScope.Project projectId)) with
    | Ok entries -> Assert.Equal<Guid list>([ entryId ], entries |> List.map _.Id)
    | Error err -> failwithf "Expected listing to succeed, got %A." err

    match Questions.findEntry store entryId with
    | Ok resolved -> Assert.Equal(entryId, resolved.Id)
    | Error err -> failwithf "Expected lookup to succeed, got %A." err

    // Removing the source from the project dynamically unassociates, not deletes, the citation.
    use connection = openConnection workspace.Root
    execute connection $"DELETE FROM ProjectDocuments WHERE ProjectId = '{projectId:D}' AND DocumentId = '{documentId:D}'"

    match Questions.findEntry store entryId with
    | Ok resolved ->
        Assert.Equal(CitationStatus.Unassociated, resolved.Points.Head.Citations.Head.Status)
        Assert.Equal(Some $"/api/documents/{documentId:D}/content#page=4", resolved.Points.Head.Citations.Head.ContentUrl)
    | Error err -> failwithf "Expected lookup after unassociation to succeed, got %A." err

    match Questions.deleteEntry store entryId with
    | Ok () -> ()
    | Error err -> failwithf "Expected deletion to succeed, got %A." err

    Assert.Equal(Error Questions.QaError.EntryNotFound, Questions.deleteEntry store entryId)
    Assert.Equal(Error Questions.QaError.EntryNotFound, Questions.findEntry store entryId)
    Assert.Equal(None, QaEntryRepository.findEntry workspace.Root entryId)
