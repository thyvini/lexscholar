module LexScholar.Server.Tests.LibraryExportQaTests

open System
open System.IO
open System.IO.Compression
open System.Text
open System.Text.Json
open System.Threading
open Microsoft.Data.Sqlite
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure
open Xunit

let private timeText = "2026-12-14T12:00:00.0000000Z"
let private time = DateTimeOffset.Parse(timeText)
let private pdfBytes = [| 1uy; 2uy; 3uy |]

let private openConnection directory =
    let connection = new SqliteConnection(WorkspaceDb.connectionString directory)
    connection.Open()
    connection

let private execute (connection: SqliteConnection) sql =
    use command = connection.CreateCommand()
    command.CommandText <- sql
    command.ExecuteNonQuery() |> ignore

let private seedWorkspaceAndProjects (directory: string) projects =
    let workspace = Guid.NewGuid()
    use db = WorkspaceDb.create directory
    db.Add(WorkspaceRow(Id = workspace, CreatedUtc = time)) |> ignore
    for id, name in projects do
        db.Add(ResearchProjectRow(Id = id, WorkspaceId = workspace, Name = name, NormalizedName = name.ToUpperInvariant(), CreatedUtc = time)) |> ignore
    db.SaveChanges() |> ignore
    workspace

let private addDocument (directory: string) (id: Guid) (fileName: string) =
    Directory.CreateDirectory(DocumentStore.originalsDirectory directory) |> ignore
    File.WriteAllBytes(Path.Combine(DocumentStore.originalsDirectory directory, $"{id:N}"), pdfBytes)
    use db = WorkspaceDb.create directory
    db.Add(LibraryDocumentRow(Id = id, Sha256 = $"sha-{id:N}", StorageKey = $"{id:N}", OriginalFileName = fileName, ByteLength = int64 pdfBytes.Length, PageCount = 8, ImportedUtc = time)) |> ignore
    db.SaveChanges() |> ignore

let private associate (directory: string) (projectId: Guid) (documentId: Guid) =
    use db = WorkspaceDb.create directory
    db.Add(ProjectDocumentRow(ProjectId = projectId, DocumentId = documentId, Role = "FocusedSource", AddedUtc = time)) |> ignore
    db.SaveChanges() |> ignore

let private citation (documentId: Guid) (fileName: string) (page: int) : StoredAnswerCitation =
    { DocumentId = documentId
      OriginalFileName = fileName
      PageNumber = page }

let private storedEntry (id: Guid) (scope: RetrievalScope) (question: string) (citations: StoredAnswerCitation list) (createdUtc: DateTimeOffset) : StoredQaEntry =
    { Id = id
      Scope = scope
      ScopeDocumentFileName =
        match scope with
        | RetrievalScope.Document _ -> Some "disponivel.pdf"
        | _ -> None
      Question = question
      InsufficientEvidence = false
      Points = [ { Text = "Resposta fundamentada nos trechos."; Citations = citations } ]
      DroppedCitationsCount = 2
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
          InspectedPassageCount = 4
          InspectedDocumentCount = 2 }
      CreatedUtc = createdUtc }

let private build directory =
    match LibraryExport.build directory CancellationToken.None with
    | Ok stream -> stream
    | Error failure -> failwithf "Expected successful Q&A export, got %A" failure

let private entryBytes (zip: ZipArchive) path =
    let entry = zip.GetEntry path
    Assert.NotNull entry
    use stream = entry.Open()
    use memory = new MemoryStream()
    stream.CopyTo(memory)
    memory.ToArray()

let private entryText (zip: ZipArchive) path = Encoding.UTF8.GetString(entryBytes zip path)

let private fields (element: JsonElement) =
    element.EnumerateObject() |> Seq.map _.Name |> Seq.sort |> Seq.toList

[<Fact; Trait("Task", "T007")>]
let ``export includes sorted questions with resolved citations in manifest and markdown files`` () =
    use workspace = TemporaryWorkspace.Create()
    WorkspaceDb.initialize workspace.Root
    let projectA, projectB, projectUnused = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
    let availableDoc, unassociatedDoc = Guid.NewGuid(), Guid.NewGuid()
    let deletedDoc = Guid.Parse("99999999-8888-7777-6666-555555555555")

    seedWorkspaceAndProjects workspace.Root [ projectA, "Projeto A"; projectB, "Projeto B"; projectUnused, "Projeto Sem Uso" ] |> ignore
    addDocument workspace.Root availableDoc "disponivel.pdf"
    addDocument workspace.Root unassociatedDoc "removido.pdf"
    associate workspace.Root projectA availableDoc

    let mainEntryId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")
    let sameTimeOtherId = Guid.Parse("bbbbbbbb-bbbb-cccc-dddd-eeeeeeeeeeee")
    let documentEntryId = Guid.Parse("cccccccc-bbbb-cccc-dddd-eeeeeeeeeeee")

    let mainEntry =
        storedEntry mainEntryId (RetrievalScope.Project projectA) "Qual é o prazo para recurso?" [
            citation availableDoc "disponivel.pdf" 4
            citation unassociatedDoc "removido.pdf" 2
            citation deletedDoc "excluido.pdf" 9 ] time

    let sameTimeEntry =
        storedEntry sameTimeOtherId RetrievalScope.Library "Pergunta da biblioteca?" [
            citation availableDoc "disponivel.pdf" 1 ] time

    let documentEntry =
        storedEntry documentEntryId (RetrievalScope.Document availableDoc) "Pergunta do documento?" [
            citation availableDoc "disponivel.pdf" 3 ] (time.AddDays(-1.0))

    // Insert deliberately out of manifest (createdUtc, id) order.
    let projectOnlyEntry =
        { storedEntry (Guid.NewGuid()) (RetrievalScope.Project projectB) "Pergunta só do projeto B?" [] (time.AddHours(-1.0)) with
            InsufficientEvidence = true
            Points = [] }

    for entry in [ sameTimeEntry; documentEntry; projectOnlyEntry; mainEntry ] do
        QaEntryRepository.insertEntry workspace.Root entry

    let expectedEntries =
        [ mainEntry; sameTimeEntry; documentEntry; projectOnlyEntry ]
        |> List.sortWith (fun a b -> compare (a.CreatedUtc, a.Id) (b.CreatedUtc, b.Id))

    use stream = build workspace.Root
    use zip = new ZipArchive(stream, ZipArchiveMode.Read)

    for entry in expectedEntries do
        Assert.NotNull(zip.GetEntry($"questions/{entry.Id:D}.md"))

    use manifest = JsonDocument.Parse(entryText zip "manifest.json")
    let root = manifest.RootElement
    Assert.Equal<string list>([ "associations"; "documents"; "format"; "notes"; "projects"; "questions"; "version" ], fields root)

    let projects = root.GetProperty("projects").EnumerateArray() |> Seq.map (fun p -> p.GetProperty("id").GetGuid()) |> Seq.toList
    Assert.Contains(projectA, projects)
    Assert.Contains(projectB, projects)
    Assert.DoesNotContain(projectUnused, projects)

    let questions = root.GetProperty("questions").EnumerateArray() |> Seq.toList
    Assert.Equal<Guid list>(expectedEntries |> List.map _.Id, questions |> List.map (fun q -> q.GetProperty("id").GetGuid()))

    for actual, expected in List.zip questions expectedEntries do
        Assert.Equal<string list>(
            [ "coverage"; "createdUtc"; "documentId"; "droppedCitationsCount"; "id"; "insufficientEvidence"; "markdownPath"; "points"; "projectId"; "provenance"; "question"; "scope"; "scopeDocumentFileName" ],
            fields actual)
        Assert.Equal(expected.Question, actual.GetProperty("question").GetString())
        Assert.Equal(expected.InsufficientEvidence, actual.GetProperty("insufficientEvidence").GetBoolean())
        Assert.Equal(expected.DroppedCitationsCount, actual.GetProperty("droppedCitationsCount").GetInt32())
        Assert.Equal(expected.CreatedUtc, actual.GetProperty("createdUtc").GetDateTimeOffset())
        Assert.Equal($"questions/{expected.Id:D}.md", actual.GetProperty("markdownPath").GetString())

        let coverage = actual.GetProperty("coverage")
        Assert.Equal<string list>([ "failedDocuments"; "indexedDocuments"; "pendingDocuments"; "totalDocuments"; "unreadablePages" ], fields coverage)
        Assert.Equal(expected.Coverage.TotalDocuments, coverage.GetProperty("totalDocuments").GetInt32())
        Assert.Equal(expected.Coverage.IndexedDocuments, coverage.GetProperty("indexedDocuments").GetInt32())
        Assert.Equal(expected.Coverage.PendingDocuments, coverage.GetProperty("pendingDocuments").GetInt32())
        Assert.Equal(expected.Coverage.FailedDocuments, coverage.GetProperty("failedDocuments").GetInt32())
        Assert.Equal(expected.Coverage.UnreadablePages, coverage.GetProperty("unreadablePages").GetInt32())

        let provenance = actual.GetProperty("provenance")
        Assert.Equal<string list>([ "inspectedDocumentCount"; "inspectedPassageCount"; "model"; "providerLabel"; "serviceHost" ], fields provenance)
        Assert.Equal(expected.Provenance.ProviderLabel, provenance.GetProperty("providerLabel").GetString())
        Assert.Equal(expected.Provenance.ServiceHost, provenance.GetProperty("serviceHost").GetString())
        Assert.Equal(expected.Provenance.Model, provenance.GetProperty("model").GetString())
        Assert.Equal(expected.Provenance.InspectedPassageCount, provenance.GetProperty("inspectedPassageCount").GetInt32())
        Assert.Equal(expected.Provenance.InspectedDocumentCount, provenance.GetProperty("inspectedDocumentCount").GetInt32())

        match expected.Scope with
        | RetrievalScope.Library ->
            Assert.Equal("library", actual.GetProperty("scope").GetString())
            Assert.Equal(JsonValueKind.Null, actual.GetProperty("projectId").ValueKind)
            Assert.Equal(JsonValueKind.Null, actual.GetProperty("documentId").ValueKind)
            Assert.Equal(JsonValueKind.Null, actual.GetProperty("scopeDocumentFileName").ValueKind)
        | RetrievalScope.Project projectId ->
            Assert.Equal("project", actual.GetProperty("scope").GetString())
            Assert.Equal(projectId, actual.GetProperty("projectId").GetGuid())
            Assert.Equal(JsonValueKind.Null, actual.GetProperty("documentId").ValueKind)
            Assert.Equal(JsonValueKind.Null, actual.GetProperty("scopeDocumentFileName").ValueKind)
        | RetrievalScope.Document documentId ->
            Assert.Equal("document", actual.GetProperty("scope").GetString())
            Assert.Equal(JsonValueKind.Null, actual.GetProperty("projectId").ValueKind)
            Assert.Equal(documentId, actual.GetProperty("documentId").GetGuid())
            Assert.Equal("disponivel.pdf", actual.GetProperty("scopeDocumentFileName").GetString())

        let points = actual.GetProperty("points").EnumerateArray() |> Seq.toList
        Assert.Equal(expected.Points.Length, points.Length)

        for actualPoint, expectedPoint in List.zip points expected.Points do
            Assert.Equal<string list>([ "citations"; "text" ], fields actualPoint)
            Assert.Equal(expectedPoint.Text, actualPoint.GetProperty("text").GetString())
            Assert.Equal(expectedPoint.Citations.Length, actualPoint.GetProperty("citations").GetArrayLength())

    let mainManifest = questions |> List.find (fun q -> q.GetProperty("id").GetGuid() = mainEntryId)
    let citations = mainManifest.GetProperty("points").[0].GetProperty("citations").EnumerateArray() |> Seq.toList

    let expectedStatuses = [ "available"; "unassociated"; "document_deleted" ]
    let expectedPdfPaths = [ Some $"pdf/{availableDoc:D}.pdf"; Some $"pdf/{unassociatedDoc:D}.pdf"; None ]

    for index in 0 .. citations.Length - 1 do
        let actual = citations[index]
        let expected: StoredAnswerCitation = mainEntry.Points.Head.Citations[index]
        Assert.Equal<string list>([ "documentId"; "originalFileName"; "pageNumber"; "pdfPath"; "status" ], fields actual)
        Assert.Equal(expected.DocumentId, actual.GetProperty("documentId").GetGuid())
        Assert.Equal(expected.OriginalFileName, actual.GetProperty("originalFileName").GetString())
        Assert.Equal(expected.PageNumber, actual.GetProperty("pageNumber").GetInt32())
        Assert.Equal(expectedStatuses[index], actual.GetProperty("status").GetString())

        match expectedPdfPaths[index] with
        | Some path -> Assert.Equal(path, actual.GetProperty("pdfPath").GetString())
        | None -> Assert.Equal(JsonValueKind.Null, actual.GetProperty("pdfPath").ValueKind)

    let mainPath = $"questions/{mainEntryId:D}.md"
    let raw = entryBytes zip mainPath
    Assert.False(raw.Length >= 3 && raw[0] = 0xEFuy && raw[1] = 0xBBuy && raw[2] = 0xBFuy, "Q&A files must be UTF-8 without BOM.")
    let markdown = Encoding.UTF8.GetString(raw)

    for expected in
        [ "Gerado por IA"; "assistência de IA"; "Gerado para sua revisão. Não verificado."
          mainEntry.Question; "Provedor: Serviço local"; "127.0.0.1"; "qwen2.5:7b"
          "Trechos inspecionados: 4"; "Documentos inspecionados: 2"
          "Resposta fundamentada nos trechos."
          "disponivel.pdf"; "p. 4"; $"pdf/{availableDoc:D}.pdf"
          "removido.pdf"; "p. 2"; $"[Removido deste projeto; disponível em pdf/{unassociatedDoc:D}.pdf]"
          "excluido.pdf"; "p. 9"; "[Documento excluído da biblioteca]"
          "Documentos no escopo: 3"; "Documentos indexados: 2"; "Documentos pendentes: 1"
          "Documentos com falha: 0"; "Páginas ilegíveis: 5" ] do
        Assert.Contains(expected, markdown)

    let readme = entryText zip "README.txt"
    Assert.Contains("Perguntas e respostas: em questions/, geradas por IA", readme)
    Assert.Contains("Resumos: em summaries/, gerados por IA.", readme)
    Assert.Contains("Notas: redigidas pelo pesquisador em notes/<projeto>/<nota>.md.", readme)
    Assert.Contains("Gerado para sua revisão. Não verificado.", readme)
    Assert.Contains("contadas a partir de 1", readme)
    Assert.Contains("não oferece restauração", readme)

[<Fact; Trait("Task", "T007")>]
let ``project owning only a Q&A entry is exported when the library has a PDF elsewhere`` () =
    use workspace = TemporaryWorkspace.Create()
    WorkspaceDb.initialize workspace.Root
    let projectWithPdf, qaOnlyProject = Guid.NewGuid(), Guid.NewGuid()
    let document = Guid.NewGuid()
    seedWorkspaceAndProjects workspace.Root [ projectWithPdf, "Projeto com PDF"; qaOnlyProject, "Só perguntas" ] |> ignore
    addDocument workspace.Root document "fonte.pdf"
    associate workspace.Root projectWithPdf document

    QaEntryRepository.insertEntry workspace.Root
        (storedEntry (Guid.NewGuid()) (RetrievalScope.Project qaOnlyProject) "Pergunta do projeto sem PDFs?" [ citation document "fonte.pdf" 1 ] time)

    use stream = build workspace.Root
    use zip = new ZipArchive(stream, ZipArchiveMode.Read)
    use manifest = JsonDocument.Parse(entryText zip "manifest.json")
    let projects = manifest.RootElement.GetProperty("projects").EnumerateArray() |> Seq.map (fun p -> p.GetProperty("id").GetGuid()) |> Seq.toList
    Assert.Contains(qaOnlyProject, projects)
    Assert.Equal(1, manifest.RootElement.GetProperty("questions").GetArrayLength())

[<Fact; Trait("Task", "T007")>]
let ``zero PDF library with Q&A entries still returns EmptyLibrary`` () =
    use workspace = TemporaryWorkspace.Create()
    WorkspaceDb.initialize workspace.Root
    let project = Guid.NewGuid()
    seedWorkspaceAndProjects workspace.Root [ project, "Projeto A" ] |> ignore
    QaEntryRepository.insertEntry workspace.Root
        (storedEntry (Guid.NewGuid()) (RetrievalScope.Project project) "Pergunta sem PDFs?" [] time)

    Assert.Equal(
        Error LexScholar.Application.LibraryExport.Failure.EmptyLibrary,
        LibraryExport.build workspace.Root CancellationToken.None)

[<Fact; Trait("Task", "T007")>]
let ``untrusted question text never leaks into ZIP paths`` () =
    use workspace = TemporaryWorkspace.Create()
    WorkspaceDb.initialize workspace.Root
    let project, document = Guid.NewGuid(), Guid.NewGuid()
    seedWorkspaceAndProjects workspace.Root [ project, "Projeto A" ] |> ignore
    addDocument workspace.Root document "fonte.pdf"

    let evil = "../evil/<script>alert(1)</script>"
    let entry = storedEntry (Guid.NewGuid()) (RetrievalScope.Project project) evil [ citation document "fonte.pdf" 1 ] time
    QaEntryRepository.insertEntry workspace.Root entry

    use stream = build workspace.Root
    use zip = new ZipArchive(stream, ZipArchiveMode.Read)
    let names = zip.Entries |> Seq.map _.FullName |> Seq.toList

    Assert.Contains($"questions/{entry.Id:D}.md", names)

    for name in names do
        Assert.DoesNotContain("evil", name)
        Assert.DoesNotContain("..", name)
        Assert.DoesNotContain("script", name)
        Assert.DoesNotContain("<", name)

    let markdown = entryText zip $"questions/{entry.Id:D}.md"
    Assert.Contains(evil, markdown)

    use manifest = JsonDocument.Parse(entryText zip "manifest.json")
    for question in manifest.RootElement.GetProperty("questions").EnumerateArray() do
        let questionId = question.GetProperty("id").GetGuid()
        Assert.Equal($"questions/{questionId:D}.md", question.GetProperty("markdownPath").GetString())

[<Fact; Trait("Task", "T007")>]
let ``malformed QaEntries payload fails export closed`` () =
    use workspace = TemporaryWorkspace.Create()
    WorkspaceDb.initialize workspace.Root
    let project, document = Guid.NewGuid(), Guid.NewGuid()
    seedWorkspaceAndProjects workspace.Root [ project, "Projeto A" ] |> ignore
    addDocument workspace.Root document "fonte.pdf"

    QaEntryRepository.insertEntry workspace.Root
        (storedEntry (Guid.NewGuid()) (RetrievalScope.Project project) "Qual é o prazo?" [ citation document "fonte.pdf" 1 ] time)

    use connection = openConnection workspace.Root
    execute connection "UPDATE QaEntries SET PayloadJson = '{\"version\":999,\"insufficientEvidence\":false,\"droppedCitationsCount\":0,\"points\":[],\"coverage\":{\"totalDocuments\":0,\"indexedDocuments\":0,\"pendingDocuments\":0,\"failedDocuments\":0,\"unreadablePages\":0},\"provenance\":{\"providerLabel\":\"L\",\"serviceHost\":\"h\",\"model\":\"m\",\"inspectedPassageCount\":0,\"inspectedDocumentCount\":0}}'"

    Assert.Throws<InvalidDataException>(fun () -> LibraryExportSnapshot.capture workspace.Root |> ignore) |> ignore

    Assert.Equal(
        Error LexScholar.Application.LibraryExport.Failure.ExportFailed,
        LibraryExport.build workspace.Root CancellationToken.None)
