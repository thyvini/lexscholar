module LexScholar.Browser.Tests.QuestionsJourneyTests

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

// Real-browser grounded Q&A journeys (F011 T006, US1 and T009, US2) against
// an isolated in-process host with the WebAssembly client. Only Playwright's
// auto-waiting assertions and deterministic handshakes (the retrieval indexer
// idle task, the popup wait, the observed document-content request, and the
// fake-service Waiting/Cancelled tasks) are used; there are no sleeps.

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

let private importAndAssociate (page: IPage) (fileName: string) = task {
    do! click (button page Texts.library)
    let input = page.GetByLabel(Texts.importPdf)
    do! Assertions.Expect(input).ToBeVisibleAsync()
    do! input.SetInputFilesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "summary", fileName))
    do! Assertions.Expect(page.GetByText(Texts.imported fileName)).ToBeVisibleAsync()
    do! click (Ui.button (page.Locator("ul.documents li").Filter(LocatorFilterOptions(HasText = fileName))) Texts.addFocused)
    do! Assertions.Expect(page.Locator("ul.project-documents li").Filter(LocatorFilterOptions(HasText = fileName))).ToBeVisibleAsync() }

let private openQuestions (page: IPage) = task {
    do! click (page.GetByTestId("questions-open"))
    do! Assertions.Expect(page.GetByTestId("questions-view")).ToBeVisibleAsync() }

let private ask (page: IPage) (question: string) = task {
    do! page.GetByTestId("questions-question").FillAsync(question)
    do! Assertions.Expect(page.GetByTestId("questions-question")).ToHaveValueAsync(question)
    do! click (page.GetByTestId("questions-ask")) }

let private groundedReply pointText =
    JsonSerializer.Serialize({| insufficientEvidence = false; points = [ {| text = pointText; passages = [ 1 ] |} ] |})

/// The sidebar Biblioteca navigation (the Perguntas scope button also reads
/// "Biblioteca", so the navigation class keeps this locator unambiguous).
let private goToLibrary (page: IPage) = task {
    do! click (page.Locator("button.library-navigation").Filter(LocatorFilterOptions(HasText = Texts.library))) }

let private unassociateFromProject (page: IPage) (fileName: string) = task {
    do! goToLibrary page
    do! Assertions.Expect(page.GetByTestId("questions-view")).ToHaveCountAsync(0)
    let row = page.Locator("ul.project-documents li").Filter(LocatorFilterOptions(HasText = fileName))
    do! Assertions.Expect(row).ToBeVisibleAsync()
    let opener = Ui.button row Texts.openDocument
    // First activation opens the source; the second reveals its guarded options.
    do! click opener
    do! click opener
    do! click (Ui.button row Texts.remove)
    do! Assertions.Expect(row).ToHaveCountAsync(0) }

let private deleteFromLibrary (page: IPage) (fileName: string) = task {
    do! goToLibrary page
    do! page.GetByRole(AriaRole.Checkbox, PageGetByRoleOptions(Name = $"{Texts.deletionSelection}: {fileName}", Exact = true)).CheckAsync()
    do! click (button page Texts.deleteSelection)
    do! Assertions.Expect(page.GetByRole(AriaRole.Region, PageGetByRoleOptions(Name = Texts.deletionImpact, Exact = true))).ToBeVisibleAsync()
    do! click (button page Texts.deletionConfirm)
    do! Assertions.Expect(page.GetByText(Texts.deletionComplete, PageGetByTextOptions(Exact = true))).ToBeVisibleAsync() }

let private citationFor (page: IPage) (fileName: string) =
    page.GetByTestId("questions-citation").Filter(LocatorFilterOptions(HasText = fileName))

let private documentIdAndPageOfHref (href: string) =
    let matched = Regex.Match(href, "/api/documents/([0-9a-fA-F-]+)/content#page=(\d+)$")
    Assert.True(matched.Success, $"Citation href lacked a document id and page: {href}")
    Guid.Parse(matched.Groups[1].Value), Int32.Parse(matched.Groups[2].Value)

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T006"); Trait("Category", "Browser")>]
let ``cloud question preserves the draft through the unconfigured CTA and cancel, previews exact passages, then answers with literal markup and a new-tab citation`` (browserName: string) =
    let scriptCanary = "<script>window.__xss=1</script>"
    let answerText = $"Os versos são recitados pelo rapaz no trem. {scriptCanary}"
    let question = "O que são versos?"
    Ui.withBrowser browserName (fun browser -> task {
        use chat = new FakeChatService(ChatScript.Reply (groundedReply answerText))
        use harness = TestHarness.Start(serveClient = true, summaryHandler = chat)
        do! Ui.withPage browser harness (fun page -> task {
            do! createProject page "Projeto perguntas"
            do! importAndAssociate page "article-pt.pdf"
            // Deterministic handshake: local indexing of the imported PDF is
            // finished before any question is asked (no sleep, no polling).
            do! RetrievalIndexerAccess.waitForIdle harness.App

            do! openQuestions page
            do! Assertions.Expect(page.GetByTestId("questions-scope-project")).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByTestId("questions-scope-project")).ToHaveAttributeAsync("aria-pressed", "true")
            do! Assertions.Expect(page.GetByTestId("questions-empty")).ToBeVisibleAsync()

            // Unconfigured provider: the notice offers a direct CTA that opens
            // the existing provider panel without losing the typed question.
            do! ask page question
            let notice = page.GetByTestId("questions-provider-not-configured")
            do! Assertions.Expect(notice).ToBeVisibleAsync()
            do! Assertions.Expect(notice).ToContainTextAsync(Texts.questionsErrorProviderNotConfigured)
            do! Assertions.Expect(page.GetByTestId("questions-question")).ToHaveValueAsync(question)
            Assert.Empty(chat.Requests)

            do! click (page.GetByTestId("questions-open-provider"))
            let panel = page.Locator(".provider-panel")
            do! Assertions.Expect(panel).ToBeVisibleAsync()
            let! _ = panel.GetByLabel(Texts.providerLabel).SelectOptionAsync([| "gemini" |])
            do! panel.GetByLabel(Texts.providerApiKeyLabel).FillAsync("test-api-key")
            do! click (Ui.button panel Texts.providerSave)
            do! Assertions.Expect(panel).ToHaveCountAsync(0)
            do! Assertions.Expect(page.Locator(".provider-status")).ToContainTextAsync("Google Gemini")
            do! Assertions.Expect(page.GetByTestId("questions-provider-not-configured")).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByTestId("questions-question")).ToHaveValueAsync(question)
            Assert.Empty(chat.Requests)

            // Cloud confirmation: provider, host, model, coverage and the
            // exact preview list of filename + physical page for every passage.
            do! click (page.GetByTestId("questions-ask"))
            let confirmation = page.GetByTestId("questions-confirmation")
            do! Assertions.Expect(confirmation).ToBeVisibleAsync()
            do! Assertions.Expect(confirmation).ToContainTextAsync(Texts.questionsConfirmTitle)
            do! Assertions.Expect(confirmation).ToContainTextAsync("Google Gemini")
            do! Assertions.Expect(confirmation).ToContainTextAsync("generativelanguage.googleapis.com")
            do! Assertions.Expect(confirmation).ToContainTextAsync("gemini-3.5-flash-lite")
            do! Assertions.Expect(confirmation).ToContainTextAsync(Texts.questionsCoverageSummary 1 1 0 0 0)
            let previewItems = page.GetByTestId("questions-confirmation-passage")
            let! previewCount = previewItems.CountAsync()
            Assert.True(previewCount >= 1, $"Expected at least one previewed passage, got {previewCount}")
            let mutable firstPreviewPage = 0
            for index in 0 .. previewCount - 1 do
                let! itemText = previewItems.Nth(index).TextContentAsync()
                Assert.Contains("article-pt.pdf", itemText)
                let matched = Regex.Match(itemText, "p\. (\d+)")
                Assert.True(matched.Success, $"Preview item lacked a page number: {itemText}")
                if index = 0 then firstPreviewPage <- Int32.Parse(matched.Groups[1].Value)
            Assert.True(firstPreviewPage >= 1)
            Assert.Empty(chat.Requests)

            // Cancelling discards the pending send and preserves the draft.
            do! click (page.GetByTestId("questions-confirm-cancel"))
            do! Assertions.Expect(confirmation).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByTestId("questions-question")).ToHaveValueAsync(question)
            Assert.Empty(chat.Requests)

            // Re-submit and confirm: the grounded answer renders safely.
            do! click (page.GetByTestId("questions-ask"))
            do! Assertions.Expect(confirmation).ToBeVisibleAsync()
            do! click (page.GetByTestId("questions-confirm-send"))

            let detail = page.GetByTestId("questions-detail")
            do! Assertions.Expect(detail).ToBeVisibleAsync()
            do! Assertions.Expect(detail).ToContainTextAsync(question)
            do! Assertions.Expect(detail).ToContainTextAsync("Os versos são recitados pelo rapaz no trem.")
            do! Assertions.Expect(detail).ToContainTextAsync(scriptCanary)
            do! Assertions.Expect(page.GetByTestId("questions-ai-notice")).ToContainTextAsync(Texts.questionsAiNotice)
            do! Assertions.Expect(page.GetByTestId("questions-provenance")).ToContainTextAsync("Google Gemini")
            do! Assertions.Expect(page.GetByTestId("questions-provenance")).ToContainTextAsync("generativelanguage.googleapis.com")
            do! Assertions.Expect(page.GetByTestId("questions-provenance")).ToContainTextAsync("gemini-3.5-flash-lite")
            do! Assertions.Expect(page.GetByTestId("questions-created")).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByTestId("questions-entry")).ToHaveCountAsync(1)
            Assert.Equal(1, chat.Requests.Length)

            // Zero script execution and zero script elements inside the view.
            let! xssUndefined = page.EvaluateAsync<bool>("() => typeof window.__xss === 'undefined'")
            Assert.True(xssUndefined)
            do! Assertions.Expect(page.GetByTestId("questions-view").Locator("script")).ToHaveCountAsync(0)

            // The verified citation for the first previewed passage opens a
            // new tab to the document content at that page; the workspace
            // stays on the Perguntas view. The popup wait and the observed
            // request are the handshakes (no sleep).
            let link = page.GetByTestId("questions-citation-link").First
            do! Assertions.Expect(link).ToBeVisibleAsync()
            do! Assertions.Expect(link).ToContainTextAsync("article-pt.pdf")
            do! Assertions.Expect(link).ToContainTextAsync($"p. {firstPreviewPage}")
            let! href = link.GetAttributeAsync("href")
            Assert.Matches($"/api/documents/[0-9a-fA-F-]+/content#page={firstPreviewPage}$", href)
            do! Assertions.Expect(link).ToHaveAttributeAsync("target", "_blank")
            do! Assertions.Expect(link).ToHaveAttributeAsync("rel", "noopener")
            let contentRequest = TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)
            page.Context.Request.Add(fun request ->
                if request.Url.Contains("/api/documents/") && request.Url.Contains("/content") then
                    contentRequest.TrySetResult(request.Url) |> ignore)
            let popupTask = page.WaitForPopupAsync()
            do! link.ClickAsync()
            let! popup = popupTask
            let! requestedUrl = contentRequest.Task
            Assert.Matches("""/api/documents/[0-9a-fA-F-]+/content$""", requestedUrl)
            do! Assertions.Expect(page.GetByTestId("questions-view")).ToBeVisibleAsync()
            do! Assertions.Expect(detail).ToBeVisibleAsync()
            try do! popup.CloseAsync() with _ -> ()
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T006"); Trait("Category", "Browser")>]
let ``question with zero matching local passages shows the no-evidence notice with zero AI requests and zero saved entries`` (browserName: string) =
    let question = "O que é xylophoninexistentezzz?"
    Ui.withBrowser browserName (fun browser -> task {
        use chat = new FakeChatService(ChatScript.Reply (groundedReply "Nunca deve ser usado."))
        use harness = TestHarness.Start(serveClient = true, summaryHandler = chat)
        do! Ui.withPage browser harness (fun page -> task {
            do! createProject page "Projeto sem evidência"
            do! importAndAssociate page "article-pt.pdf"
            do! RetrievalIndexerAccess.waitForIdle harness.App

            do! openQuestions page
            do! ask page question

            let notice = page.GetByTestId("questions-no-evidence")
            do! Assertions.Expect(notice).ToBeVisibleAsync()
            do! Assertions.Expect(notice).ToContainTextAsync(Texts.questionsNoEvidence)
            do! Assertions.Expect(notice).ToContainTextAsync(Texts.questionsCoverageSummary 1 1 0 0 0)
            do! Assertions.Expect(page.GetByTestId("questions-question")).ToHaveValueAsync(question)
            do! Assertions.Expect(page.GetByTestId("questions-entry")).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByTestId("questions-empty")).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByTestId("questions-detail")).ToHaveCountAsync(0)
            Assert.Empty(chat.Requests)
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T009"); Trait("Category", "Browser")>]
let ``persisted history survives reload and scope switching, updates lifecycle badges on removal and deletion, exports, and deletes only after confirmation`` (browserName: string) =
    let question = "O que são versos?"
    let answerText = "Os versos são recitados pelo rapaz no trem."
    Ui.withBrowser browserName (fun browser -> task {
        use chat = new FakeChatService(ChatScript.Reply (groundedReply answerText))
        use harness = TestHarness.Start(serveClient = true, summaryHandler = chat)
        do! Ui.withPage browser harness (fun page -> task {
            do! createProject page "Projeto US2 perguntas"
            do! importAndAssociate page "article-pt.pdf"
            // A second library PDF keeps the later export above the
            // at-least-one-PDF gate after the cited PDF is deleted.
            do! importAndAssociate page "partial.pdf"
            do! RetrievalIndexerAccess.waitForIdle harness.App

            // Local Ollama proceeds with no off-machine confirmation dialog.
            do! Ui.configureLocalOllama page

            do! openQuestions page
            do! Assertions.Expect(page.GetByTestId("questions-scope-project")).ToHaveAttributeAsync("aria-pressed", "true")
            do! ask page question
            let detail = page.GetByTestId("questions-detail")
            do! Assertions.Expect(detail).ToBeVisibleAsync()
            do! Assertions.Expect(detail).ToContainTextAsync(question)
            do! Assertions.Expect(detail).ToContainTextAsync(answerText)
            do! Assertions.Expect(page.GetByTestId("questions-entry")).ToHaveCountAsync(1)
            let citation = citationFor page "article-pt.pdf"
            let link = citation.GetByTestId("questions-citation-link")
            do! Assertions.Expect(link).ToBeVisibleAsync()
            do! Assertions.Expect(link).ToContainTextAsync("article-pt.pdf")
            let! href = link.GetAttributeAsync("href")
            let citedDocumentId, citedPage = documentIdAndPageOfHref href
            do! Assertions.Expect(link).ToContainTextAsync($"p. {citedPage}")
            Assert.Equal(1, chat.Requests.Length)

            // Scope switching: the project-scoped entry is not library history,
            // and switching back restores it with its clickable citation.
            do! click (page.GetByTestId("questions-scope-library"))
            do! Assertions.Expect(page.GetByTestId("questions-entry")).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByTestId("questions-empty")).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByTestId("questions-detail")).ToHaveCountAsync(0)
            do! click (page.GetByTestId("questions-scope-project"))
            do! Assertions.Expect(page.GetByTestId("questions-entry")).ToHaveCountAsync(1)
            do! Assertions.Expect(detail).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByTestId("questions-citation-link")).ToHaveAttributeAsync("href", href)

            // Reload persistence: the saved entry, its provenance and its
            // clickable citation survive a full page reload.
            let! _ = page.ReloadAsync()
            do! Ui.enterWorkspace page
            let row = page.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = "Projeto US2 perguntas"))
            do! Assertions.Expect(row).ToBeVisibleAsync()
            do! click (Ui.button row Texts.select)
            do! Assertions.Expect(row).ToHaveClassAsync("selected")
            do! openQuestions page
            do! Assertions.Expect(page.GetByTestId("questions-entry")).ToHaveCountAsync(1)
            do! Assertions.Expect(detail).ToBeVisibleAsync()
            do! Assertions.Expect(detail).ToContainTextAsync(question)
            do! Assertions.Expect(detail).ToContainTextAsync(answerText)
            do! Assertions.Expect(page.GetByTestId("questions-provenance")).ToContainTextAsync("Ollama (local)")
            do! Assertions.Expect(page.GetByTestId("questions-provenance")).ToContainTextAsync("127.0.0.1")
            do! Assertions.Expect(page.GetByTestId("questions-provenance")).ToContainTextAsync("qwen2.5:7b")
            do! Assertions.Expect(page.GetByTestId("questions-created")).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByTestId("questions-citation-link")).ToHaveAttributeAsync("href", href)

            // Removing the cited PDF from the project: the citation stays a
            // clickable link to the same page, now with the Portuguese
            // unassociated badge.
            do! unassociateFromProject page "article-pt.pdf"
            do! openQuestions page
            let unassociated = citationFor page "article-pt.pdf"
            do! Assertions.Expect(unassociated.GetByTestId("questions-citation-link")).ToBeVisibleAsync()
            do! Assertions.Expect(unassociated.GetByTestId("questions-citation-link")).ToHaveAttributeAsync("href", href)
            do! Assertions.Expect(unassociated.GetByTestId("questions-citation-status")).ToContainTextAsync(Texts.questionsCitationUnassociated)

            // Permanently deleting the cited PDF: the citation becomes
            // non-clickable preserved text with the snapshotted filename and
            // page plus the Portuguese deleted badge.
            do! deleteFromLibrary page "article-pt.pdf"
            do! openQuestions page
            let deleted = citationFor page "article-pt.pdf"
            do! Assertions.Expect(deleted.GetByTestId("questions-citation-text")).ToBeVisibleAsync()
            do! Assertions.Expect(deleted.GetByTestId("questions-citation-text")).ToContainTextAsync("article-pt.pdf")
            do! Assertions.Expect(deleted.GetByTestId("questions-citation-text")).ToContainTextAsync($"p. {citedPage}")
            do! Assertions.Expect(deleted.GetByTestId("questions-citation-status")).ToContainTextAsync(Texts.questionsCitationDeleted)
            do! Assertions.Expect(deleted.GetByTestId("questions-citation-link")).ToHaveCountAsync(0)
            do! Assertions.Expect(deleted.Locator("a")).ToHaveCountAsync(0)

            // Export: manifest.json "questions" and the identifier-based
            // Markdown file record the entry with document_deleted status,
            // while the surviving second PDF satisfies the export gate.
            do! goToLibrary page
            let downloadTask = page.WaitForDownloadAsync()
            do! click (button page Texts.exportLibrary)
            let! download = downloadTask
            Assert.Equal("lexscholar-library.zip", download.SuggestedFilename)
            let! failure = download.FailureAsync()
            Assert.Null(failure)
            let! path = download.PathAsync()
            use zip = ZipFile.OpenRead(path)
            let pdfEntries = zip.Entries |> Seq.filter (fun entry -> entry.FullName.StartsWith("pdf/")) |> Seq.toList
            Assert.Equal(1, pdfEntries.Length)
            Assert.DoesNotContain($"pdf/{citedDocumentId:D}.pdf", pdfEntries |> List.map _.FullName)
            let manifestEntry = zip.GetEntry("manifest.json")
            Assert.NotNull(manifestEntry)
            use manifestStream = manifestEntry.Open()
            use manifest = JsonDocument.Parse(manifestStream)
            let questions = manifest.RootElement.GetProperty("questions").EnumerateArray() |> Seq.toList
            Assert.Equal(1, questions.Length)
            let exported = questions.Head
            let entryId = exported.GetProperty("id").GetGuid()
            Assert.Equal("project", exported.GetProperty("scope").GetString())
            Assert.Equal(question, exported.GetProperty("question").GetString())
            Assert.Equal($"questions/{entryId:D}.md", exported.GetProperty("markdownPath").GetString())
            let exportedCitations = exported.GetProperty("points").[0].GetProperty("citations").EnumerateArray() |> Seq.toList
            Assert.Equal(1, exportedCitations.Length)
            let exportedCitation = exportedCitations.Head
            Assert.Equal(citedDocumentId, exportedCitation.GetProperty("documentId").GetGuid())
            Assert.Equal("article-pt.pdf", exportedCitation.GetProperty("originalFileName").GetString())
            Assert.Equal(citedPage, exportedCitation.GetProperty("pageNumber").GetInt32())
            Assert.Equal("document_deleted", exportedCitation.GetProperty("status").GetString())
            Assert.Equal(JsonValueKind.Null, exportedCitation.GetProperty("pdfPath").ValueKind)
            let markdownEntry = zip.GetEntry($"questions/{entryId:D}.md")
            Assert.NotNull(markdownEntry)
            use reader = new StreamReader(markdownEntry.Open())
            let markdown = reader.ReadToEnd()
            Assert.Contains(question, markdown)
            Assert.Contains(answerText, markdown)
            Assert.Contains("article-pt.pdf", markdown)
            Assert.Contains($"p. {citedPage}", markdown)
            Assert.Contains("[Documento excluído da biblioteca]", markdown)

            // Confirmed deletion: cancelling keeps the entry; confirming
            // Excluir permanentemente removes only it.
            do! openQuestions page
            do! Assertions.Expect(page.GetByTestId("questions-entry")).ToHaveCountAsync(1)
            do! click (page.GetByTestId("questions-delete"))
            do! Assertions.Expect(page.GetByTestId("questions-delete-confirm")).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByTestId("questions-delete-confirm")).ToContainTextAsync(Texts.questionsDeleteConfirm)
            do! click (page.GetByTestId("questions-delete-cancel"))
            do! Assertions.Expect(page.GetByTestId("questions-delete-confirm")).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByTestId("questions-entry")).ToHaveCountAsync(1)
            do! Assertions.Expect(detail).ToBeVisibleAsync()
            do! click (page.GetByTestId("questions-delete"))
            do! click (page.GetByTestId("questions-delete-confirm-action"))
            do! Assertions.Expect(page.GetByTestId("questions-entry")).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByTestId("questions-empty")).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByTestId("questions-detail")).ToHaveCountAsync(0)
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T009"); Trait("Category", "Browser")>]
let ``partial coverage from an image-only PDF is disclosed and provider removal cancels an in-flight question without saving it`` (browserName: string) =
    let question = "O que são versos?"
    let answerText = "Os versos são recitados pelo rapaz no trem."
    Ui.withBrowser browserName (fun browser -> task {
        use chat =
            new FakeChatService(fun number ->
                if number = 1 then ChatScript.Reply (groundedReply answerText)
                else ChatScript.Hold (groundedReply answerText))
        use harness = TestHarness.Start(serveClient = true, summaryHandler = chat)
        do! Ui.withPage browser harness (fun page -> task {
            do! createProject page "Projeto cobertura"
            do! importAndAssociate page "article-pt.pdf"
            do! importAndAssociate page "scanned.pdf"
            do! RetrievalIndexerAccess.waitForIdle harness.App
            do! Ui.configureLocalOllama page

            do! openQuestions page
            do! ask page question
            let detail = page.GetByTestId("questions-detail")
            do! Assertions.Expect(detail).ToBeVisibleAsync()
            do! Assertions.Expect(detail).ToContainTextAsync(answerText)
            do! Assertions.Expect(page.GetByTestId("questions-entry")).ToHaveCountAsync(1)
            // Partial coverage: the image-only scanned PDF contributes pages
            // without a text layer (no OCR) to the scope disclosure.
            do! Assertions.Expect(page.GetByTestId("questions-coverage")).ToContainTextAsync("página(s) sem camada de texto (sem OCR)")
            Assert.Equal(1, chat.Requests.Length)

            // A second question is held in flight by the fake service; the
            // Waiting handshake proves it reached the provider (no sleep).
            do! ask page question
            do! chat.Waiting
            do! Assertions.Expect(page.GetByTestId("questions-ask")).ToBeDisabledAsync()
            do! Assertions.Expect(page.GetByTestId("questions-ask")).ToContainTextAsync(Texts.questionsAsking)

            // Removing the provider while the question is in flight cancels
            // it cleanly at both handshake ends.
            do! click (page.Locator(".top-bar button.provider-toggle"))
            let panel = page.Locator(".provider-panel")
            do! Assertions.Expect(panel).ToBeVisibleAsync()
            do! click (Ui.button panel Texts.providerRemove)
            do! Assertions.Expect(panel).ToHaveCountAsync(0)
            do! chat.Cancelled

            // The in-flight question stops without saving a stale entry: the
            // ask control is usable again, the draft is preserved, and only
            // the first answered entry remains selected.
            do! Assertions.Expect(page.GetByTestId("questions-ask")).ToBeEnabledAsync()
            do! Assertions.Expect(page.GetByTestId("questions-ask")).ToContainTextAsync(Texts.questionsAsk)
            do! Assertions.Expect(page.GetByTestId("questions-question")).ToHaveValueAsync(question)
            do! Assertions.Expect(page.GetByTestId("questions-entry")).ToHaveCountAsync(1)
            do! Assertions.Expect(detail).ToBeVisibleAsync()
            do! Assertions.Expect(detail).ToContainTextAsync(answerText)
            Assert.Equal(2, chat.Requests.Length)
            chat.Release()
        })
    })
