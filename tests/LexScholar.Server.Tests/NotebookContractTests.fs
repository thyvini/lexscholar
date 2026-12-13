module LexScholar.Server.Tests.NotebookContractTests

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

let private notesPath (projectId: Guid) = $"/api/projects/{projectId:D}/notes"
let private notePath (projectId: Guid) (noteId: Guid) = $"/api/projects/{projectId:D}/notes/{noteId:D}"

let private assertNoStore (response: HttpResponseMessage) =
    Assert.Equal("no-store", response.Headers.CacheControl.ToString())

let private problemOf (response: HttpResponseMessage) : string * string option =
    Assert.Equal("application/problem+json", response.Content.Headers.ContentType.MediaType)
    use doc = JsonDocument.Parse(text response)
    let root = doc.RootElement
    let mutable reasonValue = Unchecked.defaultof<JsonElement>
    let reason =
        if root.TryGetProperty("reason", &reasonValue) && reasonValue.ValueKind = JsonValueKind.String then
            Some (reasonValue.GetString())
        else
            None
    root.GetProperty("code").GetString(), reason

let private expectProblem (response: HttpResponseMessage) (status: HttpStatusCode) (code: string) =
    Assert.Equal(status, response.StatusCode)
    let actual, _ = problemOf response
    Assert.Equal(code, actual)

let private expectInvalidNote (harness: TestHarness) (projectId: Guid) (payload: string) (reason: string) =
    use response = send harness HttpMethod.Post (notesPath projectId) (Some payload)
    Assert.True(response.StatusCode = HttpStatusCode.BadRequest, $"Expected 400, got {response.StatusCode}: {text response}")
    assertNoStore response
    let code, actualReason = problemOf response
    Assert.Equal("invalid_note", code)
    Assert.Equal(Some reason, actualReason)

[<Fact; Trait("Task", "T004")>]
let ``full CRUD contract with server-owned citation fields ignored`` () =
    use harness = TestHarness.Start()
    let projectId = createProject harness "Projeto Caderno"
    let documentId = uploadPdf harness "artigo.pdf" (makePdf [ "Pagina um do artigo."; "Pagina dois do artigo." ])
    associate harness projectId documentId

    let createPayload =
        JsonSerializer.Serialize({|
            title = "  Revisão metodológica  "
            body = "## Hipótese\r\nTexto da nota."
            citations =
                [ {| documentId = documentId.ToString("D")
                     pageNumber = 2
                     label = "  Definição principal  "
                     documentFileName = "FALSO.pdf"
                     status = "document_deleted"
                     contentUrl = "https://evil.example/x.pdf" |} ] |})

    let (noteId, createdUtc) =
        use created = send harness HttpMethod.Post (notesPath projectId) (Some createPayload)
        Assert.Equal(HttpStatusCode.Created, created.StatusCode)
        assertNoStore created
        let location = created.Headers.Location.OriginalString
        use doc = JsonDocument.Parse(text created)
        let root = doc.RootElement
        let id = root.GetProperty("id").GetGuid()
        Assert.Equal($"/api/projects/{projectId:D}/notes/{id:D}", location)
        Assert.Equal(projectId, root.GetProperty("projectId").GetGuid())
        Assert.Equal("Revisão metodológica", root.GetProperty("title").GetString())
        Assert.Equal("## Hipótese\nTexto da nota.", root.GetProperty("body").GetString())
        let citation = root.GetProperty("citations").[0]
        Assert.Equal(documentId, citation.GetProperty("documentId").GetGuid())
        Assert.Equal("artigo.pdf", citation.GetProperty("documentFileName").GetString())
        Assert.Equal(2, citation.GetProperty("pageNumber").GetInt32())
        Assert.Equal("Definição principal", citation.GetProperty("label").GetString())
        Assert.Equal("available", citation.GetProperty("status").GetString())
        Assert.Equal($"/api/documents/{documentId:D}/content#page=2", citation.GetProperty("contentUrl").GetString())
        id, root.GetProperty("createdUtc").GetString()

    // Location header points at the created note.
    use fetched = send harness HttpMethod.Get (notePath projectId noteId) None
    Assert.Equal(HttpStatusCode.OK, fetched.StatusCode)
    assertNoStore fetched

    use listed = send harness HttpMethod.Get (notesPath projectId) None
    Assert.Equal(HttpStatusCode.OK, listed.StatusCode)
    assertNoStore listed
    use listDoc = JsonDocument.Parse(text listed)
    Assert.Equal(1, listDoc.RootElement.GetProperty("notes").GetArrayLength())
    Assert.Equal(noteId, listDoc.RootElement.GetProperty("notes").[0].GetProperty("id").GetGuid())

    let updatedPayload =
        JsonSerializer.Serialize({|
            title = "Revisão atualizada"
            body = "Conteúdo editado."
            citations = [ {| documentId = documentId.ToString("D"); pageNumber = 2; label = "Rótulo editado" |} ] |})

    use updated = send harness HttpMethod.Put (notePath projectId noteId) (Some updatedPayload)
    Assert.Equal(HttpStatusCode.OK, updated.StatusCode)
    assertNoStore updated
    use updatedDoc = JsonDocument.Parse(text updated)
    Assert.Equal("Revisão atualizada", updatedDoc.RootElement.GetProperty("title").GetString())
    Assert.Equal(createdUtc, updatedDoc.RootElement.GetProperty("createdUtc").GetString())
    Assert.Equal("Rótulo editado", updatedDoc.RootElement.GetProperty("citations").[0].GetProperty("label").GetString())

    use deleted = send harness HttpMethod.Delete (notePath projectId noteId) None
    Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode)
    assertNoStore deleted

    use afterDelete = send harness HttpMethod.Get (notePath projectId noteId) None
    expectProblem afterDelete HttpStatusCode.NotFound "note_not_found"
    assertNoStore afterDelete

[<Fact; Trait("Task", "T004")>]
let ``list ordering is UpdatedUtc descending then Id ascending`` () =
    use harness = TestHarness.Start()
    let projectId = createProject harness "Projeto Ordem"
    let stamp = DateTimeOffset(2026, 12, 9, 18, 0, 0, TimeSpan.Zero)
    let id1 = Guid.Parse("00000000-0000-0000-0000-000000000001")
    let id2 = Guid.Parse("00000000-0000-0000-0000-000000000002")
    let id3 = Guid.Parse("00000000-0000-0000-0000-000000000003")
    let newerId = Guid.Parse("00000000-0000-0000-0000-000000000009")

    let insert (id: Guid) (updated: DateTimeOffset) =
        ProjectNoteRepository.insert
            harness.Root
            { Id = id; ProjectId = projectId; Title = $"Nota {id:N}"; Body = ""; Citations = []; CreatedUtc = stamp; UpdatedUtc = updated }

    // Inserted out of order on purpose: same-stamp notes must come back Id ASC.
    insert id3 stamp
    insert id1 stamp
    insert newerId (stamp.AddMinutes(5.0))
    insert id2 stamp

    use listed = send harness HttpMethod.Get (notesPath projectId) None
    Assert.Equal(HttpStatusCode.OK, listed.StatusCode)
    assertNoStore listed
    use doc = JsonDocument.Parse(text listed)
    let ids =
        [ for note in doc.RootElement.GetProperty("notes").EnumerateArray() -> note.GetProperty("id").GetGuid() ]
    Assert.Equal<Guid list>([ newerId; id1; id2; id3 ], ids)

[<Fact; Trait("Task", "T004")>]
let ``validation error codes and reasons match the contract`` () =
    use harness = TestHarness.Start()
    let projectId = createProject harness "Projeto Erros"
    let documentId = uploadPdf harness "erros.pdf" (makePdf [ "Pagina um."; "Pagina dois." ])
    associate harness projectId documentId
    let doc = documentId.ToString("D")

    expectInvalidNote harness projectId "{}" "missing_title"
    expectInvalidNote harness projectId "{\"title\":null}" "missing_title"
    expectInvalidNote harness projectId (JsonSerializer.Serialize({| title = String('a', 201) |})) "title_too_long"
    expectInvalidNote harness projectId (JsonSerializer.Serialize({| title = "Ok"; body = String('a', 100_001) |})) "body_too_long"

    let citation page = {| documentId = doc; pageNumber = page; label = null |}
    let many = JsonSerializer.Serialize({| title = "Ok"; citations = [ for _ in 1 .. 51 -> citation 1 ] |})
    expectInvalidNote harness projectId many "too_many_citations"

    let duplicate = JsonSerializer.Serialize({| title = "Ok"; citations = [ citation 1; citation 1 ] |})
    expectInvalidNote harness projectId duplicate "duplicate_citation"

    expectInvalidNote harness projectId "{\"title\":\"Ok\",\"citations\":[{\"documentId\":\"\",\"pageNumber\":1}]}" "invalid_citation_document"
    expectInvalidNote harness projectId "{\"title\":\"Ok\",\"citations\":[{\"documentId\":\"not-a-guid\",\"pageNumber\":1}]}" "invalid_citation_document"
    expectInvalidNote harness projectId "{\"title\":\"Ok\",\"citations\":[{\"pageNumber\":1}]}" "invalid_citation_document"

    expectInvalidNote harness projectId (JsonSerializer.Serialize({| title = "Ok"; citations = [ citation 0 ] |})) "invalid_citation_page"
    expectInvalidNote harness projectId ("{\"title\":\"Ok\",\"citations\":[{\"documentId\":\"" + doc + "\",\"pageNumber\":1.5}]}") "invalid_citation_page"
    expectInvalidNote harness projectId ("{\"title\":\"Ok\",\"citations\":[{\"documentId\":\"" + doc + "\"}]}") "invalid_citation_page"
    expectInvalidNote harness projectId ("{\"title\":\"Ok\",\"citations\":[{\"documentId\":\"" + doc + "\",\"pageNumber\":\"1\"}]}") "invalid_citation_page"

    let longLabel = JsonSerializer.Serialize({| title = "Ok"; citations = [ {| documentId = doc; pageNumber = 1; label = String('b', 201) |} ] |})
    expectInvalidNote harness projectId longLabel "citation_label_too_long"

    let unknownDoc = JsonSerializer.Serialize({| title = "Ok"; citations = [ {| documentId = Guid.NewGuid().ToString("D"); pageNumber = 1; label = null |} ] |})
    expectInvalidNote harness projectId unknownDoc "citation_document_not_in_project"

    let outOfRange = JsonSerializer.Serialize({| title = "Ok"; citations = [ citation 3 ] |})
    expectInvalidNote harness projectId outOfRange "citation_page_out_of_range"

    // Malformed JSON and wrong JSON value types are invalid_request.
    for payload in
        [ "{"
          "[]"
          "{\"title\":42}"
          "{\"title\":\"Ok\",\"body\":42}"
          "{\"title\":\"Ok\",\"citations\":{}}"
          "{\"title\":\"Ok\",\"citations\":[\"x\"]}"
          "{\"title\":\"Ok\",\"citations\":[{\"documentId\":\"" + doc + "\",\"pageNumber\":1,\"label\":42}]}" ] do
        expectInvalidNote harness projectId payload "invalid_request"

[<Fact; Trait("Task", "T004")>]
let ``unknown project and note return contract 404 codes and notes are project-scoped`` () =
    use harness = TestHarness.Start()
    let projectId = createProject harness "Projeto Isolado"
    let otherProjectId = createProject harness "Projeto Outro"
    let unknownProject = Guid.NewGuid()
    let validBody = JsonSerializer.Serialize({| title = "Nota válida" |})

    use created =
        send harness HttpMethod.Post (notesPath projectId) (Some validBody)
    Assert.Equal(HttpStatusCode.Created, created.StatusCode)
    let noteId =
        use doc = JsonDocument.Parse(text created)
        doc.RootElement.GetProperty("id").GetGuid()

    let check (method: HttpMethod) (path: string) (body: string option) (code: string) =
        use response = send harness method path body
        expectProblem response HttpStatusCode.NotFound code
        assertNoStore response

    check HttpMethod.Get (notesPath unknownProject) None "project_not_found"
    check HttpMethod.Get (notePath unknownProject noteId) None "project_not_found"
    check HttpMethod.Post (notesPath unknownProject) (Some validBody) "project_not_found"
    check HttpMethod.Put (notePath unknownProject noteId) (Some validBody) "project_not_found"
    check HttpMethod.Delete (notePath unknownProject noteId) None "project_not_found"

    check HttpMethod.Get (notePath projectId (Guid.NewGuid())) None "note_not_found"
    check HttpMethod.Put (notePath projectId (Guid.NewGuid())) (Some validBody) "note_not_found"
    check HttpMethod.Delete (notePath projectId (Guid.NewGuid())) None "note_not_found"

    // A note of another project is invisible here and stays untouched.
    check HttpMethod.Get (notePath otherProjectId noteId) None "note_not_found"
    check HttpMethod.Put (notePath otherProjectId noteId) (Some validBody) "note_not_found"
    check HttpMethod.Delete (notePath otherProjectId noteId) None "note_not_found"

    use stillThere = send harness HttpMethod.Get (notePath projectId noteId) None
    Assert.Equal(HttpStatusCode.OK, stillThere.StatusCode)

[<Fact; Trait("Task", "T004")>]
let ``body cap rejects payloads over 256 KiB with request_too_large but not exactly 256 KiB`` () =
    use harness = TestHarness.Start()
    let projectId = createProject harness "Projeto Limite"

    let validBody = JsonSerializer.Serialize({| title = "Nota limite" |})
    use created = send harness HttpMethod.Post (notesPath projectId) (Some validBody)
    Assert.Equal(HttpStatusCode.Created, created.StatusCode)
    let noteId =
        use doc = JsonDocument.Parse(text created)
        doc.RootElement.GetProperty("id").GetGuid()

    let oversized = JsonSerializer.Serialize({| title = "Ok"; body = String('a', 263_000) |})
    Assert.True(Encoding.UTF8.GetByteCount(oversized) > 262_144)
    expectInvalidNote harness projectId oversized "request_too_large"

    use putOversized = send harness HttpMethod.Put (notePath projectId noteId) (Some oversized)
    Assert.Equal(HttpStatusCode.BadRequest, putOversized.StatusCode)
    assertNoStore putOversized
    let putCode, putReason = problemOf putOversized
    Assert.Equal("invalid_note", putCode)
    Assert.Equal(Some "request_too_large", putReason)

    // Exactly 262_144 bytes is within the cap, so it reaches domain
    // validation (body_too_long) instead of request_too_large.
    let prefix = "{\"title\":\"Ok\",\"body\":\""
    let suffix = "\"}"
    let padding = 262_144 - Encoding.UTF8.GetByteCount(prefix) - Encoding.UTF8.GetByteCount(suffix)
    let exactlyAtCap = prefix + String('a', padding) + suffix
    Assert.Equal(262_144, Encoding.UTF8.GetByteCount(exactlyAtCap))
    expectInvalidNote harness projectId exactlyAtCap "body_too_long"

[<Fact; Trait("Task", "T004")>]
let ``Host Origin and CSRF attacks are rejected on POST PUT and DELETE`` () =
    use harness = TestHarness.Start()
    let projectId = createProject harness "Projeto Seguro"
    let validBody = JsonSerializer.Serialize({| title = "Nota segura" |})
    use created = send harness HttpMethod.Post (notesPath projectId) (Some validBody)
    Assert.Equal(HttpStatusCode.Created, created.StatusCode)
    let noteId =
        use doc = JsonDocument.Parse(text created)
        doc.RootElement.GetProperty("id").GetGuid()

    let csrf = token harness.Client
    let authority = harness.Client.BaseAddress.GetLeftPart(UriPartial.Authority)

    let attack (method: HttpMethod) (path: string) (body: string option) (kind: string) : HttpResponseMessage =
        use request = new HttpRequestMessage(method, path)
        let origin =
            match kind with
            | "host" -> "http://foreign.invalid"
            | "origin" -> "https://foreign.invalid"
            | _ -> authority
        request.Headers.TryAddWithoutValidation("Origin", origin) |> ignore
        if kind = "host" then request.Headers.Host <- "foreign.invalid"
        match kind with
        | "missing" -> ()
        | "invalid" -> request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", "invalid") |> ignore
        | _ -> request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrf) |> ignore
        body |> Option.iter (fun content -> request.Content <- new StringContent(content, Encoding.UTF8, "application/json"))
        harness.Client.Send(request)

    let routes: (HttpMethod * string * string option) list =
        [ HttpMethod.Post, notesPath projectId, Some validBody
          HttpMethod.Put, notePath projectId noteId, Some validBody
          HttpMethod.Delete, notePath projectId noteId, None ]

    for method, path, body in routes do
        for kind, expectedCode in
            [ "host", "invalid_host"
              "origin", "invalid_origin"
              "missing", "invalid_antiforgery_token"
              "invalid", "invalid_antiforgery_token" ] do
            use response = attack method path body kind
            Assert.True(response.StatusCode = HttpStatusCode.Forbidden, $"{method} {kind}: expected 403, got {response.StatusCode}: {text response}")
            let code, _ = problemOf response
            Assert.Equal(expectedCode, code)

    // Nothing was created, changed or deleted by the attacks.
    use listed = send harness HttpMethod.Get (notesPath projectId) None
    Assert.Equal(HttpStatusCode.OK, listed.StatusCode)
    use listDoc = JsonDocument.Parse(text listed)
    Assert.Equal(1, listDoc.RootElement.GetProperty("notes").GetArrayLength())
    Assert.Equal("Nota segura", listDoc.RootElement.GetProperty("notes").[0].GetProperty("title").GetString())

[<Fact; Trait("Task", "T004")>]
let ``host logs never contain note titles bodies or citation labels`` () =
    let titleCanary = "CANARIO_TITULO_NOTA_F010"
    let bodyCanary = "CANARIO_CORPO_NOTA_F010"
    let labelCanary = "CANARIO_ROTULO_CITACAO_F010"
    let logs = new CapturingProvider()
    use harness =
        TestHarness.Start(configureBuilder = fun builder -> builder.Logging.AddProvider(logs) |> ignore)

    let projectId = createProject harness "Projeto Sigilo"
    let documentId = uploadPdf harness "sigilo.pdf" (makePdf [ "Pagina um."; "Pagina dois." ])
    associate harness projectId documentId

    let payload =
        JsonSerializer.Serialize({|
            title = titleCanary
            body = bodyCanary
            citations = [ {| documentId = documentId.ToString("D"); pageNumber = 1; label = labelCanary |} ] |})

    use created = send harness HttpMethod.Post (notesPath projectId) (Some payload)
    Assert.Equal(HttpStatusCode.Created, created.StatusCode)
    let noteId =
        use doc = JsonDocument.Parse(text created)
        doc.RootElement.GetProperty("id").GetGuid()

    // Error path carrying the same secret content.
    let invalidPayload =
        JsonSerializer.Serialize({|
            title = titleCanary
            body = bodyCanary
            citations = [ {| documentId = documentId.ToString("D"); pageNumber = 99; label = labelCanary |} ] |})
    use rejected = send harness HttpMethod.Post (notesPath projectId) (Some invalidPayload)
    Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode)

    use updated = send harness HttpMethod.Put (notePath projectId noteId) (Some payload)
    Assert.Equal(HttpStatusCode.OK, updated.StatusCode)

    use fetched = send harness HttpMethod.Get (notePath projectId noteId) None
    Assert.Equal(HttpStatusCode.OK, fetched.StatusCode)

    use deleted = send harness HttpMethod.Delete (notePath projectId noteId) None
    Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode)

    Assert.NotEmpty(logs.Lines)
    for canary in [ titleCanary; bodyCanary; labelCanary ] do
        Assert.DoesNotContain(logs.Lines, fun line -> line.Contains(canary, StringComparison.OrdinalIgnoreCase))
