module LexScholar.Server.Tests.RetrievalHygieneTests

open System
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open UglyToad.PdfPig.Core
open UglyToad.PdfPig.Fonts.Standard14Fonts
open UglyToad.PdfPig.Writer
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure
open LexScholar.Server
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

[<Fact; Trait("Task", "T011")>]
let ``startup backfill indexes pre-existing unindexed PDFs without blocking startup and skips pending deletions`` () =
    task {
        use workspace = TemporaryWorkspace.Create()
        WorkspaceDb.initialize workspace.Root

        // Seed two pre-existing documents directly in the workspace (no DocumentIndexStates rows)
        let importDeps =
            { ImportDocument.Limits = { MaxBytes = 50_000_000L; MaxPages = 2000 }
              ImportDocument.Validate = PdfValidator.validate
              ImportDocument.OpenStagedWrite = DocumentStore.openStagedWrite workspace.Root
              ImportDocument.OpenStagedRead = DocumentStore.openStagedRead workspace.Root
              ImportDocument.Promote = DocumentStore.promote workspace.Root
              ImportDocument.Discard = DocumentStore.discard workspace.Root
              ImportDocument.OpenOriginal = DocumentStore.openOriginal workspace.Root
              ImportDocument.FindBySha256 = LibraryRepository.findBySha256 workspace.Root
              ImportDocument.Insert = LibraryRepository.insert workspace.Root
              ImportDocument.Now = fun () -> DateTimeOffset.UtcNow }

        let importRaw name bytes =
            use stream = new MemoryStream(bytes, false)
            match (ImportDocument.create importDeps stream name CancellationToken.None).GetAwaiter().GetResult() with
            | Ok outcome -> outcome.Document.Id
            | Error err -> failwithf "Import failed: %A" err

        let keepId = importRaw "preexistente.pdf" (makePdf [ "Backfill preexistente de direito administrativo." ])
        let pendingDelId = importRaw "pendente-exclusao.pdf" (makePdf [ "Documento com exclusao pendente no inicio." ])

        // Mark pendingDelId as pending deletion (suppressing startup recovery so it remains pending during backfill)
        let coordination = LibraryCoordination()
        let revision =
            match LibraryDeletion.preview (LibraryDeletionRepository.capture workspace.Root) [ pendingDelId ] with
            | Ok p -> p.Revision
            | Error err -> failwithf "Preview failed: %A" err
        match LibraryDeletionRepository.admit coordination workspace.Root (Guid.NewGuid()) [ pendingDelId ] revision with
        | Ok _ -> ()
        | Error err -> failwithf "Admit failed: %A" err

        let entered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let heldExtraction =
            RetrievalEndpoints.IndexExtraction(fun dir docId ct ->
                task {
                    entered.TrySetResult() |> ignore
                    let! _ = Task.WhenAny(release.Task, Task.Delay(Timeout.Infinite, ct))
                    ct.ThrowIfCancellationRequested()
                    return! PdfText.extractAllPages dir docId ct
                })

        use harness =
            TestHarness.Start(
                workspace = workspace,
                indexExtraction = heldExtraction,
                deletionRecovery = LibraryDeletionRecovery.StartupForTests(fun _ -> ()))

        // StartAsync returned while backfill extraction is still held open: startup is not blocked by indexing.
        Assert.False(release.Task.IsCompleted)
        do! entered.Task.WaitAsync(TimeSpan.FromSeconds(10.0))
        Assert.False(release.Task.IsCompleted)
        release.TrySetResult() |> ignore

        do! RetrievalIndexerAccess.waitForIdle harness.App

        // Backfilled document is indexed and searchable
        use searchResp = harness.Client.GetAsync("/api/retrieval/search?q=backfill").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode)
        use searchDoc = JsonDocument.Parse(searchResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        Assert.Equal(1, searchDoc.RootElement.GetProperty("totalHits").GetInt32())
        let hit = searchDoc.RootElement.GetProperty("hits").EnumerateArray() |> Seq.head
        Assert.Equal(keepId.ToString("D"), hit.GetProperty("documentId").GetString())

        // Pending-deletion document was skipped by backfill and returns 404 on index lookup
        use skipResp = harness.Client.GetAsync($"/api/documents/{pendingDelId:D}/index").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.NotFound, skipResp.StatusCode)

        // Direct SQLite proof: no index state or page rows were created for the pending-deletion document.
        use conn = new SqliteConnection(WorkspaceDb.connectionString harness.Root)
        conn.Open()
        let countPending (sql: string) =
            use cmd = conn.CreateCommand()
            cmd.CommandText <- sql
            Convert.ToInt64(cmd.ExecuteScalar())
        Assert.Equal(0L, countPending $"SELECT count(*) FROM DocumentIndexStates WHERE DocumentId = '{pendingDelId:D}'")
        Assert.Equal(0L, countPending $"SELECT count(*) FROM DocumentPages WHERE DocumentId = '{pendingDelId:D}'")
    }

[<Fact; Trait("Task", "T011")>]
let ``deleting a PDF mid-indexing fences the indexer, cascades FTS5 cleanly, and passes integrity-check`` () =
    task {
        let entered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable cancelled = false

        let mutable holdSlow = false

        let slowExtraction =
            RetrievalEndpoints.IndexExtraction(fun dir docId ct ->
                task {
                    if holdSlow then
                        entered.TrySetResult() |> ignore
                        use _reg = ct.Register(fun () -> cancelled <- true)
                        let! _ = Task.WhenAny(release.Task, Task.Delay(Timeout.Infinite, ct))
                        ct.ThrowIfCancellationRequested()
                        return Ok [ { Number = 1; Text = "Texto que nunca deve ser gravado apos exclusao." } ]
                    else
                        return! PdfText.extractAllPages dir docId ct
                })

        use harness = TestHarness.Start(indexExtraction = slowExtraction)

        // Pre-indexed document: real extraction, fully indexed, with an FTS row before deletion.
        let preId = uploadPdf harness "pre-cascata.pdf" (makePdf [ "precascatafts conteudo pre indexado unico." ])
        do! RetrievalIndexerAccess.waitForIdle harness.App

        let ftsCountBefore =
            use preConn = new SqliteConnection(WorkspaceDb.connectionString harness.Root)
            preConn.Open()
            use preCmd = preConn.CreateCommand()
            preCmd.CommandText <- "SELECT count(*) FROM DocumentPagesFts WHERE DocumentPagesFts MATCH '\"precascatafts\"'"
            Convert.ToInt64(preCmd.ExecuteScalar())
        Assert.True(ftsCountBefore > 0L, $"Expected FTS rows for pre-indexed document before deletion, got {ftsCountBefore}")

        holdSlow <- true
        let docId = uploadPdf harness "corrida-exclusao.pdf" (makePdf [ "Conteudo inicial" ])

        // Wait deterministically until background indexing enters extraction
        do! entered.Task.WaitAsync(TimeSpan.FromSeconds(10.0))

        // Confirm permanent library deletion while extraction is actively running
        let previewStatus, previewText =
            sendJson harness "/api/library/deletions/preview" (JsonSerializer.Serialize({| documentIds = [ docId.ToString("D"); preId.ToString("D") ] |}))
        Assert.Equal(HttpStatusCode.OK, previewStatus)
        use previewDoc = JsonDocument.Parse(previewText)
        let revision = previewDoc.RootElement.GetProperty("revision").GetString()

        let opId = Guid.NewGuid()
        let delStatus, _ =
            sendJson
                harness
                "/api/library/deletions"
                (JsonSerializer.Serialize({| operationId = opId.ToString("D"); revision = revision; documentIds = [ docId.ToString("D"); preId.ToString("D") ] |}))
        Assert.Equal(HttpStatusCode.Accepted, delStatus)

        let operations =
            (harness.App :> Microsoft.AspNetCore.Builder.IApplicationBuilder).Properties["LexScholar.LibraryDeletions"]
            :?> LibraryDeletion.Operations
        do! operations.Settled opId
        do! RetrievalIndexerAccess.waitForIdle harness.App

        Assert.True(cancelled, "Expected FenceDocuments to cancel active extraction")

        // Verify zero residual rows in DocumentIndexStates, DocumentPages, and DocumentPagesFts + FTS5 integrity-check
        use conn = new SqliteConnection(WorkspaceDb.connectionString harness.Root)
        conn.Open()
        let count sql =
            use cmd = conn.CreateCommand()
            cmd.CommandText <- sql
            Convert.ToInt64(cmd.ExecuteScalar())
        Assert.Equal(0L, count $"SELECT count(*) FROM DocumentIndexStates WHERE DocumentId = '{docId:D}'")
        Assert.Equal(0L, count $"SELECT count(*) FROM DocumentPages WHERE DocumentId = '{docId:D}'")
        Assert.Equal(0L, count $"SELECT count(*) FROM DocumentIndexStates WHERE DocumentId = '{preId:D}'")
        Assert.Equal(0L, count $"SELECT count(*) FROM DocumentPages WHERE DocumentId = '{preId:D}'")
        // FTS5 cascade: the pre-indexed document's token no longer matches any FTS row.
        Assert.Equal(0L, count "SELECT count(*) FROM DocumentPagesFts WHERE DocumentPagesFts MATCH '\"precascatafts\"'")
        use checkCmd = conn.CreateCommand()
        checkCmd.CommandText <- "INSERT INTO DocumentPagesFts(DocumentPagesFts) VALUES('integrity-check')"
        checkCmd.ExecuteNonQuery() |> ignore

        use searchResp = harness.Client.GetAsync("/api/retrieval/search?q=exclusao").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode)
        use searchDoc = JsonDocument.Parse(searchResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        Assert.Equal(0, searchDoc.RootElement.GetProperty("totalHits").GetInt32())

        use preSearchResp = harness.Client.GetAsync("/api/retrieval/search?q=precascatafts").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.OK, preSearchResp.StatusCode)
        use preSearchDoc = JsonDocument.Parse(preSearchResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        Assert.Equal(0, preSearchDoc.RootElement.GetProperty("totalHits").GetInt32())
    }

[<Fact; Trait("Task", "T011")>]
let ``export ZIP excludes derived index dumps, host logs never contain queries or PDF text, and F011 Retrieval.loadPassages loads grounded multi-PDF passages`` () =
    task {
        let queryCanary = "CANARIO_CONSULTA_SIGILOSA_F008"
        let textCanary1 = "CANARIO_TEXTO_DOCUMENTO_ALFA_F008 jurisprudencia tributaria especifica."
        let textCanary2 = "CANARIO_TEXTO_DOCUMENTO_BETA_F008 precedentes constitucionais especificos."
        let logs = new CapturingProvider()
        let mutable failExtraction = false

        let selectiveExtraction =
            RetrievalEndpoints.IndexExtraction(fun dir docId ct ->
                task {
                    if failExtraction then
                        return Error IndexExtractionError.ExtractionFailed
                    else
                        return! PdfText.extractAllPages dir docId ct
                })

        use harness =
            TestHarness.Start(
                indexExtraction = selectiveExtraction,
                configureBuilder = fun b -> b.Logging.AddProvider(logs) |> ignore)

        let projectId = createProject harness "Projeto Grounding F011"
        let doc1 = uploadPdf harness "alfa.pdf" (makePdf [ textCanary1; "Segunda pagina neutra." ])
        let doc2 = uploadPdf harness "beta.pdf" (makePdf [ textCanary2 ])
        associate harness projectId doc1
        associate harness projectId doc2

        do! RetrievalIndexerAccess.waitForIdle harness.App

        // Run searches (both matching and zero-hit / error paths) with secret query canaries
        use hitResp = harness.Client.GetAsync($"/api/retrieval/search?q=CANARIO_TEXTO_DOCUMENTO_ALFA_F008&scope=project&projectId={projectId:D}").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.OK, hitResp.StatusCode)
        use missResp = harness.Client.GetAsync($"/api/retrieval/search?q={queryCanary}&scope=library").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.OK, missResp.StatusCode)
        use invalidResp = harness.Client.GetAsync($"/api/retrieval/search?q={queryCanary}&limit=999").GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.BadRequest, invalidResp.StatusCode)

        // Exercise a real indexing failure path: doc3 fails extraction, so the
        // RetrievalIndexer emits its warning log (doc id + sanitized code only).
        failExtraction <- true
        let failureCanary = "CANARIO_FALHA_EXTRACAO_F008"
        let doc3 = uploadPdf harness "gamma-falha.pdf" (makePdf [ $"{failureCanary} texto que nao deve ser indexado nem registrado." ])
        do! RetrievalIndexerAccess.waitForDocument harness.App doc3
        do! RetrievalIndexerAccess.waitForIdle harness.App

        // Seed a durable partial summary for doc1 so the export must carry its .txt entry.
        SummaryRepository.save
            harness.Root
            { Project = projectId; Document = doc1 }
            { DocumentId = doc1
              Points = [ { Text = "Ponto de resumo do documento alfa."; Pages = [ 1 ] } ]
              PagesCovered = [ 1; 2 ]
              UnreadablePages = []
              OmittedPoints = 0
              GeneratedAt = DateTimeOffset.UtcNow
              ServiceHost = "local"
              Model = "hygiene-fixture" }

        // 1. Export ZIP contains PDFs and manifest.json with zero duplicated index dumps
        use exportReq = new HttpRequestMessage(HttpMethod.Post, "/api/library/export")
        exportReq.Headers.TryAddWithoutValidation("Origin", harness.Client.BaseAddress.GetLeftPart(UriPartial.Authority)) |> ignore
        exportReq.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", token harness.Client) |> ignore
        use exportResp = harness.Client.SendAsync(exportReq).GetAwaiter().GetResult()
        Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode)
        let! zipBytes = exportResp.Content.ReadAsByteArrayAsync()
        use zipStream = new MemoryStream(zipBytes)
        use archive = new ZipArchive(zipStream, ZipArchiveMode.Read)
        let entryNames = archive.Entries |> Seq.map _.FullName |> Seq.toList
        Assert.Contains("manifest.json", entryNames)
        Assert.Contains($"pdf/{doc1:D}.pdf", entryNames)
        Assert.Contains($"pdf/{doc2:D}.pdf", entryNames)
        Assert.Contains($"summaries/{projectId:D}/{doc1:D}.txt", entryNames)
        Assert.DoesNotContain(entryNames, fun name -> name.Contains("index", StringComparison.OrdinalIgnoreCase))
        Assert.DoesNotContain(entryNames, fun name -> name.Contains("fts", StringComparison.OrdinalIgnoreCase))
        Assert.DoesNotContain(entryNames, fun name -> name.Contains("pages", StringComparison.OrdinalIgnoreCase))
        let summaryEntry = archive.GetEntry($"summaries/{projectId:D}/{doc1:D}.txt")
        Assert.NotNull(summaryEntry)
        use summaryReader = new StreamReader(summaryEntry.Open(), Encoding.UTF8)
        Assert.Contains("Ponto de resumo do documento alfa.", summaryReader.ReadToEnd())
        for entry in archive.Entries do
            Assert.DoesNotContain("index", entry.FullName, StringComparison.OrdinalIgnoreCase)
            Assert.DoesNotContain("fts", entry.FullName, StringComparison.OrdinalIgnoreCase)
            Assert.DoesNotContain("pages", entry.FullName, StringComparison.OrdinalIgnoreCase)
            if not (entry.FullName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) then
                use reader = new StreamReader(entry.Open(), Encoding.UTF8)
                let content = reader.ReadToEnd()
                Assert.DoesNotContain("CANARIO_TEXTO_DOCUMENTO_ALFA_F008", content)
                Assert.DoesNotContain("CANARIO_TEXTO_DOCUMENTO_BETA_F008", content)

        // 2. Host logs were actually captured (the failed-indexing warning is present)
        // and contain zero search queries, PDF text, or snippets.
        Assert.NotEmpty(logs.Lines)
        Assert.Contains(logs.Lines, fun line -> line.Contains("Local retrieval indexing failed for document", StringComparison.OrdinalIgnoreCase))
        Assert.Contains(logs.Lines, fun line -> line.Contains(doc3.ToString("D"), StringComparison.OrdinalIgnoreCase))
        for canary in [ queryCanary; "CANARIO_TEXTO_DOCUMENTO_ALFA_F008"; "CANARIO_TEXTO_DOCUMENTO_BETA_F008"; failureCanary ] do
            Assert.DoesNotContain(logs.Lines, fun line -> line.Contains(canary, StringComparison.OrdinalIgnoreCase))

        // 3. F011 grounding port: Retrieval.search + Retrieval.loadPassages across multiple project PDFs
        let store = RetrievalRepository.storeFor harness.Root
        match Retrieval.search store (RetrievalScope.Project projectId) "especific*" None None with
        | Error err -> Assert.Fail $"Expected Ok from Retrieval.search, got {err}"
        | Ok page ->
            Assert.Equal(2, page.TotalHits)
            Assert.Equal(2, page.Coverage.TotalDocuments)
            Assert.Equal(2, page.Coverage.IndexedDocuments)
            Assert.Equal(0, page.Coverage.PendingDocuments)
            Assert.Equal(0, page.Coverage.FailedDocuments)
            // Deterministic ordering: BM25 asc, then document id, then page (the repository ORDER BY).
            let byRank (a: RetrievedPassage) (b: RetrievedPassage) =
                let byScore = compare a.Score b.Score
                if byScore <> 0 then byScore
                else
                    let byDocument = String.CompareOrdinal(a.DocumentId.ToString("D"), b.DocumentId.ToString("D"))
                    if byDocument <> 0 then byDocument else compare a.PageNumber b.PageNumber
            let hitKeys = page.Hits |> List.map (fun h -> h.DocumentId, h.PageNumber, h.Score)
            Assert.Equal<(Guid * int * float) list>(hitKeys, page.Hits |> List.sortWith byRank |> List.map (fun h -> h.DocumentId, h.PageNumber, h.Score))
            match Retrieval.search store (RetrievalScope.Project projectId) "especific*" None None with
            | Ok again ->
                Assert.Equal<(Guid * int * float) list>(hitKeys, again.Hits |> List.map (fun h -> h.DocumentId, h.PageNumber, h.Score))
            | Error err -> Assert.Fail $"Expected Ok from repeated Retrieval.search, got {err}"
            let refs = page.Hits |> List.map (fun h -> h.DocumentId, h.PageNumber)
            let grounded = Retrieval.loadPassages store refs
            Assert.Equal(2, grounded.Length)
            Assert.Contains(grounded, fun p -> p.DocumentId = doc1 && p.PageNumber = 1 && p.Text.Contains("CANARIO_TEXTO_DOCUMENTO_ALFA_F008"))
            Assert.Contains(grounded, fun p -> p.DocumentId = doc2 && p.PageNumber = 1 && p.Text.Contains("CANARIO_TEXTO_DOCUMENTO_BETA_F008"))
    }
