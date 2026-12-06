module LexScholar.Browser.Tests.SummaryJourneyTests

open LexScholar.Client
open System
open System.IO
open Microsoft.Playwright
open Xunit
open LexScholar.Server.Tests

// Real-browser summary journeys (F003 T004) against an isolated in-process host
// serving the client, with FakeOpenAi standing in for the ChatGPT plan endpoint.
// Only Playwright's auto-waiting assertions are used; there are no sleeps.

let private button = Ui.button

let private click (control: ILocator) = task {
    do! Assertions.Expect(control).ToBeVisibleAsync()
    do! control.ClickAsync() }

let private answer = """{"points":[{"text":"<b>Main</b> idea","pages":[1,2]},{"text":"Second idea","pages":[3]}]}"""

/// Opens article-en.pdf as a project document of an active project.
let arrange (page: IPage) = task {
    let projectInput = page.GetByLabel(LexScholar.Client.Texts.projectName)
    do! projectInput.FillAsync("Alpha")
    do! Assertions.Expect(projectInput).ToHaveValueAsync("Alpha")
    do! click (button (page.Locator("body")) LexScholar.Client.Texts.createProject)
    let row = page.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = "Alpha"))
    do! click (button row LexScholar.Client.Texts.select)
    do! Assertions.Expect(row).ToHaveClassAsync("selected")
    do! click (button (page.Locator("body")) LexScholar.Client.Texts.library)
    let input = page.GetByLabel(Texts.importPdf)
    do! Assertions.Expect(input).ToBeVisibleAsync()
    do! input.SetInputFilesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "summary", "article-en.pdf"))
    do! Assertions.Expect(page.GetByText((Texts.imported "article-en.pdf"))).ToBeVisibleAsync()
    do! click (button (page.Locator("ul.documents li").Filter(LocatorFilterOptions(HasText = "article-en.pdf"))) Texts.addFocused)
    let documentRow = page.Locator("ul.project-documents li").Filter(LocatorFilterOptions(HasText = "article-en.pdf"))
    do! Assertions.Expect(documentRow).ToContainTextAsync(Texts.focusedSource)
    do! click (button documentRow Texts.openDocument)
    do! Assertions.Expect(page.GetByTestId("main").GetByRole(AriaRole.Heading, LocatorGetByRoleOptions(Name = "article-en.pdf"))).ToBeVisibleAsync() }

let private panel (page: IPage) = page.Locator("section.summary")

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T007"); Trait("Task", "T011"); Trait("Category", "Browser")>]
let ``historical configured service summary retains its recorded provenance`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        use fake = new FakeOpenAi(ResponsesScript.Completed answer)
        use harness = TestHarness.Start(serveClient = true, summaryHandler = fake)
        do! Ui.withPage browser harness (fun page -> task {
            do! arrange page
            do! Ui.signInWithChatGpt page harness fake
            use! projects = harness.Client.GetAsync("/api/projects")
            let! projectBody = projects.Content.ReadAsStringAsync()
            use projectJson = System.Text.Json.JsonDocument.Parse(projectBody)
            let project = projectJson.RootElement.GetProperty("projects").[0].GetProperty("id").GetGuid()
            use! documents = harness.Client.GetAsync("/api/documents")
            let! documentBody = documents.Content.ReadAsStringAsync()
            use documentJson = System.Text.Json.JsonDocument.Parse(documentBody)
            let document = documentJson.RootElement.[0].GetProperty("id").GetGuid()
            let generatedAt = DateTimeOffset(DateTime(2026, 11, 14, 18, 54, 0, DateTimeKind.Local))
            let key: LexScholar.Domain.SummaryKey = { Project = project; Document = document }
            let summary: LexScholar.Domain.StoredSummary =
                { DocumentId = document; Points = [ { Text = "Historical point"; Pages = [ 1 ] } ]
                  PagesCovered = [ 1; 2 ]; UnreadablePages = [ 2 ]; OmittedPoints = 1
                  GeneratedAt = generatedAt; ServiceHost = "archive.example.test:8080"; Model = "historic-model" }
            LexScholar.Infrastructure.SummaryRepository.save harness.Root key summary
            let! _ = page.ReloadAsync()
            do! click (button (page.Locator("ul.project-documents li").Filter(LocatorFilterOptions(HasText = "article-en.pdf"))) Texts.openDocument)
            let context = (panel page).Locator(".summary-context")
            do! Assertions.Expect(context).ToContainTextAsync("archive.example.test:8080")
            do! Assertions.Expect(context).ToContainTextAsync("historic-model")
            do! Assertions.Expect(context).ToContainTextAsync("14/11/2026 18:54")
            do! Assertions.Expect(context).ToContainTextAsync("pp. 1–2")
            do! Assertions.Expect(context).ToContainTextAsync("Sem texto")
            do! Assertions.Expect(context).ToContainTextAsync("1 ponto gerado")
            do! Assertions.Expect(page.Locator(".summary-using-plan")).ToHaveCountAsync(0)
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T004"); Trait("Task", "T007"); Trait("Category", "Browser")>]
let ``a requested summary is labelled as generated, shows its context and plain-text points, and can be dismissed`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        use fake = new FakeOpenAi(ResponsesScript.Completed answer)
        use harness = TestHarness.Start(serveClient = true, summaryHandler = fake)
        do! Ui.withPage browser harness (fun page -> task {
            do! arrange page
            do! Ui.signInWithChatGpt page harness fake
            do! click (button (page.Locator("ul.project-documents li").Filter(LocatorFilterOptions(HasText = "article-en.pdf"))) Texts.openDocument)
            do! click (page.GetByRole(AriaRole.Button, PageGetByRoleOptions(Name = LexScholar.Client.Texts.summarize, Exact = true)))
            do! click (button (page.GetByRole(AriaRole.Alertdialog)) Texts.sendAndSummarize)
            do! Assertions.Expect(panel page).ToContainTextAsync(Texts.summaryReady)
            do! Assertions.Expect(panel page).ToContainTextAsync(Texts.generated)
            let context = panel page |> fun p -> p.Locator(".summary-context")
            do! Assertions.Expect(context).ToContainTextAsync("article-en.pdf")
            do! Assertions.Expect(context).ToContainTextAsync("ChatGPT plan")
            do! Assertions.Expect(context).ToContainTextAsync("gpt-")
            do! Assertions.Expect(context).ToContainTextAsync("pp. 1–12")
            let points = (panel page).Locator("ul.summary-points li")
            do! Assertions.Expect(points).ToHaveCountAsync(2)
            // Generated text is plain text: markup in a point is shown literally.
            do! Assertions.Expect(points.First.Locator(".point-text")).ToHaveTextAsync("<b>Main</b> idea")
            do! Assertions.Expect(points.First.Locator("b")).ToHaveCountAsync(0)
            do! Assertions.Expect(points.First.GetByRole(AriaRole.Link)).ToHaveTextAsync("pp. 1–2")
            do! click (button (panel page) LexScholar.Client.Texts.delete)
            do! click (button (page.GetByRole(AriaRole.Alertdialog)) LexScholar.Client.Texts.delete)
            do! Assertions.Expect(panel page).ToHaveCountAsync(0)
            // Dismissing changes nothing about the document or its association.
            do! Assertions.Expect(page.Locator("ul.project-documents li")).ToHaveCountAsync(1)
            do! Assertions.Expect(page.Locator("ul.project-documents li")).ToContainTextAsync(Texts.focusedSource)
            do! Assertions.Expect(page.GetByTestId("main").GetByRole(AriaRole.Heading, LocatorGetByRoleOptions(Name = "article-en.pdf"))).ToBeVisibleAsync()
        })
    })
