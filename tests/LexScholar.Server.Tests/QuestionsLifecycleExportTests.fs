module LexScholar.Server.Tests.QuestionsLifecycleExportTests

open System
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Text.Json
open System.Web
open Microsoft.AspNetCore.Builder
open Microsoft.Data.Sqlite
open Microsoft.Extensions.Logging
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

let private putCloudProvider (harness: TestHarness) =
    use response =
        send harness HttpMethod.Put "/api/summary/provider"
            (Some """{"provider":"gemini","model":"gemini-3.5-flash-lite","apiKey":"test-api-key"}""")
    Assert.Equal(HttpStatusCode.OK, response.StatusCode)

let private putLocalProvider (harness: TestHarness) =
    use response =
        send harness HttpMethod.Put "/api/summary/provider"
            (Some """{"provider":"ollama","model":"qwen2.5:7b"}""")
    Assert.Equal(HttpStatusCode.OK, response.StatusCode)

let private ask (harness: TestHarness) (payload: string) : HttpResponseMessage =
    send harness HttpMethod.Post "/api/questions/ask" (Some payload)

type private CitationView =
    { DocumentId: Guid
      OriginalFileName: string
      PageNumber: int
      Status: string
      ContentUrl: string option }

type private QuestionView =
    { Id: Guid
      Scope: string
      Question: string
      Points: (string * CitationView list) list }

let private stringOrNone (element: JsonElement) (name: string) : string option =
    match element.GetProperty(name).ValueKind with
    | JsonValueKind.String -> Some (element.GetProperty(name).GetString())
    | _ -> None

let private questionViewOf (element: JsonElement) : QuestionView =
    { Id = element.GetProperty("id").GetGuid()
      Scope = element.GetProperty("scope").GetString()
      Question = element.GetProperty("question").GetString()
      Points =
        [ for point in element.GetProperty("points").EnumerateArray() ->
            point.GetProperty("text").GetString(),
            [ for citation in point.GetProperty("citations").EnumerateArray() ->
                { DocumentId = citation.GetProperty("documentId").GetGuid()
                  OriginalFileName = citation.GetProperty("originalFileName").GetString()
                  PageNumber = citation.GetProperty("pageNumber").GetInt32()
                  Status = citation.GetProperty("status").GetString()
                  ContentUrl = stringOrNone citation "contentUrl" } ] ] }

let private getQuestion (harness: TestHarness) (questionId: Guid) : QuestionView =
    use response = send harness HttpMethod.Get $"/api/questions/{questionId:D}" None
    Assert.Equal(HttpStatusCode.OK, response.StatusCode)
    use doc = JsonDocument.Parse(textOf response)
    questionViewOf doc.RootElement

let private groundedReply (pointText: string) (passages: int list) =
    JsonSerializer.Serialize({| insufficientEvidence = false; points = [ {| text = pointText; passages = passages |} ] |})

/// Cloud two-step ask for a project-scoped question: preview (409) first so the
/// 1-based passage index of physical page 2 is known exactly, then confirm with
/// that index only, so the persisted citation deterministically points at p. 2.
let private askProjectCitingPage2
    (harness: TestHarness)
    (setPassageIndices: int list -> unit)
    (projectId: Guid)
    (documentId: Guid)
    (question: string)
    (answerText: string)
    : Guid =
    let basePayload confirmSend approved =
        JsonSerializer.Serialize({| scope = "project"; projectId = projectId.ToString("D"); question = question; confirmSend = confirmSend; approvedPassages = approved |})

    use previewResponse = ask harness (basePayload false null)
    Assert.Equal(HttpStatusCode.Conflict, previewResponse.StatusCode)
    let previewPassages =
        use doc = JsonDocument.Parse(textOf previewResponse)
        let root = doc.RootElement
        Assert.Equal("confirmation_required", root.GetProperty("code").GetString())
        [ for item in root.GetProperty("passages").EnumerateArray() ->
            item.GetProperty("documentId").GetGuid(), item.GetProperty("pageNumber").GetInt32() ]
    let page2Index =
        previewPassages
        |> List.findIndex (fun (docId, page) -> docId = documentId && page = 2)
        |> fun index -> index + 1
    setPassageIndices [ page2Index ]

    let approved =
        previewPassages
        |> List.rev
        |> List.map (fun (docId, page) -> {| documentId = docId.ToString("D"); pageNumber = page |})
    use created = ask harness (basePayload true approved)
    Assert.Equal(HttpStatusCode.Created, created.StatusCode)
    let view =
        use doc = JsonDocument.Parse(textOf created)
        let root = doc.RootElement
        Assert.Equal("answered", root.GetProperty("outcome").GetString())
        questionViewOf (root.GetProperty("entry"))
    let citation = (snd view.Points.Head).Head
    Assert.Equal(documentId, citation.DocumentId)
    Assert.Equal(2, citation.PageNumber)
    Assert.Equal("available", citation.Status)
    Assert.Equal(Some $"/api/documents/{documentId:D}/content#page=2", citation.ContentUrl)
    Assert.Equal(answerText, fst view.Points.Head)
    view.Id

let private twoPagePdf =
    makePdf
        [ "purpleelephant prazo recurso pagina um contagem intimacao sobre"
          "purpleelephant prazo recurso pagina dois contagem intimacao sobre" ]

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

type private ExportedCitation =
    { Status: string
      PdfPath: string option
      Markdown: string }

let private exportedCitationOf (harness: TestHarness) (questionId: Guid) : ExportedCitation =
    use response = send harness HttpMethod.Post "/api/library/export" None
    Assert.Equal(HttpStatusCode.OK, response.StatusCode)
    Assert.Equal("application/zip", response.Content.Headers.ContentType.MediaType)
    use stream = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
    use zip = new ZipArchive(stream, ZipArchiveMode.Read)
    let readEntry (path: string) =
        let entry = zip.GetEntry(path)
        Assert.NotNull(entry)
        use entryStream = entry.Open()
        use reader = new StreamReader(entryStream, Encoding.UTF8)
        reader.ReadToEnd()
    let markdown = readEntry $"questions/{questionId:D}.md"
    let citation =
        use manifest = JsonDocument.Parse(readEntry "manifest.json")
        let questions = manifest.RootElement.GetProperty("questions").EnumerateArray() |> Seq.toList
        let question =
            questions
            |> List.find (fun q -> q.GetProperty("id").GetGuid() = questionId)
        let first = question.GetProperty("points").[0].GetProperty("citations").[0]
        first.GetProperty("status").GetString(), stringOrNone first "pdfPath"
    { Status = fst citation; PdfPath = snd citation; Markdown = markdown }

let private countQaEntries (harness: TestHarness) (where: string) : int64 =
    use connection = new SqliteConnection(WorkspaceDb.connectionString harness.Root)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- $"SELECT count(*) FROM QaEntries WHERE {where}"
    Convert.ToInt64(command.ExecuteScalar())

[<Fact; Trait("Task", "T008")>]
let ``removing a cited PDF from the project keeps the saved Q&A intact as unassociated in GET and export`` () = task {
    let mutable passageIndices = [ 1 ]
    let fake = new FakeChatService(fun _ -> ChatScript.Reply (groundedReply "O prazo é de trinta dias." passageIndices))
    use harness = TestHarness.Start(summaryHandler = fake)
    putCloudProvider harness
    let projectId = createProject harness "Projeto Desassocia QA"
    let documentId = uploadPdf harness "citado-qa.pdf" twoPagePdf
    associate harness projectId documentId
    do! RetrievalIndexerAccess.waitForIdle harness.App

    let question = "Qual é o prazo do recurso purpleelephant?"
    let questionId =
        askProjectCitingPage2 harness (fun indices -> passageIndices <- indices) projectId documentId question "O prazo é de trinta dias."

    let removed = send harness HttpMethod.Delete $"/api/projects/{projectId:D}/documents/{documentId:D}" None
    Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode)
    removed.Dispose()

    let afterRemoval = getQuestion harness questionId
    Assert.Equal(question, afterRemoval.Question)
    Assert.Equal("project", afterRemoval.Scope)
    Assert.Equal("O prazo é de trinta dias.", fst afterRemoval.Points.Head)
    let citation = (snd afterRemoval.Points.Head).Head
    Assert.Equal(documentId, citation.DocumentId)
    Assert.Equal("citado-qa.pdf", citation.OriginalFileName)
    Assert.Equal(2, citation.PageNumber)
    Assert.Equal("unassociated", citation.Status)
    Assert.Equal(Some $"/api/documents/{documentId:D}/content#page=2", citation.ContentUrl)

    let exported = exportedCitationOf harness questionId
    Assert.Equal("unassociated", exported.Status)
    Assert.Equal(Some $"pdf/{documentId:D}.pdf", exported.PdfPath)
    Assert.Contains(question, exported.Markdown)
    Assert.Contains("citado-qa.pdf", exported.Markdown)
}

[<Fact; Trait("Task", "T008")>]
let ``permanently deleting a cited PDF succeeds cleanly and keeps the saved Q&A as document_deleted in GET and export`` () = task {
    let mutable passageIndices = [ 1 ]
    let fake = new FakeChatService(fun _ -> ChatScript.Reply (groundedReply "O prazo é de trinta dias." passageIndices))
    use harness = TestHarness.Start(summaryHandler = fake)
    putCloudProvider harness
    let projectId = createProject harness "Projeto Exclusao QA"
    let documentId = uploadPdf harness "excluido-qa.pdf" twoPagePdf
    associate harness projectId documentId
    do! RetrievalIndexerAccess.waitForIdle harness.App

    let question = "Qual é o prazo do recurso purpleelephant?"
    let questionId =
        askProjectCitingPage2 harness (fun indices -> passageIndices <- indices) projectId documentId question "O prazo é de trinta dias."

    // Permanent library deletion completes without error (complete status).
    permanentlyDelete harness documentId

    let afterDelete = getQuestion harness questionId
    Assert.Equal(question, afterDelete.Question)
    Assert.Equal("O prazo é de trinta dias.", fst afterDelete.Points.Head)
    let citation = (snd afterDelete.Points.Head).Head
    Assert.Equal(documentId, citation.DocumentId)
    Assert.Equal("excluido-qa.pdf", citation.OriginalFileName)
    Assert.Equal(2, citation.PageNumber)
    Assert.Equal("document_deleted", citation.Status)
    Assert.Equal(None, citation.ContentUrl)

    // Another PDF keeps the library non-empty so the export gate passes.
    let remainingId = uploadPdf harness "mantido-qa.pdf" (makePdf [ "purpleelephant mantido na biblioteca." ])
    let exported = exportedCitationOf harness questionId
    Assert.Equal("document_deleted", exported.Status)
    Assert.Equal(None, exported.PdfPath)
    Assert.Contains(question, exported.Markdown)
    Assert.Contains("excluido-qa.pdf", exported.Markdown)
    Assert.Contains("excluído da biblioteca", exported.Markdown)
    Assert.NotEqual(remainingId, documentId)
}

[<Fact; Trait("Task", "T008")>]
let ``storage-level project deletion cascades project-scoped Q&A only, leaving library and document entries intact`` () = task {
    let fake = new FakeChatService(ChatScript.Reply (groundedReply "O prazo é de trinta dias." [ 1 ]))
    use harness = TestHarness.Start(summaryHandler = fake)
    putLocalProvider harness
    let projectId = createProject harness "Projeto Cascade QA"
    let otherProjectId = createProject harness "Projeto Vizinho QA"
    let documentId = uploadPdf harness "cascade-qa.pdf" (makePdf [ "purpleelephant prazo recurso sobre" ])
    associate harness projectId documentId
    do! RetrievalIndexerAccess.waitForIdle harness.App

    let askAndSave payload =
        use response = ask harness payload
        Assert.Equal(HttpStatusCode.Created, response.StatusCode)
        use doc = JsonDocument.Parse(textOf response)
        doc.RootElement.GetProperty("entry").GetProperty("id").GetGuid()

    let question = "O que é purpleelephant?"
    let projectEntryId =
        askAndSave (JsonSerializer.Serialize({| scope = "project"; projectId = projectId.ToString("D"); question = question |}))
    let libraryEntryId =
        askAndSave (JsonSerializer.Serialize({| scope = "library"; question = question |}))
    let documentEntryId =
        askAndSave (JsonSerializer.Serialize({| scope = "document"; documentId = documentId.ToString("D"); question = question |}))

    Assert.Equal(3L, countQaEntries harness "1 = 1")
    Assert.Equal(1L, countQaEntries harness $"ProjectId = '{projectId:D}'")

    // No HTTP project-delete route exists: remove the association (Restrict FK),
    // activate the neighbour project (active-project Restrict FK), then delete
    // the ResearchProjects row; QaEntries.ProjectId ON DELETE CASCADE owns cleanup.
    let unassociated = send harness HttpMethod.Delete $"/api/projects/{projectId:D}/documents/{documentId:D}" None
    Assert.Equal(HttpStatusCode.NoContent, unassociated.StatusCode)
    unassociated.Dispose()
    let activated = send harness HttpMethod.Put $"/api/projects/{otherProjectId:D}/active" None
    Assert.Equal(HttpStatusCode.NoContent, activated.StatusCode)
    activated.Dispose()
    do
        use connection = new SqliteConnection(WorkspaceDb.connectionString harness.Root)
        connection.Open()
        use command = connection.CreateCommand()
        command.CommandText <- $"DELETE FROM ResearchProjects WHERE Id = '{projectId:D}'"
        Assert.Equal(1, command.ExecuteNonQuery())
        use verify = connection.CreateCommand()
        verify.CommandText <- "PRAGMA foreign_key_check"
        Assert.Null(verify.ExecuteScalar())

    Assert.Equal(0L, countQaEntries harness $"ProjectId = '{projectId:D}'")
    Assert.Equal(2L, countQaEntries harness "1 = 1")

    let gone = send harness HttpMethod.Get $"/api/questions/{projectEntryId:D}" None
    Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode)
    gone.Dispose()

    let libraryAfter = getQuestion harness libraryEntryId
    Assert.Equal("library", libraryAfter.Scope)
    Assert.Equal(question, libraryAfter.Question)
    let documentAfter = getQuestion harness documentEntryId
    Assert.Equal("document", documentAfter.Scope)
    Assert.Equal(question, documentAfter.Question)
}

let private createNoRedirectClient (baseAddress: Uri) =
    let handler = new SocketsHttpHandler(AllowAutoRedirect = false, UseCookies = true)
    new HttpClient(handler, true, BaseAddress = baseAddress)

let private rawSend (client: HttpClient) (method: HttpMethod) (path: string) (body: string option) (withAuth: bool) =
    use message = new HttpRequestMessage(method, path)
    if withAuth then
        message.Headers.TryAddWithoutValidation("Origin", client.BaseAddress.GetLeftPart(UriPartial.Authority)) |> ignore
        message.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", token client) |> ignore
    body |> Option.iter (fun content -> message.Content <- new StringContent(content, Encoding.UTF8, "application/json"))
    use response = client.Send(message)
    let location =
        if isNull response.Headers.Location then None else Some (response.Headers.Location.ToString())
    response.StatusCode, textOf response, location

[<Fact; Trait("Task", "T008")>]
let ``Google Docs manuscript text is never retrieved for Q&A and never sent to any provider`` () = task {
    let sentinel = "googlesentinelF011T008"
    let docId = "DocSentinelF011T008"
    let docJson =
        $"""{{
          "title": "Manuscrito Isolado",
          "tabs": [
            {{
              "tabProperties": {{ "tabId": "t.0", "title": "Principal" }},
              "documentTab": {{ "body": {{ "content": [ {{ "paragraph": {{ "elements": [ {{ "textRun": {{ "content": "Capitulo sobre {sentinel} no manuscrito.\n" }} }} ] }} }} ] }} }},
              "childTabs": []
            }}
          ]
        }}"""
    use fakeGoogle =
        new FakeGoogleDocsService(onDocs = (fun _ _ -> Reply(200, docJson)))
    let fakeChat = new FakeChatService(ChatScript.Reply (groundedReply "Nunca deve ser usado." [ 1 ]))
    use harness = TestHarness.Start(summaryHandler = fakeChat, googleHandler = fakeGoogle)
    putLocalProvider harness
    let projectId = createProject harness "Projeto Google QA"

    // A real indexed PDF in the project proves the scope is searched locally:
    // the sentinel exists only in the Google Doc, so the ask must short-circuit.
    let documentId = uploadPdf harness "projeto-qa.pdf" (makePdf [ "purpleelephant texto sobre recurso." ])
    associate harness projectId documentId
    do! RetrievalIndexerAccess.waitForIdle harness.App

    // Full OAuth PKCE connect + link + live read, as in the F007 hygiene flow.
    use noRedirect = createNoRedirectClient harness.Client.BaseAddress
    let clientSt, _, _ =
        rawSend noRedirect HttpMethod.Put "/api/google/client"
            (Some """{"clientId":"qa-t008.apps.googleusercontent.com","clientSecret":"GOCSPX-SENTINEL-T008"}""") true
    Assert.Equal(HttpStatusCode.OK, clientSt)
    let connectSt, connectBody, _ = rawSend noRedirect HttpMethod.Post "/api/google/connect" None true
    Assert.Equal(HttpStatusCode.OK, connectSt)
    let state =
        use doc = JsonDocument.Parse connectBody
        HttpUtility.ParseQueryString(Uri(doc.RootElement.GetProperty("authorizationUrl").GetString()).Query)["state"]
    let callbackSt, _, callbackLocation =
        rawSend noRedirect HttpMethod.Get $"/api/google/callback?state={Uri.EscapeDataString state}&code=auth-code-f011-t008" None false
    Assert.Equal(HttpStatusCode.Found, callbackSt)
    Assert.Equal(Some "/?google=connected", callbackLocation)

    let linkSt, _, _ =
        rawSend noRedirect HttpMethod.Put $"/api/projects/{projectId:D}/google-doc"
            (Some $"""{{"url":"https://docs.google.com/document/d/{docId}/edit"}}""") true
    Assert.Equal(HttpStatusCode.OK, linkSt)

    let readSt, readBody, _ =
        rawSend noRedirect HttpMethod.Post $"/api/projects/{projectId:D}/google-doc/read" None true
    Assert.Equal(HttpStatusCode.OK, readSt)
    Assert.Contains(sentinel, readBody)

    // Baseline: the ask below must add zero outbound calls to either handler.
    let googleCallsBeforeAsk = fakeGoogle.Requests.Length
    let googleDocsCallsBeforeAsk = fakeGoogle.DocsRequests.Length
    Assert.NotEqual(0, googleDocsCallsBeforeAsk)
    Assert.Empty(fakeChat.Requests)

    let payload =
        JsonSerializer.Serialize({| scope = "project"; projectId = projectId.ToString("D"); question = $"Qual é o {sentinel}?" |})
    use response = ask harness payload
    Assert.Equal(HttpStatusCode.OK, response.StatusCode)
    use doc = JsonDocument.Parse(textOf response)
    let root = doc.RootElement
    Assert.Equal("no_evidence", root.GetProperty("outcome").GetString())
    Assert.Equal(1, root.GetProperty("coverage").GetProperty("totalDocuments").GetInt32())
    Assert.Equal(1, root.GetProperty("coverage").GetProperty("indexedDocuments").GetInt32())

    Assert.Empty(fakeChat.Requests)
    Assert.Equal(googleCallsBeforeAsk, fakeGoogle.Requests.Length)
    Assert.Equal(googleDocsCallsBeforeAsk, fakeGoogle.DocsRequests.Length)
    Assert.Equal(0L, countQaEntries harness "1 = 1")
}

[<Fact; Trait("Task", "T008")>]
let ``local loopback endpoint auto-proceeds with confirmSend=false and no confirmation_required`` () = task {
    let fake = new FakeChatService(ChatScript.Reply (groundedReply "O prazo é de trinta dias." [ 1 ]))
    use harness = TestHarness.Start(summaryHandler = fake)
    // Ollama preset: endpoint http://127.0.0.1:11434/v1 (loopback, no API key).
    putLocalProvider harness
    let projectId = createProject harness "Projeto Local QA"
    let documentId = uploadPdf harness "local-qa.pdf" (makePdf [ "purpleelephant prazo recurso sobre" ])
    associate harness projectId documentId
    do! RetrievalIndexerAccess.waitForIdle harness.App

    let payload =
        JsonSerializer.Serialize({| scope = "project"; projectId = projectId.ToString("D"); question = "Qual é o prazo do recurso purpleelephant?"; confirmSend = false |})
    use response = ask harness payload
    Assert.Equal(HttpStatusCode.Created, response.StatusCode)
    Assert.Equal(1, fake.Requests.Length)

    use doc = JsonDocument.Parse(textOf response)
    let root = doc.RootElement
    Assert.Equal("answered", root.GetProperty("outcome").GetString())
    let provenance = root.GetProperty("entry").GetProperty("provenance")
    Assert.Equal("127.0.0.1", provenance.GetProperty("serviceHost").GetString())
    Assert.Equal("qwen2.5:7b", provenance.GetProperty("model").GetString())
}

[<Fact; Trait("Task", "T008")>]
let ``host logs never contain question PDF passage or answer text across no_evidence confirmation answered GET and DELETE`` () = task {
    let questionSentinel = "perguntasentinelF011T008"
    let passageSentinel = "trechosentinelF011T008"
    let answerSentinel = "respostasentinelF011T008"
    let fake = new FakeChatService(ChatScript.Reply (groundedReply answerSentinel [ 1 ]))
    let logs = new CapturingProvider()
    use harness =
        TestHarness.Start(
            summaryHandler = fake,
            configureBuilder = fun builder -> builder.Logging.AddProvider(logs) |> ignore)
    putCloudProvider harness
    let projectId = createProject harness "Projeto Logs QA"
    let documentId = uploadPdf harness "logs-qa.pdf" (makePdf [ $"purpleelephant {passageSentinel} prazo recurso sobre administrativa" ])
    associate harness projectId documentId
    do! RetrievalIndexerAccess.waitForIdle harness.App

    // no_evidence: question sentinel present, zero AI calls.
    let noEvidencePayload =
        JsonSerializer.Serialize({| scope = "project"; projectId = projectId.ToString("D"); question = $"Qual é o {questionSentinel} inexistentezzz?" |})
    use noEvidence = ask harness noEvidencePayload
    Assert.Equal(HttpStatusCode.OK, noEvidence.StatusCode)
    use noEvidenceDoc = JsonDocument.Parse(textOf noEvidence)
    Assert.Equal("no_evidence", noEvidenceDoc.RootElement.GetProperty("outcome").GetString())
    Assert.Empty(fake.Requests)

    // confirmation_required: cloud preview, still zero AI calls.
    let question = $"O que é purpleelephant {questionSentinel} sobre recurso?"
    let basePayload confirmSend approved =
        JsonSerializer.Serialize({| scope = "project"; projectId = projectId.ToString("D"); question = question; confirmSend = confirmSend; approvedPassages = approved |})
    use previewResponse = ask harness (basePayload false null)
    Assert.Equal(HttpStatusCode.Conflict, previewResponse.StatusCode)
    let approved =
        use doc = JsonDocument.Parse(textOf previewResponse)
        let root = doc.RootElement
        Assert.Equal("confirmation_required", root.GetProperty("code").GetString())
        [ for item in root.GetProperty("passages").EnumerateArray() ->
            {| documentId = item.GetProperty("documentId").GetGuid().ToString("D"); pageNumber = item.GetProperty("pageNumber").GetInt32() |} ]
    Assert.Empty(fake.Requests)

    // answered: confirmed send returns the answer sentinel as the point text.
    use created = ask harness (basePayload true approved)
    Assert.Equal(HttpStatusCode.Created, created.StatusCode)
    Assert.Equal(1, fake.Requests.Length)
    let questionId =
        use doc = JsonDocument.Parse(textOf created)
        let entry = doc.RootElement.GetProperty("entry")
        Assert.Equal(answerSentinel, entry.GetProperty("points").[0].GetProperty("text").GetString())
        entry.GetProperty("id").GetGuid()

    let fetched = send harness HttpMethod.Get $"/api/questions/{questionId:D}" None
    Assert.Equal(HttpStatusCode.OK, fetched.StatusCode)
    fetched.Dispose()
    let deleted = send harness HttpMethod.Delete $"/api/questions/{questionId:D}" None
    Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode)
    deleted.Dispose()

    Assert.NotEmpty(logs.Lines)
    for canary in [ questionSentinel; passageSentinel; answerSentinel ] do
        Assert.DoesNotContain(logs.Lines, fun line -> line.Contains(canary, StringComparison.OrdinalIgnoreCase))
}
