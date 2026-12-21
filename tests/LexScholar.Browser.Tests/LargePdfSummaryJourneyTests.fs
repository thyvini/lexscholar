module LexScholar.Browser.Tests.LargePdfSummaryJourneyTests

open System
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Http
open System.Text
open System.Text.Json
open Microsoft.Playwright
open UglyToad.PdfPig.Core
open UglyToad.PdfPig.Fonts.Standard14Fonts
open UglyToad.PdfPig.Writer
open Xunit
open LexScholar.Client
open LexScholar.Server.Tests

// Real-browser US2 journeys (F008 T010): search inside a >100-page PDF, select
// physical pages, consent with the selected-page count, verify cited and
// partial-coverage summaries, regenerate, and export. Playwright auto-waiting
// assertions only; no sleeps.

let private button = Ui.button

let private click (control: ILocator) = task {
    do! Assertions.Expect(control).ToBeVisibleAsync()
    do! control.ClickAsync() }

/// Synthetic 120-page PDF (ASCII only: the standard Helvetica font has no
/// accented glyphs). Pages 105, 110 and 118 carry the searched term plus
/// enough text to pass the summarization readability floor.
let private buildLargePdf () : byte[] =
    let builder = new PdfDocumentBuilder()
    let font = builder.AddStandard14Font(Standard14Font.Helvetica)
    for pageNumber in 1 .. 120 do
        let page = builder.AddPage(595.0, 842.0)
        let lines =
            if pageNumber = 105 || pageNumber = 110 || pageNumber = 118 then
                [ "jurisprudencia tributaria pagina especial selecionada para resumo"
                  $"Discussao detalhada sobre a jurisprudencia tributaria na pagina {pageNumber}."
                  "Analise complementar com fundamentacao suficiente para leitura e citacao."
                  "Comentario adicional sobre proporcionalidade, devido processo e prova." ]
            else
                [ $"Secao fisica {pageNumber}: analise constitucional de contratos administrativos."
                  $"Discussao detalhada na pagina {pageNumber} sobre proporcionalidade e prova."
                  "Comentario adicional garantindo caracteres legiveis suficientes para resumo."
                  "Observacao final sobre responsabilidade legal e administracao publica." ]
        lines
        |> List.iteri (fun index line ->
            page.AddText(line, 11.0, PdfPoint(50.0, 780.0 - float (index * 20)), font) |> ignore)
    builder.Build()

let private answerV1 =
    """{"points":[{"text":"A jurisprudencia tributaria analisada nas paginas selecionadas.","pages":[105,110]},{"text":"A conclusao probatoria final do documento.","pages":[118]}]}"""

let private answerV2 =
    """{"points":[{"text":"Resumo regenerado com foco revisado nas paginas finais.","pages":[105,118]}]}"""

let private citationHrefs (page: IPage) = task {
    let! links = (page.Locator("section.summary")).Locator("a.citation").AllAsync()
    let mutable hrefs = []
    for link in links do
        let! href = link.GetAttributeAsync("href")
        hrefs <- href :: hrefs
    return List.rev hrefs }

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T010"); Trait("Category", "Browser")>]
let ``search select summarize and regenerate a >100-page PDF with partial coverage and clean export`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        use fake = new FakeChatService(fun call -> if call = 1 then ChatScript.Reply answerV1 else ChatScript.Reply answerV2)
        use harness = TestHarness.Start(serveClient = true, summaryHandler = fake)
        SummaryJobsAccess.seedUnconfirmedProvider harness.Root
        let fileName = "tratado-120p.pdf"
        let tempDir = Path.Combine(Path.GetTempPath(), $"lexscholar-t010-{Guid.NewGuid():N}")
        Directory.CreateDirectory(tempDir) |> ignore
        let tempPdf = Path.Combine(tempDir, fileName)
        File.WriteAllBytes(tempPdf, buildLargePdf())
        try
            do! Ui.withPage browser harness (fun page -> task {
                // 1. Create the project, import the 120-page PDF into the library
                // and associate it as the focused source.
                let projectInput = page.GetByLabel(Texts.projectName)
                do! projectInput.FillAsync("Pesquisa Extensa")
                do! Assertions.Expect(projectInput).ToHaveValueAsync("Pesquisa Extensa")
                do! click (button (page.Locator("body")) Texts.createProject)
                let row = page.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = "Pesquisa Extensa"))
                do! click (button row Texts.select)
                do! Assertions.Expect(row).ToHaveClassAsync("selected")
                do! click (button (page.Locator("body")) Texts.library)
                let input = page.GetByLabel(Texts.importPdf)
                do! Assertions.Expect(input).ToBeVisibleAsync()
                do! input.SetInputFilesAsync(tempPdf)
                do! Assertions.Expect(page.GetByText(Texts.imported fileName)).ToBeVisibleAsync()
                File.Delete(tempPdf)
                do! click (button (page.Locator("ul.documents li").Filter(LocatorFilterOptions(HasText = fileName))) Texts.addFocused)
                let documentRow = page.Locator("ul.project-documents li").Filter(LocatorFilterOptions(HasText = fileName))
                do! Assertions.Expect(documentRow).ToBeVisibleAsync()
                do! Assertions.Expect(documentRow).ToContainTextAsync(Texts.focusedSource)
                do! RetrievalIndexerAccess.waitForIdle harness.App
                do! click (button documentRow Texts.openDocument)
                do! Assertions.Expect(page.GetByTestId("main").GetByRole(AriaRole.Heading, LocatorGetByRoleOptions(Name = fileName))).ToBeVisibleAsync()

                // 2. Expand optional page picker, then in-document search, hit-page selection and range selection.
                let disclosure = page.GetByTestId("large-doc-disclosure").Locator("summary")
                do! Assertions.Expect(disclosure).ToBeVisibleAsync()
                do! click disclosure
                let selector = page.GetByTestId("large-document-selector")
                do! Assertions.Expect(selector).ToBeVisibleAsync()
                do! selector.GetByTestId("retrieval-large-query").FillAsync("jurisprudencia")
                do! click (selector.GetByTestId("retrieval-large-submit"))
                do! Assertions.Expect(selector.GetByTestId("retrieval-selection-hits")).ToBeVisibleAsync()
                do! Assertions.Expect(selector.GetByTestId("retrieval-selection-hit")).ToHaveCountAsync(3)
                do! click (selector.GetByTestId("retrieval-select-hit-pages"))
                do! Assertions.Expect(selector.GetByTestId("retrieval-selected-counter")).ToContainTextAsync(Texts.selectedPagesCounter 3)
                do! selector.GetByTestId("retrieval-range-expression").FillAsync("105, 110, 118")
                do! click (selector.GetByTestId("retrieval-apply-range"))
                do! Assertions.Expect(selector.GetByTestId("retrieval-selected-counter")).ToContainTextAsync(Texts.selectedPagesCounter 3)

                // 3. Summarize: the off-machine dialog discloses the 3 selected pages.
                do! click (page.GetByRole(AriaRole.Button, PageGetByRoleOptions(Name = Texts.summarizeSelectedPages 3, Exact = true)))
                let dialog = page.GetByRole(AriaRole.Alertdialog)
                do! Assertions.Expect(dialog).ToBeVisibleAsync()
                do! Assertions.Expect(dialog).ToContainTextAsync(Texts.selectedPageCountNotice 3)
                do! click (button dialog Texts.sendAndSummarize)

                // 4. The Brazilian Portuguese summary cites physical pages and
                // discloses partial coverage.
                let panel = page.Locator("section.summary")
                do! Assertions.Expect(panel).ToContainTextAsync("A jurisprudencia tributaria analisada nas paginas selecionadas.")
                do! Assertions.Expect(panel).ToContainTextAsync("A conclusao probatoria final do documento.")
                let! hrefsV1 = citationHrefs page
                Assert.Contains(hrefsV1, fun href -> href.EndsWith("#page=105"))
                Assert.Contains(hrefsV1, fun href -> href.EndsWith("#page=110"))
                Assert.Contains(hrefsV1, fun href -> href.EndsWith("#page=118"))
                let banner = page.GetByTestId("partial-coverage-banner")
                do! Assertions.Expect(banner).ToBeVisibleAsync()
                do! Assertions.Expect(banner).ToContainTextAsync(Texts.partialCoverageNotice 3 120)

                // 5. Narrow the selection (105, 118) and regenerate with feedback:
                // the saved summary is replaced cleanly with updated citations.
                let regenDisclosure = page.GetByTestId("large-doc-disclosure").Locator("summary")
                do! Assertions.Expect(regenDisclosure).ToBeVisibleAsync()
                do! click regenDisclosure
                let selector = page.GetByTestId("large-document-selector")
                do! selector.GetByTestId("retrieval-range-expression").FillAsync("105, 118")
                do! click (selector.GetByTestId("retrieval-apply-range"))
                do! Assertions.Expect(selector.GetByTestId("retrieval-selected-counter")).ToContainTextAsync(Texts.selectedPagesCounter 2)
                do! page.GetByLabel(Texts.feedbackLabel).FillAsync("Enfatize a conclusao.")
                do! click (page.GetByRole(AriaRole.Button, PageGetByRoleOptions(Name = Texts.regenerate, Exact = true)))
                do! Assertions.Expect(dialog).ToBeVisibleAsync()
                do! Assertions.Expect(dialog).ToContainTextAsync(Texts.selectedPageCountNotice 2)
                do! click (button dialog Texts.sendAndSummarize)
                do! Assertions.Expect(panel).ToContainTextAsync("Resumo regenerado com foco revisado nas paginas finais.")
                let! oldPoints = panel.Locator("ul.summary-points li").AllTextContentsAsync()
                Assert.DoesNotContain(oldPoints, fun text -> text.Contains("jurisprudencia tributaria analisada"))
                let! hrefsV2 = citationHrefs page
                Assert.Contains(hrefsV2, fun href -> href.EndsWith("#page=105"))
                Assert.Contains(hrefsV2, fun href -> href.EndsWith("#page=118"))
                Assert.DoesNotContain(hrefsV2, fun href -> href.EndsWith("#page=110"))
                do! Assertions.Expect(page.GetByTestId("partial-coverage-banner")).ToContainTextAsync(Texts.partialCoverageNotice 2 120)
            })

            // 6. The F002 library export still contains the saved partial summary.
            use! projects = harness.Client.GetAsync("/api/projects")
            let! projectBody = projects.Content.ReadAsStringAsync()
            use projectJson = JsonDocument.Parse(projectBody)
            let projectId = projectJson.RootElement.GetProperty("projects").[0].GetProperty("id").GetGuid()
            use! documents = harness.Client.GetAsync("/api/documents")
            let! documentBody = documents.Content.ReadAsStringAsync()
            use documentJson = JsonDocument.Parse(documentBody)
            let documentId = documentJson.RootElement.[0].GetProperty("id").GetGuid()
            use exportRequest = new HttpRequestMessage(HttpMethod.Post, "/api/library/export")
            exportRequest.Headers.TryAddWithoutValidation("Origin", harness.Client.BaseAddress.GetLeftPart(UriPartial.Authority)) |> ignore
            exportRequest.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", ServerTestHelpers.token harness.Client) |> ignore
            use! exportResponse = harness.Client.SendAsync(exportRequest)
            Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode)
            let! zipBytes = exportResponse.Content.ReadAsByteArrayAsync()
            use zipStream = new MemoryStream(zipBytes)
            use archive = new ZipArchive(zipStream, ZipArchiveMode.Read)
            let entry = archive.GetEntry($"summaries/{projectId:D}/{documentId:D}.txt")
            Assert.NotNull(entry)
            use reader = new StreamReader(entry.Open(), Encoding.UTF8)
            let exported = reader.ReadToEnd()
            Assert.Contains("Resumo regenerado com foco revisado nas paginas finais.", exported)
        finally
            if Directory.Exists(tempDir) then Directory.Delete(tempDir, true)
    })
