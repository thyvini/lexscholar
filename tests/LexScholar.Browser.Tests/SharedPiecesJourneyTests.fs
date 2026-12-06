module LexScholar.Browser.Tests.SharedPiecesJourneyTests

open System
open System.IO
open System.Collections.Concurrent
open Microsoft.Playwright
open Xunit
open LexScholar.Client
open LexScholar.Server.Tests
open LexScholar.Browser.Tests.Ui

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T001"); Trait("Category", "Browser")>]
let ``fonts are served locally and fake sign-in shows the current account`` (browserName: string) =
    withBrowser browserName (fun browser -> task {
        use fake = new FakeOpenAi()
        use harness = TestHarness.Start(serveClient = true, summaryHandler = fake)
        do! withBaseContext browser harness.Client.BaseAddress (fun context -> task {
            let! page = context.NewPageAsync()
            let urls = ConcurrentBag<string>()
            page.Request.Add(fun request -> urls.Add(request.Url))
            let! _ = page.GotoAsync("/")
            do! Ui.enterWorkspace page
            do! Assertions.Expect(page.Locator("html")).ToHaveAttributeAsync("lang", "pt-BR")
            let! loaded = page.EvaluateAsync<bool>("async () => { await Promise.all([document.fonts.load('16px Inter'), document.fonts.load('16px \"Source Serif 4\"')]); return document.fonts.check('16px Inter') && document.fonts.check('16px \"Source Serif 4\"'); }")
            Assert.True(loaded)
            Assert.Contains(urls, fun url -> url.Contains("/fonts/inter/InterVariable.woff2"))
            Assert.Contains(urls, fun url -> url.Contains("/fonts/source-serif/SourceSerif4Variable.woff2"))
            Assert.All(urls, fun url -> Assert.Equal("127.0.0.1", Uri(url).Host))
            let projectInput = page.GetByLabel(Texts.projectName)
            do! projectInput.FillAsync("Alpha")
            do! Assertions.Expect(projectInput).ToHaveValueAsync("Alpha")
            do! click (button (page.Locator("body")) Texts.createProject)
            let project = page.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = "Alpha"))
            do! click (button project Texts.select)
            do! Assertions.Expect(project).ToHaveClassAsync("selected")
            do! click (button (page.Locator("body")) Texts.library)
            do! Assertions.Expect(page.GetByLabel(Texts.importPdf)).ToBeVisibleAsync()
            do! page.GetByLabel(Texts.importPdf).SetInputFilesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "valid.pdf"))
            do! Assertions.Expect(page.GetByText((Texts.imported "valid.pdf"))).ToBeVisibleAsync()
            let document = page.Locator("ul.documents li").Filter(LocatorFilterOptions(HasText = "valid.pdf"))
            do! click (button document Texts.addFocused)
            let associated = page.Locator("ul.project-documents li").Filter(LocatorFilterOptions(HasText = "valid.pdf"))
            do! click (button associated Texts.openDocument)
            do! signInWithChatGpt page harness fake
            do! click (button associated Texts.openDocument)
            do! Assertions.Expect(page.Locator(".chatgpt-account")).ToContainTextAsync(Texts.chatGptAccount "researcher@example.test")
        })
    })
