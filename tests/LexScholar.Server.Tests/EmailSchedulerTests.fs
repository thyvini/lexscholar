/// Hosted daily email-reading scheduler tests (F009 T009).
/// Fully deterministic: an injectable clock plus TriggerTickAsync /
/// WaitForIdleAsync handshakes drive every tick — zero sleeps, zero polling.
module LexScholar.Server.Tests.EmailSchedulerTests

open System
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Text.Json
open Microsoft.Extensions.DependencyInjection
open UglyToad.PdfPig.Core
open UglyToad.PdfPig.Fonts.Standard14Fonts
open UglyToad.PdfPig.Writer
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure
open LexScholar.Server
open Xunit

let private fullRecipient = "pesquisador@exemplo.org"
let private clientSecret = "GOCSPX-EMAIL-SENTINEL-T009"
let private day1BeforeDue = DateTimeOffset(2026, 12, 15, 6, 0, 0, TimeSpan.Zero)

let private csrfToken (client: HttpClient) =
    use response = client.GetAsync("/api/antiforgery").GetAwaiter().GetResult()
    use json = JsonDocument.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())
    json.RootElement.GetProperty("requestToken").GetString()

let private sendRaw (client: HttpClient) (method: HttpMethod) (path: string) (body: string option) =
    use message = new HttpRequestMessage(method, path)
    message.Headers.TryAddWithoutValidation("Origin", client.BaseAddress.GetLeftPart(UriPartial.Authority)) |> ignore
    if method <> HttpMethod.Get then
        message.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrfToken client) |> ignore
    body |> Option.iter (fun content -> message.Content <- new StringContent(content, Encoding.UTF8, "application/json"))
    use response = client.Send(message)
    response.StatusCode, response.Content.ReadAsStringAsync().GetAwaiter().GetResult()

let private createProject (client: HttpClient) (name: string) =
    let status, body = sendRaw client HttpMethod.Post "/api/projects" (Some (JsonSerializer.Serialize({| name = name |})))
    Assert.Equal(HttpStatusCode.Created, status)
    use doc = JsonDocument.Parse body
    doc.RootElement.GetProperty("id").GetGuid()

let private makePdf (pages: string list) : byte[] =
    let builder = new PdfDocumentBuilder()
    let font = builder.AddStandard14Font(Standard14Font.Helvetica)
    for text in pages do
        let page = builder.AddPage(595.0, 842.0)
        if not (String.IsNullOrWhiteSpace text) then
            page.AddText(text, 11.0, PdfPoint(50.0, 780.0), font) |> ignore
    builder.Build()

let private uploadPdf (client: HttpClient) (fileName: string) (bytes: byte[]) : Guid =
    use form = new MultipartFormDataContent()
    use fileContent = new ByteArrayContent(bytes)
    fileContent.Headers.ContentType <- MediaTypeHeaderValue("application/pdf")
    form.Add(fileContent, "file", fileName)
    use request = new HttpRequestMessage(HttpMethod.Post, "/api/documents", Content = form)
    request.Headers.TryAddWithoutValidation("Origin", client.BaseAddress.GetLeftPart(UriPartial.Authority)) |> ignore
    request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrfToken client) |> ignore
    use response = client.SendAsync(request).GetAwaiter().GetResult()
    let body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    Assert.Equal(HttpStatusCode.Created, response.StatusCode)
    use doc = JsonDocument.Parse body
    Guid.Parse(doc.RootElement.GetProperty("id").GetString())

let private associate (client: HttpClient) (projectId: Guid) (documentId: Guid) =
    let payload = JsonSerializer.Serialize({| documentId = documentId.ToString("D"); role = "FocusedSource" |})
    let status, _body = sendRaw client HttpMethod.Post $"/api/projects/{projectId:D}/documents" (Some payload)
    Assert.Equal(HttpStatusCode.Created, status)

let private seedSavedSummary (root: string) (projectId: Guid) (documentId: Guid) =
    let summary : StoredSummary =
        { DocumentId = documentId
          Points = [ { Text = "Resumo salvo substantivo da fonte."; Pages = [ 1 ] } ]
          PagesCovered = [ 1 ]
          UnreadablePages = []
          OmittedPoints = 0
          GeneratedAt = DateTimeOffset.UtcNow
          ServiceHost = "127.0.0.1"
          Model = "qwen2.5:7b" }
    SummaryRepository.save root { Project = projectId; Document = documentId } summary

let private setupProjectWithSource (client: HttpClient) (root: string) (projectName: string) (fileName: string) : Guid =
    let projectId = createProject client projectName
    let documentId = uploadPdf client fileName (makePdf [ "Texto substantivo da fonte sobre o tema." ])
    associate client projectId documentId
    seedSavedSummary root projectId documentId
    projectId

let private seedConnectedEmail (root: string) =
    let record : EmailReadingAccess.EmailAuthRecord =
        { Client = { ClientId = "email-client.apps.googleusercontent.com"; ClientSecret = clientSecret }
          Recipient = { Value = fullRecipient }
          Tokens =
            Some
                { AccessToken = "ya29.EMAIL-ACCESS-T009"
                  RefreshToken = "1//EMAIL-REFRESH-T009"
                  ExpiresAtUtc = DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero)
                  Scope = GmailSendScope.value } }
    EmailReadingAuthStore.save root record

let private seedClientOnlyEmail (root: string) =
    let record : EmailReadingAccess.EmailAuthRecord =
        { Client = { ClientId = "email-client.apps.googleusercontent.com"; ClientSecret = clientSecret }
          Recipient = { Value = fullRecipient }
          Tokens = None }
    EmailReadingAuthStore.save root record

let private startHosted (chat: FakeChatService) (email: FakeEmailService) (clock: EmailReadingScheduler.EmailClock) =
    TestHarness.Start(
        summaryHandler = chat,
        emailHandler = email,
        emailClock = clock,
        emailSchedulerOptions = EmailReadingScheduler.EmailReadingSchedulerOptions(TimeSpan.FromDays(365.0)))

let private startHostedIn (workspace: TemporaryWorkspace) (chat: FakeChatService) (email: FakeEmailService) (clock: EmailReadingScheduler.EmailClock) =
    TestHarness.Start(
        workspace = workspace,
        summaryHandler = chat,
        emailHandler = email,
        emailClock = clock,
        emailSchedulerOptions = EmailReadingScheduler.EmailReadingSchedulerOptions(TimeSpan.FromDays(365.0)))

let private tick (harness: TestHarness) =
    let tickTask = EmailSchedulerAccess.triggerTickAsync harness.App
    EmailSchedulerAccess.waitForIdleAsync harness.App |> fun t -> t.GetAwaiter().GetResult()
    tickTask.GetAwaiter().GetResult()

let private enableScheduleViaHttp (harness: TestHarness) (projectId: Guid) (confirmRecurringAi: bool) =
    let payload =
        if confirmRecurringAi then
            """{"enabled":true,"timeOfDay":"07:00","timezoneId":"UTC","confirmRecurringAi":true}"""
        else
            """{"enabled":true,"timeOfDay":"07:00","timezoneId":"UTC"}"""
    let status, _body = sendRaw harness.Client HttpMethod.Put $"/api/projects/{projectId:D}/email-reading/schedule" (Some payload)
    Assert.Equal(HttpStatusCode.OK, status)

let private seedEnabledSchedule (harness: TestHarness) (projectId: Guid) =
    let coordination = harness.App.Services.GetRequiredService<LibraryCoordination>()
    let schedule : EmailReadingSchedule =
        { ProjectId = projectId
          Enabled = true
          TimeOfDay = "07:00"
          TimeZoneId = "UTC"
          RecurringAiConsentUtc = None
          RecurringAiProviderLabel = None
          RecurringAiServiceHost = None
          RecurringAiModel = None
          LastFiredLocalDate = None
          LastSkipReason = None
          CreatedUtc = day1BeforeDue
          UpdatedUtc = day1BeforeDue }
    EmailReadingRepository.upsertSchedule coordination harness.Root schedule

let private scheduleOf (harness: TestHarness) (projectId: Guid) : EmailReadingSchedule =
    match EmailReadingRepository.findSchedule harness.Root projectId with
    | Some schedule -> schedule
    | None -> failwith "schedule missing"

let private deliveriesOf (harness: TestHarness) (projectId: Guid) =
    EmailReadingRepository.listDeliveries harness.Root projectId

[<Fact; Trait("Task", "T009")>]
let ``due schedule fires once on its local day, same-day re-ticks and host restart do not re-send`` () =
    let clock = EmailReadingScheduler.EmailClock(day1BeforeDue)
    let chat = new FakeChatService(ChatScript.Reply "Leitura agendada substantiva.")
    let email = new FakeEmailService()
    let workspace = TemporaryWorkspace.Create()
    try
        let harness = startHostedIn workspace chat email clock
        seedConnectedEmail harness.Root
        SummaryJobsAccess.seedLocalProvider harness.Root
        let projectId = setupProjectWithSource harness.Client harness.Root "Projeto Diário" "diario.pdf"
        enableScheduleViaHttp harness projectId false

        // Before 07:00 local: not due.
        tick harness
        Assert.Empty(email.SendRequests)
        Assert.Empty(deliveriesOf harness projectId)

        // At/after 07:00 local: fires exactly once via the Gmail fake.
        clock.Set(DateTimeOffset(2026, 12, 15, 7, 30, 0, TimeSpan.Zero))
        tick harness
        Assert.Equal(1, email.SendRequests.Length)
        Assert.Equal(1, chat.Requests.Length)
        let deliveries = deliveriesOf harness projectId
        Assert.Equal(1, deliveries.Length)
        Assert.Equal(DeliveryStatus.Accepted, deliveries.Head.Status)
        Assert.Equal(DeliveryTrigger.Scheduled, deliveries.Head.Trigger)
        Assert.Equal(Some "2026-12-15", (scheduleOf harness projectId).LastFiredLocalDate)
        Assert.Equal(None, (scheduleOf harness projectId).LastSkipReason)

        // Repeated ticks later the same local day never re-send.
        clock.Set(DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero))
        tick harness
        tick harness
        Assert.Equal(1, email.SendRequests.Length)
        Assert.Equal(1, (deliveriesOf harness projectId).Length)

        // Host restart on the same workspace/clock: the persisted claim prevents a duplicate.
        (harness :> IDisposable).Dispose()
        let restarted = startHostedIn workspace chat email clock
        try
            tick restarted
            Assert.Equal(1, email.SendRequests.Length)
            Assert.Equal(1, (deliveriesOf restarted projectId).Length)
        finally
            (restarted :> IDisposable).Dispose()
    finally
        (workspace :> IDisposable).Dispose()

[<Fact; Trait("Task", "T009")>]
let ``host-off days are skipped: advancing across three missed days fires only today`` () =
    let clock = EmailReadingScheduler.EmailClock(day1BeforeDue)
    let chat = new FakeChatService(ChatScript.Reply "Leitura de hoje.")
    let email = new FakeEmailService()
    use harness = startHosted chat email clock
    seedConnectedEmail harness.Root
    SummaryJobsAccess.seedLocalProvider harness.Root
    let projectId = setupProjectWithSource harness.Client harness.Root "Projeto Lacuna" "lacuna.pdf"
    enableScheduleViaHttp harness projectId false

    // Host off / no ticks for Dec 15-17; clock jumps straight to Dec 18 after due time.
    clock.Set(DateTimeOffset(2026, 12, 18, 8, 0, 0, TimeSpan.Zero))
    tick harness

    Assert.Equal(1, email.SendRequests.Length)
    let deliveries = deliveriesOf harness projectId
    Assert.Equal(1, deliveries.Length)
    Assert.Equal(Some "2026-12-18", (scheduleOf harness projectId).LastFiredLocalDate)

    // And that one fire is the end of the backlog: another tick sends nothing more.
    tick harness
    Assert.Equal(1, email.SendRequests.Length)

[<Fact; Trait("Task", "T009")>]
let ``disconnected Gmail records email_not_connected skip reason and sends nothing`` () =
    let clock = EmailReadingScheduler.EmailClock(DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero))
    let chat = new FakeChatService(ChatScript.Reply "Nunca enviada.")
    let email = new FakeEmailService()
    use harness = startHosted chat email clock
    seedClientOnlyEmail harness.Root
    SummaryJobsAccess.seedLocalProvider harness.Root
    let projectId = setupProjectWithSource harness.Client harness.Root "Projeto Desconectado" "desconectado.pdf"
    seedEnabledSchedule harness projectId

    tick harness

    Assert.Equal(Some ScheduleSkipReason.EmailNotConnected, (scheduleOf harness projectId).LastSkipReason)
    Assert.Equal(Some "2026-12-15", (scheduleOf harness projectId).LastFiredLocalDate)
    Assert.Empty(email.SendRequests)
    Assert.Empty(chat.Requests)
    Assert.Empty(deliveriesOf harness projectId)

[<Fact; Trait("Task", "T009")>]
let ``missing AI provider records ai_not_configured skip reason and sends nothing`` () =
    let clock = EmailReadingScheduler.EmailClock(DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero))
    let chat = new FakeChatService(ChatScript.Reply "Nunca enviada.")
    let email = new FakeEmailService()
    use harness = startHosted chat email clock
    seedConnectedEmail harness.Root
    // No summary provider seeded.
    let projectId = setupProjectWithSource harness.Client harness.Root "Projeto Sem IA" "sem-ia.pdf"
    seedEnabledSchedule harness projectId

    tick harness

    Assert.Equal(Some ScheduleSkipReason.AiNotConfigured, (scheduleOf harness projectId).LastSkipReason)
    Assert.Empty(email.SendRequests)
    Assert.Empty(chat.Requests)
    Assert.Empty(deliveriesOf harness projectId)

[<Fact; Trait("Task", "T009")>]
let ``changed AI provider records consent_changed skip reason and sends nothing`` () =
    let clock = EmailReadingScheduler.EmailClock(DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero))
    let chat = new FakeChatService(ChatScript.Reply "Nunca enviada.")
    let email = new FakeEmailService()
    use harness = startHosted chat email clock
    seedConnectedEmail harness.Root
    SummaryJobsAccess.seedProvider harness.Root
    let projectId = setupProjectWithSource harness.Client harness.Root "Projeto Consentimento" "consentimento.pdf"
    enableScheduleViaHttp harness projectId true

    // Provider changes (different model) after recurring consent was recorded.
    let changed : LexScholar.Domain.SummaryProviderConfig =
        { Provider = LexScholar.Domain.ProviderId.Gemini
          Endpoint = Uri("https://generativelanguage.googleapis.com/v1beta/openai")
          Model = "gemini-other-model"
          ApiKey = Some "test-api-key"
          Confirmed = true }
    LexScholar.Infrastructure.SummaryProviderStore.save harness.Root changed

    tick harness

    Assert.Equal(Some ScheduleSkipReason.ConsentChanged, (scheduleOf harness projectId).LastSkipReason)
    Assert.Empty(email.SendRequests)
    Assert.Empty(chat.Requests)
    Assert.Empty(deliveriesOf harness projectId)

[<Fact; Trait("Task", "T009")>]
let ``project without sources records no_sources skip reason and sends nothing`` () =
    let clock = EmailReadingScheduler.EmailClock(DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero))
    let chat = new FakeChatService(ChatScript.Reply "Nunca enviada.")
    let email = new FakeEmailService()
    use harness = startHosted chat email clock
    seedConnectedEmail harness.Root
    SummaryJobsAccess.seedLocalProvider harness.Root
    let projectId = createProject harness.Client "Projeto Vazio"
    seedEnabledSchedule harness projectId

    tick harness

    Assert.Equal(Some ScheduleSkipReason.NoSources, (scheduleOf harness projectId).LastSkipReason)
    Assert.Empty(email.SendRequests)
    Assert.Empty(chat.Requests)
    Assert.Empty(deliveriesOf harness projectId)

[<Fact; Trait("Task", "T009")>]
let ``uncertain scheduled send is recorded once and never auto-retried on later ticks`` () =
    let clock = EmailReadingScheduler.EmailClock(DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero))
    let chat = new FakeChatService(ChatScript.Reply "Leitura incerta.")
    let email = new FakeEmailService(onSend = fun _ _ -> EmailStatus 500)
    use harness = startHosted chat email clock
    seedConnectedEmail harness.Root
    SummaryJobsAccess.seedLocalProvider harness.Root
    let projectId = setupProjectWithSource harness.Client harness.Root "Projeto Incerto" "incerto.pdf"
    enableScheduleViaHttp harness projectId false

    tick harness
    Assert.Equal(1, email.SendRequests.Length)
    let deliveries = deliveriesOf harness projectId
    Assert.Single(deliveries) |> ignore
    Assert.Equal(DeliveryStatus.Uncertain, deliveries.Head.Status)
    Assert.Equal(DeliveryTrigger.Scheduled, deliveries.Head.Trigger)
    Assert.Equal(Some "gmail_ambiguous", deliveries.Head.ErrorCode)

    // Subsequent ticks (even later the same day) never re-submit.
    clock.Set(DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero))
    tick harness
    tick harness
    Assert.Equal(1, email.SendRequests.Length)
    Assert.Equal(1, (deliveriesOf harness projectId).Length)
    Assert.Equal(1, chat.Requests.Length)

[<Fact; Trait("Task", "T009")>]
let ``disconnect cancels the active scheduled run, disables schedules, and later ticks send nothing`` () =
    let clock = EmailReadingScheduler.EmailClock(DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero))
    let chat = new FakeChatService(ChatScript.Hold "Leitura nunca terminada.")
    let email = new FakeEmailService()
    use harness = startHosted chat email clock
    seedConnectedEmail harness.Root
    SummaryJobsAccess.seedLocalProvider harness.Root
    let projectId = setupProjectWithSource harness.Client harness.Root "Projeto Cancelamento" "cancelamento.pdf"
    enableScheduleViaHttp harness projectId false

    // Start a tick and deterministically wait until the AI call is in flight.
    let tickTask = EmailSchedulerAccess.triggerTickAsync harness.App
    chat.Waiting.GetAwaiter().GetResult()

    // Disconnect mid-run: vault cancellation aborts composition before any Gmail submission.
    let status, body = sendRaw harness.Client HttpMethod.Delete "/api/email/connection" None
    Assert.Equal(HttpStatusCode.OK, status)
    let _ = body

    tickTask.GetAwaiter().GetResult()
    EmailSchedulerAccess.waitForIdleAsync harness.App |> fun t -> t.GetAwaiter().GetResult()
    chat.Cancelled.GetAwaiter().GetResult()

    Assert.Empty(email.SendRequests)
    Assert.Empty(deliveriesOf harness projectId)
    Assert.False((scheduleOf harness projectId).Enabled)
    Assert.False(System.IO.File.Exists(System.IO.Path.Combine(harness.Root, "email-reading-auth.json")))

    // Later ticks (next day included) cannot fire a disabled schedule.
    clock.Set(DateTimeOffset(2026, 12, 16, 8, 0, 0, TimeSpan.Zero))
    tick harness
    Assert.Empty(email.SendRequests)
    Assert.Empty(deliveriesOf harness projectId)

[<Fact; Trait("Task", "T009")>]
let ``host shutdown cancels an in-flight scheduled tick cleanly without hanging`` () =
    let clock = EmailReadingScheduler.EmailClock(DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero))
    let chat = new FakeChatService(ChatScript.Hold "Leitura em voo.")
    let email = new FakeEmailService()
    let harness = startHosted chat email clock
    seedConnectedEmail harness.Root
    SummaryJobsAccess.seedLocalProvider harness.Root
    let projectId = setupProjectWithSource harness.Client harness.Root "Projeto Desligamento" "desligamento.pdf"
    enableScheduleViaHttp harness projectId false

    let tickTask = EmailSchedulerAccess.triggerTickAsync harness.App
    chat.Waiting.GetAwaiter().GetResult()
    Assert.False(tickTask.IsCompleted)

    // Host shutdown drains the scheduler: the in-flight tick is cancelled
    // through ApplicationStopping and disposal returns instead of hanging.
    (harness :> IDisposable).Dispose()

    Assert.True(chat.Cancelled.IsCompleted)
    Assert.True(tickTask.IsCompleted)
    Assert.Empty(email.SendRequests)

[<Fact; Trait("Task", "T009")>]
let ``deleting the schedule stops all future fires`` () =
    let clock = EmailReadingScheduler.EmailClock(DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero))
    let chat = new FakeChatService(ChatScript.Reply "Leitura nunca enviada.")
    let email = new FakeEmailService()
    use harness = startHosted chat email clock
    seedConnectedEmail harness.Root
    SummaryJobsAccess.seedLocalProvider harness.Root
    let projectId = setupProjectWithSource harness.Client harness.Root "Projeto Apagado" "apagado.pdf"
    enableScheduleViaHttp harness projectId false

    let status, _ = sendRaw harness.Client HttpMethod.Delete $"/api/projects/{projectId:D}/email-reading/schedule" None
    Assert.Equal(HttpStatusCode.NoContent, status)

    tick harness
    clock.Set(DateTimeOffset(2026, 12, 16, 8, 0, 0, TimeSpan.Zero))
    tick harness
    Assert.Empty(email.SendRequests)
    Assert.Empty(deliveriesOf harness projectId)
