module LexScholar.Server.Tests.QuestionsContractTests

open System
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Text.Json
open Microsoft.Extensions.Logging
open UglyToad.PdfPig.Core
open UglyToad.PdfPig.Fonts.Standard14Fonts
open UglyToad.PdfPig.Writer
open LexScholar.Application
open LexScholar.Domain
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

let private text (response: HttpResponseMessage) =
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
    use doc = JsonDocument.Parse(text response)
    Guid.Parse(doc.RootElement.GetProperty("id").GetString())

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
    use doc = JsonDocument.Parse(text response)
    Guid.Parse(doc.RootElement.GetProperty("id").GetString())

let private associate (harness: TestHarness) (projectId: Guid) (documentId: Guid) =
    let payload = JsonSerializer.Serialize({| documentId = documentId.ToString("D"); role = "FocusedSource" |})
    use response = send harness HttpMethod.Post $"/api/projects/{projectId:D}/documents" (Some payload)
    Assert.Equal(HttpStatusCode.Created, response.StatusCode)

let private setupDocument (harness: TestHarness) (fileName: string) (pages: string list) : Guid * Guid =
    let projectId = createProject harness "Projeto Perguntas"
    let documentId = uploadPdf harness fileName (makePdf pages)
    associate harness projectId documentId
    projectId, documentId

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

let private assertNoStore (response: HttpResponseMessage) =
    Assert.NotNull(response.Headers.CacheControl)
    Assert.Equal("no-store", response.Headers.CacheControl.ToString())

let private problemDoc (response: HttpResponseMessage) : JsonDocument =
    Assert.Equal("application/problem+json", response.Content.Headers.ContentType.MediaType)
    JsonDocument.Parse(text response)

let private expectProblem (response: HttpResponseMessage) (status: HttpStatusCode) (code: string) =
    Assert.Equal(status, response.StatusCode)
    assertNoStore response
    use doc = problemDoc response
    Assert.Equal(code, doc.RootElement.GetProperty("code").GetString())

let private ask (harness: TestHarness) (payload: string) : HttpResponseMessage =
    send harness HttpMethod.Post "/api/questions/ask" (Some payload)

let private storedEntry (id: Guid) (scope: RetrievalScope) (documentId: Guid) (question: string) (created: DateTimeOffset) : StoredQaEntry =
    let scopeFileName =
        match scope with
        | RetrievalScope.Document _ -> Some "artigo.pdf"
        | _ -> None

    { Id = id
      Scope = scope
      ScopeDocumentFileName = scopeFileName
      Question = question
      InsufficientEvidence = false
      Points =
        [ { Text = "Ponto um."
            Citations =
              [ { DocumentId = documentId
                  OriginalFileName = "artigo.pdf"
                  PageNumber = 1 } ] } ]
      DroppedCitationsCount = 0
      Coverage =
        { TotalDocuments = 1
          IndexedDocuments = 1
          PendingDocuments = 0
          FailedDocuments = 0
          UnreadablePages = 0 }
      Provenance =
        { ProviderLabel = "Google Gemini"
          ServiceHost = "generativelanguage.googleapis.com"
          Model = "gemini-3.5-flash-lite"
          InspectedPassageCount = 1
          InspectedDocumentCount = 1 }
      CreatedUtc = created }

let private listIds (harness: TestHarness) (path: string) : Guid list =
    use response = send harness HttpMethod.Get path None
    Assert.Equal(HttpStatusCode.OK, response.StatusCode)
    assertNoStore response
    use doc = JsonDocument.Parse(text response)
    [ for entry in doc.RootElement.GetProperty("entries").EnumerateArray() -> entry.GetProperty("id").GetGuid() ]

let private groundedReply pointText =
    JsonSerializer.Serialize({| insufficientEvidence = false; points = [ {| text = pointText; passages = [ 1 ] |} ] |})

[<Fact; Trait("Task", "T004")>]
let ``GET list validates scope filters, resolves unknown targets and orders created desc id asc`` () =
    use harness = TestHarness.Start()
    let projectId = createProject harness "Projeto Lista"
    let documentId = uploadPdf harness "artigo.pdf" (makePdf [ "Pagina um." ])
    associate harness projectId documentId

    let stamp = DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero)
    let id1 = Guid.Parse("00000000-0000-0000-0000-000000000001")
    let id2 = Guid.Parse("00000000-0000-0000-0000-000000000002")
    let newerId = Guid.Parse("00000000-0000-0000-0000-000000000009")

    // Inserted out of order on purpose: equal stamps must come back Id ASC.
    QaEntryRepository.insertEntry harness.Root (storedEntry id2 (RetrievalScope.Project projectId) documentId "Pergunta projeto?" stamp)
    QaEntryRepository.insertEntry harness.Root (storedEntry newerId (RetrievalScope.Document documentId) documentId "Pergunta documento?" (stamp.AddMinutes(5.0)))
    QaEntryRepository.insertEntry harness.Root (storedEntry id1 RetrievalScope.Library documentId "Pergunta biblioteca?" stamp)

    Assert.Equal<Guid list>([ newerId; id1; id2 ], listIds harness "/api/questions")
    Assert.Equal<Guid list>([ id1 ], listIds harness "/api/questions?scope=library")
    Assert.Equal<Guid list>([ id2 ], listIds harness $"/api/questions?scope=project&projectId={projectId:D}")
    Assert.Equal<Guid list>([ newerId ], listIds harness $"/api/questions?scope=document&documentId={documentId:D}")

    let checkBad (path: string) =
        use response = send harness HttpMethod.Get path None
        expectProblem response HttpStatusCode.BadRequest "invalid_scope"

    checkBad $"/api/questions?scope=library&projectId={projectId:D}"
    checkBad $"/api/questions?scope=library&documentId={documentId:D}"
    checkBad "/api/questions?scope=project"
    checkBad "/api/questions?scope=project&projectId=not-a-guid"
    checkBad $"/api/questions?scope=project&projectId={projectId:D}&documentId={documentId:D}"
    checkBad "/api/questions?scope=document"
    checkBad $"/api/questions?scope=document&documentId={documentId:D}&projectId={projectId:D}"
    checkBad $"/api/questions?projectId={projectId:D}"
    checkBad $"/api/questions?documentId={documentId:D}"
    checkBad "/api/questions?scope=banana"

    use unknownProject = send harness HttpMethod.Get $"/api/questions?scope=project&projectId={Guid.NewGuid():D}" None
    expectProblem unknownProject HttpStatusCode.NotFound "project_not_found"

    use unknownDocument = send harness HttpMethod.Get $"/api/questions?scope=document&documentId={Guid.NewGuid():D}" None
    expectProblem unknownDocument HttpStatusCode.NotFound "document_not_found"

    use missing = send harness HttpMethod.Get $"/api/questions/{Guid.NewGuid():D}" None
    expectProblem missing HttpStatusCode.NotFound "qa_entry_not_found"

    // One entry resolves dynamically with scope fields and citation status.
    use fetched = send harness HttpMethod.Get $"/api/questions/{newerId:D}" None
    Assert.Equal(HttpStatusCode.OK, fetched.StatusCode)
    assertNoStore fetched
    use fetchedDoc = JsonDocument.Parse(text fetched)
    let root = fetchedDoc.RootElement
    Assert.Equal("document", root.GetProperty("scope").GetString())
    Assert.Equal(documentId, root.GetProperty("documentId").GetGuid())
    Assert.Equal("artigo.pdf", root.GetProperty("scopeDocumentFileName").GetString())
    Assert.Equal("Pergunta documento?", root.GetProperty("question").GetString())
    let citation = root.GetProperty("points").[0].GetProperty("citations").[0]
    Assert.Equal("available", citation.GetProperty("status").GetString())
    Assert.Equal($"/api/documents/{documentId:D}/content#page=1", citation.GetProperty("contentUrl").GetString())

[<Fact; Trait("Task", "T004")>]
let ``ask rejects invalid scope question unknown targets and oversized bodies`` () =
    let fake = new FakeChatService(ChatScript.Status 500)
    use harness = TestHarness.Start(summaryHandler = fake)

    let checkBad payload status code =
        use response = ask harness payload
        expectProblem response status code

    checkBad "{" HttpStatusCode.BadRequest "invalid_question"
    checkBad """{"scope":"banana","question":"Qual é o prazo?"}""" HttpStatusCode.BadRequest "invalid_scope"
    checkBad """{"question":"Qual é o prazo?"}""" HttpStatusCode.BadRequest "invalid_scope"
    checkBad (JsonSerializer.Serialize({| scope = "library"; documentId = Guid.NewGuid().ToString("D"); question = "Qual é o prazo?" |})) HttpStatusCode.BadRequest "invalid_scope"
    checkBad (JsonSerializer.Serialize({| scope = "project"; question = "Qual é o prazo?" |})) HttpStatusCode.BadRequest "invalid_scope"
    checkBad (JsonSerializer.Serialize({| scope = "project"; projectId = "not-a-guid"; question = "Qual é o prazo?" |})) HttpStatusCode.BadRequest "invalid_scope"
    checkBad (JsonSerializer.Serialize({| scope = "library"; question = "   " |})) HttpStatusCode.BadRequest "invalid_question"
    checkBad (JsonSerializer.Serialize({| scope = "library"; question = String('a', 1001) |})) HttpStatusCode.BadRequest "invalid_question"
    checkBad (JsonSerializer.Serialize({| scope = "project"; projectId = Guid.NewGuid().ToString("D"); question = "Qual é o prazo?" |})) HttpStatusCode.NotFound "project_not_found"
    checkBad (JsonSerializer.Serialize({| scope = "document"; documentId = Guid.NewGuid().ToString("D"); question = "Qual é o prazo?" |})) HttpStatusCode.NotFound "document_not_found"

    let oversized = JsonSerializer.Serialize({| scope = "library"; question = String('a', 17_000) |})
    Assert.True(Encoding.UTF8.GetByteCount(oversized) > 16_384)
    checkBad oversized HttpStatusCode.RequestEntityTooLarge "payload_too_large"

    Assert.Empty(fake.Requests)
    Assert.Empty(listIds harness "/api/questions")

[<Fact; Trait("Task", "T004")>]
let ``ask with no local evidence short-circuits with zero AI calls and persists nothing`` () = task {
    let fake = new FakeChatService(ChatScript.Reply (groundedReply "Nunca deve ser usado."))
    use harness = TestHarness.Start(summaryHandler = fake)
    let _, documentId = setupDocument harness "evidencia.pdf" [ "purpleelephant texto sobre recurso." ]
    do! RetrievalIndexerAccess.waitForIdle harness.App

    // No provider is configured at all: the short-circuit must come first.
    let payload =
        JsonSerializer.Serialize({| scope = "document"; documentId = documentId.ToString("D"); question = "Qual é o termoinexistentezzz?" |})

    use response = ask harness payload
    Assert.Equal(HttpStatusCode.OK, response.StatusCode)
    assertNoStore response
    use doc = JsonDocument.Parse(text response)
    let root = doc.RootElement
    Assert.Equal("no_evidence", root.GetProperty("outcome").GetString())
    let coverage = root.GetProperty("coverage")
    Assert.Equal(1, coverage.GetProperty("totalDocuments").GetInt32())
    Assert.Equal(1, coverage.GetProperty("indexedDocuments").GetInt32())
    Assert.Equal(0, coverage.GetProperty("pendingDocuments").GetInt32())

    Assert.Empty(fake.Requests)
    Assert.Empty(listIds harness "/api/questions")
}

[<Fact; Trait("Task", "T004")>]
let ``ask with evidence but no configured provider returns summary_not_configured`` () = task {
    let fake = new FakeChatService(ChatScript.Reply (groundedReply "Nunca deve ser usado."))
    use harness = TestHarness.Start(summaryHandler = fake)
    let _, documentId = setupDocument harness "semprovider.pdf" [ "purpleelephant texto sobre recurso." ]
    do! RetrievalIndexerAccess.waitForIdle harness.App

    let payload =
        JsonSerializer.Serialize({| scope = "document"; documentId = documentId.ToString("D"); question = "O que é purpleelephant?" |})

    use response = ask harness payload
    expectProblem response HttpStatusCode.ServiceUnavailable "summary_not_configured"
    Assert.Empty(fake.Requests)
    Assert.Empty(listIds harness "/api/questions")
}

[<Fact; Trait("Task", "T004")>]
let ``cloud ask previews exact passages rejects mismatched approval and confirmed ask persists then deletes`` () = task {
    let fake = new FakeChatService(ChatScript.Reply (groundedReply "O prazo é de trinta dias."))
    use harness = TestHarness.Start(summaryHandler = fake)
    putCloudProvider harness
    let _, documentId =
        setupDocument harness "artigo.pdf"
            [ "purpleelephant prazo recurso administrativo"
              "purpleelephant recurso prazo contagem intimacao" ]
    do! RetrievalIndexerAccess.waitForIdle harness.App

    let question = "Qual é o prazo do recurso purpleelephant?"
    let basePayload confirmSend approved =
        JsonSerializer.Serialize({| scope = "document"; documentId = documentId.ToString("D"); question = question; confirmSend = confirmSend; approvedPassages = approved |})

    let previewOf (response: HttpResponseMessage) =
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode)
        assertNoStore response
        let doc = problemDoc response
        let root = doc.RootElement
        Assert.Equal("confirmation_required", root.GetProperty("code").GetString())
        Assert.Equal("Google Gemini", root.GetProperty("providerLabel").GetString())
        Assert.Equal("generativelanguage.googleapis.com", root.GetProperty("serviceHost").GetString())
        Assert.Equal("gemini-3.5-flash-lite", root.GetProperty("model").GetString())
        Assert.Equal(1, root.GetProperty("coverage").GetProperty("totalDocuments").GetInt32())
        let passages =
            [ for item in root.GetProperty("passages").EnumerateArray() ->
                item.GetProperty("documentId").GetGuid(), item.GetProperty("fileName").GetString(), item.GetProperty("pageNumber").GetInt32() ]
        doc, passages

    use previewResponse = ask harness (basePayload false null)
    let previewDoc, preview = previewOf previewResponse
    use previewDoc = previewDoc
    Assert.Equal(2, preview.Length)
    Assert.Equal<Set<Guid * string * int>>(Set.ofList [ (documentId, "artigo.pdf", 1); (documentId, "artigo.pdf", 2) ], Set.ofList preview)
    Assert.Empty(fake.Requests)

    // confirmSend without approvedPassages comes back with a fresh preview.
    use missingApproval = ask harness (basePayload true null)
    let missingDoc, missingPreview = previewOf missingApproval
    use missingDoc = missingDoc
    Assert.Equal<Set<Guid * string * int>>(Set.ofList preview, Set.ofList missingPreview)
    Assert.Empty(fake.Requests)

    // A mismatched (partial) approval is also rejected with a fresh preview.
    let _, _, firstPreviewPage = preview.[0]
    let partial = [ {| documentId = documentId.ToString("D"); pageNumber = firstPreviewPage |} ]
    use mismatched = ask harness (basePayload true partial)
    let mismatchDoc, mismatchPreview = previewOf mismatched
    use mismatchDoc = mismatchDoc
    Assert.Equal<Set<Guid * string * int>>(Set.ofList preview, Set.ofList mismatchPreview)
    Assert.Empty(fake.Requests)
    Assert.Empty(listIds harness "/api/questions")

    // Exact approval (sent reversed: set parity, not order) proceeds and persists.
    let approved =
        preview
        |> List.rev
        |> List.map (fun (docId, _, page) -> {| documentId = docId.ToString("D"); pageNumber = page |})

    use created = ask harness (basePayload true approved)
    Assert.Equal(HttpStatusCode.Created, created.StatusCode)
    assertNoStore created
    Assert.Equal(1, fake.Requests.Length)

    let entryId =
        use doc = JsonDocument.Parse(text created)
        let root = doc.RootElement
        Assert.Equal("answered", root.GetProperty("outcome").GetString())
        let entry = root.GetProperty("entry")
        Assert.Equal("document", entry.GetProperty("scope").GetString())
        Assert.Equal(documentId, entry.GetProperty("documentId").GetGuid())
        Assert.Equal("artigo.pdf", entry.GetProperty("scopeDocumentFileName").GetString())
        Assert.Equal(question, entry.GetProperty("question").GetString())
        Assert.False(entry.GetProperty("insufficientEvidence").GetBoolean())
        Assert.Equal(0, entry.GetProperty("droppedCitationsCount").GetInt32())
        let point = entry.GetProperty("points").[0]
        Assert.Equal("O prazo é de trinta dias.", point.GetProperty("text").GetString())
        let citation = point.GetProperty("citations").[0]
        Assert.Equal(documentId, citation.GetProperty("documentId").GetGuid())
        Assert.Equal(firstPreviewPage, citation.GetProperty("pageNumber").GetInt32())
        Assert.Equal("available", citation.GetProperty("status").GetString())
        Assert.Equal($"/api/documents/{documentId:D}/content#page={firstPreviewPage}", citation.GetProperty("contentUrl").GetString())
        let provenance = entry.GetProperty("provenance")
        Assert.Equal("Google Gemini", provenance.GetProperty("providerLabel").GetString())
        Assert.Equal("generativelanguage.googleapis.com", provenance.GetProperty("serviceHost").GetString())
        Assert.Equal(2, provenance.GetProperty("inspectedPassageCount").GetInt32())
        Assert.Equal(1, provenance.GetProperty("inspectedDocumentCount").GetInt32())
        entry.GetProperty("id").GetGuid()

    Assert.Equal<Guid list>([ entryId ], listIds harness $"/api/questions?scope=document&documentId={documentId:D}")
    Assert.Equal<Guid list>([ entryId ], listIds harness "/api/questions")

    use fetched = send harness HttpMethod.Get $"/api/questions/{entryId:D}" None
    Assert.Equal(HttpStatusCode.OK, fetched.StatusCode)
    assertNoStore fetched

    use deleted = send harness HttpMethod.Delete $"/api/questions/{entryId:D}" None
    Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode)
    assertNoStore deleted

    use afterDelete = send harness HttpMethod.Get $"/api/questions/{entryId:D}" None
    expectProblem afterDelete HttpStatusCode.NotFound "qa_entry_not_found"

    use deleteAgain = send harness HttpMethod.Delete $"/api/questions/{entryId:D}" None
    expectProblem deleteAgain HttpStatusCode.NotFound "qa_entry_not_found"
}

[<Fact; Trait("Task", "T004")>]
let ``local provider auto-proceeds without confirmation and logs never contain question passage or answer`` () = task {
    let answerCanary = "RESPOSTACANARIO_F011_T004"
    let passageCanary = "trechosecretoF011T004"
    let fake = new FakeChatService(ChatScript.Reply (groundedReply answerCanary))
    let logs = new CapturingProvider()
    use harness =
        TestHarness.Start(
            summaryHandler = fake,
            configureBuilder = fun builder -> builder.Logging.AddProvider(logs) |> ignore)
    putLocalProvider harness
    let _, documentId =
        setupDocument harness "local.pdf" [ $"purpleelephant {passageCanary} sobre recurso" ]
    do! RetrievalIndexerAccess.waitForIdle harness.App

    let payload =
        JsonSerializer.Serialize({| scope = "document"; documentId = documentId.ToString("D"); question = "O que é purpleelephant?"; confirmSend = false |})

    use created = ask harness payload
    Assert.Equal(HttpStatusCode.Created, created.StatusCode)
    assertNoStore created
    Assert.Equal(1, fake.Requests.Length)

    use doc = JsonDocument.Parse(text created)
    let entry = doc.RootElement.GetProperty("entry")
    Assert.Equal(answerCanary, entry.GetProperty("points").[0].GetProperty("text").GetString())
    Assert.Equal("127.0.0.1", entry.GetProperty("provenance").GetProperty("serviceHost").GetString())
    Assert.Equal("qwen2.5:7b", entry.GetProperty("provenance").GetProperty("model").GetString())

    Assert.NotEmpty(logs.Lines)
    for canary in [ "purpleelephant"; passageCanary; answerCanary ] do
        Assert.DoesNotContain(logs.Lines, fun line -> line.Contains(canary, StringComparison.OrdinalIgnoreCase))
}

[<Fact; Trait("Task", "T004")>]
let ``ask maps rate limit service failure and unusable output without persisting or leaking`` () = task {
    let secret = "SEGREDO_SERVICO_F011_T004"
    let fake =
        new FakeChatService(fun number ->
            match number with
            | 1 -> ChatScript.Status 429
            | 2 -> ChatScript.StatusWithBody(500, $"{{\"error\":{{\"message\":\"falha {secret}\"}}}}")
            | _ -> ChatScript.Reply "isto nao e json valido")
    use harness = TestHarness.Start(summaryHandler = fake)
    putLocalProvider harness
    let _, documentId = setupDocument harness "erros.pdf" [ "purpleelephant texto sobre recurso." ]
    do! RetrievalIndexerAccess.waitForIdle harness.App

    let payload =
        JsonSerializer.Serialize({| scope = "document"; documentId = documentId.ToString("D"); question = "O que é purpleelephant?" |})

    use rateLimited = ask harness payload
    expectProblem rateLimited HttpStatusCode.TooManyRequests "rate_limited"

    use serviceError = ask harness payload
    Assert.Equal(HttpStatusCode.BadGateway, serviceError.StatusCode)
    assertNoStore serviceError
    let serviceBody = text serviceError
    Assert.DoesNotContain(secret, serviceBody)
    use serviceDoc = JsonDocument.Parse(serviceBody)
    Assert.Equal("qa_service_error", serviceDoc.RootElement.GetProperty("code").GetString())

    use unusable = ask harness payload
    expectProblem unusable HttpStatusCode.BadGateway "qa_unusable_response"

    Assert.Equal(3, fake.Requests.Length)
    Assert.Empty(listIds harness "/api/questions")
}

[<Fact; Trait("Task", "T004")>]
let ``POST ask and DELETE entry enforce Host Origin and CSRF`` () =
    let fake = new FakeChatService(ChatScript.Reply (groundedReply "Nunca deve ser usado."))
    use harness = TestHarness.Start(summaryHandler = fake)
    let entryId = Guid.Parse("00000000-0000-0000-0000-0000000000aa")
    let stamp = DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero)
    QaEntryRepository.insertEntry harness.Root (storedEntry entryId RetrievalScope.Library (Guid.NewGuid()) "Pergunta segura?" stamp)

    let csrf = token harness.Client
    let authority = harness.Client.BaseAddress.GetLeftPart(UriPartial.Authority)
    let payload = """{"scope":"library","question":"Qual é o prazo?"}"""

    let attack (method: HttpMethod) (path: string) (body: string option) (kind: string) expectedCode =
        use request = new HttpRequestMessage(method, path)
        let origin =
            match kind with
            | "origin" -> "https://foreign.invalid"
            | _ -> authority
        request.Headers.TryAddWithoutValidation("Origin", origin) |> ignore
        if kind = "host" then request.Headers.Host <- "foreign.invalid"
        match kind with
        | "missing" -> ()
        | "invalid" -> request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", "invalid") |> ignore
        | _ -> request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrf) |> ignore
        body |> Option.iter (fun content -> request.Content <- new StringContent(content, Encoding.UTF8, "application/json"))
        use response = harness.Client.Send(request)
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode)
        use doc = JsonDocument.Parse(text response)
        Assert.Equal(expectedCode, doc.RootElement.GetProperty("code").GetString())

    let routes: (HttpMethod * string * string option) list =
        [ HttpMethod.Post, "/api/questions/ask", Some payload
          HttpMethod.Delete, $"/api/questions/{entryId:D}", None ]

    for method, path, body in routes do
        attack method path body "host" "invalid_host"
        attack method path body "origin" "invalid_origin"
        attack method path body "missing" "invalid_antiforgery_token"
        attack method path body "invalid" "invalid_antiforgery_token"

    Assert.Empty(fake.Requests)
    Assert.Equal<Guid list>([ entryId ], listIds harness "/api/questions")

[<Fact; Trait("Task", "T004")>]
let ``provider removed mid-flight answers provider_changed and persists nothing`` () = task {
    let fake = new FakeChatService(ChatScript.WaitUntilCancelled)
    use harness = TestHarness.Start(summaryHandler = fake)
    putLocalProvider harness
    let _, documentId = setupDocument harness "cancelado.pdf" [ "purpleelephant texto sobre recurso." ]
    do! RetrievalIndexerAccess.waitForIdle harness.App

    let payload =
        JsonSerializer.Serialize({| scope = "document"; documentId = documentId.ToString("D"); question = "O que é purpleelephant?" |})

    use request = new HttpRequestMessage(HttpMethod.Post, "/api/questions/ask")
    request.Headers.TryAddWithoutValidation("Origin", harness.Client.BaseAddress.GetLeftPart(UriPartial.Authority)) |> ignore
    request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", token harness.Client) |> ignore
    request.Content <- new StringContent(payload, Encoding.UTF8, "application/json")
    let askTask = harness.Client.SendAsync(request)

    do! fake.Waiting.WaitAsync(TimeSpan.FromSeconds(30.0))

    use removed = send harness HttpMethod.Delete "/api/summary/provider" None
    Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode)

    do! fake.Cancelled.WaitAsync(TimeSpan.FromSeconds(30.0))
    use! response = askTask
    expectProblem response HttpStatusCode.Conflict "provider_changed"
    Assert.Equal(1, fake.Requests.Length)
    Assert.Empty(listIds harness "/api/questions")
}
