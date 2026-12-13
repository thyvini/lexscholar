module LexScholar.Server.Tests.NotebookLifecycleExportTests

open System
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Text.Json
open Microsoft.AspNetCore.Builder
open Microsoft.Data.Sqlite
open UglyToad.PdfPig.Core
open UglyToad.PdfPig.Fonts.Standard14Fonts
open UglyToad.PdfPig.Writer
open LexScholar.Application
open LexScholar.Infrastructure
open LexScholar.Server.Tests.ServerTestHelpers
open Xunit

let private makePdf (pages: string list) : byte[] =
    let builder = new PdfDocumentBuilder()
    let font = builder.AddStandard14Font(Standard14Font.Helvetica)
    for text in pages do
        let page = builder.AddPage(595.0, 842.0)
        if not (String.IsNullOrWhiteSpace text) then
            page.AddText(text, 11.0, PdfPoint(50.0, 780.0), font) |> ignore
    builder.Build()

let private textOf (response: HttpResponseMessage) =
    response.Content.ReadAsStringAsync().GetAwaiter().GetResult()

let private send (harness: TestHarness) (method: HttpMethod) (path: string) (body: string option) : HttpResponseMessage =
    use request = new HttpRequestMessage(method, path)
    request.Headers.TryAddWithoutValidation("Origin", harness.Client.BaseAddress.GetLeftPart(UriPartial.Authority)) |> ignore
    request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", token harness.Client) |> ignore
    body |> Option.iter (fun content -> request.Content <- new StringContent(content, Encoding.UTF8, "application/json"))
    harness.Client.Send(request)

let private createProject (harness: TestHarness) (name: string) : Guid =
    use response = send harness HttpMethod.Post "/api/projects" (Some (JsonSerializer.Serialize({| name = name |})))
    Assert.Equal(HttpStatusCode.Created, response.StatusCode)
    use doc = JsonDocument.Parse(textOf response)
    doc.RootElement.GetProperty("id").GetGuid()

let private uploadPdf (harness: TestHarness) (fileName: string) (bytes: byte[]) : Guid =
    use form = new MultipartFormDataContent()
    use fileContent = new ByteArrayContent(bytes)
    fileContent.Headers.ContentType <- MediaTypeHeaderValue("application/pdf")
    form.Add(fileContent, "file", fileName)
    use request = new HttpRequestMessage(HttpMethod.Post, "/api/documents", Content = form)
    request.Headers.TryAddWithoutValidation("Origin", harness.Client.BaseAddress.GetLeftPart(UriPartial.Authority)) |> ignore
    request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", token harness.Client) |> ignore
    use response = harness.Client.SendAsync(request).GetAwaiter().GetResult()
    Assert.Equal(HttpStatusCode.Created, response.StatusCode)
    use doc = JsonDocument.Parse(textOf response)
    doc.RootElement.GetProperty("id").GetGuid()

let private associate (harness: TestHarness) (projectId: Guid) (documentId: Guid) =
    let payload = JsonSerializer.Serialize({| documentId = documentId.ToString("D"); role = "FocusedSource" |})
    use response = send harness HttpMethod.Post $"/api/projects/{projectId:D}/documents" (Some payload)
    Assert.Equal(HttpStatusCode.Created, response.StatusCode)

let private notesPath (projectId: Guid) = $"/api/projects/{projectId:D}/notes"
let private notePath (projectId: Guid) (noteId: Guid) = $"/api/projects/{projectId:D}/notes/{noteId:D}"

type private CitationView =
    { DocumentId: Guid
      DocumentFileName: string
      PageNumber: int
      Label: string option
      Status: string
      ContentUrl: string option }

type private NoteView =
    { Id: Guid
      Title: string
      Body: string
      Citations: CitationView list }

let private stringOrNone (element: JsonElement) (name: string) : string option =
    match element.GetProperty(name).ValueKind with
    | JsonValueKind.String -> Some (element.GetProperty(name).GetString())
    | _ -> None

let private noteViewOf (element: JsonElement) : NoteView =
    { Id = element.GetProperty("id").GetGuid()
      Title = element.GetProperty("title").GetString()
      Body = element.GetProperty("body").GetString()
      Citations =
        [ for citation in element.GetProperty("citations").EnumerateArray() ->
            { DocumentId = citation.GetProperty("documentId").GetGuid()
              DocumentFileName = citation.GetProperty("documentFileName").GetString()
              PageNumber = citation.GetProperty("pageNumber").GetInt32()
              Label = stringOrNone citation "label"
              Status = citation.GetProperty("status").GetString()
              ContentUrl = stringOrNone citation "contentUrl" } ] }

let private getNote (harness: TestHarness) (projectId: Guid) (noteId: Guid) : NoteView =
    use response = send harness HttpMethod.Get (notePath projectId noteId) None
    Assert.Equal(HttpStatusCode.OK, response.StatusCode)
    use doc = JsonDocument.Parse(textOf response)
    noteViewOf doc.RootElement

let private notePayload (title: string) (body: string) (citations: (Guid * int * string option) list) =
    JsonSerializer.Serialize(
        {| title = title
           body = body
           citations =
            citations
            |> List.map (fun (documentId, page, label) ->
                {| documentId = documentId.ToString("D"); pageNumber = page; label = label |}) |> List.toArray |})

let private createNote (harness: TestHarness) (projectId: Guid) (title: string) (body: string) (citations: (Guid * int * string option) list) : Guid =
    use response = send harness HttpMethod.Post (notesPath projectId) (Some (notePayload title body citations))
    Assert.Equal(HttpStatusCode.Created, response.StatusCode)
    use doc = JsonDocument.Parse(textOf response)
    doc.RootElement.GetProperty("id").GetGuid()

let private putNote (harness: TestHarness) (projectId: Guid) (noteId: Guid) (title: string) (body: string) (citations: (Guid * int * string option) list) : NoteView =
    use response = send harness HttpMethod.Put (notePath projectId noteId) (Some (notePayload title body citations))
    Assert.Equal(HttpStatusCode.OK, response.StatusCode)
    use doc = JsonDocument.Parse(textOf response)
    noteViewOf doc.RootElement

let private expectInvalidNote (response: HttpResponseMessage) (expectedReason: string) =
    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode)
    use doc = JsonDocument.Parse(textOf response)
    let root = doc.RootElement
    Assert.Equal("invalid_note", root.GetProperty("code").GetString())
    Assert.Equal(expectedReason, root.GetProperty("reason").GetString())

let private operationsOf (harness: TestHarness) : LibraryDeletion.Operations =
    (harness.App :> IApplicationBuilder).Properties["LexScholar.LibraryDeletions"] :?> LibraryDeletion.Operations

let private previewRevision (harness: TestHarness) (documentIds: Guid list) : string =
    let payload = JsonSerializer.Serialize({| documentIds = documentIds |> List.map (fun id -> id.ToString("D")) |})
    use response = send harness HttpMethod.Post "/api/library/deletions/preview" (Some payload)
    Assert.Equal(HttpStatusCode.OK, response.StatusCode)
    use doc = JsonDocument.Parse(textOf response)
    doc.RootElement.GetProperty("revision").GetString()

let private admitDeletion (harness: TestHarness) (documentId: Guid) (revision: string) : Guid =
    let operation = Guid.NewGuid()
    let payload =
        JsonSerializer.Serialize({| operationId = operation.ToString("D"); documentIds = [ documentId.ToString("D") ]; revision = revision |})
    use response = send harness HttpMethod.Post "/api/library/deletions" (Some payload)
    Assert.Equal(HttpStatusCode.Accepted, response.StatusCode)
    operation

let private settleDeletion (harness: TestHarness) (operation: Guid) =
    (operationsOf harness).Settled(operation).WaitAsync(TimeSpan.FromSeconds 10.0).GetAwaiter().GetResult()
    use response = harness.Client.GetAsync($"/api/library/deletions/{operation:D}").GetAwaiter().GetResult()
    Assert.Equal(HttpStatusCode.OK, response.StatusCode)
    use doc = JsonDocument.Parse(textOf response)
    Assert.Equal("complete", doc.RootElement.GetProperty("status").GetString())

let private permanentlyDelete (harness: TestHarness) (documentId: Guid) =
    let operation = admitDeletion harness documentId (previewRevision harness [ documentId ])
    settleDeletion harness operation

let private countProjectNotes (harness: TestHarness) (projectId: Guid) : int64 =
    use connection = new SqliteConnection(WorkspaceDb.connectionString harness.Root)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- $"SELECT count(*) FROM ProjectNotes WHERE ProjectId = '{projectId:D}'"
    Convert.ToInt64(command.ExecuteScalar())

[<Fact; Trait("Task", "T009")>]
let ``removing a cited PDF unassociates the citation, preserves its link, and still allows edits`` () =
    use harness = TestHarness.Start()
    let projectId = createProject harness "Projeto Desassociacao"
    let documentId = uploadPdf harness "citado.pdf" (makePdf [ "Pagina um citada."; "Pagina dois citada." ])
    associate harness projectId documentId
    let noteId = createNote harness projectId "Nota citada" "Texto original." [ documentId, 2, Some "Rótulo original" ]

    let created = getNote harness projectId noteId
    Assert.Equal("available", created.Citations.Head.Status)
    Assert.Equal(Some $"/api/documents/{documentId:D}/content#page=2", created.Citations.Head.ContentUrl)

    use removed = send harness HttpMethod.Delete $"/api/projects/{projectId:D}/documents/{documentId:D}" None
    Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode)

    let unassociated = getNote harness projectId noteId
    Assert.Equal("unassociated", unassociated.Citations.Head.Status)
    Assert.Equal("citado.pdf", unassociated.Citations.Head.DocumentFileName)
    Assert.Equal(2, unassociated.Citations.Head.PageNumber)
    Assert.Equal(Some $"/api/documents/{documentId:D}/content#page=2", unassociated.Citations.Head.ContentUrl)

    // Text and label edits retaining the historical citation still succeed.
    let edited = putNote harness projectId noteId "Nota citada" "Texto editado sem o PDF no projeto." [ documentId, 2, Some "Rótulo editado" ]
    Assert.Equal("Texto editado sem o PDF no projeto.", edited.Body)
    Assert.Equal("unassociated", edited.Citations.Head.Status)
    Assert.Equal(Some "Rótulo editado", edited.Citations.Head.Label)
    Assert.Equal(Some $"/api/documents/{documentId:D}/content#page=2", edited.Citations.Head.ContentUrl)

[<Fact; Trait("Task", "T009")>]
let ``permanently deleting a cited PDF keeps the note editable, snapshots the filename, and rejects new citations`` () =
    use harness = TestHarness.Start()
    let projectId = createProject harness "Projeto Exclusao"
    let documentId = uploadPdf harness "excluido.pdf" (makePdf [ "Pagina um excluida."; "Pagina dois excluida." ])
    associate harness projectId documentId
    let noteId = createNote harness projectId "Nota historica" "Texto antes da exclusao." [ documentId, 1, Some "Rótulo histórico" ]

    let operation = admitDeletion harness documentId (previewRevision harness [ documentId ])

    // While the deletion is pending (or already settled), a brand-new citation
    // to this document is rejected; both states yield the same contract error.
    use pendingNew = send harness HttpMethod.Post (notesPath projectId) (Some (notePayload "Nova" "Corpo." [ documentId, 2, None ]))
    expectInvalidNote pendingNew "citation_document_not_in_project"

    settleDeletion harness operation

    let afterDelete = getNote harness projectId noteId
    Assert.Equal("Nota historica", afterDelete.Title)
    Assert.Equal("Texto antes da exclusao.", afterDelete.Body)
    let citation = afterDelete.Citations.Head
    Assert.Equal(documentId, citation.DocumentId)
    Assert.Equal("excluido.pdf", citation.DocumentFileName)
    Assert.Equal(1, citation.PageNumber)
    Assert.Equal("document_deleted", citation.Status)
    Assert.Equal(None, citation.ContentUrl)

    // Adding a new citation (new page on create, page change on update) is rejected.
    use createNew = send harness HttpMethod.Post (notesPath projectId) (Some (notePayload "Nova" "Corpo." [ documentId, 2, None ]))
    expectInvalidNote createNew "citation_document_not_in_project"
    use addPage = send harness HttpMethod.Put (notePath projectId noteId) (Some (notePayload "Nota historica" "Texto." [ documentId, 1, Some "Rótulo histórico"; documentId, 2, None ]))
    expectInvalidNote addPage "citation_document_not_in_project"

    // Retaining the historical citation with edited text and label still succeeds.
    let edited = putNote harness projectId noteId "Nota historica" "Texto editado apos a exclusao." [ documentId, 1, Some "Rótulo novo" ]
    Assert.Equal("Texto editado apos a exclusao.", edited.Body)
    Assert.Equal("document_deleted", edited.Citations.Head.Status)
    Assert.Equal("excluido.pdf", edited.Citations.Head.DocumentFileName)
    Assert.Equal(Some "Rótulo novo", edited.Citations.Head.Label)
    Assert.Equal(None, edited.Citations.Head.ContentUrl)

[<Fact; Trait("Task", "T009")>]
let ``deleting a project cascades its ProjectNotes leaving zero orphans`` () =
    use harness = TestHarness.Start()
    let projectId = createProject harness "Projeto Cascade"
    let otherProjectId = createProject harness "Projeto Vizinho"
    let documentId = uploadPdf harness "cascade.pdf" (makePdf [ "Pagina unica cascade." ])
    associate harness projectId documentId
    createNote harness projectId "Nota um" "Corpo um." [ documentId, 1, None ] |> ignore
    createNote harness projectId "Nota dois" "Corpo dois." [] |> ignore
    createNote harness otherProjectId "Nota vizinha" "Corpo vizinho." [] |> ignore
    Assert.Equal(2L, countProjectNotes harness projectId)

    // No HTTP DELETE /api/projects/{id} route exists; project removal is the
    // ResearchProjects row deletion whose ON DELETE CASCADE owns ProjectNotes
    // (the same deletion the T003 schema test exercises at the storage layer).
    // Select the surviving project first: the workspace's active-project FK
    // would otherwise (correctly) refuse deleting the active project. The
    // ProjectDocuments FK to ResearchProjects is likewise Restrict, so the
    // association is removed first (the notes survive that, per fact 1).
    use unassociated = send harness HttpMethod.Delete $"/api/projects/{projectId:D}/documents/{documentId:D}" None
    Assert.Equal(HttpStatusCode.NoContent, unassociated.StatusCode)
    use activated = send harness HttpMethod.Put $"/api/projects/{otherProjectId:D}/active" None
    Assert.Equal(HttpStatusCode.NoContent, activated.StatusCode)
    do
        use connection = new SqliteConnection(WorkspaceDb.connectionString harness.Root)
        connection.Open()
        use command = connection.CreateCommand()
        command.CommandText <- $"DELETE FROM ResearchProjects WHERE Id = '{projectId:D}'"
        Assert.Equal(1, command.ExecuteNonQuery())

    Assert.Equal(0L, countProjectNotes harness projectId)
    Assert.Equal(1L, countProjectNotes harness otherProjectId)

    use listed = send harness HttpMethod.Get (notesPath projectId) None
    Assert.Equal(HttpStatusCode.NotFound, listed.StatusCode)
    use doc = JsonDocument.Parse(textOf listed)
    Assert.Equal("project_not_found", doc.RootElement.GetProperty("code").GetString())

[<Fact; Trait("Task", "T009")>]
let ``library export includes active and deleted citations, note-owning projects, and their markdown files`` () =
    use harness = TestHarness.Start()
    let activeProject = createProject harness "Projeto Exporta"
    let noteOnlyProject = createProject harness "Projeto So Nota"
    let emptyProject = createProject harness "Projeto Vazio"
    let keptId = uploadPdf harness "mantido.pdf" (makePdf [ "Pagina mantida um."; "Pagina mantida dois." ])
    let deletedId = uploadPdf harness "apagado.pdf" (makePdf [ "Pagina apagada um." ])
    associate harness activeProject keptId
    associate harness activeProject deletedId
    let activeNoteId = createNote harness activeProject "Nota ativa" "Corpo ativo." [ keptId, 1, Some "Ativa" ]
    let deletedNoteId = createNote harness activeProject "Nota historica exportada" "Corpo historico." [ deletedId, 1, None ]
    let noteOnlyId = createNote harness noteOnlyProject "Nota sem citacao" "Corpo sem citacao." []

    permanentlyDelete harness deletedId

    use response = send harness HttpMethod.Post "/api/library/export" None
    Assert.Equal(HttpStatusCode.OK, response.StatusCode)
    Assert.Equal("application/zip", response.Content.Headers.ContentType.MediaType)
    use stream = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
    use zip = new ZipArchive(stream, ZipArchiveMode.Read)

    for noteId, owner in [ activeNoteId, activeProject; deletedNoteId, activeProject; noteOnlyId, noteOnlyProject ] do
        Assert.NotNull(zip.GetEntry($"notes/{owner:D}/{noteId:D}.md"))
    Assert.NotNull(zip.GetEntry($"pdf/{keptId:D}.pdf"))
    Assert.Null(zip.GetEntry($"pdf/{deletedId:D}.pdf"))

    let readEntry (path: string) =
        use entryStream = zip.GetEntry(path).Open()
        use reader = new StreamReader(entryStream, Encoding.UTF8)
        reader.ReadToEnd()

    let activeMarkdown = readEntry $"notes/{activeProject:D}/{activeNoteId:D}.md"
    Assert.Contains("mantido.pdf", activeMarkdown)
    Assert.Contains($"pdf/{keptId:D}.pdf", activeMarkdown)
    let deletedMarkdown = readEntry $"notes/{activeProject:D}/{deletedNoteId:D}.md"
    Assert.Contains("apagado.pdf", deletedMarkdown)
    Assert.Contains("[Documento excluído da biblioteca]", deletedMarkdown)

    use manifest = JsonDocument.Parse(readEntry "manifest.json")
    let root = manifest.RootElement
    let projectIds =
        [ for project in root.GetProperty("projects").EnumerateArray() -> project.GetProperty("id").GetGuid() ]
    Assert.Equal<Guid list>([ activeProject; noteOnlyProject ] |> List.sort, projectIds |> List.sort)
    Assert.DoesNotContain(emptyProject, projectIds)

    let notes = [ for note in root.GetProperty("notes").EnumerateArray() -> note ]
    Assert.Equal<Guid list>(
        [ activeNoteId; deletedNoteId; noteOnlyId ] |> List.sort,
        notes |> List.map (fun note -> note.GetProperty("id").GetGuid()) |> List.sort)

    let manifestNote noteId =
        notes |> List.find (fun note -> note.GetProperty("id").GetGuid() = noteId)

    let activeCitation = (manifestNote activeNoteId).GetProperty("citations")[0]
    Assert.Equal(keptId, activeCitation.GetProperty("documentId").GetGuid())
    Assert.Equal("available", activeCitation.GetProperty("status").GetString())
    Assert.Equal($"pdf/{keptId:D}.pdf", activeCitation.GetProperty("pdfPath").GetString())

    let deletedCitation = (manifestNote deletedNoteId).GetProperty("citations")[0]
    Assert.Equal(deletedId, deletedCitation.GetProperty("documentId").GetGuid())
    Assert.Equal("apagado.pdf", deletedCitation.GetProperty("documentFileName").GetString())
    Assert.Equal("document_deleted", deletedCitation.GetProperty("status").GetString())
    Assert.Equal(JsonValueKind.Null, deletedCitation.GetProperty("pdfPath").ValueKind)

[<Fact; Trait("Task", "T009")>]
let ``library export still returns empty_library when zero PDFs exist even if notes exist`` () =
    use harness = TestHarness.Start()
    let projectId = createProject harness "Projeto Sem PDFs"
    createNote harness projectId "Nota orfa de PDF" "Corpo sem nenhum PDF na biblioteca." [] |> ignore

    use response = send harness HttpMethod.Post "/api/library/export" None
    Assert.Equal(HttpStatusCode.Conflict, response.StatusCode)
    use doc = JsonDocument.Parse(textOf response)
    Assert.Equal("empty_library", doc.RootElement.GetProperty("code").GetString())
