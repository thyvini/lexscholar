/// Journeys for background summaries (F004): leaving a document or project neither stops the work nor loses its result.
/// Only Playwright's auto-waiting assertions and the fake's handshakes are used; there are no sleeps.
module LexScholar.Browser.Tests.BackgroundSummaryJourneyTests
open LexScholar.Client

open System
open System.IO
open System.Threading.Tasks
open Microsoft.Playwright
open Xunit
open LexScholar.Server.Tests

let private button = Ui.button

let private click (control: ILocator) = task {
    do! Assertions.Expect(control).ToBeVisibleAsync()
    do! control.ClickAsync() }

let private answer = """{"points":[{"text":"Main idea","pages":[1,2]}]}"""

let private projectRow (page: IPage) (name: string) = page.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = name))

let private selectProject (page: IPage) (name: string) = task {
    let row = projectRow page name
    do! click (button row LexScholar.Client.Texts.select)
    do! Assertions.Expect(row).ToHaveClassAsync("selected") }

let private createProject (page: IPage) (name: string) = task {
    let projectInput = page.GetByLabel(LexScholar.Client.Texts.projectName)
    do! projectInput.FillAsync(name)
    do! Assertions.Expect(projectInput).ToHaveValueAsync(name)
    do! click (button (page.Locator("body")) LexScholar.Client.Texts.createProject)
    do! selectProject page name }

let private importAndAdd (page: IPage) (fileName: string) = task {
    do! click (button (page.Locator("body")) LexScholar.Client.Texts.library)
    let input = page.GetByLabel(Texts.importPdf)
    do! Assertions.Expect(input).ToBeVisibleAsync()
    do! input.SetInputFilesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "summary", fileName))
    do! Assertions.Expect(page.GetByText((Texts.imported fileName))).ToBeVisibleAsync()
    do! click (button (page.Locator("ul.documents li").Filter(LocatorFilterOptions(HasText = fileName))) Texts.addFocused)
    do! Assertions.Expect(page.Locator("ul.project-documents li").Filter(LocatorFilterOptions(HasText = fileName))).ToContainTextAsync(Texts.focusedSource) }

let private openDocument (page: IPage) (fileName: string) = task {
    let row = page.Locator("ul.project-documents li").Filter(LocatorFilterOptions(HasText = fileName))
    do! click (button row Texts.openDocument)
    do! Assertions.Expect(page.GetByTestId("main").Locator("iframe")).ToHaveCountAsync(0) }

let private documentRow (page: IPage) (fileName: string) = page.Locator("ul.project-documents li").Filter(LocatorFilterOptions(HasText = fileName))

let private summarizeButton (page: IPage) = page.GetByRole(AriaRole.Button, PageGetByRoleOptions(Name = LexScholar.Client.Texts.summarize, Exact = true))

let private panel (page: IPage) = page.Locator("section.summary")

let private expectCitation (page: IPage) = task {
    do! Assertions.Expect(panel page).ToContainTextAsync("Main idea")
    let citation = (panel page).GetByRole(AriaRole.Link, LocatorGetByRoleOptions(Name = "pp. 1–2", Exact = true))
    do! Assertions.Expect(citation).ToHaveAttributeAsync("href", Text.RegularExpressions.Regex("/content#page=1$"))
    do! Assertions.Expect(citation).ToHaveAttributeAsync("target", "_blank")
    do! click citation
    do! Assertions.Expect(panel page).ToContainTextAsync("Main idea") }

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T008"); Trait("Category", "Browser")>]
let ``deleting a finished summary requires confirmation and survives restart`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        use workspace = TemporaryWorkspace.Create()
        use fake = new FakeOpenAi(ResponsesScript.Completed answer)
        do!
            task {
                use harness = TestHarness.Start(serveClient = true, summaryHandler = fake, workspace = workspace)
                do! Ui.withPage browser harness (fun page -> task {
                    do! createProject page "Alpha"
                    do! importAndAdd page "article-en.pdf"
                    do! openDocument page "article-en.pdf"
                    do! Ui.signInWithChatGpt page harness fake
                    do! openDocument page "article-en.pdf"
                    do! click (summarizeButton page)
                    do! click (button (page.GetByRole(AriaRole.Alertdialog)) Texts.sendAndSummarize)
                    do! expectCitation page
                    do! click (button (panel page) LexScholar.Client.Texts.delete)
                    let dialog = page.GetByRole(AriaRole.Alertdialog)
                    do! Assertions.Expect(dialog).ToContainTextAsync(LexScholar.Client.Texts.confirmDelete)
                    do! Assertions.Expect(page.Locator(".summary-using-plan")).ToContainTextAsync(LexScholar.Client.Texts.usingPlan)
                    do! Assertions.Expect(page.Locator(".summary-using-plan").GetByRole(AriaRole.Link)).ToBeVisibleAsync()
                    do! click (button dialog LexScholar.Client.Texts.cancel)
                    do! Assertions.Expect(panel page).ToContainTextAsync("Main idea")
                    do! click (button (panel page) LexScholar.Client.Texts.delete)
                    do! click (button dialog LexScholar.Client.Texts.delete)
                    do! Assertions.Expect(summarizeButton page).ToBeVisibleAsync()
                })
            }
        use restarted = TestHarness.Start(serveClient = true, workspace = workspace)
        do! Ui.withPage browser restarted (fun page -> task {
            do! openDocument page "article-en.pdf"
            do! Assertions.Expect(summarizeButton page).ToBeVisibleAsync()
            do! Assertions.Expect(panel page).ToHaveCountAsync(0)
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T004"); Trait("Task", "T010"); Trait("Task", "T007"); Trait("Category", "Browser")>]
let ``returning to a running summary shows progress, updates markers live and displays the finished summary`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        use fake = new FakeOpenAi(ResponsesScript.Hold answer)
        use harness = TestHarness.Start(serveClient = true, summaryHandler = fake)
        do! Ui.withPage browser harness (fun page -> task {
            do! createProject page "Alpha"
            do! importAndAdd page "article-en.pdf"
            do! importAndAdd page "article-pt.pdf"
            do! openDocument page "article-en.pdf"
            do! Ui.signInWithChatGpt page harness fake
            do! openDocument page "article-en.pdf"
            do! click (summarizeButton page)
            do! click (button (page.GetByRole(AriaRole.Alertdialog)) Texts.sendAndSummarize)
            do! fake.Waiting.WaitAsync(TimeSpan.FromSeconds 30.)
            do! openDocument page "article-pt.pdf"
            // Viewing B: A's marker and the project's marker say running; B has none.
            do! Assertions.Expect(panel page).ToHaveCountAsync(0)
            do! Assertions.Expect((documentRow page "article-en.pdf").Locator(".summary-marker")).ToHaveTextAsync(LexScholar.Client.Texts.summaryRunning)
            do! Assertions.Expect((documentRow page "article-pt.pdf").Locator(".summary-marker")).ToHaveCountAsync(0)
            do! Assertions.Expect((projectRow page "Alpha").Locator(".summary-marker")).ToHaveTextAsync(LexScholar.Client.Texts.summaryRunning)
            do! openDocument page "article-en.pdf"
            // Back while it still runs: the running state, not the Summarize button.
            do! Assertions.Expect(page.GetByRole(AriaRole.Status).Filter(LocatorFilterOptions(HasText = "Gerando resumo"))).ToBeVisibleAsync()
            do! Assertions.Expect(button (page.GetByRole(AriaRole.Status).Filter(LocatorFilterOptions(HasText = "Gerando resumo"))) LexScholar.Client.Texts.stop).ToBeVisibleAsync()
            do! Assertions.Expect(summarizeButton page).ToHaveCountAsync(0)
            do! openDocument page "article-pt.pdf"
            fake.Release()
            // No reload, no click: polling updates both markers and displays the finished summary on return.
            do! Assertions.Expect((documentRow page "article-en.pdf").Locator(".summary-marker")).ToHaveTextAsync(LexScholar.Client.Texts.summaryReady)
            do! Assertions.Expect((projectRow page "Alpha").Locator(".summary-marker")).ToHaveTextAsync(LexScholar.Client.Texts.summaryReady)
            do! openDocument page "article-en.pdf"
            do! expectCitation page
            do! Assertions.Expect(page.GetByTestId("main").Locator("iframe")).ToHaveCountAsync(0)
            Assert.False(fake.Cancelled.IsCompleted)
            Assert.Equal(1, (fake.RequestsTo("api.openai.com", "/v1/responses")).Length)
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T008"); Trait("Task", "T007"); Trait("Category", "Browser")>]
let ``Stop clears a running summary, the held call is cancelled and she can ask again`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        use fake = new FakeOpenAi(fun call -> if call = 1 then ResponsesScript.Hold answer else ResponsesScript.Completed answer)
        use harness = TestHarness.Start(serveClient = true, summaryHandler = fake)
        do! Ui.withPage browser harness (fun page -> task {
            do! createProject page "Alpha"
            do! importAndAdd page "article-en.pdf"
            do! openDocument page "article-en.pdf"
            do! Ui.signInWithChatGpt page harness fake
            do! openDocument page "article-en.pdf"
            do! click (summarizeButton page)
            do! click (button (page.GetByRole(AriaRole.Alertdialog)) Texts.sendAndSummarize)
            do! fake.Waiting.WaitAsync(TimeSpan.FromSeconds 30.)
            do! click (button (page.GetByRole(AriaRole.Status).Filter(LocatorFilterOptions(HasText = "Gerando resumo"))) LexScholar.Client.Texts.stop)
            do! fake.Cancelled.WaitAsync(TimeSpan.FromSeconds 30.)
            do! Assertions.Expect(summarizeButton page).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByRole(AriaRole.Status).Filter(LocatorFilterOptions(HasText = "Gerando resumo"))).ToHaveCountAsync(0)
            Assert.Equal(1, (fake.RequestsTo("api.openai.com", "/v1/responses")).Length)
            do! click (summarizeButton page)
            do! expectCitation page
            Assert.Equal(2, (fake.RequestsTo("api.openai.com", "/v1/responses")).Length)
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T013"); Trait("Task", "T007"); Trait("Category", "Browser")>]
let ``dismissing while the ask is still in flight stops the job that the late POST creates`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        use fake = new FakeOpenAi(fun call -> if call = 1 then ResponsesScript.Hold answer else ResponsesScript.Completed answer)
        use harness = TestHarness.Start(serveClient = true, summaryHandler = fake)
        do! Ui.withPage browser harness (fun page -> task {
            do! createProject page "Alpha"
            do! importAndAdd page "article-en.pdf"
            do! openDocument page "article-en.pdf"
            do! Ui.signInWithChatGpt page harness fake
            do! openDocument page "article-en.pdf"
            do! click (summarizeButton page)
            do! Assertions.Expect(page.GetByRole(AriaRole.Alertdialog)).ToBeVisibleAsync()
            // Hold the POST in the browser: the DELETE reaches the server before any job exists, then the POST lands.
            let intercepted = TaskCompletionSource<IRoute>(TaskCreationOptions.RunContinuationsAsynchronously)
            let handler (route: IRoute) : Task =
                if route.Request.Method = "POST" then
                    intercepted.TrySetResult route |> ignore
                    Task.CompletedTask
                else route.ContinueAsync()
            use! _ = page.RouteAsync("**/summary", Func<IRoute, Task>(handler))
            let deleted = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            let secondDeleted = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            let deletes = ref 0
            page.Response.Add(fun response ->
                if response.Request.Method = "DELETE" then
                    deletes.Value <- deletes.Value + 1
                    (if deletes.Value = 1 then deleted else secondDeleted).TrySetResult() |> ignore)
            do! click (button (page.GetByRole(AriaRole.Alertdialog)) Texts.sendAndSummarize)
            let! route = intercepted.Task.WaitAsync(TimeSpan.FromSeconds 30.)
            do! click (button (page.GetByRole(AriaRole.Status).Filter(LocatorFilterOptions(HasText = "Gerando resumo"))) Texts.close)
            do! deleted.Task.WaitAsync(TimeSpan.FromSeconds 30.)
            Assert.Equal(0, (fake.RequestsTo("api.openai.com", "/v1/responses")).Length)
            do! route.ContinueAsync()
            // The POST creates the job after the first DELETE; the second DELETE stops it (whether or not its call reached the fake yet).
            do! secondDeleted.Task.WaitAsync(TimeSpan.FromSeconds 30.)
            do! Assertions.Expect(summarizeButton page).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByRole(AriaRole.Status).Filter(LocatorFilterOptions(HasText = "Gerando resumo"))).ToHaveCountAsync(0)
            // The server holds nothing: the status list read after the last DELETE has no marker for the document or the project.
            do! Assertions.Expect((documentRow page "article-en.pdf").Locator(".summary-marker")).ToHaveCountAsync(0)
            do! Assertions.Expect((projectRow page "Alpha").Locator(".summary-marker")).ToHaveCountAsync(0)
        })
    })
