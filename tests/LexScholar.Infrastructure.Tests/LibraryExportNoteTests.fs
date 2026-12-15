module LexScholar.Infrastructure.Tests.LibraryExportNoteTests

open System
open System.IO
open System.IO.Compression
open System.Text
open System.Text.Json
open System.Threading
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure
open LexScholar.Infrastructure.Tests.SchemaTestSupport
open Xunit

let private timeText = "2026-12-10T12:00:00.0000000Z"
let private time = DateTimeOffset.Parse(timeText)
let private pdfBytes = [| 1uy; 2uy; 3uy |]

let private addDocument (directory: string) (connection: Microsoft.Data.Sqlite.SqliteConnection) (id: Guid) (fileName: string) =
    Directory.CreateDirectory(DocumentStore.originalsDirectory directory) |> ignore
    File.WriteAllBytes(Path.Combine(DocumentStore.originalsDirectory directory, $"{id:N}"), pdfBytes)
    execute connection $"INSERT INTO LibraryDocuments VALUES ('{id:D}', 'sha-{id:N}', '{id:N}', '{fileName}', {pdfBytes.Length}, 8, '{timeText}')"

let private storedNote (projectId: Guid) (noteId: Guid) (title: string) (body: string) (citations: StoredNoteCitation list) (createdUtc: DateTimeOffset) : Notebook.StoredProjectNote =
    { Id = noteId
      ProjectId = projectId
      Title = title
      Body = body
      Citations = citations
      CreatedUtc = createdUtc
      UpdatedUtc = createdUtc.AddHours(1.0) }

let private citation (documentId: Guid) (fileName: string) (page: int) (label: string option) : StoredNoteCitation =
    { DocumentId = documentId
      DocumentFileName = fileName
      PageNumber = page
      Label = label }

let private build directory =
    match LibraryExport.build directory CancellationToken.None with
    | Ok stream -> stream
    | Error failure -> failwithf "Expected successful note export, got %A" failure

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

[<Fact; Trait("Task", "T008")>]
let ``export includes sorted notes with resolved citations in manifest and markdown files`` () =
    use dir = new TemporaryDirectory()
    WorkspaceDb.initialize dir.Path
    let workspace = Guid.NewGuid()
    let projectA, projectB, projectUnused = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
    let availableDoc, unassociatedDoc = Guid.NewGuid(), Guid.NewGuid()
    let deletedDoc = Guid.Parse("99999999-8888-7777-6666-555555555555")

    use connection = openConnection dir.Path
    addWorkspace connection workspace
    addProject connection projectA workspace "Projeto A"
    addProject connection projectB workspace "Projeto B"
    addProject connection projectUnused workspace "Projeto Sem Uso"
    addDocument dir.Path connection availableDoc "disponivel.pdf"
    addDocument dir.Path connection unassociatedDoc "removido.pdf"
    execute connection $"INSERT INTO ProjectDocuments VALUES ('{projectA:D}', '{availableDoc:D}', 'FocusedSource', '{timeText}')"

    let mainNote =
        storedNote projectA (Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")) "Revisão metodológica" "## Hipótese\nTexto da nota." [
            citation availableDoc "disponivel.pdf" 4 (Some "Definição principal")
            citation unassociatedDoc "removido.pdf" 2 None
            citation deletedDoc "excluido.pdf" 9 (Some "Trecho histórico") ] time

    let noteOnlyProjectNote =
        storedNote projectB (Guid.NewGuid()) "Nota do projeto B" "Corpo B" [] (time.AddDays(-2.0))

    let laterNoteA =
        storedNote projectA (Guid.NewGuid()) "Nota posterior" "Corpo posterior" [
            citation availableDoc "disponivel.pdf" 1 None ] (time.AddDays(1.0))

    // Insert deliberately out of manifest order.
    for note in [ laterNoteA; noteOnlyProjectNote; mainNote ] do
        ProjectNoteRepository.insert dir.Path note

    let expectedNotes =
        [ mainNote; noteOnlyProjectNote; laterNoteA ]
        |> List.sortWith (fun a b -> compare (a.ProjectId, a.CreatedUtc, a.Id) (b.ProjectId, b.CreatedUtc, b.Id))

    use stream = build dir.Path
    use zip = new ZipArchive(stream, ZipArchiveMode.Read)

    for note in expectedNotes do
        Assert.NotNull(zip.GetEntry($"notes/{note.ProjectId:D}/{note.Id:D}.md"))

    let manifestText = entryText zip "manifest.json"
    use manifest = JsonDocument.Parse(manifestText)
    let root = manifest.RootElement
    Assert.Equal<string list>([ "associations"; "documents"; "format"; "notes"; "projects"; "questions"; "version" ], fields root)

    let projects = root.GetProperty("projects").EnumerateArray() |> Seq.map (fun p -> p.GetProperty("id").GetGuid()) |> Seq.toList
    Assert.Contains(projectA, projects)
    Assert.Contains(projectB, projects)
    Assert.DoesNotContain(projectUnused, projects)

    let notes = root.GetProperty("notes").EnumerateArray() |> Seq.toList
    Assert.Equal<Guid list>(expectedNotes |> List.map _.Id, notes |> List.map (fun n -> n.GetProperty("id").GetGuid()))

    for actual, expected in List.zip notes expectedNotes do
        Assert.Equal<string list>(
            [ "body"; "citations"; "createdUtc"; "id"; "markdownPath"; "projectId"; "title"; "updatedUtc" ],
            fields actual)
        Assert.Equal(expected.ProjectId, actual.GetProperty("projectId").GetGuid())
        Assert.Equal(expected.Title, actual.GetProperty("title").GetString())
        Assert.Equal(expected.Body, actual.GetProperty("body").GetString())
        Assert.Equal(expected.CreatedUtc, actual.GetProperty("createdUtc").GetDateTimeOffset())
        Assert.Equal(expected.UpdatedUtc, actual.GetProperty("updatedUtc").GetDateTimeOffset())
        Assert.Equal($"notes/{expected.ProjectId:D}/{expected.Id:D}.md", actual.GetProperty("markdownPath").GetString())
        Assert.Equal(expected.Citations.Length, actual.GetProperty("citations").GetArrayLength())

    let mainManifest = notes |> List.find (fun n -> n.GetProperty("id").GetGuid() = mainNote.Id)
    let citations = mainManifest.GetProperty("citations").EnumerateArray() |> Seq.toList

    let expectedStatuses = [ "available"; "unassociated"; "document_deleted" ]
    let expectedPdfPaths =
        [ Some $"pdf/{availableDoc:D}.pdf"; Some $"pdf/{unassociatedDoc:D}.pdf"; None ]

    for index in 0 .. citations.Length - 1 do
        let actual = citations[index]
        let expected: StoredNoteCitation = mainNote.Citations[index]
        let status = expectedStatuses[index]
        let pdf = expectedPdfPaths[index]
        Assert.Equal<string list>([ "documentFileName"; "documentId"; "label"; "pageNumber"; "pdfPath"; "status" ], fields actual)
        Assert.Equal(expected.DocumentId, actual.GetProperty("documentId").GetGuid())
        Assert.Equal(expected.DocumentFileName, actual.GetProperty("documentFileName").GetString())
        Assert.Equal(expected.PageNumber, actual.GetProperty("pageNumber").GetInt32())

        match expected.Label with
        | Some label -> Assert.Equal(label, actual.GetProperty("label").GetString())
        | None -> Assert.Equal(JsonValueKind.Null, actual.GetProperty("label").ValueKind)

        Assert.Equal(status, actual.GetProperty("status").GetString())

        match pdf with
        | Some path -> Assert.Equal(path, actual.GetProperty("pdfPath").GetString())
        | None -> Assert.Equal(JsonValueKind.Null, actual.GetProperty("pdfPath").ValueKind)

    let mainPath = $"notes/{projectA:D}/{mainNote.Id:D}.md"
    let raw = entryBytes zip mainPath
    Assert.False(raw.Length >= 3 && raw[0] = 0xEFuy && raw[1] = 0xBBuy && raw[2] = 0xBFuy, "Note files must be UTF-8 without BOM.")
    let markdown = Encoding.UTF8.GetString(raw)
    for expected in
        [ $"# {mainNote.Title}"; "Projeto: Projeto A"; $"ID do projeto: {projectA:D}"; $"ID da nota: {mainNote.Id:D}"
          "Criada em:"; timeText; "Atualizada em:"; "## Citações"
          "disponivel.pdf"; "p. 4"; "Definição principal"; $"pdf/{availableDoc:D}.pdf"
          "removido.pdf"; "p. 2"; $"[Removido deste projeto; disponível em pdf/{unassociatedDoc:D}.pdf]"
          "excluido.pdf"; "p. 9"; "Trecho histórico"; "[Documento excluído da biblioteca]"
          "## Conteúdo"; mainNote.Body ] do
        Assert.Contains(expected, markdown)

    let emptyCitationsMarkdown = entryText zip $"notes/{projectB:D}/{noteOnlyProjectNote.Id:D}.md"
    Assert.Contains("Nenhuma citação vinculada.", emptyCitationsMarkdown)
    Assert.Contains("Projeto: Projeto B", emptyCitationsMarkdown)

    let readme = entryText zip "README.txt"
    Assert.Contains("Gerado para sua revisão. Não verificado.", readme)
    Assert.Contains("contadas a partir de 1", readme)
    Assert.Contains("não oferece restauração", readme)
    Assert.Contains("Notas: redigidas pelo pesquisador em notes/<projeto>/<nota>.md.", readme)
    Assert.Contains("summaries/", readme)
    Assert.Contains("notes/", readme)

[<Fact; Trait("Task", "T008")>]
let ``zero PDF workspace with notes still returns EmptyLibrary`` () =
    use dir = new TemporaryDirectory()
    WorkspaceDb.initialize dir.Path
    let workspace, project = Guid.NewGuid(), Guid.NewGuid()
    use connection = openConnection dir.Path
    addWorkspace connection workspace
    addProject connection project workspace "Projeto A"
    ProjectNoteRepository.insert dir.Path (storedNote project (Guid.NewGuid()) "Só nota" "Corpo" [] time)
    Assert.Equal(
        Error LexScholar.Application.LibraryExport.Failure.EmptyLibrary,
        LibraryExport.build dir.Path CancellationToken.None)

[<Fact; Trait("Task", "T008")>]
let ``unknown stored citation version fails export closed`` () =
    use dir = new TemporaryDirectory()
    WorkspaceDb.initialize dir.Path
    let workspace, project, document = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
    use connection = openConnection dir.Path
    addWorkspace connection workspace
    addProject connection project workspace "Projeto A"
    addDocument dir.Path connection document "fonte.pdf"
    execute connection $"INSERT INTO ProjectDocuments VALUES ('{project:D}', '{document:D}', 'FocusedSource', '{timeText}')"
    ProjectNoteRepository.insert dir.Path
        (storedNote project (Guid.NewGuid()) "Nota" "Corpo" [ citation document "fonte.pdf" 1 None ] time)
    execute connection "UPDATE ProjectNotes SET Citations = '{\"version\":999,\"citations\":[]}'"
    Assert.Throws<InvalidDataException>(fun () -> LibraryExportSnapshot.capture dir.Path |> ignore) |> ignore
    Assert.Equal(
        Error LexScholar.Application.LibraryExport.Failure.ExportFailed,
        LibraryExport.build dir.Path CancellationToken.None)

[<Fact; Trait("Task", "T008")>]
let ``untrusted note titles produce UUID only archive paths`` () =
    use dir = new TemporaryDirectory()
    WorkspaceDb.initialize dir.Path
    let workspace, project, document = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
    use connection = openConnection dir.Path
    addWorkspace connection workspace
    addProject connection project workspace "Projeto A"
    addDocument dir.Path connection document "fonte.pdf"

    let traversal = storedNote project (Guid.NewGuid()) "../../etc/passwd" "Corpo" [] time
    let script = storedNote project (Guid.NewGuid()) "<script>alert(1)</script>" "Corpo" [] (time.AddMinutes(1.0))
    ProjectNoteRepository.insert dir.Path traversal
    ProjectNoteRepository.insert dir.Path script

    use stream = build dir.Path
    use zip = new ZipArchive(stream, ZipArchiveMode.Read)
    let names = zip.Entries |> Seq.map _.FullName |> Seq.toList

    for note in [ traversal; script ] do
        Assert.Contains($"notes/{project:D}/{note.Id:D}.md", names)

    for name in names do
        Assert.DoesNotContain("passwd", name)
        Assert.DoesNotContain("..", name)
        Assert.DoesNotContain("script", name)
        Assert.DoesNotContain("<", name)

    let markdown = entryText zip $"notes/{project:D}/{traversal.Id:D}.md"
    Assert.Contains("# ../../etc/passwd", markdown)

    use manifest = JsonDocument.Parse(entryText zip "manifest.json")
    for note in manifest.RootElement.GetProperty("notes").EnumerateArray() do
        let noteId = note.GetProperty("id").GetGuid()
        Assert.Equal($"notes/{project:D}/{noteId:D}.md", note.GetProperty("markdownPath").GetString())

[<Fact; Trait("Task", "T008")>]
let ``snapshot reads notes from the WAL transaction established before a writer commits`` () =
    use dir = new TemporaryDirectory()
    WorkspaceDb.initialize dir.Path
    let workspace, project, document = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
    let oldNoteId, newNoteId, newDocument = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

    use writer = openConnection dir.Path
    addWorkspace writer workspace
    addProject writer project workspace "Projeto A"
    addDocument dir.Path writer document "fonte.pdf"
    execute writer $"INSERT INTO ProjectDocuments VALUES ('{project:D}', '{document:D}', 'FocusedSource', '{timeText}')"
    ProjectNoteRepository.insert dir.Path (storedNote project oldNoteId "Antes" "Corpo antigo" [] time)

    let snapshot =
        LibraryExportSnapshot.withSnapshot dir.Path (fun db ->
            execute writer "BEGIN IMMEDIATE"
            execute writer $"INSERT INTO LibraryDocuments VALUES ('{newDocument:D}', 'sha-novo', 'key-novo', 'novo.pdf', 3, 1, '{timeText}')"
            execute writer $"INSERT INTO ProjectNotes (Id, ProjectId, Title, Body, Citations, CreatedUtc, UpdatedUtc) VALUES ('{newNoteId:D}', '{project:D}', 'Depois', 'Corpo novo', '{{\"version\":1,\"citations\":[]}}', '{timeText}', '{timeText}')"
            execute writer "COMMIT"
            LibraryExportSnapshot.read db)

    Assert.Equal(1, snapshot.Documents.Length)
    Assert.Single(snapshot.Notes |> List.filter (fun note -> note.Id = oldNoteId)) |> ignore
    Assert.DoesNotContain(snapshot.Notes, fun note -> note.Id = newNoteId)

    let later = LibraryExportSnapshot.capture dir.Path
    Assert.Equal(2, later.Documents.Length)
    Assert.Contains(later.Notes, fun note -> note.Id = newNoteId)
