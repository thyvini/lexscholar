module LexScholar.Browser.Tests.LibraryJourneyTests

open System
open System.IO
open Microsoft.Playwright
open Xunit
open LexScholar.Server.Tests
open LexScholar.Client

// Real-browser library journeys (T033) against an isolated in-process host
// serving the WebAssembly client, with real fixtures from tests/Fixtures.
// Only Playwright's auto-waiting assertions are used; there are no sleeps.

let private fixture name = Path.Combine(AppContext.BaseDirectory, "Fixtures", name)

let private createProject (page: IPage) (name: string) = task {
    do! Ui.openProjectMenu page
    do! page.GetByLabel(Texts.projectName).FillAsync(name)
    do! Ui.click (Ui.button (page.Locator("body")) Texts.createProject)
    do! Ui.openProjectMenu page
    do! Assertions.Expect(page.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = name))).ToBeVisibleAsync() }

let private select (page: IPage) (name: string) = task {
    do! Ui.openProjectMenu page
    let row = page.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = name))
    do! Ui.click (Ui.button row Texts.select)
    do! Ui.click (Ui.button (page.Locator("body")) Texts.library) }

let private importFile (page: IPage) (name: string) = task {
    let input = page.GetByLabel(Texts.importPdf)
    do! input.SetInputFilesAsync(fixture name) }

let private libraryRows (page: IPage) = page.Locator("ul.documents li")
let private libraryRow (page: IPage) (name: string) = (libraryRows page).Filter(LocatorFilterOptions(HasText = name))
let private projectRows (page: IPage) = page.Locator("ul.project-documents li")
let private projectRow (page: IPage) (name: string) = (projectRows page).Filter(LocatorFilterOptions(HasText = name))

let private addToProject (page: IPage) (name: string) (role: string) = task {
    do! (libraryRow page name).GetByRole(AriaRole.Button, LocatorGetByRoleOptions(Name = (if role = Texts.focusedSource then "+ Principal" else "+ Referência"))).ClickAsync()
    do! Assertions.Expect(projectRow page name).ToContainTextAsync(role) }

/// Imports a fixture and waits for its success notice.
let private imported (page: IPage) (name: string) = task {
    do! importFile page name
    do! Assertions.Expect(page.GetByText((Texts.imported name))).ToBeVisibleAsync() }

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T033"); Trait("Task", "T002"); Trait("Task", "T009"); Trait("Category", "Browser")>]
let ``importing adds to the shared library, reuses identical bytes and explains rejections`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        use harness = TestHarness.Start(serveClient = true)
        do! Ui.withPage browser harness (fun page -> task {
            do! Ui.click (Ui.button (page.Locator("body")) Texts.library)
            do! Assertions.Expect(page.GetByText(Texts.emptyLibrary)).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByText(Texts.noProject)).ToBeVisibleAsync()
            do! imported page "valid.pdf"
            do! Assertions.Expect(libraryRows page).ToHaveCountAsync(1)
            do! Assertions.Expect(libraryRow page "valid.pdf").ToBeVisibleAsync()
            // Identical bytes under another name reuse the existing document.
            do! importFile page "valid-renamed.pdf"
            do! Assertions.Expect(page.GetByText((Texts.reused "valid.pdf"))).ToBeVisibleAsync()
            do! Assertions.Expect(libraryRows page).ToHaveCountAsync(1)
            do! importFile page "not-a-pdf.txt"
            do! Assertions.Expect(page.GetByRole(AriaRole.Alert)).ToHaveTextAsync("Esse arquivo não é um PDF. Escolha um arquivo PDF.")
            do! importFile page "distinct.pdf"
            do! Assertions.Expect(page.GetByText((Texts.imported "distinct.pdf"))).ToBeVisibleAsync()
            do! Assertions.Expect(libraryRows page).ToHaveCountAsync(2)
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T002"); Trait("Category", "Browser")>]
let ``workspace groups sources and opens the library in the main column`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        use harness = TestHarness.Start(serveClient = true)
        do! Ui.withPage browser harness (fun page -> task {
            do! Assertions.Expect(page.GetByTestId("main")).ToContainTextAsync(Texts.chooseDocument)
            let! columns = page.Locator(".workspace").EvaluateAsync<string>("element => getComputedStyle(element).gridTemplateColumns")
            Assert.Equal(3, columns.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length)
            do! Ui.click (Ui.button (page.Locator("body")) Texts.library)
            do! Assertions.Expect(page.Locator(".breadcrumb")).ToHaveTextAsync($"{Texts.breadcrumbSeparator}{Texts.library}")
            do! createProject page "Alpha"
            do! createProject page "Beta"
            do! select page "Alpha"
            do! Ui.click (Ui.button (page.Locator("body")) Texts.addDocuments)
            do! Assertions.Expect(page.GetByTestId("main").GetByLabel(Texts.importPdf)).ToBeVisibleAsync()
            do! imported page "valid.pdf"
            do! imported page "distinct.pdf"
            do! addToProject page "valid.pdf" Texts.focusedSource
            do! addToProject page "distinct.pdf" Texts.referenceSource
            let focused = Ui.listNamed page Texts.focusedSources
            let reference = Ui.listNamed page Texts.referenceSources
            do! Assertions.Expect(focused).ToContainTextAsync("valid.pdf")
            do! Assertions.Expect(focused).Not.ToContainTextAsync("distinct.pdf")
            do! Assertions.Expect(reference).ToContainTextAsync("distinct.pdf")
            do! Assertions.Expect(reference).Not.ToContainTextAsync("valid.pdf")
            do! Ui.openProjectMenu page
            do! Assertions.Expect(page.Locator(".project-count")).ToHaveTextAsync("2")
            do! Ui.click (page.GetByTestId("project-switcher-toggle"))
            do! Assertions.Expect(page.Locator(".document-column")).ToContainTextAsync(Texts.documentCount 2)
            do! Assertions.Expect(page.Locator("button[aria-label='Biblioteca'] .library-count")).ToHaveTextAsync("2")
            do! Ui.click (Ui.button (projectRow page "valid.pdf") Texts.openDocument)
            do! Assertions.Expect(page.GetByTestId("main").GetByRole(AriaRole.Heading, LocatorGetByRoleOptions(Name = "valid.pdf", Exact = true))).ToBeVisibleAsync()
            do! Assertions.Expect(page.Locator(".project-switcher-name")).ToHaveTextAsync("Alpha")
            do! Assertions.Expect(page.Locator(".breadcrumb")).ToContainTextAsync($"{Texts.breadcrumbSeparator}valid.pdf")
            do! Ui.click (Ui.button (page.Locator("body")) Texts.library)
            do! Assertions.Expect(page.GetByTestId("main").GetByLabel(Texts.importPdf)).ToBeVisibleAsync()
            do! Assertions.Expect(page.Locator(".project-switcher-name")).ToHaveTextAsync("Alpha")
            do! Assertions.Expect(page.Locator(".breadcrumb")).ToHaveTextAsync($"{Texts.breadcrumbSeparator}{Texts.library}")
            do! Assertions.Expect(page.Locator(".project-documents li.selected")).ToHaveCountAsync(0)
            // Inactive counts are intentionally deferred; only Alpha has a count.
            do! Ui.openProjectMenu page
            do! Assertions.Expect(page.Locator(".project-count")).ToHaveCountAsync(1)
        })
    })
