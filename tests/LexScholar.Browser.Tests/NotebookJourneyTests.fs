module LexScholar.Browser.Tests.NotebookJourneyTests

open System
open System.IO
open System.IO.Compression
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading.Tasks
open Microsoft.Playwright
open Xunit
open LexScholar.Client
open LexScholar.Server.Tests

// Real-browser project notebook journeys (F010 T006, US1 core CRUD) against an
// isolated in-process host with the WebAssembly client. Only Playwright's
// auto-waiting assertions are used; there are no sleeps.

let private button (page: IPage) text =
    page.GetByRole(AriaRole.Button, PageGetByRoleOptions(Name = text, Exact = true))

let private click (control: ILocator) = task {
    do! Assertions.Expect(control).ToBeVisibleAsync()
    do! control.ClickAsync() }

let private createProject (page: IPage) (name: string) = task {
    do! page.GetByLabel(Texts.projectName).FillAsync(name)
    do! click (button page Texts.createProject)
    let row = page.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = name))
    do! Assertions.Expect(row).ToBeVisibleAsync()
    do! click (Ui.button row Texts.select)
    do! Assertions.Expect(row).ToHaveClassAsync("selected") }

let private openNotebook (page: IPage) = task {
    do! click (page.GetByTestId("notebook-open"))
    do! Assertions.Expect(page.GetByTestId("notebook-view")).ToBeVisibleAsync() }

let private importAndAssociate (page: IPage) (fileName: string) = task {
    do! click (button page Texts.library)
    let input = page.GetByLabel(Texts.importPdf)
    do! Assertions.Expect(input).ToBeVisibleAsync()
    do! input.SetInputFilesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "summary", fileName))
    do! Assertions.Expect(page.GetByText(Texts.imported fileName)).ToBeVisibleAsync()
    do! click (Ui.button (page.Locator("ul.documents li").Filter(LocatorFilterOptions(HasText = fileName))) Texts.addFocused)
    do! Assertions.Expect(page.Locator("ul.project-documents li").Filter(LocatorFilterOptions(HasText = fileName))).ToBeVisibleAsync() }

let private selectCitationDocumentFor (page: IPage) (fileName: string) = task {
    let select = page.GetByTestId("notebook-citation-document")
    do! Assertions.Expect(select).ToBeVisibleAsync()
    let option = select.Locator("option").Filter(LocatorFilterOptions(HasText = fileName))
    do! Assertions.Expect(option).ToHaveCountAsync(1)
    let! optionText = option.First.TextContentAsync()
    Assert.Contains(fileName, optionText)
    Assert.Contains("páginas", optionText)
    let! value = option.First.GetAttributeAsync("value")
    Assert.False(String.IsNullOrWhiteSpace(value))
    let! _ = select.SelectOptionAsync([| value |])
    do! Assertions.Expect(select).ToHaveValueAsync(value) }

let private selectCitationDocument (page: IPage) = selectCitationDocumentFor page "article-pt.pdf"

let private addCitation (page: IPage) (fileName: string) = task {
    do! selectCitationDocumentFor page fileName
    do! page.GetByTestId("notebook-citation-page").FillAsync("1")
    do! click (page.GetByTestId("notebook-add-citation"))
    do! Assertions.Expect(page.GetByTestId("notebook-draft-citations")).ToContainTextAsync(fileName) }

let private citationFor (page: IPage) (fileName: string) =
    page.GetByTestId("notebook-citation").Filter(LocatorFilterOptions(HasText = fileName))

let private documentIdOfHref (href: string) =
    let matched = Regex.Match(href, "/api/documents/([0-9a-fA-F-]+)/content#page=1$")
    Assert.True(matched.Success, $"Citation href did not target page 1: {href}")
    Guid.Parse(matched.Groups[1].Value)

let private reopenNotebookSelecting (page: IPage) (title: string) = task {
    do! openNotebook page
    let item = page.GetByTestId("notebook-item").Filter(LocatorFilterOptions(HasText = title))
    do! Assertions.Expect(item).ToBeVisibleAsync()
    do! click (item.GetByTestId("notebook-select"))
    do! Assertions.Expect(page.GetByTestId("notebook-reading")).ToBeVisibleAsync() }

let private editNoteBody (page: IPage) (body: string) (marker: string) = task {
    do! click (page.GetByTestId("notebook-edit"))
    do! page.GetByTestId("notebook-body").FillAsync(body)
    do! click (page.GetByTestId("notebook-save"))
    do! Assertions.Expect(page.GetByTestId("notebook-reading")).ToContainTextAsync(marker) }

let private unassociateFromProject (page: IPage) (fileName: string) = task {
    do! click (page.GetByTestId("notebook-close"))
    do! Assertions.Expect(page.GetByTestId("notebook-view")).ToHaveCountAsync(0)
    let row = page.Locator("ul.project-documents li").Filter(LocatorFilterOptions(HasText = fileName))
    do! Assertions.Expect(row).ToBeVisibleAsync()
    let opener = Ui.button row Texts.openDocument
    // First activation opens the source; the second reveals its guarded options.
    do! click opener
    do! click opener
    do! click (Ui.button row Texts.remove)
    do! Assertions.Expect(row).ToHaveCountAsync(0) }

let private deleteFromLibrary (page: IPage) (fileName: string) = task {
    do! click (Ui.button (page.Locator("body")) Texts.library)
    do! page.GetByRole(AriaRole.Checkbox, PageGetByRoleOptions(Name = $"{Texts.deletionSelection}: {fileName}", Exact = true)).CheckAsync()
    do! click (button page Texts.deleteSelection)
    do! Assertions.Expect(page.GetByRole(AriaRole.Region, PageGetByRoleOptions(Name = Texts.deletionImpact, Exact = true))).ToBeVisibleAsync()
    do! click (button page Texts.deletionConfirm)
    do! Assertions.Expect(page.GetByText(Texts.deletionComplete, PageGetByTextOptions(Exact = true))).ToBeVisibleAsync() }

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T006"); Trait("Category", "Browser")>]
let ``create renders markdown blocks and literal script safely, persists across reload, edits preserving creation, and deletes only after confirmation`` (browserName: string) =
    let scriptCanary = "<script>window.__xss=1</script>"
    Ui.withBrowser browserName (fun browser -> task {
        use harness = TestHarness.Start(serveClient = true)
        do! Ui.withPage browser harness (fun page -> task {
            do! createProject page "Caderno de pesquisa"
            do! openNotebook page
            do! Assertions.Expect(page.GetByTestId("notebook-empty")).ToBeVisibleAsync()

            // Create a note whose title and body carry a literal script canary.
            do! click (page.GetByTestId("notebook-new"))
            do! page.GetByTestId("notebook-title").FillAsync($"Nota XSS {scriptCanary}")
            let body =
                "# Título principal\n\n## Subtítulo\n\n- Item um\n- Item dois\n\n> Citação importante\n\nParágrafo com " + scriptCanary + " literal.\n"
            do! page.GetByTestId("notebook-body").FillAsync(body)
            do! Assertions.Expect(page.GetByTestId("notebook-form")).ToBeVisibleAsync()
            do! click (page.GetByTestId("notebook-save"))

            let reading = page.GetByTestId("notebook-reading")
            do! Assertions.Expect(reading).ToBeVisibleAsync()
            do! Assertions.Expect(reading).ToContainTextAsync(scriptCanary)

            // Zero script execution and zero script elements inside the note DOM.
            let! xssUndefined = page.EvaluateAsync<bool>("() => typeof window.__xss === 'undefined'")
            Assert.True(xssUndefined)
            do! Assertions.Expect(page.GetByTestId("notebook-view").Locator("script")).ToHaveCountAsync(0)
            do! Assertions.Expect(reading.Locator("script")).ToHaveCountAsync(0)

            // Markdown-friendly blocks render as safe structured elements.
            let blocks = page.GetByTestId("notebook-block")
            do! Assertions.Expect(blocks).ToHaveCountAsync(5)
            do! Assertions.Expect(blocks.Nth(0)).ToContainTextAsync("Título principal")
            do! Assertions.Expect(blocks.Nth(1)).ToContainTextAsync("Subtítulo")
            do! Assertions.Expect(blocks.Nth(2).Locator("li")).ToHaveCountAsync(2)
            do! Assertions.Expect(blocks.Nth(2)).ToContainTextAsync("Item um")
            do! Assertions.Expect(blocks.Nth(2)).ToContainTextAsync("Item dois")
            do! Assertions.Expect(blocks.Nth(3)).ToContainTextAsync("Citação importante")
            do! Assertions.Expect(blocks.Nth(4)).ToContainTextAsync(scriptCanary)

            do! Assertions.Expect(page.GetByTestId("notebook-created")).ToBeVisibleAsync()
            let! createdAt = page.GetByTestId("notebook-created").TextContentAsync()
            Assert.False(String.IsNullOrWhiteSpace(createdAt))

            // Full reload: the note persists, still rendering the canary literally.
            let! _ = page.ReloadAsync()
            do! Ui.enterWorkspace page
            let row = page.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = "Caderno de pesquisa"))
            do! Assertions.Expect(row).ToBeVisibleAsync()
            do! click (Ui.button row Texts.select)
            do! openNotebook page
            let item = page.GetByTestId("notebook-item").Filter(LocatorFilterOptions(HasText = "Nota XSS"))
            do! Assertions.Expect(item).ToBeVisibleAsync()
            do! click (item.GetByTestId("notebook-select"))
            do! Assertions.Expect(reading).ToBeVisibleAsync()
            do! Assertions.Expect(reading).ToContainTextAsync("Título principal")
            do! Assertions.Expect(reading).ToContainTextAsync(scriptCanary)
            let! xssStillUndefined = page.EvaluateAsync<bool>("() => typeof window.__xss === 'undefined'")
            Assert.True(xssStillUndefined)
            do! Assertions.Expect(page.GetByTestId("notebook-created")).ToHaveTextAsync(createdAt)

            // Edit preserves the creation timestamp.
            do! click (page.GetByTestId("notebook-edit"))
            do! page.GetByTestId("notebook-body").FillAsync("# Título editado\n\nParágrafo editado com " + scriptCanary + ".\n")
            do! click (page.GetByTestId("notebook-save"))
            do! Assertions.Expect(reading).ToBeVisibleAsync()
            do! Assertions.Expect(reading).ToContainTextAsync("Parágrafo editado")
            do! Assertions.Expect(reading).ToContainTextAsync(scriptCanary)
            do! Assertions.Expect(page.GetByTestId("notebook-created")).ToHaveTextAsync(createdAt)
            do! Assertions.Expect(page.GetByTestId("notebook-updated")).ToBeVisibleAsync()

            // Delete: cancelling keeps the note; confirming removes only it.
            do! click (page.GetByTestId("notebook-delete"))
            do! Assertions.Expect(page.GetByTestId("notebook-delete-confirm")).ToBeVisibleAsync()
            do! click (page.GetByTestId("notebook-delete-cancel"))
            do! Assertions.Expect(page.GetByTestId("notebook-delete-confirm")).ToHaveCountAsync(0)
            do! Assertions.Expect(item).ToBeVisibleAsync()
            do! Assertions.Expect(reading).ToContainTextAsync("Parágrafo editado")

            do! click (page.GetByTestId("notebook-delete"))
            do! click (page.GetByTestId("notebook-delete-confirm-action"))
            do! Assertions.Expect(page.GetByTestId("notebook-item")).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByTestId("notebook-empty")).ToBeVisibleAsync()
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T007"); Trait("Category", "Browser")>]
let ``citation picker validates page and duplicates retaining the draft, opens the PDF in a new tab, and isolates notes per project`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        use chat = new FakeChatService(ChatScript.Reply """{"points":[]}""")
        use harness = TestHarness.Start(serveClient = true, summaryHandler = chat)
        do! Ui.withPage browser harness (fun page -> task {
            do! createProject page "Projeto citação A"
            do! importAndAssociate page "article-pt.pdf"
            do! openNotebook page
            do! click (page.GetByTestId("notebook-new"))
            do! page.GetByTestId("notebook-title").FillAsync("Nota com citação")
            do! page.GetByTestId("notebook-body").FillAsync("Texto da nota com citação.\n")
            do! selectCitationDocument page

            // Invalid page: Portuguese builder error, draft title/body and
            // builder inputs retained untouched.
            do! page.GetByTestId("notebook-citation-page").FillAsync("999")
            do! page.GetByTestId("notebook-citation-label").FillAsync("Definição principal")
            do! click (page.GetByTestId("notebook-add-citation"))
            let builderError = page.GetByTestId("notebook-builder-error")
            do! Assertions.Expect(builderError).ToContainTextAsync(Texts.notebookErrorCitationPageOutOfRange)
            do! Assertions.Expect(page.GetByTestId("notebook-title")).ToHaveValueAsync("Nota com citação")
            do! Assertions.Expect(page.GetByTestId("notebook-body")).ToHaveValueAsync("Texto da nota com citação.\n")
            do! Assertions.Expect(page.GetByTestId("notebook-citation-page")).ToHaveValueAsync("999")

            // Verified page citation attaches to the draft.
            do! page.GetByTestId("notebook-citation-page").FillAsync("1")
            do! click (page.GetByTestId("notebook-add-citation"))
            let draftCitations = page.GetByTestId("notebook-draft-citations")
            do! Assertions.Expect(draftCitations).ToBeVisibleAsync()
            do! Assertions.Expect(draftCitations).ToContainTextAsync("article-pt.pdf")
            do! Assertions.Expect(draftCitations).ToContainTextAsync("p. 1")
            do! Assertions.Expect(draftCitations).ToContainTextAsync("Definição principal")
            do! Assertions.Expect(builderError).ToHaveCountAsync(0)

            // Duplicate citation: Portuguese builder error, draft retained.
            do! page.GetByTestId("notebook-citation-page").FillAsync("1")
            do! click (page.GetByTestId("notebook-add-citation"))
            do! Assertions.Expect(builderError).ToContainTextAsync(Texts.notebookErrorDuplicateCitation)
            do! Assertions.Expect(page.GetByTestId("notebook-title")).ToHaveValueAsync("Nota com citação")
            do! Assertions.Expect(page.GetByTestId("notebook-body")).ToHaveValueAsync("Texto da nota com citação.\n")
            do! Assertions.Expect(page.GetByTestId("notebook-citation-page")).ToHaveValueAsync("1")
            do! Assertions.Expect(page.GetByTestId("notebook-draft-citations").Locator("li")).ToHaveCountAsync(1)

            do! click (page.GetByTestId("notebook-save"))
            let reading = page.GetByTestId("notebook-reading")
            do! Assertions.Expect(reading).ToBeVisibleAsync()
            let link = page.GetByTestId("notebook-citation-link")
            do! Assertions.Expect(link).ToBeVisibleAsync()
            do! Assertions.Expect(link).ToContainTextAsync("article-pt.pdf")
            do! Assertions.Expect(link).ToContainTextAsync("p. 1")
            do! Assertions.Expect(link).ToContainTextAsync("Definição principal")
            let! href = link.GetAttributeAsync("href")
            Assert.Matches("""/api/documents/[0-9a-fA-F-]+/content#page=1$""", href)
            do! Assertions.Expect(link).ToHaveAttributeAsync("target", "_blank")
            do! Assertions.Expect(link).ToHaveAttributeAsync("rel", "noopener noreferrer")

            // Clicking opens a new tab on the PDF page; the workspace stays
            // on the notebook view. The popup wait and the observed navigation
            // request are the handshakes (no sleep): headless browsers hand
            // PDFs to their built-in viewer, whose page URL Playwright cannot
            // observe, so the request itself is the targeting proof.
            let contentRequest = TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)
            page.Context.Request.Add(fun request ->
                if request.Url.Contains("/api/documents/") && request.Url.Contains("/content") then
                    contentRequest.TrySetResult(request.Url) |> ignore)
            let popupTask = page.WaitForPopupAsync()
            do! link.ClickAsync()
            let! popup = popupTask
            let! requestedUrl = contentRequest.Task
            // The `#page=1` fragment is asserted on the href above; it is
            // never sent to the server, so the observed request ends at
            // `/content`.
            Assert.Matches("""/api/documents/[0-9a-fA-F-]+/content$""", requestedUrl)
            do! Assertions.Expect(page.GetByTestId("notebook-view")).ToBeVisibleAsync()
            do! Assertions.Expect(reading).ToBeVisibleAsync()
            try do! popup.CloseAsync() with _ -> ()

            // Cross-project isolation: Project B never sees Project A's note.
            do! click (page.GetByTestId("notebook-close"))
            do! createProject page "Projeto citação B"
            do! openNotebook page
            do! Assertions.Expect(page.GetByTestId("notebook-empty")).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByTestId("notebook-item")).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByTestId("notebook-reading")).ToHaveCountAsync(0)

            // Back in Project A the cited note is intact.
            do! click (page.GetByTestId("notebook-close"))
            let rowA = page.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = "Projeto citação A"))
            do! Assertions.Expect(rowA).ToBeVisibleAsync()
            do! click (Ui.button rowA Texts.select)
            do! Assertions.Expect(rowA).ToHaveClassAsync("selected")
            do! openNotebook page
            do! Assertions.Expect(page.GetByTestId("notebook-item").Filter(LocatorFilterOptions(HasText = "Nota com citação"))).ToBeVisibleAsync()

            Assert.Empty(chat.Requests)
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T010"); Trait("Category", "Browser")>]
let ``unassociating then deleting a cited PDF keeps the note editable and exports both citation statuses`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        use harness = TestHarness.Start(serveClient = true)
        do! Ui.withPage browser harness (fun page -> task {
            do! createProject page "Projeto US2"
            do! importAndAssociate page "article-pt.pdf"
            do! importAndAssociate page "partial.pdf"

            do! openNotebook page
            do! click (page.GetByTestId("notebook-new"))
            do! page.GetByTestId("notebook-title").FillAsync("Nota do ciclo de vida US2")
            do! page.GetByTestId("notebook-body").FillAsync("Texto da nota US2.\n")
            do! addCitation page "article-pt.pdf"
            do! addCitation page "partial.pdf"
            do! click (page.GetByTestId("notebook-save"))

            let reading = page.GetByTestId("notebook-reading")
            do! Assertions.Expect(reading).ToBeVisibleAsync()
            let articleLink = (citationFor page "article-pt.pdf").GetByTestId("notebook-citation-link")
            do! Assertions.Expect(articleLink).ToBeVisibleAsync()
            let! articleHref = articleLink.GetAttributeAsync("href")
            let articleId = documentIdOfHref articleHref
            let partialLink = (citationFor page "partial.pdf").GetByTestId("notebook-citation-link")
            do! Assertions.Expect(partialLink).ToBeVisibleAsync()
            let! partialHref = partialLink.GetAttributeAsync("href")
            let partialId = documentIdOfHref partialHref
            Assert.NotEqual(articleId, partialId)

            // Unassociating the cited PDF: the citation stays a clickable
            // page-1 link with the Portuguese removed indicator, and the
            // note body remains editable and saveable.
            do! unassociateFromProject page "article-pt.pdf"
            do! reopenNotebookSelecting page "Nota do ciclo de vida US2"
            let unassociatedLink = (citationFor page "article-pt.pdf").GetByTestId("notebook-citation-link")
            do! Assertions.Expect(unassociatedLink).ToBeVisibleAsync()
            do! Assertions.Expect(unassociatedLink).ToContainTextAsync("article-pt.pdf")
            do! Assertions.Expect(unassociatedLink).ToContainTextAsync("p. 1")
            do! Assertions.Expect(unassociatedLink).ToHaveAttributeAsync("href", articleHref)
            do! Assertions.Expect((citationFor page "article-pt.pdf").GetByTestId("notebook-citation-status")).ToContainTextAsync(Texts.notebookCitationUnassociated)
            do! editNoteBody page "Texto editado após remover o PDF do projeto.\n" "após remover o PDF do projeto"
            do! Assertions.Expect((citationFor page "article-pt.pdf").GetByTestId("notebook-citation-status")).ToContainTextAsync(Texts.notebookCitationUnassociated)

            // Permanently deleting the cited PDF from the shared library:
            // the citation renders as non-clickable preserved text with the
            // Portuguese deleted indicator, and editing still succeeds.
            do! deleteFromLibrary page "article-pt.pdf"
            do! reopenNotebookSelecting page "Nota do ciclo de vida US2"
            let deletedCitation = citationFor page "article-pt.pdf"
            do! Assertions.Expect(deletedCitation.GetByTestId("notebook-citation-text")).ToBeVisibleAsync()
            do! Assertions.Expect(deletedCitation.GetByTestId("notebook-citation-text")).ToContainTextAsync("article-pt.pdf")
            do! Assertions.Expect(deletedCitation.GetByTestId("notebook-citation-text")).ToContainTextAsync("p. 1")
            do! Assertions.Expect(deletedCitation.GetByTestId("notebook-citation-status")).ToContainTextAsync(Texts.notebookCitationDeleted)
            do! Assertions.Expect(deletedCitation.GetByTestId("notebook-citation-link")).ToHaveCountAsync(0)
            do! Assertions.Expect(deletedCitation.Locator("a")).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByTestId("notebook-citation-link")).ToHaveCountAsync(1)
            do! Assertions.Expect((citationFor page "partial.pdf").GetByTestId("notebook-citation-link")).ToBeVisibleAsync()

            let finalBody = "Texto editado após excluir o PDF da biblioteca.\n"
            do! editNoteBody page finalBody "após excluir o PDF da biblioteca"
            do! Assertions.Expect((citationFor page "article-pt.pdf").GetByTestId("notebook-citation-link")).ToHaveCountAsync(0)
            do! Assertions.Expect((citationFor page "article-pt.pdf").GetByTestId("notebook-citation-status")).ToContainTextAsync(Texts.notebookCitationDeleted)

            // Export: manifest notes and the markdown file carry the active
            // citation to partial.pdf and the deleted citation to
            // article-pt.pdf, with the final edited body.
            do! click (Ui.button (page.Locator("body")) Texts.library)
            let downloadTask = page.WaitForDownloadAsync()
            do! click (button page Texts.exportLibrary)
            let! download = downloadTask
            Assert.Equal("lexscholar-library.zip", download.SuggestedFilename)
            let! failure = download.FailureAsync()
            Assert.Null(failure)
            let! path = download.PathAsync()
            use zip = ZipFile.OpenRead(path)
            let manifestEntry = zip.GetEntry("manifest.json")
            Assert.NotNull(manifestEntry)
            use manifestStream = manifestEntry.Open()
            use manifest = JsonDocument.Parse(manifestStream)
            let notes = manifest.RootElement.GetProperty("notes").EnumerateArray() |> Seq.toList
            Assert.Equal(1, notes.Length)
            let note = notes.Head
            let projectId = note.GetProperty("projectId").GetGuid()
            let noteId = note.GetProperty("id").GetGuid()
            Assert.Equal("Nota do ciclo de vida US2", note.GetProperty("title").GetString())
            Assert.Equal(finalBody, note.GetProperty("body").GetString())
            let markdownPath = $"notes/{projectId:D}/{noteId:D}.md"
            Assert.Equal(markdownPath, note.GetProperty("markdownPath").GetString())

            let citations = note.GetProperty("citations").EnumerateArray() |> Seq.toList
            Assert.Equal(2, citations.Length)
            let citationByName (name: string) =
                citations |> List.find (fun citation -> citation.GetProperty("documentFileName").GetString() = name)
            let partialCitation = citationByName "partial.pdf"
            Assert.Equal(partialId, partialCitation.GetProperty("documentId").GetGuid())
            Assert.Equal(1, partialCitation.GetProperty("pageNumber").GetInt32())
            Assert.Equal("available", partialCitation.GetProperty("status").GetString())
            Assert.Equal($"pdf/{partialId:D}.pdf", partialCitation.GetProperty("pdfPath").GetString())
            let deletedManifestCitation = citationByName "article-pt.pdf"
            Assert.Equal(articleId, deletedManifestCitation.GetProperty("documentId").GetGuid())
            Assert.Equal(1, deletedManifestCitation.GetProperty("pageNumber").GetInt32())
            Assert.Equal("document_deleted", deletedManifestCitation.GetProperty("status").GetString())
            Assert.Equal(JsonValueKind.Null, deletedManifestCitation.GetProperty("pdfPath").ValueKind)

            let markdownEntry = zip.GetEntry(markdownPath)
            Assert.NotNull(markdownEntry)
            use reader = new StreamReader(markdownEntry.Open())
            let markdown = reader.ReadToEnd()
            Assert.Contains("# Nota do ciclo de vida US2", markdown)
            Assert.Contains(finalBody.Trim(), markdown)
            Assert.Contains("partial.pdf", markdown)
            Assert.Contains("p. 1", markdown)
            Assert.Contains($"pdf/{partialId:D}.pdf", markdown)
            Assert.Contains("article-pt.pdf", markdown)
            Assert.Contains("[Documento excluído da biblioteca]", markdown)
        })
    })
