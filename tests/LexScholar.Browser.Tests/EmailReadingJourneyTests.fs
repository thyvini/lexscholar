/// Real-browser Chromium and Firefox journeys for F009 Email Readings US1 (T008)
/// and US2 (T011):
/// Gmail send-only connect (client save + OAuth redirect + `/?email=` stripping),
/// cloud confirmation, accepted delivery in history, and the uncertain outcome
/// with its check-inbox-before-retrying disclosure and zero automatic retries;
/// plus the daily schedule (cloud recurring-AI consent confirmation, deterministic
/// scheduler tick via `EmailSchedulerAccess`, history refresh and single-entry
/// inline delete) and the Gmail disconnect flow (inline confirmation with the
/// Google project-wide revocation caveat, disabled-schedule count, schedule and
/// connection refresh).
/// Only Playwright auto-waiting assertions and the deterministic indexer-idle /
/// scheduler-idle handshakes are used; there are no sleeps and no raw
/// `LaunchAsync` (Ui.fs owns browser launching).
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
    do! Ui.openProjectMenu page
    do! page.GetByLabel(Texts.projectName).FillAsync(name)
    do! click (button page Texts.createProject)
    do! Ui.openProjectMenu page
    let row = page.Locator("ul.projects li").Filter(LocatorFilterOptions(HasText = name))
    do! Assertions.Expect(row).ToBeVisibleAsync()
    do! click (Ui.button row Texts.select) }

let private importAndAssociate (page: IPage) (fileName: string) = task {
    do! click (button page Texts.library)
    let input = page.GetByLabel(Texts.importPdf)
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
        let scope = query["scope"]
        Assert.Contains(GmailSendScope.value, scope)
        Assert.Equal("S256", query["code_challenge_method"])
        let redirectUri = query["redirect_uri"]
        Assert.StartsWith($"http://127.0.0.1:{harness.Client.BaseAddress.Port}/api/google/callback", redirectUri)
        let state = query["state"]
        Assert.False(String.IsNullOrWhiteSpace state)
        let callbackUrl = $"{redirectUri}?state={Uri.EscapeDataString state}&code=email-auth-code-t008"
        let html = $"<!doctype html><html><body><script>window.location.replace({JsonSerializer.Serialize callbackUrl});</script></body></html>"
        do! route.FulfillAsync(RouteFulfillOptions(Status = 200, ContentType = "text/html", Body = html))
    } :> Task)))
    return () }

let private sharedGoogleToken _ _ =
    Reply(200, """{"access_token":"fake-access-token","refresh_token":"fake-refresh-token","expires_in":3600,"scope":"https://www.googleapis.com/auth/documents.readonly https://www.googleapis.com/auth/gmail.send"}""")

let private connectGmailSendOnly (page: IPage) (clientSecret: string) = task {
    do! click (page.GetByTestId("google-account-open"))
    let view = page.GetByTestId("google-account-view")
    do! view.Locator("details.google-scopes-disclosure > summary").ClickAsync()
    do! Assertions.Expect(view).ToContainTextAsync(Texts.emailReadingScopeSendOnly)
    do! Assertions.Expect(view).ToContainTextAsync(Texts.emailReadingScopeRevocationCaveat)
    do! view.GetByLabel(Texts.googleDocsClientIdLabel).FillAsync("email-client-t008.apps.googleusercontent.com")
    do! view.GetByLabel(Texts.googleDocsClientSecretLabel).FillAsync(clientSecret)
    do! click (Ui.button view Texts.googleDocsSaveClient)
    do! Assertions.Expect(view).ToContainTextAsync(Texts.googleDocsClientSaved)
    do! view.GetByLabel(Texts.emailReadingRecipientLabel).FillAsync("destinatario@exemplo.org")
    do! click (page.GetByTestId("email-client-save"))
    do! Assertions.Expect(view).ToContainTextAsync("d***@exemplo.org")
    let! htmlAfterSave = page.ContentAsync()
    Assert.DoesNotContain(clientSecret, htmlAfterSave)
    Assert.DoesNotContain("destinatario@exemplo.org", htmlAfterSave)
    do! click (view.Locator("button.google-docs-connect"))
    do! Assertions.Expect(page.Locator(".google-docs-notice")).ToContainTextAsync(Texts.googleDocsReturnConnected)
    do! openEmailReadings page
    do! Assertions.Expect(page.GetByTestId("email-readings-view")).ToContainTextAsync(Texts.emailReadingConnected) }

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T008"); Trait("Category", "Browser")>]
let ``US1 connect send-only, cloud confirmation and accepted delivery in history`` (browserName: string) =
    let clientSecret = "GOCSPX_EMAIL_SENTINEL_T008"
    Ui.withBrowser browserName (fun browser -> task {
        use chat = new FakeChatService(ChatScript.Reply "Leitura substantiva gerada para o envio por e-mail.")
        use email = new FakeEmailService()
        use google = new FakeGoogleDocsService(onToken = sharedGoogleToken)
        use harness = TestHarness.Start(serveClient = true, summaryHandler = chat, emailHandler = email, googleHandler = google)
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
        use google = new FakeGoogleDocsService(onToken = sharedGoogleToken)
        use harness = TestHarness.Start(serveClient = true, summaryHandler = chat, emailHandler = email, googleHandler = google)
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

/// Enables the daily schedule at 07:00 UTC through the cloud recurring-AI
/// consent dialog: refusing first (nothing is saved) and confirming on the
/// second save. Asserts the skip-missed-days disclosure and the next local
/// fire display, so a change to any of them fails here.
let private enableDailyScheduleWithCloudConsent (page: IPage) = task {
    let schedule = page.GetByTestId("email-readings-schedule")
    do! Assertions.Expect(schedule).ToContainTextAsync(Texts.emailReadingScheduleSkipMissed)
    let enabled = page.GetByTestId("email-schedule-enabled")
    do! Assertions.Expect(enabled).ToBeVisibleAsync()
    do! enabled.CheckAsync()
    do! Assertions.Expect(enabled).ToBeCheckedAsync()
    do! page.GetByTestId("email-schedule-time").FillAsync("07:00")
    let! _ = page.GetByTestId("email-schedule-timezone").SelectOptionAsync("Etc/GMT")

    // First save: the cloud recurring-AI confirmation names provider/host/model
    // and, on refusal, nothing is scheduled and nothing is sent.
    do! click (page.GetByTestId("email-schedule-save"))
    let recurring = page.GetByTestId("email-recurring-confirmation")
    do! Assertions.Expect(recurring).ToBeVisibleAsync()
    do! Assertions.Expect(recurring).ToContainTextAsync(Texts.emailReadingScheduleRecurringTitle)
    do! Assertions.Expect(recurring).ToContainTextAsync("Google Gemini")
    do! Assertions.Expect(recurring).ToContainTextAsync("generativelanguage.googleapis.com")
    do! Assertions.Expect(recurring).ToContainTextAsync("gemini-3.5-flash-lite")
    do! Assertions.Expect(recurring).ToContainTextAsync(Texts.emailReadingScheduleRecurringBody "Google Gemini" "generativelanguage.googleapis.com" "gemini-3.5-flash-lite")
    do! click (page.GetByTestId("email-recurring-cancel"))
    do! Assertions.Expect(recurring).ToHaveCountAsync(0)
    do! Assertions.Expect(page.GetByTestId("email-readings-schedule-saved")).ToHaveCountAsync(0)
    do! Assertions.Expect(page.GetByTestId("email-readings-schedule-next-fire")).ToHaveCountAsync(0)

    // Second save + confirmation: the schedule is saved and enabled in the UI.
    do! click (page.GetByTestId("email-schedule-save"))
    do! Assertions.Expect(recurring).ToBeVisibleAsync()
    do! click (page.GetByTestId("email-recurring-confirm"))
    do! Assertions.Expect(page.GetByTestId("email-readings-schedule-saved")).ToBeVisibleAsync()
    do! Assertions.Expect(enabled).ToBeCheckedAsync()
    do! Assertions.Expect(page.GetByTestId("email-readings-schedule-next-fire")).ToBeVisibleAsync()
    do! Assertions.Expect(page.GetByTestId("email-readings-schedule-next-fire")).ToContainTextAsync("07:00")
    do! Assertions.Expect(page.GetByTestId("email-readings-schedule-next-fire")).ToContainTextAsync("Etc/GMT") }

/// Starts a harness whose scheduler only ticks when the test triggers it:
/// the injected clock starts before the 07:00 UTC due time and the background
/// interval is a year, so every fire below is the deterministic
/// `EmailSchedulerAccess` handshake — never a timer race or a sleep.
let private startScheduledHarness (chat: FakeChatService) (email: FakeEmailService) =
    let clock = LexScholar.Server.EmailReadingScheduler.EmailClock(DateTimeOffset(2026, 12, 15, 6, 0, 0, TimeSpan.Zero))
    let google = new FakeGoogleDocsService(onToken = sharedGoogleToken)
    let harness =
        TestHarness.Start(
            serveClient = true,
            summaryHandler = chat,
            emailHandler = email,
            googleHandler = google,
            emailClock = clock,
            emailSchedulerOptions = LexScholar.Server.EmailReadingScheduler.EmailReadingSchedulerOptions(TimeSpan.FromDays(365.0)))
    clock, harness

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T011"); Trait("Category", "Browser")>]
let ``US2 configure and enable daily schedule with cloud consent, tick fires once, refresh shows scheduled delivery, delete removes it`` (browserName: string) =
    let clientSecret = "GOCSPX_EMAIL_SENTINEL_T011_SCHEDULE"
    Ui.withBrowser browserName (fun browser -> task {
        use chat = new FakeChatService(ChatScript.Reply "Leitura diária agendada substantiva.")
        use email = new FakeEmailService()
        let clock, harness = startScheduledHarness chat email
        use harness = harness
        do! Ui.withPage browser harness (fun page -> task {
            do! createProject page "Projeto diário"
            do! importAndAssociate page "article-pt.pdf"
            // Deterministic handshake: indexing finished before any send.
            do! RetrievalIndexerAccess.waitForIdle harness.App
            do! Ui.configureCloudProvider page
            do! grantConsent page harness

            do! openEmailReadings page
            do! connectGmailSendOnly page clientSecret
            do! enableDailyScheduleWithCloudConsent page
            Assert.Empty(chat.Requests)
            Assert.Empty(email.SendRequests)

            // Deterministic tick at 07:30 UTC, past the 07:00 local due time:
            // exactly one scheduled delivery and no manual-send prompt involved.
            clock.Set(DateTimeOffset(2026, 12, 15, 7, 30, 0, TimeSpan.Zero))
            do! EmailSchedulerAccess.triggerTickAsync harness.App
            do! EmailSchedulerAccess.waitForIdleAsync harness.App
            Assert.Equal(1, chat.Requests.Length)
            Assert.Equal(1, email.SendRequests.Length)

            // History refresh (explicit UI refresh, as after a reload) surfaces
            // the scheduled delivery and the persisted last-fired local date.
            do! Assertions.Expect(page.GetByTestId("email-deliveries-empty")).ToBeVisibleAsync()
            do! click (page.GetByTestId("email-readings-refresh"))
            do! Assertions.Expect(page.GetByTestId("email-delivery")).ToHaveCountAsync(1)
            let delivery = page.GetByTestId("email-delivery").First
            do! Assertions.Expect(delivery).ToContainTextAsync(Texts.emailReadingDeliveryStatusAccepted)
            do! Assertions.Expect(delivery).ToContainTextAsync(Texts.emailReadingDeliveryTriggerScheduled)
            do! Assertions.Expect(delivery).ToContainTextAsync("d***@exemplo.org")
            do! Assertions.Expect(delivery).ToContainTextAsync("gmail-message-1")
            do! Assertions.Expect(page.GetByTestId("email-readings-schedule-last-fired")).ToContainTextAsync(Texts.emailReadingScheduleLastFired "2026-12-15")

            // A repeated same-day tick never duplicates the scheduled delivery.
            do! EmailSchedulerAccess.triggerTickAsync harness.App
            do! EmailSchedulerAccess.waitForIdleAsync harness.App
            Assert.Equal(1, email.SendRequests.Length)

            // Single-entry inline delete: cancel keeps the entry, confirm removes only it.
            do! click (page.GetByTestId("email-delivery-delete"))
            let deleteConfirm = page.GetByTestId("email-delivery-delete-confirm")
            do! Assertions.Expect(deleteConfirm).ToBeVisibleAsync()
            do! Assertions.Expect(deleteConfirm).ToContainTextAsync(Texts.emailReadingDeliveryDeleteConfirm)
            do! click (page.GetByTestId("email-delivery-delete-cancel"))
            do! Assertions.Expect(deleteConfirm).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByTestId("email-delivery")).ToHaveCountAsync(1)

            do! click (page.GetByTestId("email-delivery-delete"))
            do! Assertions.Expect(deleteConfirm).ToBeVisibleAsync()
            do! click (page.GetByTestId("email-delivery-delete-confirm-action"))
            do! Assertions.Expect(page.GetByTestId("email-delivery")).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByTestId("email-deliveries-empty")).ToBeVisibleAsync()
            Assert.Equal(1, email.SendRequests.Length)

            let! html = page.ContentAsync()
            Assert.DoesNotContain(clientSecret, html)
            Assert.DoesNotContain("destinatario@exemplo.org", html)
            Assert.DoesNotContain("Leitura diária agendada", html)
        })
    })

[<Theory; InlineData "chromium"; InlineData "firefox"; Trait("Task", "T011"); Trait("Category", "Browser")>]
let ``US2 disconnect Gmail shows project-wide revocation caveat, disables count and schedule, and returns to reconnect-needed state`` (browserName: string) =
    let clientSecret = "GOCSPX_EMAIL_SENTINEL_T011_DISCONNECT"
    Ui.withBrowser browserName (fun browser -> task {
        use chat = new FakeChatService(ChatScript.Reply "Leitura diária antes da desconexão.")
        use email = new FakeEmailService()
        let _clock, harness = startScheduledHarness chat email
        use harness = harness
        do! Ui.withPage browser harness (fun page -> task {
            do! createProject page "Projeto desconexão"
            do! importAndAssociate page "article-pt.pdf"
            do! RetrievalIndexerAccess.waitForIdle harness.App
            do! Ui.configureCloudProvider page
            do! grantConsent page harness

            do! openEmailReadings page
            do! connectGmailSendOnly page clientSecret
            do! enableDailyScheduleWithCloudConsent page

            // Inline disconnect confirmation carries the project-wide
            // revocation caveat before anything is disconnected.
            do! click (page.GetByTestId("email-disconnect"))
            let disconnectConfirm = page.GetByTestId("email-disconnect-confirm")
            do! Assertions.Expect(disconnectConfirm).ToBeVisibleAsync()
            do! Assertions.Expect(disconnectConfirm).ToContainTextAsync(Texts.emailReadingDisconnectConfirm)
            // The disconnect note embeds the scope caveat verbatim after
            // "Atenção: " (lowercase sentence start there), so assert the note
            // itself plus the caveat's exact-case core sentence.
            do! Assertions.Expect(disconnectConfirm).ToContainTextAsync(Texts.emailReadingDisconnectNote)
            do! Assertions.Expect(disconnectConfirm).ToContainTextAsync("pode remover todas as permissões OAuth concedidas ao mesmo projeto do Google Cloud.")
            do! click (page.GetByTestId("email-disconnect-cancel"))
            do! Assertions.Expect(disconnectConfirm).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByTestId("email-readings-schedule-saved")).ToBeVisibleAsync()

            do! click (page.GetByTestId("email-disconnect"))
            do! Assertions.Expect(disconnectConfirm).ToBeVisibleAsync()
            do! click (page.GetByTestId("email-disconnect-confirm-action"))

            // The notice confirms revocation, reports the one disabled schedule,
            // and the panel is back in the reconnect-needed (not configured) state.
            let notice = page.GetByTestId("email-readings-notice")
            do! Assertions.Expect(notice).ToContainTextAsync(Texts.emailReadingDisconnectedRevoked)
            do! Assertions.Expect(notice).ToContainTextAsync(Texts.emailReadingDisconnectedSchedulesDisabled 1)
            Assert.Single(email.RevokeRequests) |> ignore
            do! Assertions.Expect(page.GetByTestId("email-readings-view")).ToContainTextAsync(Texts.emailReadingNotConfigured)
            do! Assertions.Expect(page.GetByTestId("email-readings-connected")).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByTestId("email-readings-recipient-masked")).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByTestId("email-disconnect")).ToHaveCountAsync(0)

            // The previously active daily schedule is disabled in the UI:
            // the enable checkbox is unchecked and no saved/enabled indicator remains.
            do! Assertions.Expect(page.GetByTestId("email-schedule-enabled")).Not.ToBeCheckedAsync()
            do! Assertions.Expect(page.GetByTestId("email-readings-schedule-saved")).ToHaveCountAsync(0)
            do! Assertions.Expect(page.GetByTestId("email-readings-schedule-next-fire")).ToHaveCountAsync(0)

            let! html = page.ContentAsync()
            Assert.DoesNotContain(clientSecret, html)
            Assert.DoesNotContain("destinatario@exemplo.org", html)
            Assert.DoesNotContain("Leitura diária antes da desconexão", html)
        })
    })
