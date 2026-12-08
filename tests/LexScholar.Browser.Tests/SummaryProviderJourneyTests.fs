/// Real-browser Chromium and Firefox journeys for F013 in-app summary provider setup (T008).
module LexScholar.Browser.Tests.SummaryProviderJourneyTests

open System
open System.IO
open System.Text.Json
open System.Threading.Tasks
open Microsoft.Playwright
open Xunit
open LexScholar.Client
open LexScholar.Domain
open LexScholar.Infrastructure
open LexScholar.Server.Tests

let private button = Ui.button
let private click = Ui.click

let private openDocument (page: IPage) (fileName: string) = task {
    let row = page.Locator("ul.project-documents li").Filter(LocatorFilterOptions(HasText = fileName))
    do! click (button row Texts.openDocument)
    do! Assertions.Expect(page.GetByTestId("main").GetByRole(AriaRole.Heading, LocatorGetByRoleOptions(Name = fileName))).ToBeVisibleAsync()
}

let private uploadAndAddFocused (page: IPage) (fixtureName: string) = task {
    let input = page.GetByLabel(Texts.importPdf)
    do! Assertions.Expect(input).ToBeVisibleAsync()
    do! input.SetInputFilesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "summary", fixtureName))
    do! Assertions.Expect(page.GetByText(Texts.imported fixtureName, PageGetByTextOptions(Exact = true))).ToBeVisibleAsync()
    let libRow = page.Locator("ul.documents li").Filter(LocatorFilterOptions(HasText = fixtureName))
    do! click (button libRow Texts.addFocused)
    let docRow = page.Locator("ul.project-documents li").Filter(LocatorFilterOptions(HasText = fixtureName))
    do! Assertions.Expect(docRow).ToContainTextAsync(Texts.focusedSource)
}

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T008"); Trait("Category", "Browser")>]
let ``cloud preset setup, off-machine consent cadence, and secret hygiene work end-to-end`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        let secret = "gsk_SENTINEL_T008_NEVER_LEAK"
        use fake = new FakeChatService(fun number ->
            match number with
            | 1 -> ChatScript.Reply """{"points":[{"text":"Resumo Groq inicial","pages":[1]}]}"""
            | 2 -> ChatScript.Reply """{"points":[{"text":"Resumo do segundo PDF","pages":[1]}]}"""
            | _ -> ChatScript.Reply """{"points":[{"text":"Resumo regenerado Groq","pages":[1]}]}""")
        use harness = TestHarness.Start(serveClient = true, summaryHandler = fake)
        do! Ui.withBaseContext browser harness.Client.BaseAddress (fun context -> task {
            let! page = context.NewPageAsync()
            do! page.BringToFrontAsync()
            let! _ = page.GotoAsync("/")

            // (1) First-run onboarding has zero ChatGPT sign-in buttons or mentions
            do! Assertions.Expect(page.GetByRole(AriaRole.Heading, PageGetByRoleOptions(Name = Texts.welcome, Exact = true))).ToBeVisibleAsync()
            do! Assertions.Expect(page.Locator("button[data-oai-siwc-button]")).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByText("ChatGPT", PageGetByTextOptions(Exact = false))).ToHaveCountAsync(0)

            // Enter workspace -> top bar also has zero ChatGPT sign-in buttons
            do! click (button (page.Locator("body")) Texts.skipOnboarding)
            do! Assertions.Expect(page.Locator(".top-bar button.provider-toggle")).ToBeVisibleAsync()
            do! Assertions.Expect(page.Locator("button[data-oai-siwc-button]")).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByText("ChatGPT", PageGetByTextOptions(Exact = false))).ToHaveCountAsync(0)

            // Create project, import two readable PDFs, open the first
            do! page.GetByLabel(Texts.projectName).FillAsync("Pesquisa")
            do! click (button (page.Locator("body")) Texts.createProject)
            let projectRow = page.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = "Pesquisa"))
            do! click (button projectRow Texts.select)
            do! Assertions.Expect(projectRow).ToHaveClassAsync("selected")
            do! click (button (page.Locator("body")) Texts.library)
            do! uploadAndAddFocused page "article-en.pdf"
            do! uploadAndAddFocused page "article-pt.pdf"
            do! openDocument page "article-en.pdf"

            // Unconfigured summary card offers CTA that opens the provider setup panel
            let unconfigured = page.Locator(".summary-unconfigured")
            do! Assertions.Expect(unconfigured).ToContainTextAsync(Texts.summaryProviderNotConfigured)
            do! click (button unconfigured Texts.configureSummaryProvider)

            // (2) Configure Groq preset: verify default model pre-fill, edit model, paste API key, save
            let panel = page.Locator(".provider-panel")
            do! Assertions.Expect(panel).ToBeVisibleAsync()
            let! _ = panel.GetByLabel(Texts.providerLabel).SelectOptionAsync([| "groq" |])
            let modelInput = panel.GetByLabel(Texts.providerModelLabel)
            do! Assertions.Expect(modelInput).ToHaveValueAsync("qwen/qwen3.8-27b")
            do! modelInput.FillAsync("llama-3.3-70b-versatile")
            do! panel.GetByLabel(Texts.providerApiKeyLabel).FillAsync(secret)
            do! click (button panel Texts.providerSave)
            do! Assertions.Expect(panel).ToHaveCountAsync(0)
            do! Assertions.Expect(page.Locator(".provider-status")).ToContainTextAsync("Groq")
            do! Assertions.Expect(page.Locator(".provider-status")).ToContainTextAsync("llama-3.3-70b-versatile")
            Assert.Empty(fake.Requests)

            // Reload confirms persistence and zero API key leakage in DOM or browser storage
            let! _ = page.ReloadAsync()
            do! Assertions.Expect(page.Locator(".provider-status")).ToContainTextAsync("Groq")
            do! Assertions.Expect(page.Locator(".provider-status")).ToContainTextAsync("llama-3.3-70b-versatile")
            let! html = page.ContentAsync()
            Assert.DoesNotContain(secret, html)
            let! storageDump = page.EvaluateAsync<string>("() => JSON.stringify({ local: Object.entries(localStorage), session: Object.entries(sessionStorage) })")
            Assert.DoesNotContain(secret, storageDump)

            // Reopening panel never echoes the saved API key back
            do! click (page.Locator(".top-bar button.provider-toggle"))
            do! Assertions.Expect(panel).ToBeVisibleAsync()
            do! Assertions.Expect(panel.GetByLabel(Texts.providerApiKeyOptionalLabel)).ToHaveValueAsync("")
            do! click (button panel Texts.close)
            do! Assertions.Expect(panel).ToHaveCountAsync(0)

            // (3) Explicit off-machine consent names Groq / api.groq.com / model; Cancel sends nothing
            do! openDocument page "article-en.pdf"
            do! click (button (page.Locator("body")) Texts.summarize)
            let dialog = page.GetByRole(AriaRole.Alertdialog)
            do! Assertions.Expect(dialog).ToBeVisibleAsync()
            do! Assertions.Expect(dialog).ToContainTextAsync("Groq")
            do! Assertions.Expect(dialog).ToContainTextAsync("api.groq.com")
            do! Assertions.Expect(dialog).ToContainTextAsync("llama-3.3-70b-versatile")
            do! Assertions.Expect(dialog).ToContainTextAsync(Texts.providerConfirmPrivacyNote)
            do! click (button dialog Texts.cancel)
            do! Assertions.Expect(dialog).ToHaveCountAsync(0)
            Assert.Empty(fake.Requests)

            // Confirm sends the first document and records ordinary consent for (api.groq.com, llama-3.3-70b-versatile)
            do! click (button (page.Locator("body")) Texts.summarize)
            do! click (button (page.GetByRole(AriaRole.Alertdialog)) Texts.sendAndSummarize)
            do! Assertions.Expect(page.Locator(".summary-points")).ToContainTextAsync("Resumo Groq inicial")
            do! Assertions.Expect(page.Locator(".summary-context")).ToContainTextAsync("api.groq.com")
            do! Assertions.Expect(page.Locator(".summary-context")).ToContainTextAsync("llama-3.3-70b-versatile")
            Assert.Single(fake.Requests) |> ignore

            // Second document summarizes with the same (host, model) without re-prompting
            do! openDocument page "article-pt.pdf"
            do! click (button (page.Locator("body")) Texts.summarize)
            do! Assertions.Expect(page.GetByRole(AriaRole.Alertdialog)).ToHaveCountAsync(0)
            do! Assertions.Expect(page.Locator(".summary-points")).ToContainTextAsync("Resumo do segundo PDF")
            Assert.Equal(2, fake.Requests.Length)

            // Regeneration ALWAYS prompts fresh off-machine consent even after ordinary consent was remembered
            do! openDocument page "article-en.pdf"
            do! click (button (page.Locator("body")) Texts.regenerate)
            let regenDialog = page.GetByRole(AriaRole.Alertdialog)
            do! Assertions.Expect(regenDialog).ToBeVisibleAsync()
            do! Assertions.Expect(regenDialog).ToContainTextAsync("Groq")
            do! Assertions.Expect(regenDialog).ToContainTextAsync("api.groq.com")
            do! Assertions.Expect(regenDialog).ToContainTextAsync("llama-3.3-70b-versatile")
            do! click (button regenDialog Texts.sendAndSummarize)
            do! Assertions.Expect(page.Locator(".summary-points")).ToContainTextAsync("Resumo regenerado Groq")
            Assert.Equal(3, fake.Requests.Length)
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T008"); Trait("Category", "Browser")>]
let ``local Ollama skips off-machine consent and historical ChatGPT plan summaries stay visible`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        use fake = new FakeChatService(fun number ->
            match number with
            | 1 -> ChatScript.Reply """{"points":[{"text":"Resumo local Ollama","pages":[1]}]}"""
            | _ -> ChatScript.Reply """{"points":[{"text":"Resumo local regenerado","pages":[1]}]}""")
        use harness = TestHarness.Start(serveClient = true, summaryHandler = fake)
        do! Ui.withPage browser harness (fun page -> task {
            do! SummaryJourneyTests.arrange page

            // (5) Historical "ChatGPT plan" summary provenance stays visible even before configuring a new provider
            use! projects = harness.Client.GetAsync("/api/projects")
            let! projectBody = projects.Content.ReadAsStringAsync()
            use projectJson = JsonDocument.Parse(projectBody)
            let projectId = projectJson.RootElement.GetProperty("projects").[0].GetProperty("id").GetGuid()
            use! documents = harness.Client.GetAsync("/api/documents")
            let! documentBody = documents.Content.ReadAsStringAsync()
            use documentJson = JsonDocument.Parse(documentBody)
            let documentId = documentJson.RootElement.[0].GetProperty("id").GetGuid()
            let historical : StoredSummary =
                { DocumentId = documentId
                  Points = [ { Text = "Ponto histórico do ChatGPT preservado"; Pages = [ 1 ] } ]
                  PagesCovered = [ 1 ]
                  UnreadablePages = []
                  OmittedPoints = 0
                  GeneratedAt = DateTimeOffset(DateTime(2026, 4, 15, 10, 30, 0, DateTimeKind.Local))
                  ServiceHost = "ChatGPT plan"
                  Model = "gpt-5.4-mini" }
            SummaryRepository.save harness.Root { Project = projectId; Document = documentId } historical

            let! _ = page.ReloadAsync()
            do! openDocument page "article-en.pdf"
            do! Assertions.Expect(page.Locator(".summary-points")).ToContainTextAsync("Ponto histórico do ChatGPT preservado")
            let context = page.Locator("section.summary .summary-context")
            do! Assertions.Expect(context).ToContainTextAsync("ChatGPT plan")
            do! Assertions.Expect(context).ToContainTextAsync("gpt-5.4-mini")

            // Delete the historical summary so we can exercise fresh local Ollama summarization
            do! click (button (page.Locator("section.summary")) Texts.delete)
            do! click (button (page.GetByRole(AriaRole.Alertdialog)) Texts.delete)
            do! Assertions.Expect(page.Locator(".summary-unconfigured")).ToBeVisibleAsync()

            // (4) Local Ollama hides the API key input, saves without a key, and summarizes + regenerates with zero consent dialogs
            do! click (page.Locator(".top-bar button.provider-toggle"))
            let panel = page.Locator(".provider-panel")
            do! Assertions.Expect(panel).ToBeVisibleAsync()
            let! _ = panel.GetByLabel(Texts.providerLabel).SelectOptionAsync([| "ollama" |])
            do! Assertions.Expect(panel.GetByLabel(Texts.providerApiKeyLabel)).ToHaveCountAsync(0)
            do! Assertions.Expect(panel.GetByLabel(Texts.providerApiKeyOptionalLabel)).ToHaveCountAsync(0)
            do! Assertions.Expect(panel.GetByText(Texts.providerOllamaNoKey, LocatorGetByTextOptions(Exact = true))).ToBeVisibleAsync()
            do! click (button panel Texts.providerSave)
            do! Assertions.Expect(panel).ToHaveCountAsync(0)
            do! Assertions.Expect(page.Locator(".provider-status")).ToContainTextAsync("Ollama (local)")

            do! click (button (page.Locator("body")) Texts.summarize)
            do! Assertions.Expect(page.GetByRole(AriaRole.Alertdialog)).ToHaveCountAsync(0)
            do! Assertions.Expect(page.Locator(".summary-points")).ToContainTextAsync("Resumo local Ollama")
            do! Assertions.Expect(page.Locator(".summary-context")).ToContainTextAsync("127.0.0.1")
            do! Assertions.Expect(page.Locator(".summary-context")).ToContainTextAsync("qwen2.5:7b")

            do! click (button (page.Locator("body")) Texts.regenerate)
            do! Assertions.Expect(page.GetByRole(AriaRole.Alertdialog)).ToHaveCountAsync(0)
            do! Assertions.Expect(page.Locator(".summary-points")).ToContainTextAsync("Resumo local regenerado")
            Assert.Equal(2, fake.Requests.Length)
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T010"); Trait("Category", "Browser")>]
let ``live provider removal while regeneration is held cancels cleanly, removes disk config, preserves saved summary, and leaks no secrets`` (browserName: string) =
    Ui.withBrowser browserName (fun browser -> task {
        let secret = "sk-BROWSER-SENTINEL-T010-NEVER-LEAK"
        use fake = new FakeChatService(fun number ->
            match number with
            | 1 -> ChatScript.Reply """{"points":[{"text":"Resumo preservado antes da remoção","pages":[1]}]}"""
            | _ -> ChatScript.WaitUntilCancelled)
        use harness = TestHarness.Start(serveClient = true, summaryHandler = fake)
        do! Ui.withPage browser harness (fun page -> task {
            do! SummaryJourneyTests.arrange page

            // Configure Gemini with a sentinel key
            do! click (page.Locator(".top-bar button.provider-toggle"))
            let panel = page.Locator(".provider-panel")
            do! Assertions.Expect(panel).ToBeVisibleAsync()
            let! _ = panel.GetByLabel(Texts.providerLabel).SelectOptionAsync([| "gemini" |])
            do! panel.GetByLabel(Texts.providerApiKeyLabel).FillAsync(secret)
            do! click (button panel Texts.providerSave)
            do! Assertions.Expect(panel).ToHaveCountAsync(0)
            let providerFile = Path.Combine(harness.Root, "summary-provider.json")
            Assert.True(File.Exists providerFile)

            // Produce and persist an initial summary
            do! click (button (page.Locator("body")) Texts.summarize)
            do! click (button (page.GetByRole(AriaRole.Alertdialog)) Texts.sendAndSummarize)
            do! Assertions.Expect(page.Locator(".summary-points")).ToContainTextAsync("Resumo preservado antes da remoção")

            // Start regeneration and hold it in flight
            do! click (button (page.Locator("body")) Texts.regenerate)
            do! click (button (page.GetByRole(AriaRole.Alertdialog)) Texts.sendAndSummarize)
            do! fake.Waiting
            do! Assertions.Expect(page.GetByText(Texts.replacing, PageGetByTextOptions(Exact = false))).ToBeVisibleAsync()

            // Remove the configured provider while regeneration is active
            do! click (page.Locator(".top-bar button.provider-toggle"))
            do! Assertions.Expect(panel).ToBeVisibleAsync()
            do! click (button panel Texts.providerRemove)
            do! Assertions.Expect(panel).ToHaveCountAsync(0)
            do! fake.Cancelled

            // Disk credentials deleted, top-bar status cleared, regeneration fails with provider_changed, saved summary preserved
            Assert.False(File.Exists providerFile)
            do! Assertions.Expect(page.Locator(".provider-status")).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByText(FailureTexts.summaryCode "provider_changed", PageGetByTextOptions(Exact = false))).ToBeVisibleAsync()
            do! Assertions.Expect(page.Locator(".summary-points")).ToContainTextAsync("Resumo preservado antes da remoção")

            // Secret never leaked into DOM or browser storage
            let! html = page.ContentAsync()
            Assert.DoesNotContain(secret, html)
            let! storageDump = page.EvaluateAsync<string>("() => JSON.stringify({ local: Object.entries(localStorage), session: Object.entries(sessionStorage) })")
            Assert.DoesNotContain(secret, storageDump)
        })
    })
