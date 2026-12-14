module LexScholar.Browser.Tests.NotebookJourneyTests

open System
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
