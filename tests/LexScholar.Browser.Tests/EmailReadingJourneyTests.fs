/// Real-browser Chromium and Firefox journeys for F009 Email Readings US1 (T008):
/// Gmail send-only connect (client save + OAuth redirect + `/?email=` stripping),
/// cloud confirmation, accepted delivery in history, and the uncertain outcome
/// with its check-inbox-before-retrying disclosure and zero automatic retries.
/// Only Playwright auto-waiting assertions and the deterministic indexer-idle
/// handshake are used; there are no sleeps and no raw `LaunchAsync` (Ui.fs owns
/// browser launching).
module LexScholar.Browser.Tests.EmailReadingJourneyTests

open System
open System.IO
open System.Text.Json
open System.Threading.Tasks
open System.Web
open Microsoft.Playwright
open Xunit
open LexScholar.Client
open LexScholar.Domain
open LexScholar.Server.Tests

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

let private openEmailReadings (page: IPage) = task {
    do! click (page.GetByTestId("email-readings-open"))
    do! Assertions.Expect(page.GetByTestId("email-readings-view")).ToBeVisibleAsync() }

/// Intercepts the Google consent screen as a granting researcher: asserts the
/// send-only scope and PKCE, then redirects to the loopback callback with a code.
let private grantConsent (page: IPage) (harness: TestHarness) = task {
    let! _ = page.RouteAsync("https://accounts.google.com/**", Func<IRoute, Task>(fun (route: IRoute) -> (task {
        let query = HttpUtility.ParseQueryString(Uri(route.Request.Url).Query)
        Assert.Equal(GmailSendScope.value, query["scope"])
        Assert.Equal("S256", query["code_challenge_method"])
        let redirectUri = query["redirect_uri"]
        Assert.StartsWith($"http://127.0.0.1:{harness.Client.BaseAddress.Port}/api/email/callback", redirectUri)
        let state = query["state"]
        Assert.False(String.IsNullOrWhiteSpace state)
        let callbackUrl = $"{redirectUri}?state={Uri.EscapeDataString state}&code=email-auth-code-t008"
        let html = $"<!doctype html><html><body><script>window.location.replace({JsonSerializer.Serialize callbackUrl});</script></body></html>"
        do! route.FulfillAsync(RouteFulfillOptions(Status = 200, ContentType = "text/html", Body = html))
    } :> Task)))
    return () }

let private connectGmailSendOnly (page: IPage) (clientSecret: string) = task {
    let view = page.GetByTestId("email-readings-view")
    do! Assertions.Expect(view).ToContainTextAsync(Texts.emailReadingScopeSendOnly)
    do! Assertions.Expect(view).ToContainTextAsync(Texts.emailReadingScopeSeparate)
    do! Assertions.Expect(view).ToContainTextAsync(Texts.emailReadingScopeRevocationCaveat)
    do! view.GetByLabel(Texts.emailReadingClientIdLabel).FillAsync("email-client-t008.apps.googleusercontent.com")
    do! view.GetByLabel(Texts.emailReadingClientSecretLabel).FillAsync(clientSecret)
    do! view.GetByLabel(Texts.emailReadingRecipientLabel).FillAsync("destinatario@exemplo.org")
    do! click (page.GetByTestId("email-client-save"))
    do! Assertions.Expect(view).ToContainTextAsync(Texts.emailReadingClientSaved)
    do! Assertions.Expect(view.GetByLabel(Texts.emailReadingClientSecretOptionalLabel)).ToHaveValueAsync("")
    do! Assertions.Expect(view).ToContainTextAsync("d***@exemplo.org")
    let! htmlAfterSave = page.ContentAsync()
    Assert.DoesNotContain(clientSecret, htmlAfterSave)
    Assert.DoesNotContain("destinatario@exemplo.org", htmlAfterSave)
    do! click (page.GetByTestId("email-connect"))
    // The callback reloads the app to the workspace: the return notice shows
    // as a banner there, and reopening Leituras por e-mail shows it in-panel.
    do! Assertions.Expect(page.GetByTestId("email-readings-notice")).ToContainTextAsync(Texts.emailReadingReturnConnected)
    do! openEmailReadings page
    do! Assertions.Expect(page.GetByTestId("email-readings-view")).ToContainTextAsync(Texts.emailReadingConnected) }

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T008"); Trait("Category", "Browser")>]
let ``US1 connect send-only, cloud confirmation and accepted delivery in history`` (browserName: string) =
    let clientSecret = "GOCSPX_EMAIL_SENTINEL_T008"
    Ui.withBrowser browserName (fun browser -> task {
        use chat = new FakeChatService(ChatScript.Reply "Leitura substantiva gerada para o envio por e-mail.")
        use email = new FakeEmailService()
        use harness = TestHarness.Start(serveClient = true, summaryHandler = chat, emailHandler = email)
        do! Ui.withPage browser harness (fun page -> task {
            do! createProject page "Projeto leituras"
            do! importAndAssociate page "article-pt.pdf"
            // Deterministic handshake: local indexing finished before sending,
            // so the page-text source is available (no sleep).
            do! RetrievalIndexerAccess.waitForIdle harness.App
            do! Ui.configureCloudProvider page
            do! grantConsent page harness

            do! openEmailReadings page
            do! connectGmailSendOnly page clientSecret

            // `/?email=connected` must be stripped from the address bar.
            let canonicalAppUrl = Uri(harness.Client.BaseAddress, "/index.html").ToString()
            do! Assertions.Expect(page).ToHaveURLAsync(canonicalAppUrl)

            // Cloud confirmation names provider/host/model, exact sources and
            // the masked recipient — and nothing has been sent yet.
            do! click (page.GetByTestId("email-send"))
            let confirmation = page.GetByTestId("email-send-confirmation")
            do! Assertions.Expect(confirmation).ToBeVisibleAsync()
            do! Assertions.Expect(confirmation).ToContainTextAsync(Texts.emailReadingSendConfirmTitle)
            do! Assertions.Expect(confirmation).ToContainTextAsync("Google Gemini")
            do! Assertions.Expect(confirmation).ToContainTextAsync("generativelanguage.googleapis.com")
            do! Assertions.Expect(confirmation).ToContainTextAsync("gemini-3.5-flash-lite")
            do! Assertions.Expect(page.GetByTestId("email-send-confirmation-source")).ToContainTextAsync("article-pt.pdf")
            do! Assertions.Expect(page.GetByTestId("email-send-confirmation-recipient")).ToContainTextAsync("d***@exemplo.org")
            Assert.Empty(chat.Requests)
            Assert.Empty(email.SendRequests)

            do! click (page.GetByTestId("email-send-confirm"))
            do! Assertions.Expect(page.GetByTestId("email-send-accepted")).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByTestId("email-send-accepted")).ToContainTextAsync(Texts.emailReadingAccepted)
            Assert.Equal(1, chat.Requests.Length)
            Assert.Equal(1, email.SendRequests.Length)
            Assert.Single(email.TokenRequests) |> ignore

            // The accepted delivery appears in history with masked metadata only.
            let history = page.GetByTestId("email-deliveries")
            do! Assertions.Expect(history).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByTestId("email-delivery")).ToHaveCountAsync(1)
            let delivery = page.GetByTestId("email-delivery").First
            do! Assertions.Expect(page.GetByTestId("email-delivery-status")).ToContainTextAsync(Texts.emailReadingDeliveryStatusAccepted)
            do! Assertions.Expect(delivery).ToContainTextAsync(Texts.emailReadingDeliveryTriggerManual)
            do! Assertions.Expect(delivery).ToContainTextAsync("d***@exemplo.org")
            do! Assertions.Expect(delivery).ToContainTextAsync("gmail-message-1")
            do! Assertions.Expect(delivery).ToContainTextAsync("Google Gemini")

            let! html = page.ContentAsync()
            Assert.DoesNotContain(clientSecret, html)
            Assert.DoesNotContain("destinatario@exemplo.org", html)
            Assert.DoesNotContain("Leitura substantiva gerada", html)
            let! storage = page.EvaluateAsync<string>("() => JSON.stringify({ local: Object.entries(localStorage), session: Object.entries(sessionStorage) })")
            Assert.DoesNotContain(clientSecret, storage)
            Assert.DoesNotContain("destinatario@exemplo.org", storage)
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T008"); Trait("Category", "Browser")>]
let ``US1 uncertain send shows check-inbox disclosure with exactly one submission and no confirmation for loopback AI`` (browserName: string) =
    let clientSecret = "GOCSPX_EMAIL_SENTINEL_T008_UNCERTAIN"
    Ui.withBrowser browserName (fun browser -> task {
        use chat = new FakeChatService(ChatScript.Reply "Leitura substantiva do envio incerto.")
        use email = new FakeEmailService(onSend = fun _ _ -> EmailStatus 500)
        use harness = TestHarness.Start(serveClient = true, summaryHandler = chat, emailHandler = email)
        do! Ui.withPage browser harness (fun page -> task {
            do! createProject page "Projeto incerto"
            do! importAndAssociate page "article-pt.pdf"
            do! RetrievalIndexerAccess.waitForIdle harness.App
            // Loopback AI proceeds without the off-machine cloud confirmation.
            do! Ui.configureLocalOllama page
            do! grantConsent page harness

            do! openEmailReadings page
            do! connectGmailSendOnly page clientSecret

            do! click (page.GetByTestId("email-send"))
            // No cloud confirmation dialog for loopback AI: the outcome itself
            // is the observable handshake that the send completed.
            do! Assertions.Expect(page.GetByTestId("email-send-uncertain")).ToBeVisibleAsync()
            do! Assertions.Expect(page.GetByTestId("email-send-uncertain")).ToContainTextAsync(Texts.emailReadingUncertain)
            do! Assertions.Expect(page.GetByTestId("email-send-confirmation")).ToHaveCountAsync(0)
            // Zero automatic retries: exactly one Gmail submission was made.
            Assert.Equal(1, email.SendRequests.Length)
            Assert.Equal(1, chat.Requests.Length)

            do! Assertions.Expect(page.GetByTestId("email-delivery")).ToHaveCountAsync(1)
            do! Assertions.Expect(page.GetByTestId("email-delivery-status")).ToContainTextAsync(Texts.emailReadingDeliveryStatusUncertain)
            Assert.Equal(1, email.SendRequests.Length)
        })
    })
