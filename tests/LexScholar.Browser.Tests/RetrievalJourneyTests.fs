module LexScholar.Browser.Tests.RetrievalJourneyTests

open System
open System.IO
open System.Threading.Tasks
open Microsoft.Playwright
open Xunit
open LexScholar.Client
open LexScholar.Server.Tests

// Real-browser local retrieval journeys (F008 T007) against an isolated in-process
// host with the WebAssembly client. Only Playwright's auto-waiting assertions are
// used; there are no sleeps.

let private fixture name =
    Path.Combine(AppContext.BaseDirectory, "Fixtures", "summary", name)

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

let private importFile (page: IPage) (name: string) = task {
    let input = page.GetByLabel(Texts.importPdf)
    do! Assertions.Expect(input).ToBeVisibleAsync()
    do! input.SetInputFilesAsync(fixture name)
    do! Assertions.Expect(page.GetByText(Texts.imported name)).ToBeVisibleAsync() }

let private search (page: IPage) (query: string) = task {
    do! page.GetByTestId("retrieval-query").FillAsync(query)
    do! click (page.GetByTestId("retrieval-submit")) }

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T007"); Trait("Category", "Browser")>]
let ``search finds accented phrases across scopes, highlights snippets, jumps to physical pages, discloses scans and forgets deleted documents`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        use harness = TestHarness.Start(serveClient = true)
        do! Ui.withPage browser harness (fun page -> task {
            // Arrange: a Portuguese document associated with a project, plus a
            // partly scanned document so coverage has unreadable pages to report.
            do! createProject page "Pesquisa"
            do! click (button page Texts.library)
            do! importFile page "article-pt.pdf"
            do! click (Ui.button (page.Locator("ul.documents li").Filter(LocatorFilterOptions(HasText = "article-pt.pdf"))) Texts.addFocused)
            do! Assertions.Expect(page.Locator("ul.project-documents li").Filter(LocatorFilterOptions(HasText = "article-pt.pdf"))).ToBeVisibleAsync()
            do! importFile page "partial.pdf"

            // The search UI is a thin mode over the workspace.
            do! click (page.GetByTestId("retrieval-navigation"))
            do! Assertions.Expect(page.GetByTestId("retrieval-view")).ToBeVisibleAsync()

            // Diacritic-insensitive exact phrase within the current project.
            do! click (page.GetByTestId("retrieval-scope-project"))
            do! Assertions.Expect(page.GetByTestId("retrieval-scope-project")).ToHaveAttributeAsync("aria-pressed", "true")
            do! search page "\"conheço de vista\""
            let hits = page.GetByTestId("retrieval-hit")
            do! Assertions.Expect(hits.First).ToBeVisibleAsync()
            do! Assertions.Expect(hits.First.Locator(".retrieval-hit-file")).ToHaveTextAsync("article-pt.pdf")
            do! Assertions.Expect(hits.First.Locator("mark")).ToBeVisibleAsync()
            let link = hits.First.GetByTestId("retrieval-hit-link")
            let! href = link.GetAttributeAsync("href")
            Assert.Matches("""/api/documents/[0-9a-fA-F-]+/content#page=1$""", href)
            do! Assertions.Expect(hits.First.Locator(".retrieval-page-badge")).ToContainTextAsync("1")
            do! Assertions.Expect(link).ToHaveAttributeAsync("target", "_blank")
            do! Assertions.Expect(link).ToHaveAttributeAsync("rel", "noopener noreferrer")

            // The same document is reachable from the shared library scope.
            do! click (page.GetByTestId("retrieval-scope-library"))
            do! Assertions.Expect(page.GetByTestId("retrieval-scope-library")).ToHaveAttributeAsync("aria-pressed", "true")
            do! search page "\"conheço de vista\""
            do! Assertions.Expect(hits.First).ToBeVisibleAsync()

            // Explicit Portuguese image-only/no-OCR disclosure.
            let notice = page.GetByTestId("retrieval-no-ocr-notice")
            do! Assertions.Expect(notice).ToBeVisibleAsync()
            do! Assertions.Expect(notice).ToContainTextAsync("sem OCR")
            do! Assertions.Expect(notice).ToContainTextAsync("não podem ser pesquisadas")

            // Permanent library deletion removes the document from search results.
            do! click (button page Texts.library)
            do!
                page.GetByRole(AriaRole.Checkbox, PageGetByRoleOptions(Name = $"{Texts.deletionSelection}: article-pt.pdf", Exact = true)).CheckAsync()
            do! click (button page Texts.deleteSelection)
            do! click (button page Texts.deletionConfirm)
            do! Assertions.Expect(page.GetByText(Texts.deletionComplete, PageGetByTextOptions(Exact = true))).ToBeVisibleAsync()

            do! click (page.GetByTestId("retrieval-navigation"))
            do! click (page.GetByTestId("retrieval-scope-project"))
            do! search page "\"conheço de vista\""
            do! Assertions.Expect(page.GetByTestId("retrieval-empty")).ToBeVisibleAsync()
            do! Assertions.Expect(hits).ToHaveCountAsync(0)
        })
    })
