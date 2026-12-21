module LexScholar.Server.Tests.LargePdfSummaryContractTests

open System
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Text.Json
open UglyToad.PdfPig.Core
open UglyToad.PdfPig.Fonts.Standard14Fonts
open UglyToad.PdfPig.Writer
open LexScholar.Server.Tests.ServerTestHelpers
open Xunit

/// Generates a lightweight 120-page PDF in memory where page 115 is image-only (no text layer)
/// and pages 105, 110, 118 have rich searchable text exceeding the 200-char readability floor.
let private buildLargePdfWith (pageCount: int) (blankPages: Set<int>) (shortPages: Set<int>) : byte[] =
    let builder = new PdfDocumentBuilder()
    let font = builder.AddStandard14Font(Standard14Font.Helvetica)
    for pageNumber in 1 .. pageCount do
        let page = builder.AddPage(595.0, 842.0)
        if blankPages.Contains pageNumber then
            page.DrawRectangle(PdfPoint(50.0, 50.0), 495.0, 742.0, 1.0) |> ignore
        elif shortPages.Contains pageNumber then
            page.AddText("Curto.", 11.0, PdfPoint(50.0, 780.0), font) |> ignore
        else
            let line1 = $"Physical section {pageNumber}: constitutional analysis of administrative contracts and legal responsibility."
            let line2 = $"Detailed jurisprudential discussion on page {pageNumber} covering proportionality, due process, and evidence."
            let line3 = $"Additional scholarly commentary for page {pageNumber} ensuring sufficient readable characters for summarization."
            page.AddText(line1, 11.0, PdfPoint(50.0, 780.0), font) |> ignore
            page.AddText(line2, 11.0, PdfPoint(50.0, 760.0), font) |> ignore
            page.AddText(line3, 11.0, PdfPoint(50.0, 740.0), font) |> ignore
    builder.Build()

let private buildLargePdf (pageCount: int) (blankPages: Set<int>) : byte[] =
    buildLargePdfWith pageCount blankPages Set.empty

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
    use doc = JsonDocument.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())
    Guid.Parse(doc.RootElement.GetProperty("id").GetString())

let private createProject (harness: TestHarness) (name: string) : Guid =
    let status, body = sendJson harness "/api/projects" (JsonSerializer.Serialize({| name = name |}))
    Assert.Equal(HttpStatusCode.Created, status)
    use doc = JsonDocument.Parse(body)
    Guid.Parse(doc.RootElement.GetProperty("id").GetString())

let private associate (harness: TestHarness) (projectId: Guid) (documentId: Guid) =
    let payload = JsonSerializer.Serialize({| documentId = documentId.ToString("D"); role = "FocusedSource" |})
    let status, _ = sendJson harness $"/api/projects/{projectId:D}/documents" payload
    Assert.Equal(HttpStatusCode.Created, status)

[<Fact; Trait("Task", "T008")>]
let ``>100-page summary allows whole-document cloud consent, enforces selectedPages validation, discloses selectedPageCount on subset consent, verifies physical citations, and exports cleanly`` () =
    task {
        let answerV1 =
            """{"points":[{"text":"Análise constitucional das páginas selecionadas.","pages":[105,110]},{"text":"Citação alucinada fora da seleção.","pages":[1]},{"text":"Discussão probatória final.","pages":[118]}]}"""
        let answerV2 =
            """{"points":[{"text":"Resumo regenerado com foco revisado.","pages":[105,118]}]}"""
        let fake = new FakeChatService(fun call -> if call = 1 then ChatScript.Reply answerV1 else ChatScript.Reply answerV2)
        use harness = TestHarness.Start(summaryHandler = fake)
        SummaryJobsAccess.seedUnconfirmedProvider harness.Root

        let projectId = createProject harness "Pesquisa Extensa"
        let pdfBytes = buildLargePdfWith 120 (Set.singleton 115) (Set.singleton 116)
        let docId = uploadPdf harness "tratado-120p.pdf" pdfBytes
        associate harness projectId docId
        let summaryPath = $"/api/projects/{projectId:D}/documents/{docId:D}/summary"
        let regenPath = $"{summaryPath}/regenerate"

        // 1. Bare POST without selectedPages now reaches cloud consent (whole-document >100-page summaries supported)
        let bareStatus, bareBody = sendJson harness summaryPath "{}"
        Assert.Equal(HttpStatusCode.Conflict, bareStatus)
        use bareDoc = JsonDocument.Parse(bareBody)
        Assert.Equal("confirmation_required", bareDoc.RootElement.GetProperty("code").GetString())
        Assert.Empty(fake.Requests)

        // 2. Validation errors return 400 invalid_page_selection with exact reasons
        let invalidCases =
            [ """{"selectedPages":[]}""", "empty_selection"
              """{"selectedPages":"1-5"}""", "invalid_selection_format"
              """{"selectedPages":[1, "two"]}""", "invalid_selection_format"
              """{"selectedPages":[0, 1]}""", "page_out_of_range"
              """{"selectedPages":[121]}""", "page_out_of_range"
              JsonSerializer.Serialize({| selectedPages = [ 1 .. 101 ] |}), "too_many_selected_pages" ]
        for payload, expectedReason in invalidCases do
            let status, body = sendJson harness summaryPath payload
            Assert.Equal(HttpStatusCode.BadRequest, status)
            use doc = JsonDocument.Parse(body)
            Assert.Equal("invalid_page_selection", doc.RootElement.GetProperty("code").GetString())
            Assert.Equal(expectedReason, doc.RootElement.GetProperty("reason").GetString())
        Assert.Empty(fake.Requests)

        // 3. Selecting only an unreadable page returns 422 no_text without sending anything
        let noTextStatus, noTextBody = sendJson harness summaryPath """{"selectedPages":[115]}"""
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noTextStatus)
        use noTextDoc = JsonDocument.Parse(noTextBody)
        Assert.Equal("no_text", noTextDoc.RootElement.GetProperty("code").GetString())
        Assert.Empty(fake.Requests)

        // 3b. Selecting only a page with too little text returns 422 not_enough_text
        let shortStatus, shortBody = sendJson harness summaryPath """{"selectedPages":[116]}"""
        Assert.Equal(HttpStatusCode.UnprocessableEntity, shortStatus)
        use shortDoc = JsonDocument.Parse(shortBody)
        Assert.Equal("not_enough_text", shortDoc.RootElement.GetProperty("code").GetString())
        Assert.Empty(fake.Requests)

        // 4. Unconfirmed cloud provider returns 409 confirmation_required with selectedPageCount = 3 (readable subset of [105, 110, 115, 118])
        let confirmStatus, confirmBody = sendJson harness summaryPath """{"selectedPages":[118, 105, 115, 110, 105]}"""
        Assert.Equal(HttpStatusCode.Conflict, confirmStatus)
        use confirmDoc = JsonDocument.Parse(confirmBody)
        Assert.Equal("confirmation_required", confirmDoc.RootElement.GetProperty("code").GetString())
        Assert.Equal(3, confirmDoc.RootElement.GetProperty("selectedPageCount").GetInt32())
        Assert.Empty(fake.Requests)

        // 5. Confirmed send summarizes ONLY [105, 110, 118], drops hallucinated citation [1], and records unreadable [115]
        let okStatus, _ = sendJson harness summaryPath """{"confirmSend":true,"selectedPages":[105,110,115,118]}"""
        Assert.Equal(HttpStatusCode.Accepted, okStatus)
        do! SummaryJobsAccess.settled harness.App projectId docId

        Assert.Single(fake.Requests) |> ignore
        Assert.Contains("Physical section 105", fake.Requests[0].Body)
        Assert.Contains("Physical section 110", fake.Requests[0].Body)
        Assert.Contains("Physical section 118", fake.Requests[0].Body)
        Assert.DoesNotContain("Physical section 1:", fake.Requests[0].Body)

        use savedResp = harness.Client.GetAsync($"{summaryPath}/saved").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.OK, savedResp.StatusCode)
        use savedDoc = JsonDocument.Parse(savedResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        let summaryEl = savedDoc.RootElement.GetProperty("summary")
        let covered = summaryEl.GetProperty("pagesCovered").EnumerateArray() |> Seq.map _.GetInt32() |> Seq.toList
        let unreadable = summaryEl.GetProperty("unreadablePages").EnumerateArray() |> Seq.map _.GetInt32() |> Seq.toList
        let points = summaryEl.GetProperty("points").EnumerateArray() |> Seq.toList
        Assert.Equal<int list>([ 105; 110; 118 ], covered)
        Assert.Equal<int list>([ 115 ], unreadable)
        Assert.Equal(1, summaryEl.GetProperty("omittedPoints").GetInt32())
        Assert.Equal(2, points.Length)

        // 5b. Structural selection checks run before the job/provider checks
        // (step 2), so an empty array or more than 100 unique pages is a 400
        // even with a saved summary.
        let emptyStatus, emptyBody = sendJson harness summaryPath """{"selectedPages":[]}"""
        Assert.Equal(HttpStatusCode.BadRequest, emptyStatus)
        use emptyDoc = JsonDocument.Parse(emptyBody)
        Assert.Equal("empty_selection", emptyDoc.RootElement.GetProperty("reason").GetString())

        let tooManyStatus, tooManyBody =
            sendJson
                harness
                summaryPath
                (sprintf "{\"selectedPages\":[%s]}" (String.concat "," [ for page in 1 .. 101 -> string page ]))
        Assert.Equal(HttpStatusCode.BadRequest, tooManyStatus)
        use tooManyDoc = JsonDocument.Parse(tooManyBody)
        Assert.Equal("too_many_selected_pages", tooManyDoc.RootElement.GetProperty("reason").GetString())

        // 5c. The page range is checked after the existing-summary check (step 4),
        // so an out-of-range selection here is not a 400.
        let existingStatus, _ = sendJson harness summaryPath """{"selectedPages":[0]}"""
        Assert.Equal(HttpStatusCode.OK, existingStatus)

        // 6. Regeneration on cloud requires fresh confirmation (409 with selectedPageCount = 2) and updates saved summary on confirm
        let regenConfirmStatus, regenConfirmBody =
            sendJson harness regenPath """{"instruction":"Foque nos aspectos finais","selectedPages":[105,118]}"""
        Assert.Equal(HttpStatusCode.Conflict, regenConfirmStatus)
        use regenConfirmDoc = JsonDocument.Parse(regenConfirmBody)
        Assert.Equal("confirmation_required", regenConfirmDoc.RootElement.GetProperty("code").GetString())
        Assert.Equal(2, regenConfirmDoc.RootElement.GetProperty("selectedPageCount").GetInt32())

        let regenOkStatus, _ =
            sendJson harness regenPath """{"confirmSend":true,"instruction":"Foque nos aspectos finais","selectedPages":[105,118]}"""
        Assert.Equal(HttpStatusCode.Accepted, regenOkStatus)
        do! SummaryJobsAccess.settled harness.App projectId docId

        use savedV2Resp = harness.Client.GetAsync($"{summaryPath}/saved").GetAwaiter().GetResult()
        use savedV2Doc = JsonDocument.Parse(savedV2Resp.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        let coveredV2 =
            savedV2Doc.RootElement.GetProperty("summary").GetProperty("pagesCovered").EnumerateArray()
            |> Seq.map _.GetInt32()
            |> Seq.toList
        Assert.Equal<int list>([ 105; 118 ], coveredV2)

        // 7. F002 LibraryExport exports the saved partial summary cleanly in manifest.json and summaries/<p>/<d>.txt
        use exportReq = new HttpRequestMessage(HttpMethod.Post, "/api/library/export")
        exportReq.Headers.TryAddWithoutValidation("Origin", harness.Client.BaseAddress.GetLeftPart(UriPartial.Authority)) |> ignore
        exportReq.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", token harness.Client) |> ignore
        use exportResp = harness.Client.SendAsync(exportReq).GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode)
        let! zipBytes = exportResp.Content.ReadAsByteArrayAsync()
        use zipStream = new MemoryStream(zipBytes)
        use archive = new ZipArchive(zipStream, ZipArchiveMode.Read)
        let summaryEntry = archive.GetEntry($"summaries/{projectId:D}/{docId:D}.txt")
        Assert.NotNull(summaryEntry)
        use reader = new StreamReader(summaryEntry.Open(), Encoding.UTF8)
        let txt = reader.ReadToEnd()
        Assert.Contains("Resumo regenerado com foco revisado.", txt)
    }

[<Fact; Trait("Task", "T008")>]
let ``local Ollama provider summarizes selected >100-page subset without off-machine confirmation`` () =
    task {
        let answer = """{"points":[{"text":"Síntese local verificada.","pages":[102,119]}]}"""
        let fake = new FakeChatService(ChatScript.Reply answer)
        use harness = TestHarness.Start(summaryHandler = fake)
        SummaryJobsAccess.seedLocalProvider harness.Root

        let projectId = createProject harness "Pesquisa Local"
        let docId = uploadPdf harness "local-120p.pdf" (buildLargePdf 120 Set.empty)
        associate harness projectId docId
        let summaryPath = $"/api/projects/{projectId:D}/documents/{docId:D}/summary"

        // No confirmSend required for local loopback provider
        let status, _ = sendJson harness summaryPath """{"selectedPages":[102,119]}"""
        Assert.Equal(HttpStatusCode.Accepted, status)
        do! SummaryJobsAccess.settled harness.App projectId docId

        use savedResp = harness.Client.GetAsync($"{summaryPath}/saved").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.OK, savedResp.StatusCode)
        use savedDoc = JsonDocument.Parse(savedResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        let covered =
            savedDoc.RootElement.GetProperty("summary").GetProperty("pagesCovered").EnumerateArray()
            |> Seq.map _.GetInt32()
            |> Seq.toList
        Assert.Equal<int list>([ 102; 119 ], covered)
    }
