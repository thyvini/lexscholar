module LexScholar.Server.Tests.RetrievalContractTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Text.Json
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Server
open LexScholar.Server.Tests.ServerTestHelpers
open Xunit

let private summaryFixture name =
    File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "summary", name))

let private uploadPdf (harness: TestHarness) (fileName: string) (bytes: byte[]) : Guid =
    use form = new MultipartFormDataContent()
    use fileContent = new ByteArrayContent(bytes)
    fileContent.Headers.ContentType <- MediaTypeHeaderValue("application/pdf")
    form.Add(fileContent, "file", fileName)
    use request = new HttpRequestMessage(HttpMethod.Post, "/api/documents", Content = form)
    request.Headers.TryAddWithoutValidation("Origin", harness.Client.BaseAddress.GetLeftPart(UriPartial.Authority)) |> ignore
    request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", token harness.Client) |> ignore
    use response = harness.Client.SendAsync(request).GetAwaiter().GetResult()
    Assert.True(
        response.StatusCode = HttpStatusCode.Created || response.StatusCode = HttpStatusCode.OK,
        $"Expected 201/200 on upload, got {response.StatusCode}")
    use doc = JsonDocument.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())
    Guid.Parse(doc.RootElement.GetProperty("id").GetString())

let private createProject (harness: TestHarness) (name: string) : Guid =
    let payload = JsonSerializer.Serialize({| name = name |})
    let status, body = sendJson harness "/api/projects" payload
    Assert.Equal(HttpStatusCode.Created, status)
    use doc = JsonDocument.Parse(body)
    Guid.Parse(doc.RootElement.GetProperty("id").GetString())

let private associate (harness: TestHarness) (projectId: Guid) (documentId: Guid) =
    let payload = JsonSerializer.Serialize({| documentId = documentId.ToString("D"); role = "FocusedSource" |})
    let status, _ = sendJson harness $"/api/projects/{projectId:D}/documents" payload
    Assert.Equal(HttpStatusCode.Created, status)

[<Fact; Trait("Task", "T005")>]
let ``importing PDFs triggers local FTS5 indexing, serves scoped ranked search with snippets and coverage, and respects deletion`` () =
    task {
        use harness = TestHarness.Start()
        let projectA = createProject harness "Projeto Constitucional"
        let projectB = createProject harness "Projeto Civil"

        let partialId = uploadPdf harness "partial.pdf" (summaryFixture "partial.pdf")
        let articleId = uploadPdf harness "article-en.pdf" (summaryFixture "article-en.pdf")
        associate harness projectA partialId
        associate harness projectB articleId

        do! RetrievalIndexerAccess.waitForIdle harness.App

        // Per-document index reports exact unreadable pages for partial.pdf (pages 2 and 5)
        use indexResp = harness.Client.GetAsync($"/api/documents/{partialId:D}/index").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.OK, indexResp.StatusCode)
        use indexDoc = JsonDocument.Parse(indexResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        Assert.Equal("indexed", indexDoc.RootElement.GetProperty("status").GetString())
        Assert.Equal(6, indexDoc.RootElement.GetProperty("totalPages").GetInt32())
        Assert.Equal(4, indexDoc.RootElement.GetProperty("readablePages").GetInt32())
        Assert.Equal(2, indexDoc.RootElement.GetProperty("unreadablePages").GetInt32())
        let unreadable =
            indexDoc.RootElement.GetProperty("unreadablePageNumbers").EnumerateArray()
            |> Seq.map _.GetInt32()
            |> Seq.toList
        Assert.Equal<int list>([ 2; 5 ], unreadable)

        // Status endpoint reports scope coverage for projectA
        use statusResp = harness.Client.GetAsync($"/api/retrieval/status?scope=project&projectId={projectA:D}").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.OK, statusResp.StatusCode)
        use statusDoc = JsonDocument.Parse(statusResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        let cov = statusDoc.RootElement.GetProperty("coverage")
        Assert.Equal(1, cov.GetProperty("totalDocuments").GetInt32())
        Assert.Equal(1, cov.GetProperty("indexedDocuments").GetInt32())
        Assert.Equal(2, cov.GetProperty("unreadablePages").GetInt32())

        // Library search finds matches with structured snippet segments and #page=N links
        use searchResp = harness.Client.GetAsync("/api/retrieval/search?q=Ishmael&scope=library&limit=10&offset=0").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode)
        use searchDoc = JsonDocument.Parse(searchResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        Assert.True(searchDoc.RootElement.GetProperty("totalHits").GetInt32() > 0)
        let firstHit = searchDoc.RootElement.GetProperty("hits").EnumerateArray() |> Seq.head
        let hitDocId = firstHit.GetProperty("documentId").GetString()
        let hitPage = firstHit.GetProperty("pageNumber").GetInt32()
        Assert.Equal($"/api/documents/{hitDocId}/content#page={hitPage}", firstHit.GetProperty("pageUrl").GetString())
        let segments = firstHit.GetProperty("snippet").EnumerateArray() |> Seq.toList
        Assert.NotEmpty(segments)
        Assert.Contains(segments, fun seg -> seg.GetProperty("isMatch").GetBoolean())

        // Delete partialId via F002 library deletion and verify it disappears immediately from search & index lookup
        let previewBody = JsonSerializer.Serialize({| documentIds = [ partialId.ToString("D") ] |})
        let previewStatus, previewText = sendJson harness "/api/library/deletions/preview" previewBody
        Assert.Equal(HttpStatusCode.OK, previewStatus)
        use previewDoc = JsonDocument.Parse(previewText)
        let revision = previewDoc.RootElement.GetProperty("revision").GetString()

        let operationId = Guid.NewGuid()
        let confirmBody =
            JsonSerializer.Serialize(
                {| operationId = operationId.ToString("D")
                   revision = revision
                   documentIds = [ partialId.ToString("D") ] |})
        let confirmStatus, _ = sendJson harness "/api/library/deletions" confirmBody
        Assert.Equal(HttpStatusCode.Accepted, confirmStatus)

        // Immediately excluded from /api/documents/{id}/index and projectA search
        use afterIdxResp = harness.Client.GetAsync($"/api/documents/{partialId:D}/index").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.NotFound, afterIdxResp.StatusCode)

        use afterSearchResp = harness.Client.GetAsync($"/api/retrieval/search?q=Ishmael&scope=project&projectId={projectA:D}").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.OK, afterSearchResp.StatusCode)
        use afterSearchDoc = JsonDocument.Parse(afterSearchResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        Assert.Equal(0, afterSearchDoc.RootElement.GetProperty("totalHits").GetInt32())
    }

[<Fact; Trait("Task", "T005")>]
let ``retrieval endpoints return exact ProblemDetails codes, enforce CSRF/Origin and 4 KiB cap on reindex, and support recovery reindex`` () =
    task {
        let mutable failFirstAttempt = true
        let extraction =
            RetrievalEndpoints.IndexExtraction(fun _dir _docId _ct ->
                task {
                    if failFirstAttempt then
                        failFirstAttempt <- false
                        return Error IndexExtractionError.ExtractionFailed
                    else
                        return Ok [ { Number = 1; Text = "Constituição Federal e direitos fundamentais." } ]
                })

        use harness = TestHarness.Start(indexExtraction = extraction)

        // Empty query -> 400 invalid_query / empty_query
        use emptyResp = harness.Client.GetAsync("/api/retrieval/search?q=").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.BadRequest, emptyResp.StatusCode)
        use emptyDoc = JsonDocument.Parse(emptyResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        Assert.Equal("invalid_query", emptyDoc.RootElement.GetProperty("code").GetString())
        Assert.Equal("empty_query", emptyDoc.RootElement.GetProperty("reason").GetString())

        // Invalid scope -> 400 invalid_scope
        use badScopeResp = harness.Client.GetAsync("/api/retrieval/search?q=direito&scope=project").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.BadRequest, badScopeResp.StatusCode)
        use badScopeDoc = JsonDocument.Parse(badScopeResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        Assert.Equal("invalid_scope", badScopeDoc.RootElement.GetProperty("code").GetString())

        // Invalid pagination -> 400 invalid_pagination
        use badPageResp = harness.Client.GetAsync("/api/retrieval/search?q=direito&limit=101").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.BadRequest, badPageResp.StatusCode)
        use badPageDoc = JsonDocument.Parse(badPageResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        Assert.Equal("invalid_pagination", badPageDoc.RootElement.GetProperty("code").GetString())

        // Unknown project / document -> 404 project_not_found / document_not_found
        let missing = Guid.NewGuid()
        use missingProjResp = harness.Client.GetAsync($"/api/retrieval/search?q=direito&scope=project&projectId={missing:D}").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.NotFound, missingProjResp.StatusCode)
        use missingProjDoc = JsonDocument.Parse(missingProjResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        Assert.Equal("project_not_found", missingProjDoc.RootElement.GetProperty("code").GetString())

        use missingDocResp = harness.Client.GetAsync($"/api/documents/{missing:D}/index").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.NotFound, missingDocResp.StatusCode)
        use missingDocJson = JsonDocument.Parse(missingDocResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        Assert.Equal("document_not_found", missingDocJson.RootElement.GetProperty("code").GetString())

        // POST /api/retrieval/reindex without CSRF token -> 403, matching every
        // other unsafe endpoint (see HostSecurityTests / GoogleDocsContractTests).
        use noCsrfReq = new HttpRequestMessage(HttpMethod.Post, "/api/retrieval/reindex", Content = new StringContent("{}", Encoding.UTF8, "application/json"))
        noCsrfReq.Headers.TryAddWithoutValidation("Origin", harness.Client.BaseAddress.GetLeftPart(UriPartial.Authority)) |> ignore
        use noCsrfResp = harness.Client.SendAsync(noCsrfReq).GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.Forbidden, noCsrfResp.StatusCode)

        // POST /api/retrieval/reindex with >4 KiB body -> 400 invalid_request
        let hugeBody = "{\"pad\":\"" + String('a', 4100) + "\"}"
        let hugeStatus, hugeText = sendJson harness "/api/retrieval/reindex" hugeBody
        Assert.Equal(HttpStatusCode.BadRequest, hugeStatus)
        use hugeDoc = JsonDocument.Parse(hugeText)
        Assert.Equal("invalid_request", hugeDoc.RootElement.GetProperty("code").GetString())

        // Upload a PDF whose first extraction fails, then recover via POST /api/retrieval/reindex
        let docId = uploadPdf harness "recover.pdf" (summaryFixture "partial.pdf")
        do! RetrievalIndexerAccess.waitForDocument harness.App docId

        use failedIdxResp = harness.Client.GetAsync($"/api/documents/{docId:D}/index").GetAwaiter().GetResult()
        use failedIdxDoc = JsonDocument.Parse(failedIdxResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        Assert.Equal("failed", failedIdxDoc.RootElement.GetProperty("status").GetString())
        Assert.Equal("extraction_failed", failedIdxDoc.RootElement.GetProperty("errorCode").GetString())

        let reindexStatus, reindexText = sendJson harness "/api/retrieval/reindex" "{}"
        Assert.Equal(HttpStatusCode.Accepted, reindexStatus)
        use reindexDoc = JsonDocument.Parse(reindexText)
        Assert.Equal(1, reindexDoc.RootElement.GetProperty("enqueued").GetInt32())

        do! RetrievalIndexerAccess.waitForIdle harness.App

        use okSearchResp = harness.Client.GetAsync("/api/retrieval/search?q=constituicao").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.OK, okSearchResp.StatusCode)
        use okSearchDoc = JsonDocument.Parse(okSearchResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        Assert.Equal(1, okSearchDoc.RootElement.GetProperty("totalHits").GetInt32())
    }
