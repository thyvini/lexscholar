/// Lifecycle, tri-handler isolation, disconnect-cleanup, export-exclusion and
/// zero-content-logging tests for F009 email readings (T010).
/// All three HTTP fakes (F013 summary, F007 Google Docs, F009 Gmail) are
/// injected simultaneously to prove the three consents/vaults stay strictly
/// separate, project deletion cascades only email metadata, disconnect only
/// touches the Gmail vault/schedules, the library ZIP never carries email
/// credentials/content, and no secret/recipient/reading/PDF text reaches
/// disk (outside the owner-only auth vault), logs, or HTTP responses.
module LexScholar.Server.Tests.EmailLifecycleIsolationTests

open System
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Text.Json
open System.Web
open Microsoft.Data.Sqlite
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open UglyToad.PdfPig.Core
open UglyToad.PdfPig.Fonts.Standard14Fonts
open UglyToad.PdfPig.Writer
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure
open LexScholar.Server
open LexScholar.Server.Tests.ServerTestHelpers
open Xunit

let private fullRecipient = "pesquisador@exemplo-t010.org"
let private maskedRecipient = "p***@exemplo-t010.org"
let private emailClientSecret = "GOCSPX-EMAIL-CANARY-T010"
let private emailAccessToken = "ya29.EMAIL-ACCESS-CANARY-T010"
let private emailRefreshToken = "1//EMAIL-REFRESH-CANARY-T010"
let private googleClientSecret = "GOCSPX-DOCS-CANARY-T010"
let private googleAccessToken = "ya29.DOCS-ACCESS-CANARY-T010"
let private googleRefreshToken = "1//DOCS-REFRESH-CANARY-T010"
let private googleDocId = "1IsolationDoc_T010"
let private readingSentinel = "LEITURA-CANARIO-T010-UNICA"
let private pdfTextSentinel = "textofontecanariot010"
let private summaryText = "ResumoSalvoCanarioT010 substantivo da fonte."

let private csrfToken (client: HttpClient) =
    use response = client.GetAsync("/api/antiforgery").GetAwaiter().GetResult()
    use json = JsonDocument.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())
    json.RootElement.GetProperty("requestToken").GetString()

let private sameOrigin (client: HttpClient) =
    Some (client.BaseAddress.GetLeftPart(UriPartial.Authority))

/// Like the F011/T008 zero-leakage flow: read with shared access so a live
/// SQLite `-wal`/`-shm` file never fails the scan, and treat a file that
/// vanished between enumeration and open as absent instead of throwing.
let private tryReadShared (path: string) : string option =
    try
        use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
        use ms = new MemoryStream()
        stream.CopyTo(ms)
        Some(Encoding.UTF8.GetString(ms.ToArray()))
    with
    | :? FileNotFoundException -> None
    | :? DirectoryNotFoundException -> None
    | :? IOException -> None

let private sendRaw (client: HttpClient) (method: HttpMethod) (path: string) (body: string option) (csrf: string option) (origin: string option) =
    use message = new HttpRequestMessage(method, path)
    origin |> Option.iter (fun value -> message.Headers.TryAddWithoutValidation("Origin", value) |> ignore)
    csrf |> Option.iter (fun value -> message.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", value) |> ignore)
    body |> Option.iter (fun content -> message.Content <- new StringContent(content, Encoding.UTF8, "application/json"))
    let response = client.Send(message)
    let text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    let location =
        if isNull response.Headers.Location then None
        else Some (response.Headers.Location.ToString())
    let status = response.StatusCode
    response.Dispose()
    status, text, location

let private send (harness: TestHarness) (method: HttpMethod) (path: string) (body: string option) =
    sendRaw harness.Client method path body (Some (csrfToken harness.Client)) (sameOrigin harness.Client)

let private get (harness: TestHarness) (path: string) =
    sendRaw harness.Client HttpMethod.Get path None None None

let private createNoRedirectClient (baseAddress: Uri) =
    let handler = new SocketsHttpHandler(AllowAutoRedirect = false, UseCookies = true)
    new HttpClient(handler, true, BaseAddress = baseAddress)

let private createProject (harness: TestHarness) (name: string) : Guid =
    let status, body, _ = send harness HttpMethod.Post "/api/projects" (Some (JsonSerializer.Serialize({| name = name |})))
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

let private uploadPdf (harness: TestHarness) (fileName: string) (bytes: byte[]) : Guid =
    use form = new MultipartFormDataContent()
    use fileContent = new ByteArrayContent(bytes)
    fileContent.Headers.ContentType <- MediaTypeHeaderValue("application/pdf")
    form.Add(fileContent, "file", fileName)
    use request = new HttpRequestMessage(HttpMethod.Post, "/api/documents", Content = form)
    request.Headers.TryAddWithoutValidation("Origin", harness.Client.BaseAddress.GetLeftPart(UriPartial.Authority)) |> ignore
    request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrfToken harness.Client) |> ignore
    use response = harness.Client.SendAsync(request).GetAwaiter().GetResult()
    let body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    Assert.Equal(HttpStatusCode.Created, response.StatusCode)
    use doc = JsonDocument.Parse body
    Guid.Parse(doc.RootElement.GetProperty("id").GetString())

let private associate (harness: TestHarness) (projectId: Guid) (documentId: Guid) =
    let payload = JsonSerializer.Serialize({| documentId = documentId.ToString("D"); role = "FocusedSource" |})
    let status, _, _ = send harness HttpMethod.Post $"/api/projects/{projectId:D}/documents" (Some payload)
    Assert.Equal(HttpStatusCode.Created, status)

let private seedSavedSummary (root: string) (projectId: Guid) (documentId: Guid) =
    let summary : StoredSummary =
        { DocumentId = documentId
          Points = [ { Text = summaryText; Pages = [ 1 ] } ]
          PagesCovered = [ 1 ]
          UnreadablePages = []
          OmittedPoints = 0
          GeneratedAt = DateTimeOffset.UtcNow
          ServiceHost = "127.0.0.1"
          Model = "qwen2.5:7b" }
    SummaryRepository.save root { Project = projectId; Document = documentId } summary

let private setupProjectWithSource (harness: TestHarness) (projectName: string) (fileName: string) : Guid * Guid =
    let projectId = createProject harness projectName
    let documentId = uploadPdf harness fileName (makePdf [ $"Texto substantivo {pdfTextSentinel} sobre o tema." ])
    associate harness projectId documentId
    seedSavedSummary harness.Root projectId documentId
    projectId, documentId

let private seedConnectedEmail (root: string) =
    let record : EmailReadingAccess.EmailAuthRecord =
        { Client = { ClientId = "email-client.apps.googleusercontent.com"; ClientSecret = emailClientSecret }
          Recipient = { Value = fullRecipient }
          Tokens =
            Some
                { AccessToken = emailAccessToken
                  RefreshToken = emailRefreshToken
                  ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1.0)
                  Scope = GmailSendScope.value } }
    EmailReadingAuthStore.save root record

let private seedConnectedGoogle (root: string) =
    let record : GoogleDocsAuthRecord =
        { Client = { ClientId = "docs-client.apps.googleusercontent.com"; ClientSecret = googleClientSecret }
          Tokens =
            Some
                { AccessToken = googleAccessToken
                  RefreshToken = googleRefreshToken
                  ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1.0)
                  Scope = GoogleOAuth.readOnlyScope } }
    GoogleDocsAuthStore.save root record

let private googleAuthPath (harness: TestHarness) = Path.Combine(harness.Root, "google-docs-auth.json")
let private emailAuthPath (harness: TestHarness) = Path.Combine(harness.Root, "email-reading-auth.json")
let private summaryProviderPath (harness: TestHarness) = Path.Combine(harness.Root, "summary-provider.json")

let private assertNoEmailSecrets (body: string) =
    Assert.DoesNotContain(emailClientSecret, body)
    Assert.DoesNotContain(emailAccessToken, body)
    Assert.DoesNotContain(emailRefreshToken, body)
    Assert.DoesNotContain(fullRecipient, body)

let private assertNoGoogleSecrets (body: string) =
    Assert.DoesNotContain(googleClientSecret, body)
    Assert.DoesNotContain(googleAccessToken, body)
    Assert.DoesNotContain(googleRefreshToken, body)

let private enableSchedule (harness: TestHarness) (projectId: Guid) (payload: string) =
    let status, body, _ = send harness HttpMethod.Put $"/api/projects/{projectId:D}/email-reading/schedule" (Some payload)
    Assert.Equal(HttpStatusCode.OK, status)
    body

let private scheduleEnabled (harness: TestHarness) (projectId: Guid) : bool =
    let status, body, _ = get harness $"/api/projects/{projectId:D}/email-reading/schedule"
    Assert.Equal(HttpStatusCode.OK, status)
    use doc = JsonDocument.Parse body
    doc.RootElement.GetProperty("enabled").GetBoolean()

let private countRows (harness: TestHarness) (table: string) (where: string) : int64 =
    use connection = new SqliteConnection(WorkspaceDb.connectionString harness.Root)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- $"SELECT count(*) FROM {table} WHERE {where}"
    Convert.ToInt64(command.ExecuteScalar())

let private coordination (harness: TestHarness) =
    harness.App.Services.GetRequiredService<LibraryCoordination>()

let private seedSchedule (harness: TestHarness) (projectId: Guid) (enabled: bool) =
    let now = DateTimeOffset(2026, 12, 15, 6, 0, 0, TimeSpan.Zero)
    let schedule : EmailReadingSchedule =
        { ProjectId = projectId
          Enabled = enabled
          TimeOfDay = "07:00"
          TimeZoneId = "UTC"
          RecurringAiConsentUtc = None
          RecurringAiProviderLabel = None
          RecurringAiServiceHost = None
          RecurringAiModel = None
          LastFiredLocalDate = None
          LastSkipReason = None
          CreatedUtc = now
          UpdatedUtc = now }
    EmailReadingRepository.upsertSchedule (coordination harness) harness.Root schedule

let private seedDelivery (harness: TestHarness) (projectId: Guid) (attempted: DateTimeOffset) : Guid =
    let id = Guid.NewGuid()
    let delivery : EmailReadingDelivery =
        { Id = id
          ProjectId = projectId
          Status = DeliveryStatus.Accepted
          Trigger = DeliveryTrigger.Manual
          AttemptedUtc = attempted
          RecipientMasked = maskedRecipient
          SourceDocumentCount = 1
          ProviderLabel = Some "Ollama (local)"
          ServiceHost = Some "127.0.0.1"
          Model = Some "qwen2.5:7b"
          GmailMessageId = Some "gmail-message-t010"
          ErrorCode = None }
    EmailReadingRepository.insertDelivery (coordination harness) harness.Root delivery
    id

[<Fact; Trait("Task", "T010")>]
let ``tri-handler isolation: Gmail connect send schedule touch only the email fake and Google connect read disconnect touch only the Google fake`` () =
    let chat = new FakeChatService(ChatScript.Reply readingSentinel)
    let google = new FakeGoogleDocsService()
    let email =
        new FakeEmailService(
            onToken = fun _ _ ->
                EmailReply(200, $"""{{"access_token":"{emailAccessToken}","refresh_token":"{emailRefreshToken}","expires_in":3600,"scope":"https://www.googleapis.com/auth/gmail.send"}}"""))
    use harness = TestHarness.Start(summaryHandler = chat, googleHandler = google, emailHandler = email)
    use noRedirect = createNoRedirectClient harness.Client.BaseAddress
    let token = csrfToken noRedirect
    let origin = sameOrigin noRedirect

    // Seed + link the F007 Google Docs side first; capture its vault bytes.
    seedConnectedGoogle harness.Root
    let googleBytesBefore = File.ReadAllBytes(googleAuthPath harness)
    let projectId, _documentId = setupProjectWithSource harness "Projeto Triplo" "triplo.pdf"
    let linkStatus, _, _ =
        sendRaw noRedirect HttpMethod.Put $"/api/projects/{projectId:D}/google-doc"
            (Some $"""{{"url":"https://docs.google.com/document/d/{googleDocId}/edit"}}""") (Some token) origin
    Assert.Equal(HttpStatusCode.OK, linkStatus)
    SummaryJobsAccess.seedLocalProvider harness.Root

    // Connect Gmail through its own OAuth flow: zero Google Docs handler calls.
    let clientStatus, _, _ =
        sendRaw noRedirect HttpMethod.Put "/api/email/client"
            (Some $"""{{"clientId":"email-client.apps.googleusercontent.com","clientSecret":"{emailClientSecret}","recipientEmail":"{fullRecipient}"}}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, clientStatus)
    Assert.Empty(google.Requests)

    let connectStatus, _, connectLocation =
        sendRaw noRedirect HttpMethod.Post "/api/email/connect" None (Some token) origin
    Assert.Equal(HttpStatusCode.Found, connectStatus)
    let emailState =
        match connectLocation with
        | Some location -> HttpUtility.ParseQueryString(Uri(location).Query)["state"]
        | None -> failwith "missing email connect Location"
    let callbackStatus, callbackBody, callbackLocation =
        sendRaw noRedirect HttpMethod.Get $"/api/email/callback?state={Uri.EscapeDataString emailState}&code=auth-code-t010" None None None
    Assert.Equal(HttpStatusCode.Found, callbackStatus)
    Assert.Equal(Some "/?email=connected", callbackLocation)
    assertNoEmailSecrets callbackBody
    Assert.Empty(google.Requests)
    let emailBytesAfterConnect = File.ReadAllBytes(emailAuthPath harness)

    // Send one reading (loopback AI: no confirmation) and enable its schedule.
    let sendStatus, sendBody, _ =
        send harness HttpMethod.Post $"/api/projects/{projectId:D}/email-reading/send" (Some """{"confirmSend":false}""")
    Assert.Equal(HttpStatusCode.Created, sendStatus)
    Assert.DoesNotContain(readingSentinel, sendBody)
    assertNoEmailSecrets sendBody
    // Exactly the one composed AI call on the summary fake and one Gmail send.
    // The linked Google Doc is read live (read-only) before composing the reading,
    // without modifying the Google Docs vault file.
    Assert.Equal(1, chat.Requests.Length)
    Assert.Equal(1, email.SendRequests.Length)
    Assert.Equal<byte[]>(googleBytesBefore, File.ReadAllBytes(googleAuthPath harness))

    enableSchedule harness projectId """{"enabled":true,"timeOfDay":"07:00","timezoneId":"UTC"}""" |> ignore
    Assert.Equal<byte[]>(googleBytesBefore, File.ReadAllBytes(googleAuthPath harness))

    // The Google Docs link is untouched by every email operation above.
    let linkGetStatus, linkGetBody, _ = get harness $"/api/projects/{projectId:D}/google-doc"
    Assert.Equal(HttpStatusCode.OK, linkGetStatus)
    use linkDoc = JsonDocument.Parse linkGetBody
    Assert.Equal(googleDocId, linkDoc.RootElement.GetProperty("linked").GetProperty("documentId").GetString())

    // Now the reverse direction: a live Google Docs read touches only the Google fake.
    let emailCallsBefore = email.Requests.Length
    let readStatus, readBody, _ =
        send harness HttpMethod.Post $"/api/projects/{projectId:D}/google-doc/read" None
    Assert.Equal(HttpStatusCode.OK, readStatus)
    assertNoGoogleSecrets readBody
    // One live read before composing the email reading + one explicit read above.
    Assert.Equal(2, google.DocsRequests.Length)
    Assert.Equal(emailCallsBefore, email.Requests.Length)
    Assert.Equal(1, chat.Requests.Length)
    Assert.Equal<byte[]>(emailBytesAfterConnect, File.ReadAllBytes(emailAuthPath harness))
    Assert.True(scheduleEnabled harness projectId)

    // Disconnecting Google Docs best-effort revokes only its own token and
    // leaves the email vault, email handler counts, and schedule intact.
    let discStatus, discBody, _ = send harness HttpMethod.Delete "/api/google/connection" None
    Assert.Equal(HttpStatusCode.OK, discStatus)
    assertNoGoogleSecrets discBody
    Assert.Equal(emailCallsBefore, email.Requests.Length)
    Assert.Equal<byte[]>(emailBytesAfterConnect, File.ReadAllBytes(emailAuthPath harness))
    Assert.True(scheduleEnabled harness projectId)
    let emailStatus, emailBody, _ = get harness "/api/email/connection"
    Assert.Equal(HttpStatusCode.OK, emailStatus)
    use emailDoc = JsonDocument.Parse emailBody
    Assert.True(emailDoc.RootElement.GetProperty("connected").GetBoolean())
    assertNoEmailSecrets emailBody

[<Fact; Trait("Task", "T010")>]
let ``project deletion cascades only its schedules and deliveries, delivery deletion removes exactly one entry, neighbours and Gmail connection survive`` () =
    let chat = new FakeChatService(ChatScript.Reply readingSentinel)
    let google = new FakeGoogleDocsService()
    let email = new FakeEmailService()
    use harness = TestHarness.Start(summaryHandler = chat, googleHandler = google, emailHandler = email)
    seedConnectedEmail harness.Root
    SummaryJobsAccess.seedLocalProvider harness.Root

    let projectA, documentA = setupProjectWithSource harness "Projeto Cascata" "cascata.pdf"
    let projectB, _documentB = setupProjectWithSource harness "Projeto Vizinho" "vizinho.pdf"

    seedSchedule harness projectA true
    seedSchedule harness projectB true
    let stamp = DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero)
    let deletedDelivery = seedDelivery harness projectA stamp
    let keptDeliveryA = seedDelivery harness projectA (stamp.AddHours(1.0))
    let keptDeliveryB = seedDelivery harness projectB stamp

    // Deleting one delivery affects exactly that entry (idempotent repeat is a no-op shape).
    let delStatus, _, _ =
        send harness HttpMethod.Delete $"/api/projects/{projectA:D}/email-reading/deliveries/{deletedDelivery:D}" None
    Assert.Equal(HttpStatusCode.NoContent, delStatus)
    Assert.Equal(1L, countRows harness "EmailReadingDeliveries" $"ProjectId = '{projectA:D}'")
    Assert.Equal(1L, countRows harness "EmailReadingDeliveries" $"ProjectId = '{projectB:D}'")
    Assert.Equal<Guid list>(
        [ keptDeliveryA ],
        EmailReadingRepository.listDeliveries harness.Root projectA |> List.map _.Id)

    // Storage-level project removal (no HTTP project-delete route; same steps
    // as the F011 cascade test: unassociate, activate the neighbour, delete
    // the ResearchProjects row and let ON DELETE CASCADE do the cleanup).
    let unassocStatus, _, _ = send harness HttpMethod.Delete $"/api/projects/{projectA:D}/documents/{documentA:D}" None
    Assert.Equal(HttpStatusCode.NoContent, unassocStatus)
    let activateStatus, _, _ = send harness HttpMethod.Put $"/api/projects/{projectB:D}/active" None
    Assert.Equal(HttpStatusCode.NoContent, activateStatus)
    do
        use connection = new SqliteConnection(WorkspaceDb.connectionString harness.Root)
        connection.Open()
        use command = connection.CreateCommand()
        command.CommandText <- $"DELETE FROM ResearchProjects WHERE Id = '{projectA:D}'"
        Assert.Equal(1, command.ExecuteNonQuery())
        use verify = connection.CreateCommand()
        verify.CommandText <- "PRAGMA foreign_key_check"
        Assert.Null(verify.ExecuteScalar())

    // Zero orphan rows anywhere; the neighbour's rows and the Gmail vault survive untouched.
    Assert.Equal(0L, countRows harness "EmailReadingSchedules" $"ProjectId = '{projectA:D}'")
    Assert.Equal(0L, countRows harness "EmailReadingDeliveries" $"ProjectId = '{projectA:D}'")
    Assert.Equal(1L, countRows harness "EmailReadingSchedules" $"ProjectId = '{projectB:D}'")
    Assert.Equal(1L, countRows harness "EmailReadingDeliveries" $"ProjectId = '{projectB:D}'")
    Assert.Equal<Guid list>(
        [ keptDeliveryB ],
        EmailReadingRepository.listDeliveries harness.Root projectB |> List.map _.Id)
    Assert.True(File.Exists(emailAuthPath harness))
    Assert.True(scheduleEnabled harness projectB)

    let goneStatus, goneBody, _ = get harness $"/api/projects/{projectA:D}/email-reading/schedule"
    Assert.Equal(HttpStatusCode.NotFound, goneStatus)
    Assert.Equal("project_not_found", ServerTestHelpers.problemCode goneBody)

[<Fact; Trait("Task", "T010")>]
let ``removing the only document and its saved summary makes the scheduled tick record no_sources with zero AI Gmail and Google calls`` () =
    let clock = EmailReadingScheduler.EmailClock(DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero))
    let chat = new FakeChatService(ChatScript.Reply readingSentinel)
    let google = new FakeGoogleDocsService()
    let email = new FakeEmailService()
    use harness =
        TestHarness.Start(
            summaryHandler = chat,
            googleHandler = google,
            emailHandler = email,
            emailClock = clock,
            emailSchedulerOptions = EmailReadingScheduler.EmailReadingSchedulerOptions(TimeSpan.FromDays(365.0)))
    seedConnectedEmail harness.Root
    SummaryJobsAccess.seedLocalProvider harness.Root
    let projectId, documentId = setupProjectWithSource harness "Projeto Sem Fontes" "sem-fontes.pdf"
    enableSchedule harness projectId """{"enabled":true,"timeOfDay":"07:00","timezoneId":"UTC"}""" |> ignore

    // Remove the project's only source: unassociate the document and delete its saved summary.
    let removeStatus, _, _ = send harness HttpMethod.Delete $"/api/projects/{projectId:D}/documents/{documentId:D}" None
    Assert.Equal(HttpStatusCode.NoContent, removeStatus)
    SummaryRepository.delete harness.Root { Project = projectId; Document = documentId }

    let tickTask = EmailSchedulerAccess.triggerTickAsync harness.App
    EmailSchedulerAccess.waitForIdleAsync harness.App |> fun t -> t.GetAwaiter().GetResult()
    tickTask.GetAwaiter().GetResult()

    let schedule =
        match EmailReadingRepository.findSchedule harness.Root projectId with
        | Some value -> value
        | None -> failwith "schedule missing"
    Assert.Equal(Some ScheduleSkipReason.NoSources, schedule.LastSkipReason)
    Assert.Equal(Some "2026-12-15", schedule.LastFiredLocalDate)
    Assert.Empty(chat.Requests)
    Assert.Empty(email.SendRequests)
    Assert.Empty(google.Requests)
    Assert.Empty(EmailReadingRepository.listDeliveries harness.Root projectId)

[<Fact; Trait("Task", "T010")>]
let ``email disconnect cancels an in-flight send, disables every schedule, deletes only the email vault, revokes best-effort, and leaves Google Docs and AI provider credentials byte-identical`` () = task {
    let chat = new FakeChatService(ChatScript.Hold readingSentinel)
    let google = new FakeGoogleDocsService()
    let email = new FakeEmailService()
    use harness = TestHarness.Start(summaryHandler = chat, googleHandler = google, emailHandler = email)
    seedConnectedEmail harness.Root
    seedConnectedGoogle harness.Root
    SummaryJobsAccess.seedLocalProvider harness.Root
    let projectId, _ = setupProjectWithSource harness "Projeto Desconexao" "desconexao.pdf"
    let otherId, _ = setupProjectWithSource harness "Projeto Desconexao Dois" "desconexao-dois.pdf"
    enableSchedule harness projectId """{"enabled":true,"timeOfDay":"07:00","timezoneId":"UTC"}""" |> ignore
    enableSchedule harness otherId """{"enabled":true,"timeOfDay":"08:00","timezoneId":"UTC"}""" |> ignore

    let googleBytesBefore = File.ReadAllBytes(googleAuthPath harness)
    let summaryBytesBefore = File.ReadAllBytes(summaryProviderPath harness)

    // Hold one manual send in flight at the AI fake, then disconnect mid-run.
    let sendTask =
        System.Threading.Tasks.Task.Run(fun () ->
            send harness HttpMethod.Post $"/api/projects/{projectId:D}/email-reading/send" (Some """{"confirmSend":false}"""))
    do! chat.Waiting

    let discStatus, discBody, _ = send harness HttpMethod.Delete "/api/email/connection" None
    Assert.Equal(HttpStatusCode.OK, discStatus)
    use discDoc = JsonDocument.Parse discBody
    Assert.True(discDoc.RootElement.GetProperty("revocationConfirmed").GetBoolean())
    Assert.Equal(2, discDoc.RootElement.GetProperty("disabledSchedules").GetInt32())
    assertNoEmailSecrets discBody
    Assert.DoesNotContain(readingSentinel, discBody)

    // The held send is cancelled before any Gmail submission and records no delivery.
    do! chat.Cancelled
    let! sendStatus, sendBody, _ = sendTask
    Assert.Equal(HttpStatusCode.Conflict, sendStatus)
    Assert.Equal("email_not_connected", ServerTestHelpers.problemCode sendBody)
    Assert.DoesNotContain(readingSentinel, sendBody)
    assertNoEmailSecrets sendBody
    Assert.Empty(email.SendRequests)
    Assert.Empty(EmailReadingRepository.listDeliveries harness.Root projectId)

    // Local Gmail vault deleted, best-effort revoke attempted once with the refresh token.
    Assert.False(File.Exists(emailAuthPath harness))
    let revokeReq = Assert.Single email.RevokeRequests
    Assert.Contains($"token={Uri.EscapeDataString emailRefreshToken}", revokeReq.Body)

    // Every schedule disabled; F007 Google vault and F013 AI provider file untouched.
    Assert.False(scheduleEnabled harness projectId)
    Assert.False(scheduleEnabled harness otherId)
    Assert.Equal<byte[]>(googleBytesBefore, File.ReadAllBytes(googleAuthPath harness))
    Assert.Equal<byte[]>(summaryBytesBefore, File.ReadAllBytes(summaryProviderPath harness))
    Assert.Empty(google.Requests)

    let googleStatus, googleBody, _ = get harness "/api/google/connection"
    Assert.Equal(HttpStatusCode.OK, googleStatus)
    use googleDoc = JsonDocument.Parse googleBody
    Assert.True(googleDoc.RootElement.GetProperty("connected").GetBoolean())
    assertNoGoogleSecrets googleBody

    let emailStatus, emailAfterBody, _ = get harness "/api/email/connection"
    Assert.Equal(HttpStatusCode.OK, emailStatus)
    use emailAfterDoc = JsonDocument.Parse emailAfterBody
    Assert.False(emailAfterDoc.RootElement.GetProperty("connected").GetBoolean())
    assertNoEmailSecrets emailAfterBody
}

[<Fact; Trait("Task", "T010")>]
let ``library ZIP export contains no email auth secrets tokens recipient schedule delivery rows reading or Google Docs material`` () = task {
    let chat = new FakeChatService(ChatScript.Reply readingSentinel)
    let google = new FakeGoogleDocsService()
    let email = new FakeEmailService()
    use harness = TestHarness.Start(summaryHandler = chat, googleHandler = google, emailHandler = email)
    seedConnectedEmail harness.Root
    seedConnectedGoogle harness.Root
    SummaryJobsAccess.seedProvider harness.Root
    let projectId, _ = setupProjectWithSource harness "Projeto Exportacao" "exportavel.pdf"

    // One real accepted delivery + enabled schedule + Google link, so any
    // export leak of email metadata/content would have data to leak.
    let sendStatus, sendBody, _ =
        send harness HttpMethod.Post $"/api/projects/{projectId:D}/email-reading/send" (Some """{"confirmSend":true}""")
    Assert.Equal(HttpStatusCode.Created, sendStatus)
    Assert.DoesNotContain(readingSentinel, sendBody)
    Assert.Equal(1, email.SendRequests.Length)
    enableSchedule harness projectId """{"enabled":true,"timeOfDay":"07:00","timezoneId":"UTC","confirmRecurringAi":true}""" |> ignore
    let linkStatus, _, _ =
        send harness HttpMethod.Put $"/api/projects/{projectId:D}/google-doc"
            (Some $"""{{"url":"https://docs.google.com/document/d/{googleDocId}/edit"}}""")
    Assert.Equal(HttpStatusCode.OK, linkStatus)

    use request = new HttpRequestMessage(HttpMethod.Post, "/api/library/export")
    request.Headers.Add("Origin", harness.Client.BaseAddress.GetLeftPart(UriPartial.Authority))
    request.Headers.Add("X-CSRF-TOKEN", csrfToken harness.Client)
    use! exportResponse = harness.Client.SendAsync(request)
    Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode)
    Assert.Equal("application/zip", exportResponse.Content.Headers.ContentType.MediaType)
    use! zipStream = exportResponse.Content.ReadAsStreamAsync()
    use zip = new ZipArchive(zipStream, ZipArchiveMode.Read)
    Assert.Contains(zip.Entries, fun entry -> entry.FullName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
    for entry in zip.Entries do
        let name = entry.FullName
        Assert.DoesNotContain("email-reading-auth", name, StringComparison.OrdinalIgnoreCase)
        Assert.DoesNotContain("google-docs-auth", name, StringComparison.OrdinalIgnoreCase)
        Assert.DoesNotContain("summary-provider", name, StringComparison.OrdinalIgnoreCase)
        Assert.DoesNotContain("EmailReading", name, StringComparison.OrdinalIgnoreCase)
        Assert.DoesNotContain("deliver", name, StringComparison.OrdinalIgnoreCase)
        if not (name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) then
            use reader = new StreamReader(entry.Open(), Encoding.UTF8)
            let entryText = reader.ReadToEnd()
            for canary in
                [ emailClientSecret; emailAccessToken; emailRefreshToken; fullRecipient; maskedRecipient
                  googleClientSecret; googleAccessToken; googleRefreshToken; googleDocId
                  readingSentinel; "test-api-key"; "email-reading-auth"; "EmailReadingSchedules"; "EmailReadingDeliveries" ] do
                Assert.DoesNotContain(canary, entryText)
}

[<Fact; Trait("Task", "T010")>]
let ``zero reading persistence outside the email vault and zero secret recipient reading or PDF text in logs or responses, uncertain sends exactly once with no retries`` () =
    let chatCanary = readingSentinel
    let chat = new FakeChatService(ChatScript.Reply chatCanary)
    let email = new FakeEmailService(onSend = fun _ _ -> EmailStatus 500)
    let logs = new CapturingProvider()
    use harness =
        TestHarness.Start(
            summaryHandler = chat,
            emailHandler = email,
            configureBuilder = fun builder -> builder.Logging.AddProvider(logs) |> ignore)
    seedConnectedEmail harness.Root
    SummaryJobsAccess.seedLocalProvider harness.Root
    let projectId, _ = setupProjectWithSource harness "Projeto Higiene" "higiene.pdf"

    let responses = ResizeArray<string>()

    let connStatus, connBody, _ = get harness "/api/email/connection"
    Assert.Equal(HttpStatusCode.OK, connStatus)
    responses.Add(connBody)

    // Uncertain outcome: exactly one Gmail submission, recorded once, never retried.
    let sendStatus, sendBody, _ =
        send harness HttpMethod.Post $"/api/projects/{projectId:D}/email-reading/send" (Some """{"confirmSend":false}""")
    Assert.Equal(HttpStatusCode.Accepted, sendStatus)
    responses.Add(sendBody)
    use sendDoc = JsonDocument.Parse sendBody
    let delivery = sendDoc.RootElement.GetProperty("delivery")
    Assert.Equal("uncertain", delivery.GetProperty("status").GetString())
    Assert.Equal("gmail_ambiguous", delivery.GetProperty("errorCode").GetString())
    Assert.Equal(1, email.SendRequests.Length)
    Assert.Equal(1, chat.Requests.Length)

    let listStatus, listBody, _ = get harness $"/api/projects/{projectId:D}/email-reading/deliveries"
    Assert.Equal(HttpStatusCode.OK, listStatus)
    responses.Add(listBody)
    use listDoc = JsonDocument.Parse listBody
    Assert.Equal(1, listDoc.RootElement.GetProperty("deliveries").GetArrayLength())
    Assert.Equal("uncertain", listDoc.RootElement.GetProperty("deliveries").[0].GetProperty("status").GetString())

    enableSchedule harness projectId """{"enabled":true,"timeOfDay":"07:00","timezoneId":"UTC"}""" |> responses.Add
    let schedStatus, schedBody, _ = get harness $"/api/projects/{projectId:D}/email-reading/schedule"
    Assert.Equal(HttpStatusCode.OK, schedStatus)
    responses.Add(schedBody)

    // Subsequent reads/schedule writes caused no retry: still exactly one submission.
    Assert.Equal(1, email.SendRequests.Length)
    Assert.Equal(1, chat.Requests.Length)

    // (1) HTTP responses: no reading, PDF text, saved-summary text, full recipient, or secrets.
    for canary in [ chatCanary; pdfTextSentinel; summaryText; fullRecipient; emailClientSecret; emailAccessToken; emailRefreshToken ] do
        for body in responses do
            Assert.DoesNotContain(canary, body)

    // (2) Host logs: same canaries, case-insensitive, across the whole flow.
    Assert.NotEmpty(logs.Lines)
    for canary in [ chatCanary; pdfTextSentinel; summaryText; fullRecipient; emailClientSecret; emailAccessToken; emailRefreshToken ] do
        Assert.DoesNotContain(logs.Lines, fun line -> line.Contains(canary, StringComparison.OrdinalIgnoreCase))

    // (3) Disk: the composed reading exists nowhere; each email secret and the
    // full recipient exist in exactly one file — the owner-only email vault.
    // (PDF text and saved-summary text legitimately persist in the library
    // PDF/index/summary store, so they are canaries for logs/responses only.)
    let filesByName =
        Directory.GetFiles(harness.Root, "*", SearchOption.AllDirectories)
        |> Array.choose (fun path -> tryReadShared path |> Option.map (fun text -> Path.GetFileName(path), text))
    Assert.NotEmpty(filesByName)
    for canary in [ chatCanary ] do
        Assert.DoesNotContain(filesByName, fun (_name, text) -> text.Contains(canary))
    for canary in [ fullRecipient; emailClientSecret; emailAccessToken; emailRefreshToken ] do
        let holders =
            filesByName
            |> Array.filter (fun (_name, text) -> text.Contains(canary))
            |> Array.map fst
            |> Array.toList
        Assert.Equal<string list>([ "email-reading-auth.json" ], holders)
