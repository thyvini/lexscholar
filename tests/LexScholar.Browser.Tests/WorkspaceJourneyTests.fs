module LexScholar.Browser.Tests.WorkspaceJourneyTests

open System
open System.Text.Json
open System.Threading.Tasks
open Microsoft.Playwright
open Xunit
open LexScholar.Client
open LexScholar.Server.Tests
open LexScholar.Browser.Tests.Ui

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T022"); Trait("Category", "Browser")>]
let ``account disclosure floats without moving the workspace and retains keyboard sign out`` (browserName: string) =
    withBrowser browserName (fun browser -> task {
        use fake = new FakeOpenAi(ResponsesScript.Completed """{"points":[]}""")
        use harness = TestHarness.Start(serveClient = true, summaryHandler = fake)
        do! withPage browser harness (fun page -> task {
            do! SummaryJourneyTests.arrange page
            do! signInWithChatGpt page harness fake
            let header = page.Locator(".top-bar")
            let details = header.Locator("details")
            let account = details.Locator("summary")
            let signOut = button details Texts.signOut
            do! Assertions.Expect(account).ToHaveAccessibleNameAsync(Texts.account)
            for width in [ 1440; 1000 ] do
                do! page.SetViewportSizeAsync(width, 900)
                do! Assertions.Expect(signOut).ToBeHiddenAsync()
                let! before = header.BoundingBoxAsync()
                let! mainBefore = page.GetByTestId("main").BoundingBoxAsync()
                do! click account
                do! Assertions.Expect(signOut).ToBeVisibleAsync()
                let! after = header.BoundingBoxAsync()
                let! mainAfter = page.GetByTestId("main").BoundingBoxAsync()
                Assert.True(abs (before.Height - after.Height) < 1.0f, "Opening Conta must not expand the top bar")
                Assert.Equal(mainBefore.Y, mainAfter.Y)
                Assert.Equal(mainBefore.Height, mainAfter.Height)
                let panel = details.Locator(".account-panel")
                do! Assertions.Expect(panel).ToHaveCSSAsync("position", "absolute")
                do! Assertions.Expect(panel).ToHaveCSSAsync("background-color", "rgb(255, 255, 255)")
                do! Assertions.Expect(panel).ToHaveCSSAsync("border-top-width", "1px")
                let! panelBox = panel.BoundingBoxAsync()
                let! triggerBox = account.BoundingBoxAsync()
                Assert.True(panelBox.Y >= triggerBox.Y + triggerBox.Height)
                Assert.True(abs (panelBox.X + panelBox.Width - triggerBox.X - triggerBox.Width) < 1.0f)
                let! unobscured = signOut.EvaluateAsync<bool>("element => { const r = element.getBoundingClientRect(); return element.contains(document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2)); }")
                Assert.True(unobscured, "The floating sign-out control must be above workspace content")
                do! account.FocusAsync()
                do! page.Keyboard.PressAsync("Enter")
                do! Assertions.Expect(signOut).ToBeHiddenAsync()
                do! Assertions.Expect(account).ToBeFocusedAsync()
            do! page.Keyboard.PressAsync("Space")
            do! Assertions.Expect(signOut).ToBeVisibleAsync()
            do! page.Keyboard.PressAsync("Tab")
            do! Assertions.Expect(signOut).ToBeFocusedAsync()
            do! page.Keyboard.PressAsync("Enter")
            do! Assertions.Expect(details).ToHaveCountAsync(0)
            do! Assertions.Expect(header.Locator(".signed-in")).ToHaveCountAsync(0)
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T021"); Trait("Category", "Browser")>]
let ``unbroken project names keep the PDF control visible and keyboard reachable across widths`` (browserName: string) =
    withBrowser browserName (fun browser -> task {
        use harness = TestHarness.Start(serveClient = true)
        do! withPage browser harness (fun page -> task {
            do! SummaryJourneyTests.arrange page
            let name = String.replicate 120 "Projeto"
            do! page.GetByLabel(Texts.projectName).FillAsync(name)
            do! click (button (page.Locator("body")) Texts.createProject)
            let project = page.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = name))
            do! click (button project Texts.select)
            do! Assertions.Expect(project).ToHaveAttributeAsync("aria-current", "true")
            do! click (button (page.Locator("body")) Texts.library)
            do! click (button (page.Locator("ul.documents li")) Texts.addFocused)
            do! click (button (page.Locator("ul.project-documents li")) Texts.openDocument)
            let heading = page.GetByTestId("main").Locator(".document-heading")
            let pdf = link heading Texts.openPdf
            do! Assertions.Expect(heading.Locator("p")).ToContainTextAsync(name)
            for width in [ 1440; 1000; 900; 800; 1440 ] do
                do! page.SetViewportSizeAsync(width, 900)
                let! fits = heading.EvaluateAsync<bool>("""element => {
                    const pdf = element.querySelector('.open-pdf').getBoundingClientRect();
                    const heading = element.getBoundingClientRect();
                    const details = element.querySelector('p');
                    return pdf.left >= heading.left && pdf.right <= heading.right + 1
                        && pdf.right <= window.innerWidth && details.scrollWidth <= details.clientWidth + 1;
                }""")
                Assert.True(fits, $"PDF and complete project details must fit the heading at {width}px")
                do! pdf.FocusAsync()
                do! page.Keyboard.PressAsync("Tab")
                do! page.Keyboard.PressAsync("Shift+Tab")
                do! Assertions.Expect(pdf).ToBeFocusedAsync()
                do! Assertions.Expect(pdf).ToHaveCSSAsync("outline-style", "solid")
                do! Assertions.Expect(pdf).ToHaveAttributeAsync("target", "_blank")
                do! Assertions.Expect(pdf).ToHaveAttributeAsync("rel", "noopener")
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T021"); Trait("Task", "T017"); Trait("Task", "T003"); Trait("Task", "T007"); Trait("Category", "Browser")>]
let ``document heading sits above separate cards, uses interface typography and opens PDF in fresh tabs`` (browserName: string) =
    withBrowser browserName (fun browser -> task {
        let answer = """{"points":[{"text":"Range","pages":[1,2]},{"text":"Single","pages":[3]},{"text":"Separate","pages":[3,5]},{"text":"Last","pages":[12]}]}"""
        use fake = new FakeOpenAi(ResponsesScript.Completed answer)
        use harness = TestHarness.Start(serveClient = true, summaryHandler = fake)
        do! withPage browser harness (fun page -> task {
            do! SummaryJourneyTests.arrange page
            do! signInWithChatGpt page harness fake
            do! click (button (page.Locator("ul.project-documents li")) Texts.openDocument)
            let main = page.GetByTestId("main")
            let heading = main.Locator(".document-heading")
            do! Assertions.Expect(heading).ToBeVisibleAsync()
            // A surface around the whole document would swallow the intended separation.
            do! Assertions.Expect(heading.Locator("xpath=ancestor::*[contains(concat(' ', normalize-space(@class), ' '), ' card ')]")).ToHaveCountAsync(0)
            let request = main.Locator(".summary-request")
            do! Assertions.Expect(request).ToHaveCSSAsync("background-color", "rgb(255, 255, 255)")
            do! Assertions.Expect(request).ToHaveCSSAsync("border-top-width", "1px")
            let summarize = button request Texts.summarize
            do! Assertions.Expect(summarize).ToHaveCSSAsync("background-color", "rgb(14, 110, 128)")
            do! Assertions.Expect(summarize).ToHaveCSSAsync("color", "rgb(255, 255, 255)")
            let! headingBox = heading.BoundingBoxAsync()
            let! requestBox = request.BoundingBoxAsync()
            let! actionBox = summarize.BoundingBoxAsync()
            Assert.True(headingBox.Y + headingBox.Height < requestBox.Y)
            Assert.True(actionBox.X > requestBox.X + requestBox.Width / 2.0f)
            let! interfaceFont = main.EvaluateAsync<string>("element => getComputedStyle(element).fontFamily")
            let pdf = link main Texts.openPdf
            // The inline-flex link is blockified as a document-heading flex item.
            do! Assertions.Expect(pdf).ToHaveCSSAsync("display", "flex")
            do! Assertions.Expect(pdf).ToHaveCSSAsync("border-top-style", "solid")
            do! Assertions.Expect(pdf).ToHaveCSSAsync("border-top-width", "1px")
            do! Assertions.Expect(pdf).ToHaveCSSAsync("text-decoration-line", "none")
            do! Assertions.Expect(pdf).ToHaveCSSAsync("font-family", interfaceFont)
            do! Assertions.Expect(pdf.Locator("[aria-hidden=true]")).ToHaveCountAsync(1)
            do! pdf.HoverAsync()
            do! Assertions.Expect(pdf).ToHaveCSSAsync("color", "rgb(10, 85, 98)")
            do! pdf.FocusAsync()
            do! page.Keyboard.PressAsync("Tab")
            do! page.Keyboard.PressAsync("Shift+Tab")
            do! Assertions.Expect(pdf).ToBeFocusedAsync()
            do! Assertions.Expect(pdf).ToHaveCSSAsync("outline-style", "solid")

            do! click summarize
            do! click (button (page.GetByRole(AriaRole.Alertdialog)) Texts.sendAndSummarize)
            let summary = main.Locator("section.summary")
            do! Assertions.Expect(summary).ToContainTextAsync(Texts.summaryReady)
            do! Assertions.Expect(summary).ToHaveCSSAsync("background-color", "rgb(255, 255, 255)")
            do! Assertions.Expect(summary).ToHaveCSSAsync("border-top-width", "1px")
            do! Assertions.Expect(summary.Locator(".summary-label")).ToHaveCSSAsync("background-color", "rgb(255, 246, 229)")
            do! Assertions.Expect(summary.Locator(".summary-label")).ToHaveCSSAsync("color", "rgb(92, 59, 0)")
            let points = summary.Locator(".summary-points")
            do! Assertions.Expect(points).ToHaveCSSAsync("list-style-type", "none")
            do! Assertions.Expect(points).ToHaveCSSAsync("padding-left", "0px")
            do! Assertions.Expect(points.Locator("li").Nth(1)).ToHaveCSSAsync("margin-top", "24px")
            do! Assertions.Expect(points).ToHaveCSSAsync("font-family", interfaceFont)
            do! Assertions.Expect(points.Locator(".citation").First).ToHaveCSSAsync("font-family", interfaceFont)
            let! summaryBox = summary.BoundingBoxAsync()
            Assert.True(headingBox.Y + headingBox.Height < summaryBox.Y)

            use! response = harness.Client.GetAsync("/api/documents")
            let! body = response.Content.ReadAsStringAsync()
            use json = JsonDocument.Parse(body)
            let content = json.RootElement.[0].GetProperty("contentUrl").GetString()
            do! Assertions.Expect(points.Locator("li").Nth(2).GetByRole(AriaRole.Link)).ToHaveTextAsync([| "p. 3"; "p. 5" |])
            let opened = ResizeArray<IPage>()
            let requests = System.Collections.Concurrent.ConcurrentQueue<string>()
            for name, fragment in [ "p. 3", "#page=3"; "pp. 1–2", "#page=1"; "p. 12", "#page=12"; "p. 3", "#page=3"; Texts.openPdf, "" ] do
                let control = link main name |> fun links -> links.First
                do! Assertions.Expect(control).ToHaveAttributeAsync("href", content + fragment)
                do! Assertions.Expect(control).ToHaveAttributeAsync("target", "_blank")
                do! Assertions.Expect(control).ToHaveAttributeAsync("rel", "noopener")
                let requested = TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)
                let handler = EventHandler<IRequest>(fun _ req ->
                    if req.IsNavigationRequest && req.Url.Contains("/api/documents/") then
                        requests.Enqueue(req.Url)
                        requested.TrySetResult(req.Url) |> ignore)
                page.Context.Request.AddHandler(handler)
                let! popup = page.Context.RunAndWaitForPageAsync(fun () -> control.ClickAsync())
                let! url = requested.Task.WaitAsync(TimeSpan.FromSeconds(10.0))
                page.Context.Request.RemoveHandler(handler)
                Assert.Equal(Uri(harness.Client.BaseAddress, content).AbsoluteUri, url)
                Assert.DoesNotContain(popup, opened)
                opened.Add(popup)
                // Bundled browsers download PDFs; href retains the fragment if navigation aborts.
                do! Assertions.Expect(summary).ToContainTextAsync(Texts.generated)
                do! Assertions.Expect(summary.Locator(".summary-context")).ToContainTextAsync("ChatGPT plan")
                do! Assertions.Expect(points.Locator("li")).ToHaveCountAsync(4)
            for popup in opened do
                do! popup.CloseAsync()
            Assert.Equal(5, requests.Count)
            Assert.All(requests, fun url -> Assert.Equal(Uri(harness.Client.BaseAddress, content).AbsoluteUri, url))
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T026"); Trait("Category", "Browser")>]
let ``library remains actionable while project creation reloads`` (browserName: string) =
    withBrowser browserName (fun browser -> task {
        use harness = TestHarness.Start(serveClient = true)
        do! withPage browser harness (fun page -> task {
            do! SummaryJourneyTests.arrange page
            let arrived = TaskCompletionSource<unit>()
            let release = TaskCompletionSource<unit>()
            let holdProjects (route: IRoute) : Task = task {
                let! response = route.FetchAsync()
                arrived.SetResult()
                do! release.Task
                do! route.FulfillAsync(RouteFulfillOptions(Response = response))
            }
            use! _ = page.RouteAsync("**/api/projects", Func<IRoute, Task>(fun route ->
                if route.Request.Method = "GET" then holdProjects route else route.ContinueAsync()))
            do! page.GetByLabel(Texts.projectName).FillAsync("Beta")
            do! click (button (page.Locator("body")) Texts.createProject)
            do! arrived.Task
            let library = button (page.Locator("body")) Texts.library
            let! before = library.BoundingBoxAsync()
            do! page.Mouse.MoveAsync(before.X + before.Width / 2.0f, before.Y + before.Height / 2.0f)
            do! page.Mouse.DownAsync()
            release.SetResult()
            let beta = page.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = "Beta"))
            do! Assertions.Expect(button beta Texts.select).ToBeEnabledAsync()
            do! page.Mouse.UpAsync()
            do! Assertions.Expect(page.GetByTestId("main").GetByLabel(Texts.importPdf)).ToBeVisibleAsync()
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T026"); Trait("Category", "Browser")>]
let ``library and long project list remain keyboard accessible across widths`` (browserName: string) =
    withBrowser browserName (fun browser -> task {
        use harness = TestHarness.Start(serveClient = true)
        do! withPage browser harness (fun page -> task {
            do! SummaryJourneyTests.arrange page
            let sidebar = page.Locator(".project-column")
            for index in 1..10 do
                let name = sprintf "Project %02d" index
                do! page.GetByLabel(Texts.projectName).FillAsync(name)
                do! click (button sidebar Texts.createProject)
                let row = sidebar.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = name))
                do! Assertions.Expect(button row Texts.select).ToBeEnabledAsync()
            let last = sidebar.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = "Project 10"))
            let library = button sidebar Texts.library
            for width in [ 1440; 800 ] do
                do! page.SetViewportSizeAsync(width, 600)
                do! (button last Texts.select).ScrollIntoViewIfNeededAsync()
                do! (button last Texts.select).PressAsync("Enter")
                do! Assertions.Expect(last).ToHaveAttributeAsync("aria-current", "true")
                do! library.ScrollIntoViewIfNeededAsync()
                do! library.FocusAsync()
                do! Assertions.Expect(library).ToBeFocusedAsync()
                do! page.Keyboard.PressAsync("Enter")
                do! Assertions.Expect(page.GetByTestId("main").GetByLabel(Texts.importPdf)).ToBeVisibleAsync()
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T019"); Trait("Task", "T018"); Trait("Category", "Browser")>]
let ``item activation reveals guarded options, selection is tinted and focus stays distinct from selection`` (browserName: string) =
    withBrowser browserName (fun browser -> task {
        use harness = TestHarness.Start(serveClient = true)
        do! withPage browser harness (fun page -> task {
            do! Assertions.Expect(page.Locator(".selected")).ToHaveCountAsync(0)
            do! SummaryJourneyTests.arrange page
            let alpha = page.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = "Alpha"))
            do! Assertions.Expect(alpha).ToHaveAttributeAsync("aria-current", "true")
            do! Assertions.Expect(alpha).ToHaveCSSAsync("background-color", "rgb(229, 241, 242)")
            do! Assertions.Expect(alpha).ToHaveCSSAsync("outline-style", "none")
            do! Assertions.Expect(alpha).ToHaveCSSAsync("border-right-width", "0px")
            // These are frame dividers, not selection borders.
            do! Assertions.Expect(page.Locator(".project-column")).ToHaveCSSAsync("border-right-width", "1px")
            do! Assertions.Expect(page.Locator(".document-column")).ToHaveCSSAsync("border-right-width", "1px")

            let source = page.Locator("ul.project-documents li").Filter(LocatorFilterOptions(HasText = "article-en.pdf"))
            let openSource = button source Texts.openDocument
            do! Assertions.Expect(openSource).ToHaveAttributeAsync("aria-current", "true")
            do! Assertions.Expect(source).ToHaveCSSAsync("outline-style", "solid")
            do! click (button (page.Locator("body")) Texts.library)
            do! Assertions.Expect(source).Not.ToHaveClassAsync("selected")
            do! Assertions.Expect(source).ToHaveCSSAsync("outline-style", "none")
            do! Assertions.Expect(openSource).ToHaveAttributeAsync("aria-current", "false")
            do! Assertions.Expect(button source Texts.remove).ToHaveCountAsync(0)
            do! openSource.FocusAsync()
            do! page.Keyboard.PressAsync("Shift+Tab")
            do! page.Keyboard.PressAsync("Tab")
            do! Assertions.Expect(openSource).ToBeFocusedAsync()
            do! Assertions.Expect(openSource).ToHaveCSSAsync("outline-style", "solid")
            do! openSource.PressAsync("Enter")
            do! Assertions.Expect(source).ToHaveClassAsync("selected")
            do! Assertions.Expect(openSource).ToHaveAttributeAsync("aria-current", "true")
            do! Assertions.Expect(page.GetByTestId("main").GetByRole(AriaRole.Heading, LocatorGetByRoleOptions(Name = "article-en.pdf", Exact = true))).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByRole(AriaRole.Heading, PageGetByRoleOptions(Name = Texts.requestSummary, Exact = true))).ToBeVisibleAsync()

            // Repeated activation reveals guarded source options; single activation does not.
            do! Assertions.Expect(source.GetByRole(AriaRole.Button, LocatorGetByRoleOptions(Name = Texts.openDocument, Exact = true))).ToHaveCountAsync(0)
            do! Assertions.Expect(button source Texts.remove).ToHaveCountAsync(0)
            do! openSource.FocusAsync()
            do! page.Keyboard.PressAsync("Enter")
            do! Assertions.Expect(openSource).ToBeFocusedAsync()
            do! Assertions.Expect(openSource).ToHaveAttributeAsync("aria-expanded", "true")
            do! Assertions.Expect(button source Texts.makeReference).ToBeVisibleAsync()
            do! click (button source Texts.makeReference)
            do! Assertions.Expect(listNamed page Texts.referenceSources).ToContainTextAsync("article-en.pdf")
            do! Assertions.Expect(link (page.GetByTestId("main")) Texts.openPdf).ToBeVisibleAsync()

            // Project selection switches tint and sources without stealing keyboard focus outline.
            do! page.GetByLabel(Texts.projectName).FillAsync("Beta")
            do! click (button (page.Locator("body")) Texts.createProject)
            let beta = page.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = "Beta"))
            let selectBeta = button beta Texts.select
            do! selectBeta.FocusAsync()
            do! page.Keyboard.PressAsync("Shift+Tab")
            do! page.Keyboard.PressAsync("Tab")
            do! Assertions.Expect(selectBeta).ToBeFocusedAsync()
            do! Assertions.Expect(selectBeta).ToHaveCSSAsync("outline-style", "solid")
            do! selectBeta.PressAsync("Enter")
            do! Assertions.Expect(beta).ToHaveAttributeAsync("aria-current", "true")
            do! Assertions.Expect(alpha).ToHaveAttributeAsync("aria-current", "false")
            do! Assertions.Expect(alpha).ToHaveCSSAsync("outline-style", "none")
            do! Assertions.Expect(page.Locator("ul.project-documents li")).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByTestId("main").GetByRole(AriaRole.Heading, LocatorGetByRoleOptions(Name = "article-en.pdf", Exact = true))).ToHaveCountAsync(0)

            do! click (button alpha Texts.select)
            do! Assertions.Expect(listNamed page Texts.referenceSources).ToContainTextAsync("article-en.pdf")
            do! Assertions.Expect(page.Locator("ul.project-documents li.selected")).ToHaveCountAsync(0)
            let alphaName = alpha.GetByRole(AriaRole.Button, LocatorGetByRoleOptions(Name = "Alpha", Exact = true))
            do! alphaName.FocusAsync()
            do! page.Keyboard.PressAsync("Space")
            do! Assertions.Expect(alphaName).ToBeFocusedAsync()
            do! Assertions.Expect(alphaName).ToHaveAttributeAsync("aria-expanded", "true")
            do! Assertions.Expect(button alpha Texts.refresh).ToBeVisibleAsync()

            do! openSource.PressAsync("Enter")
            do! openSource.PressAsync("Enter")
            do! click (button source Texts.remove)
            do! Assertions.Expect(source).ToHaveCountAsync(0)
            do! click (button (page.Locator("body")) Texts.library)
            do! Assertions.Expect(page.Locator("ul.documents")).ToContainTextAsync("article-en.pdf")
        })
    })
