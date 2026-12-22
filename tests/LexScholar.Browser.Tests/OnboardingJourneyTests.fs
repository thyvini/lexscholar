module LexScholar.Browser.Tests.OnboardingJourneyTests

open System
open System.Threading.Tasks
open Microsoft.Playwright
open Xunit
open LexScholar.Client
open LexScholar.Server.Tests

let private withFirstRun (browser: IBrowser) (harness: TestHarness) (action: IPage -> Task) =
    Ui.withBaseContext browser harness.Client.BaseAddress (fun context -> task {
        let! page = context.NewPageAsync()
        let! _ = page.GotoAsync("/")
        do! Assertions.Expect(page.GetByRole(AriaRole.Heading, PageGetByRoleOptions(Name = Texts.welcome, Exact = true))).ToBeVisibleAsync()
        do! action page
    })

let private noMenus (page: IPage) = task {
    do! Assertions.Expect(page.Locator("aside")).ToHaveCountAsync(0)
    do! Assertions.Expect(page.GetByText(Texts.chooseDocument, PageGetByTextOptions(Exact = true))).ToHaveCountAsync(0)
}

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T014"); Trait("Task", "T006"); Trait("Category", "Browser")>]
let ``onboarding stays through project import provider setup and reload until finish`` browserName =
    Ui.withBrowser browserName (fun browser -> task {
        use fake = new FakeChatService(ChatScript.Reply """{"points":[]}""")
        use harness = TestHarness.Start(serveClient = true, summaryHandler = fake)
        do! withFirstRun browser harness (fun page -> task {
            do! noMenus page
            do! Assertions.Expect(page.GetByText("Boas-vindas ao LexScholar", PageGetByTextOptions(Exact = true))).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByText("Crie seu primeiro projeto", PageGetByTextOptions(Exact = true))).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByText("Importe seus PDFs", PageGetByTextOptions(Exact = true))).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByText(Texts.configureSummaryForSummaries, PageGetByTextOptions(Exact = true))).ToBeVisibleAsync()
            do! Assertions.Expect(page.Locator("button[data-oai-siwc-button]")).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByLabel(Texts.choosePdfs)).ToHaveCountAsync(1)
            do! page.GetByLabel(Texts.projectName).FillAsync("Dissertação")
            do! Ui.click (Ui.button (page.Locator("body")) Texts.createProject)
            do! Assertions.Expect(page.GetByText(Texts.projectCreated "Dissertação", PageGetByTextOptions(Exact = true))).ToBeVisibleAsync()
            do! noMenus page
            let! _ = page.ReloadAsync()
            do! Assertions.Expect(page.GetByRole(AriaRole.Heading, PageGetByRoleOptions(Name = Texts.welcome, Exact = true))).ToBeVisibleAsync()
            do! page.GetByLabel(Texts.choosePdfs).SetInputFilesAsync(IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "valid.pdf"))
            do! Assertions.Expect(page.GetByText(Texts.imported "valid.pdf", PageGetByTextOptions(Exact = true))).ToBeVisibleAsync()
            let setup = page.Locator(".onboarding-provider")
            let! _ = setup.GetByLabel(Texts.providerLabel).SelectOptionAsync([| "ollama" |])
            do! Ui.click (Ui.button setup Texts.providerSave)
            do! Assertions.Expect(page.GetByRole(AriaRole.Heading, PageGetByRoleOptions(Name = Texts.welcome, Exact = true))).ToBeVisibleAsync()
            do! Assertions.Expect(setup).ToContainTextAsync("Ollama (local)")
            do! noMenus page
            do! Ui.click (Ui.button (page.Locator("body")) Texts.finishOnboarding)
            do! Assertions.Expect(page.Locator("aside")).ToHaveCountAsync(2)
            let! _ = page.ReloadAsync()
            do! Assertions.Expect(page.Locator("aside")).ToHaveCountAsync(2)
            do! Assertions.Expect(page.GetByText(Texts.welcome, PageGetByTextOptions(Exact = true))).ToHaveCountAsync(0)
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T014"); Trait("Category", "Browser")>]
let ``onboarding can skip optional setup and finish with no project`` browserName =
    Ui.withBrowser browserName (fun browser -> task {
        use harness = TestHarness.Start(serveClient = true)
        do! withFirstRun browser harness (fun page -> task {
            do! noMenus page
            do! Ui.click (Ui.button (page.Locator("body")) Texts.skipOnboarding)
            do! Assertions.Expect(page.Locator("aside")).ToHaveCountAsync(2)
            let! _ = page.ReloadAsync()
            do! Assertions.Expect(page.Locator("aside")).ToHaveCountAsync(2)
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T014"); Trait("Category", "Browser")>]
let ``localhost onboarding canonicalizes origin, survives provider setup and bypasses existing workspaces`` browserName =
    Ui.withBrowser browserName (fun browser -> task {
        use fake = new FakeChatService(ChatScript.Reply """{"points":[]}""")
        use harness = TestHarness.Start(serveClient = true, summaryHandler = fake)
        let source = UriBuilder(harness.Client.BaseAddress)
        source.Host <- "localhost"
        do! Ui.withContext browser (fun context -> task {
            let! page = context.NewPageAsync()
            let! _ = page.GotoAsync("data:text/html,<html><body>Previous page</body></html>")
            let! _ = page.GotoAsync(source.Uri.ToString())
            do! Assertions.Expect(page.GetByRole(AriaRole.Heading, PageGetByRoleOptions(Name = Texts.welcome, Exact = true))).ToBeVisibleAsync()
            Assert.Equal("127.0.0.1", Uri(page.Url).Host)
            let! _ = page.GoBackAsync()
            do! Assertions.Expect(page.GetByText("Previous page", PageGetByTextOptions(Exact = true))).ToBeVisibleAsync()
            let! _ = page.GoForwardAsync()
            do! Assertions.Expect(page.GetByRole(AriaRole.Heading, PageGetByRoleOptions(Name = Texts.welcome, Exact = true))).ToBeVisibleAsync()
            do! page.GetByLabel(Texts.projectName).FillAsync("Pesquisa local")
            do! Ui.click (Ui.button (page.Locator("body")) Texts.createProject)
            do! Assertions.Expect(page.GetByText(Texts.projectCreated "Pesquisa local", PageGetByTextOptions(Exact = true))).ToBeVisibleAsync()
            let setup = page.Locator(".onboarding-provider")
            let! _ = setup.GetByLabel(Texts.providerLabel).SelectOptionAsync([| "ollama" |])
            do! Ui.click (Ui.button setup Texts.providerSave)
            do! Assertions.Expect(page.GetByRole(AriaRole.Heading, PageGetByRoleOptions(Name = Texts.welcome, Exact = true))).ToBeVisibleAsync()
            do! Assertions.Expect(setup).ToContainTextAsync("Ollama (local)")
            Assert.Equal("127.0.0.1", Uri(page.Url).Host)
            do! noMenus page
            let! _ = page.GotoAsync(source.Uri.ToString())
            do! Assertions.Expect(page.GetByText(Texts.projectCreated "Pesquisa local", PageGetByTextOptions(Exact = true))).ToBeVisibleAsync()
            do! noMenus page
            do! Ui.click (Ui.button (page.Locator("body")) Texts.finishOnboarding)
            do! Assertions.Expect(page.Locator("aside")).ToHaveCountAsync(2)
            let! _ = page.GotoAsync(source.Uri.ToString())
            do! Assertions.Expect(page.Locator(".workspace[data-ready='True']")).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByText(Texts.welcome, PageGetByTextOptions(Exact = true))).ToHaveCountAsync(0)
            let! _ = page.GoBackAsync()
            do! Assertions.Expect(page.Locator("aside")).ToHaveCountAsync(2)
            do! Assertions.Expect(page.GetByText(Texts.welcome, PageGetByTextOptions(Exact = true))).ToHaveCountAsync(0)
        })
        // A fresh browser context has no onboarding marker, but the workspace already has a project.
        do! Ui.withContext browser (fun context -> task {
            let! another = context.NewPageAsync()
            let! _ = another.GotoAsync(source.Uri.ToString())
            do! Assertions.Expect(another.Locator(".workspace[data-ready='True']")).ToBeVisibleAsync()
            do! Assertions.Expect(another.GetByText(Texts.welcome, PageGetByTextOptions(Exact = true))).ToHaveCountAsync(0)
            do! Ui.openProjectMenu another
            do! Assertions.Expect(another.Locator("ul.projects li")).ToContainTextAsync("Pesquisa local")
            Assert.Equal("127.0.0.1", Uri(another.Url).Host)
        })
    })
