/// HTTP contract tests for F009 email-reading routes (T006).
/// Covers the OAuth client/connect/callback/disconnect flow, send-now
/// (cloud confirmation + loopback + uncertain/certain outcomes), schedule
/// CRUD, delivery history, and the host security surface (antiforgery,
/// Origin/Host, `Cache-Control: no-store`, zero secrets/bodies returned).
module LexScholar.Server.Tests.EmailReadingContractTests

open System
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Text.Json
open System.Web
open Microsoft.Extensions.DependencyInjection
open UglyToad.PdfPig.Core
open UglyToad.PdfPig.Fonts.Standard14Fonts
open UglyToad.PdfPig.Writer
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure
open Xunit

let private fullRecipient = "pesquisador@exemplo.org"
let private maskedRecipient = "p***@exemplo.org"
let private clientSecret = "GOCSPX-EMAIL-SENTINEL-T006"
let private accessToken = "ya29.EMAIL-ACCESS-T006"
let private refreshToken = "1//EMAIL-REFRESH-T006"

let private csrfToken (client: HttpClient) =
    use response = client.GetAsync("/api/antiforgery").GetAwaiter().GetResult()
    use json = JsonDocument.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())
    json.RootElement.GetProperty("requestToken").GetString()

let private sameOrigin (client: HttpClient) =
    Some (client.BaseAddress.GetLeftPart(UriPartial.Authority))

let private sendRaw (client: HttpClient) (method: HttpMethod) (path: string) (body: string option) (csrf: string option) (origin: string option) =
    use message = new HttpRequestMessage(method, path)
    origin |> Option.iter (fun value -> message.Headers.TryAddWithoutValidation("Origin", value) |> ignore)
    csrf |> Option.iter (fun value -> message.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", value) |> ignore)
    body |> Option.iter (fun content -> message.Content <- new StringContent(content, Encoding.UTF8, "application/json"))
    let response = client.Send(message)
    let text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    let cacheControl =
        if isNull response.Headers.CacheControl then ""
        else response.Headers.CacheControl.ToString()
    let location =
        if isNull response.Headers.Location then None
        else Some (response.Headers.Location.ToString())
    let status = response.StatusCode
    response.Dispose()
    status, text, cacheControl, location

let private createNoRedirectClient (baseAddress: Uri) =
    let handler = new SocketsHttpHandler(AllowAutoRedirect = false, UseCookies = true)
    new HttpClient(handler, true, BaseAddress = baseAddress)

let private createProject (client: HttpClient) (name: string) =
    let token = csrfToken client
    let status, body, _, _ =
        sendRaw client HttpMethod.Post "/api/projects"
            (Some (JsonSerializer.Serialize({| name = name |})))
            (Some token) (sameOrigin client)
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
    let status, body, _, _ =
        sendRaw client HttpMethod.Post $"/api/projects/{projectId:D}/documents" (Some payload)
            (Some (csrfToken client)) (sameOrigin client)
    Assert.Equal(HttpStatusCode.Created, status)

let private seedConnectedEmail (root: string) =
    let record : EmailReadingAccess.EmailAuthRecord =
        { Client = { ClientId = "email-client.apps.googleusercontent.com"; ClientSecret = clientSecret }
          Recipient = { Value = fullRecipient }
          Tokens =
            Some
                { AccessToken = accessToken
                  RefreshToken = refreshToken
                  ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1.0)
                  Scope = GmailSendScope.value } }
    EmailReadingAuthStore.save root record

let private seedClientOnly (root: string) =
    let record : EmailReadingAccess.EmailAuthRecord =
        { Client = { ClientId = "email-client.apps.googleusercontent.com"; ClientSecret = clientSecret }
          Recipient = { Value = fullRecipient }
          Tokens = None }
    EmailReadingAuthStore.save root record

let private seedSavedSummary (root: string) (projectId: Guid) (documentId: Guid) (text: string) =
    let summary : StoredSummary =
        { DocumentId = documentId
          Points = [ { Text = text; Pages = [ 1 ] } ]
          PagesCovered = [ 1 ]
          UnreadablePages = []
          OmittedPoints = 0
          GeneratedAt = DateTimeOffset.UtcNow
          ServiceHost = "127.0.0.1"
          Model = "qwen2.5:7b" }
    SummaryRepository.save root { Project = projectId; Document = documentId } summary

let private setupProjectWithSource (client: HttpClient) (root: string) (projectName: string) (fileName: string) : Guid * Guid =
    let projectId = createProject client projectName
    let documentId = uploadPdf client fileName (makePdf [ "Texto substantivo da fonte sobre o tema." ])
    associate client projectId documentId
    seedSavedSummary root projectId documentId "Resumo salvo substantivo da fonte."
    projectId, documentId

let private assertNoSecrets (body: string) =
    Assert.DoesNotContain(clientSecret, body)
    Assert.DoesNotContain(accessToken, body)
    Assert.DoesNotContain(refreshToken, body)
    Assert.DoesNotContain(fullRecipient, body)

[<Fact; Trait("Task", "T006")>]
let ``connection status, client validation, oversized bodies, and host antiforgery/origin enforcement`` () =
    use fake = new FakeEmailService()
    use harness = TestHarness.Start(emailHandler = fake)
    let client = harness.Client
    let token = csrfToken client
    let origin = sameOrigin client

    // Unconfigured status, masked shape, no-store.
    let st, body, cc, _ = sendRaw client HttpMethod.Get "/api/email/connection" None None None
    Assert.Equal(HttpStatusCode.OK, st)
    Assert.Contains("no-store", cc, StringComparison.OrdinalIgnoreCase)
    use doc = JsonDocument.Parse body
    Assert.False(doc.RootElement.GetProperty("clientConfigured").GetBoolean())
    Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("clientId").ValueKind)
    Assert.False(doc.RootElement.GetProperty("connected").GetBoolean())
    Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("recipientMasked").ValueKind)

    // Connect before client config -> 409 email_client_not_configured (contract route).
    let preStatus, preBody, preCc, _ =
        sendRaw client HttpMethod.Post "/api/email/connect" None (Some token) origin
    Assert.Equal(HttpStatusCode.Conflict, preStatus)
    Assert.Contains("no-store", preCc, StringComparison.OrdinalIgnoreCase)
    Assert.Equal("email_client_not_configured", ServerTestHelpers.problemCode preBody)

    // Unsafe routes enforce the host antiforgery/Origin middleware (403 from HostSecurity).
    let projectId = createProject client "Projeto Segurança"
    let noCsrfPut, _, _, _ =
        sendRaw client HttpMethod.Put "/api/email/client"
            (Some $"""{{"clientId":"c","clientSecret":"s","recipientEmail":"{fullRecipient}"}}""") None origin
    Assert.Equal(HttpStatusCode.Forbidden, noCsrfPut)
    let noCsrfConnect, _, _, _ = sendRaw client HttpMethod.Post "/api/email/connect" None None origin
    Assert.Equal(HttpStatusCode.Forbidden, noCsrfConnect)
    let noCsrfDelete, _, _, _ = sendRaw client HttpMethod.Delete "/api/email/connection" None None origin
    Assert.Equal(HttpStatusCode.Forbidden, noCsrfDelete)
    let noCsrfSend, _, _, _ =
        sendRaw client HttpMethod.Post $"/api/projects/{projectId:D}/email-reading/send" (Some "{}") None origin
    Assert.Equal(HttpStatusCode.Forbidden, noCsrfSend)
    let noCsrfSchedule, _, _, _ =
        sendRaw client HttpMethod.Put $"/api/projects/{projectId:D}/email-reading/schedule"
            (Some """{"enabled":false,"timeOfDay":"07:00","timezoneId":"UTC"}""") None origin
    Assert.Equal(HttpStatusCode.Forbidden, noCsrfSchedule)
    let badOrigin, badOriginBody, _, _ =
        sendRaw client HttpMethod.Put "/api/email/client"
            (Some $"""{{"clientId":"c","clientSecret":"s","recipientEmail":"{fullRecipient}"}}""")
            (Some token) (Some "http://evil.example")
    Assert.Equal(HttpStatusCode.Forbidden, badOrigin)
    Assert.Equal("invalid_origin", ServerTestHelpers.problemCode badOriginBody)

    // Validation: bad recipient / missing client id -> 400 invalid_email_client, secret never echoed.
    let badBodies =
        [ $"""{{"clientId":"email-client.apps.googleusercontent.com","clientSecret":"{clientSecret}","recipientEmail":"not-an-email"}}"""
          $"""{{"clientId":"  ","clientSecret":"{clientSecret}","recipientEmail":"{fullRecipient}"}}"""
          $"""{{"clientId":"email-client.apps.googleusercontent.com","clientSecret":"{clientSecret}"}}""" ]
    for payload in badBodies do
        let bst, bbody, bcc, _ = sendRaw client HttpMethod.Put "/api/email/client" (Some payload) (Some token) origin
        Assert.Equal(HttpStatusCode.BadRequest, bst)
        Assert.Contains("no-store", bcc, StringComparison.OrdinalIgnoreCase)
        Assert.Equal("invalid_email_client", ServerTestHelpers.problemCode bbody)
        assertNoSecrets bbody

    // Oversized client body -> 413 payload_too_large.
    let oversized = $"""{{"clientId":"{String('a', 17000)}","clientSecret":"{clientSecret}","recipientEmail":"{fullRecipient}"}}"""
    let oStatus, oBody, oCc, _ = sendRaw client HttpMethod.Put "/api/email/client" (Some oversized) (Some token) origin
    Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oStatus)
    Assert.Contains("no-store", oCc, StringComparison.OrdinalIgnoreCase)
    Assert.Equal("payload_too_large", ServerTestHelpers.problemCode oBody)
    assertNoSecrets oBody

    // Valid save via the contracted route: masked recipient, secret never echoed, zero outbound calls.
    let okStatus, okBody, okCc, _ =
        sendRaw client HttpMethod.Put "/api/email/client"
            (Some $"""{{"clientId":"email-client.apps.googleusercontent.com","clientSecret":"{clientSecret}","recipientEmail":"{fullRecipient}"}}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, okStatus)
    Assert.Contains("no-store", okCc, StringComparison.OrdinalIgnoreCase)
    assertNoSecrets okBody
    use okDoc = JsonDocument.Parse okBody
    Assert.True(okDoc.RootElement.GetProperty("clientConfigured").GetBoolean())
    Assert.Equal("email-client.apps.googleusercontent.com", okDoc.RootElement.GetProperty("clientId").GetString())
    Assert.False(okDoc.RootElement.GetProperty("connected").GetBoolean())
    Assert.Equal(maskedRecipient, okDoc.RootElement.GetProperty("recipientMasked").GetString())
    Assert.Empty(fake.Requests)

    // Only exact contracted routes exist: former alias paths answer 404.
    let aliasClientStatus, _, _, _ =
        sendRaw client HttpMethod.Put "/api/email/connection/client"
            (Some $"""{{"clientId":"c","clientSecret":"s","recipientEmail":"{fullRecipient}"}}""") (Some token) origin
    Assert.Equal(HttpStatusCode.NotFound, aliasClientStatus)
    let aliasSendStatus, _, _, _ =
        sendRaw client HttpMethod.Post $"/api/projects/{projectId:D}/email-readings/send" (Some "{}") (Some token) origin
    Assert.Equal(HttpStatusCode.NotFound, aliasSendStatus)

[<Fact; Trait("Task", "T006")>]
let ``OAuth start uses LocalPort redirect_uri gmail.send scope and S256, callback handles denied reused state and connected, disconnect returns revocation shape`` () =
    let authCode = "auth-code-t006"
    use fake =
        new FakeEmailService(
            onToken = fun _ _ ->
                EmailReply(200, $"""{{"access_token":"{accessToken}","refresh_token":"{refreshToken}","expires_in":3600,"scope":"https://www.googleapis.com/auth/gmail.send"}}"""))
    use harness = TestHarness.Start(emailHandler = fake)
    SummaryJobsAccess.seedLocalProvider harness.Root
    use client = createNoRedirectClient harness.Client.BaseAddress
    let token = csrfToken client
    let origin = sameOrigin client

    let saveStatus, _, _, _ =
        sendRaw client HttpMethod.Put "/api/email/client"
            (Some $"""{{"clientId":"email-client.apps.googleusercontent.com","clientSecret":"{clientSecret}","recipientEmail":"{fullRecipient}"}}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, saveStatus)

    // Start via the contracted route: 302 to Google with LocalPort-derived redirect_uri.
    let c1Status, _, c1Cc, c1Loc =
        sendRaw client HttpMethod.Post "/api/email/connect" None (Some token) origin
    Assert.Equal(HttpStatusCode.Found, c1Status)
    Assert.Contains("no-store", c1Cc, StringComparison.OrdinalIgnoreCase)
    let location1 = match c1Loc with Some value -> value | None -> failwith "missing Location header"
    let authUrl1 = Uri(location1)
    let q1 = HttpUtility.ParseQueryString(authUrl1.Query)
    Assert.Equal("accounts.google.com", authUrl1.Host)
    Assert.Equal("email-client.apps.googleusercontent.com", q1["client_id"])
    Assert.Equal($"http://127.0.0.1:{harness.Client.BaseAddress.Port}/api/email/callback", q1["redirect_uri"])
    Assert.Equal("code", q1["response_type"])
    Assert.Equal(GmailSendScope.value, q1["scope"])
    Assert.Equal("S256", q1["code_challenge_method"])
    let state1 = q1["state"]
    Assert.False(String.IsNullOrWhiteSpace state1)

    // Denied consent -> /?email=denied, and the state is consumed (reuse fails).
    let denyStatus, _, denyCc, denyLoc =
        sendRaw client HttpMethod.Get $"/api/email/callback?state={Uri.EscapeDataString state1}&error=access_denied" None None None
    Assert.Equal(HttpStatusCode.Found, denyStatus)
    Assert.Contains("no-store", denyCc, StringComparison.OrdinalIgnoreCase)
    Assert.Equal(Some "/?email=denied", denyLoc)

    let replayStatus, _, _, replayLoc =
        sendRaw client HttpMethod.Get $"/api/email/callback?state={Uri.EscapeDataString state1}&code={Uri.EscapeDataString authCode}" None None None
    Assert.Equal(HttpStatusCode.Found, replayStatus)
    Assert.Equal(Some "/?email=failed", replayLoc)

    // Invalid state -> failed.
    let badStateStatus, _, _, badStateLoc =
        sendRaw client HttpMethod.Get "/api/email/callback?state=bogus-state&code=whatever" None None None
    Assert.Equal(HttpStatusCode.Found, badStateStatus)
    Assert.Equal(Some "/?email=failed", badStateLoc)

    // Granted consent via the contract route -> connected, token exchanged once with PKCE verifier.
    let c2Status, _, _, c2Loc = sendRaw client HttpMethod.Post "/api/email/connect" None (Some token) origin
    Assert.Equal(HttpStatusCode.Found, c2Status)
    let location2 = match c2Loc with Some value -> value | None -> failwith "missing Location header"
    let state2 = HttpUtility.ParseQueryString(Uri(location2).Query)["state"]

    let okStatus, okBody, okCc, okLoc =
        sendRaw client HttpMethod.Get $"/api/email/callback?state={Uri.EscapeDataString state2}&code={Uri.EscapeDataString authCode}" None None None
    Assert.Equal(HttpStatusCode.Found, okStatus)
    Assert.Contains("no-store", okCc, StringComparison.OrdinalIgnoreCase)
    Assert.Equal(Some "/?email=connected", okLoc)
    assertNoSecrets okBody

    let tokenReq = Assert.Single fake.TokenRequests
    Assert.Contains("grant_type=authorization_code", tokenReq.Body)
    Assert.Contains($"code={Uri.EscapeDataString authCode}", tokenReq.Body)
    Assert.Contains("code_verifier=", tokenReq.Body)
    let expectedRedirectUri = $"http://127.0.0.1:{harness.Client.BaseAddress.Port}/api/email/callback"
    Assert.Contains($"redirect_uri={Uri.EscapeDataString expectedRedirectUri}", tokenReq.Body)

    let stStatus, stBody, _, _ = sendRaw client HttpMethod.Get "/api/email/connection" None None None
    Assert.Equal(HttpStatusCode.OK, stStatus)
    assertNoSecrets stBody
    use stDoc = JsonDocument.Parse stBody
    Assert.True(stDoc.RootElement.GetProperty("connected").GetBoolean())
    Assert.Equal(maskedRecipient, stDoc.RootElement.GetProperty("recipientMasked").GetString())

    // Enable a schedule, then disconnect: 200 { revocationConfirmed, disabledSchedules }.
    let projectId = createProject client "Projeto Disconnect"
    let schedStatus, _, _, _ =
        sendRaw client HttpMethod.Put $"/api/projects/{projectId:D}/email-reading/schedule"
            (Some """{"enabled":true,"timeOfDay":"07:00","timezoneId":"UTC"}""") (Some token) origin
    Assert.Equal(HttpStatusCode.OK, schedStatus)
    Assert.True(System.IO.File.Exists(System.IO.Path.Combine(harness.Root, "email-reading-auth.json")))

    let dStatus, dBody, dCc, _ = sendRaw client HttpMethod.Delete "/api/email/connection" None (Some token) origin
    Assert.Equal(HttpStatusCode.OK, dStatus)
    Assert.Contains("no-store", dCc, StringComparison.OrdinalIgnoreCase)
    assertNoSecrets dBody
    use dDoc = JsonDocument.Parse dBody
    Assert.True(dDoc.RootElement.GetProperty("revocationConfirmed").GetBoolean())
    Assert.Equal(1, dDoc.RootElement.GetProperty("disabledSchedules").GetInt32())
    Assert.False(System.IO.File.Exists(System.IO.Path.Combine(harness.Root, "email-reading-auth.json")))
    let revokeReq = Assert.Single fake.RevokeRequests
    Assert.Contains($"token={Uri.EscapeDataString refreshToken}", revokeReq.Body)

    let gStatus, gBody, _, _ = sendRaw client HttpMethod.Get $"/api/projects/{projectId:D}/email-reading/schedule" None None None
    Assert.Equal(HttpStatusCode.OK, gStatus)
    use gDoc = JsonDocument.Parse gBody
    Assert.False(gDoc.RootElement.GetProperty("enabled").GetBoolean())

    // Idempotent second disconnect: no token to revoke -> confirmed true, zero schedules.
    let d2Status, d2Body, _, _ = sendRaw client HttpMethod.Delete "/api/email/connection" None (Some token) origin
    Assert.Equal(HttpStatusCode.OK, d2Status)
    use d2Doc = JsonDocument.Parse d2Body
    Assert.True(d2Doc.RootElement.GetProperty("revocationConfirmed").GetBoolean())
    Assert.Equal(0, d2Doc.RootElement.GetProperty("disabledSchedules").GetInt32())

[<Fact; Trait("Task", "T006")>]
let ``send-now cloud preview then confirmed accepted and local loopback accepted, with delivery list and delete without leaking reading or recipient`` () =
    let readingCanary = "LEITURA-CANARIO-T006"
    let chat = new FakeChatService(ChatScript.Reply readingCanary)
    let email = new FakeEmailService()
    use harness = TestHarness.Start(summaryHandler = chat, emailHandler = email)
    seedConnectedEmail harness.Root
    SummaryJobsAccess.seedProvider harness.Root
    let projectId, _ = setupProjectWithSource harness.Client harness.Root "Projeto Envio" "lei.pdf"

    // Cloud without confirmation -> 409 preview carrying provider/sources/masked recipient only.
    let pStatus, pBody, pCc, _ =
        sendRaw harness.Client HttpMethod.Post $"/api/projects/{projectId:D}/email-reading/send"
            (Some """{"confirmSend":false}""") (Some (csrfToken harness.Client)) (sameOrigin harness.Client)
    Assert.Equal(HttpStatusCode.Conflict, pStatus)
    Assert.Contains("no-store", pCc, StringComparison.OrdinalIgnoreCase)
    Assert.DoesNotContain(readingCanary, pBody)
    assertNoSecrets pBody
    use pDoc = JsonDocument.Parse pBody
    Assert.Equal("confirmation_required", pDoc.RootElement.GetProperty("code").GetString())
    Assert.Contains("The reading will be composed", pDoc.RootElement.GetProperty("detail").GetString())
    Assert.Equal("Google Gemini", pDoc.RootElement.GetProperty("providerLabel").GetString())
    Assert.Equal("generativelanguage.googleapis.com", pDoc.RootElement.GetProperty("serviceHost").GetString())
    Assert.Equal("gemini-3.5-flash-lite", pDoc.RootElement.GetProperty("model").GetString())
    Assert.Equal(maskedRecipient, pDoc.RootElement.GetProperty("recipientMasked").GetString())
    let previewSources =
        [ for s in pDoc.RootElement.GetProperty("sources").EnumerateArray() -> s.GetProperty("fileName").GetString() ]
    Assert.Equal<string list>([ "lei.pdf" ], previewSources)
    Assert.Empty(chat.Requests)
    Assert.Empty(email.SendRequests)

    // Confirmed cloud send via the contracted route -> 201 accepted, exactly one AI + one Gmail call.
    let sStatus, sBody, sCc, _ =
        sendRaw harness.Client HttpMethod.Post $"/api/projects/{projectId:D}/email-reading/send"
            (Some """{"confirmSend":true}""") (Some (csrfToken harness.Client)) (sameOrigin harness.Client)
    Assert.Equal(HttpStatusCode.Created, sStatus)
    Assert.Contains("no-store", sCc, StringComparison.OrdinalIgnoreCase)
    Assert.DoesNotContain(readingCanary, sBody)
    assertNoSecrets sBody
    use sDoc = JsonDocument.Parse sBody
    Assert.Equal("accepted", sDoc.RootElement.GetProperty("outcome").GetString())
    let delivery = sDoc.RootElement.GetProperty("delivery")
    let deliveryId = delivery.GetProperty("id").GetGuid()
    Assert.Equal("accepted", delivery.GetProperty("status").GetString())
    Assert.Equal("manual", delivery.GetProperty("trigger").GetString())
    Assert.Equal(maskedRecipient, delivery.GetProperty("recipientMasked").GetString())
    Assert.Equal(1, delivery.GetProperty("sourceDocumentCount").GetInt32())
    Assert.Equal("gmail-message-1", delivery.GetProperty("gmailMessageId").GetString())
    Assert.Equal(JsonValueKind.Null, delivery.GetProperty("errorCode").ValueKind)
    Assert.Equal(1, chat.Requests.Length)
    Assert.Equal(1, email.SendRequests.Length)
    let gmailReq = email.SendRequests[0]
    Assert.Equal(Some $"Bearer {accessToken}", gmailReq.Authorization)
    Assert.Contains("\"raw\"", gmailReq.Body)

    // Delivery list shows the metadata row; deleting it removes exactly that entry.
    let lStatus, lBody, lCc, _ =
        sendRaw harness.Client HttpMethod.Get $"/api/projects/{projectId:D}/email-reading/deliveries" None None None
    Assert.Equal(HttpStatusCode.OK, lStatus)
    Assert.Contains("no-store", lCc, StringComparison.OrdinalIgnoreCase)
    assertNoSecrets lBody
    Assert.DoesNotContain(readingCanary, lBody)
    use lDoc = JsonDocument.Parse lBody
    Assert.Equal(1, lDoc.RootElement.GetProperty("deliveries").GetArrayLength())
    let listedId = lDoc.RootElement.GetProperty("deliveries").[0].GetProperty("id").GetGuid()
    Assert.Equal(deliveryId, listedId)

    let delStatus, _, delCc, _ =
        sendRaw harness.Client HttpMethod.Delete $"/api/projects/{projectId:D}/email-reading/deliveries/{deliveryId:D}"
            None (Some (csrfToken harness.Client)) (sameOrigin harness.Client)
    Assert.Equal(HttpStatusCode.NoContent, delStatus)
    Assert.Contains("no-store", delCc, StringComparison.OrdinalIgnoreCase)

    let l2Status, l2Body, _, _ =
        sendRaw harness.Client HttpMethod.Get $"/api/projects/{projectId:D}/email-reading/deliveries" None None None
    Assert.Equal(HttpStatusCode.OK, l2Status)
    use l2Doc = JsonDocument.Parse l2Body
    Assert.Equal(0, l2Doc.RootElement.GetProperty("deliveries").GetArrayLength())

    // Loopback AI proceeds with no confirmation (fresh harness state: local provider).
    SummaryJobsAccess.seedLocalProvider harness.Root
    let localStatus, localBody, localCc, _ =
        sendRaw harness.Client HttpMethod.Post $"/api/projects/{projectId:D}/email-reading/send"
            (Some """{"confirmSend":false}""") (Some (csrfToken harness.Client)) (sameOrigin harness.Client)
    Assert.Equal(HttpStatusCode.Created, localStatus)
    Assert.Contains("no-store", localCc, StringComparison.OrdinalIgnoreCase)
    Assert.DoesNotContain(readingCanary, localBody)
    use localDoc = JsonDocument.Parse localBody
    Assert.Equal("accepted", localDoc.RootElement.GetProperty("outcome").GetString())
    Assert.Equal(2, chat.Requests.Length)
    Assert.Equal(2, email.SendRequests.Length)

[<Fact; Trait("Task", "T006")>]
let ``send-now returns gmail_unavailable when pre-send refresh fails without recording or delivering`` () =
    let chat = new FakeChatService(ChatScript.Reply "Leitura substantiva para envio.")
    use email = new FakeEmailService(onToken = fun _ _ -> EmailStatus 503)
    use harness = TestHarness.Start(summaryHandler = chat, emailHandler = email)
    let expired : EmailReadingAccess.EmailAuthRecord =
        { Client = { ClientId = "email-client.apps.googleusercontent.com"; ClientSecret = clientSecret }
          Recipient = { Value = fullRecipient }
          Tokens =
            Some
                { AccessToken = accessToken
                  RefreshToken = refreshToken
                  ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-10.0)
                  Scope = GmailSendScope.value } }
    EmailReadingAuthStore.save harness.Root expired
    SummaryJobsAccess.seedLocalProvider harness.Root
    let projectId, _ = setupProjectWithSource harness.Client harness.Root "Projeto Refresh" "refresh.pdf"
    let status, body, _, _ =
        sendRaw harness.Client HttpMethod.Post $"/api/projects/{projectId:D}/email-reading/send"
            (Some "{}") (Some (csrfToken harness.Client)) (sameOrigin harness.Client)
    Assert.Equal(HttpStatusCode.ServiceUnavailable, status)
    Assert.Equal("gmail_unavailable", ServerTestHelpers.problemCode body)
    Assert.Empty(email.SendRequests)
    Assert.Empty(EmailReadingRepository.listDeliveries harness.Root projectId)

[<Fact; Trait("Task", "T006")>]
let ``send-now uncertain returns 202 with one Gmail call and certain rejection returns 502 gmail_rejected with failed delivery`` () =
    let chat = new FakeChatService(ChatScript.Reply "Leitura substantiva para envio.")
    let email =
        new FakeEmailService(onSend = fun call _ ->
            if call = 1 then EmailStatus 500 else EmailStatus 403)
    use harness = TestHarness.Start(summaryHandler = chat, emailHandler = email)
    seedConnectedEmail harness.Root
    SummaryJobsAccess.seedLocalProvider harness.Root
    let projectId, _ = setupProjectWithSource harness.Client harness.Root "Projeto Incerto" "edital.pdf"
    let token = csrfToken harness.Client
    let origin = sameOrigin harness.Client

    let uStatus, uBody, uCc, _ =
        sendRaw harness.Client HttpMethod.Post $"/api/projects/{projectId:D}/email-reading/send"
            (Some """{"confirmSend":false}""") (Some token) origin
    Assert.Equal(HttpStatusCode.Accepted, uStatus)
    Assert.Contains("no-store", uCc, StringComparison.OrdinalIgnoreCase)
    use uDoc = JsonDocument.Parse uBody
    Assert.Equal("uncertain", uDoc.RootElement.GetProperty("outcome").GetString())
    let uDelivery = uDoc.RootElement.GetProperty("delivery")
    Assert.Equal("uncertain", uDelivery.GetProperty("status").GetString())
    Assert.Equal(Some "gmail_ambiguous", (let e = uDelivery.GetProperty("errorCode") in if e.ValueKind = JsonValueKind.Null then None else Some (e.GetString())))
    Assert.Equal(1, email.SendRequests.Length)

    let fStatus, fBody, fCc, _ =
        sendRaw harness.Client HttpMethod.Post $"/api/projects/{projectId:D}/email-reading/send"
            (Some """{"confirmSend":false}""") (Some token) origin
    Assert.Equal(HttpStatusCode.BadGateway, fStatus)
    Assert.Contains("no-store", fCc, StringComparison.OrdinalIgnoreCase)
    Assert.Equal("gmail_rejected", ServerTestHelpers.problemCode fBody)
    Assert.Equal(2, email.SendRequests.Length)

    // Both terminal deliveries persisted, newest first, with sanitized error codes only.
    let lStatus, lBody, _, _ =
        sendRaw harness.Client HttpMethod.Get $"/api/projects/{projectId:D}/email-reading/deliveries" None None None
    Assert.Equal(HttpStatusCode.OK, lStatus)
    use lDoc = JsonDocument.Parse lBody
    let deliveries = lDoc.RootElement.GetProperty("deliveries")
    Assert.Equal(2, deliveries.GetArrayLength())
    let codes =
        [ for d in deliveries.EnumerateArray() ->
            d.GetProperty("status").GetString(), (if d.GetProperty("errorCode").ValueKind = JsonValueKind.Null then None else Some (d.GetProperty("errorCode").GetString())) ]
    Assert.Contains(("failed", Some "gmail_rejected"), codes)
    Assert.Contains(("uncertain", Some "gmail_ambiguous"), codes)

[<Fact; Trait("Task", "T006")>]
let ``send-now guards: unknown project, no sources, disconnected, AI not configured, rate limited, invalid and oversized bodies`` () =
    let chat = new FakeChatService(fun call -> if call = 1 then ChatScript.Status 429 else ChatScript.Reply "Leitura.")
    let email = new FakeEmailService()
    use harness = TestHarness.Start(summaryHandler = chat, emailHandler = email)
    let client = harness.Client
    let token = csrfToken client
    let origin = sameOrigin client
    let unknown = Guid.NewGuid()

    let nfStatus, nfBody, _, _ =
        sendRaw client HttpMethod.Post $"/api/projects/{unknown:D}/email-reading/send" (Some "{}") (Some token) origin
    Assert.Equal(HttpStatusCode.NotFound, nfStatus)
    Assert.Equal("project_not_found", ServerTestHelpers.problemCode nfBody)

    // No sources (empty project) -> 409 no_sources with zero AI/Gmail calls.
    let emptyProject = createProject client "Projeto Vazio"
    seedConnectedEmail harness.Root
    let nsStatus, nsBody, _, _ =
        sendRaw client HttpMethod.Post $"/api/projects/{emptyProject:D}/email-reading/send" (Some "{}") (Some token) origin
    Assert.Equal(HttpStatusCode.Conflict, nsStatus)
    Assert.Equal("no_sources", ServerTestHelpers.problemCode nsBody)
    Assert.Empty(chat.Requests)
    Assert.Empty(email.SendRequests)

    // Invalid JSON and oversized bodies.
    let projectId, _ = setupProjectWithSource client harness.Root "Projeto Guardas" "guarda.pdf"
    let invStatus, invBody, _, _ =
        sendRaw client HttpMethod.Post $"/api/projects/{projectId:D}/email-reading/send" (Some "{broken") (Some token) origin
    Assert.Equal(HttpStatusCode.BadRequest, invStatus)
    Assert.Equal("invalid_email_reading_request", ServerTestHelpers.problemCode invBody)

    let big = JsonSerializer.Serialize({| confirmSend = true; padding = String('a', 17000) |})
    let bigStatus, bigBody, _, _ =
        sendRaw client HttpMethod.Post $"/api/projects/{projectId:D}/email-reading/send" (Some big) (Some token) origin
    Assert.Equal(HttpStatusCode.RequestEntityTooLarge, bigStatus)
    Assert.Equal("payload_too_large", ServerTestHelpers.problemCode bigBody)
    Assert.Empty(chat.Requests)
    Assert.Empty(email.SendRequests)

    // AI not configured (connected + sources, no provider seeded yet) -> 503.
    let ncStatus, ncBody, _, _ =
        sendRaw client HttpMethod.Post $"/api/projects/{projectId:D}/email-reading/send" (Some "{}") (Some token) origin
    Assert.Equal(HttpStatusCode.ServiceUnavailable, ncStatus)
    Assert.Equal("summary_not_configured", ServerTestHelpers.problemCode ncBody)
    Assert.Empty(email.SendRequests)

    // Rate-limited AI -> 429 rate_limited, no Gmail submission, no delivery.
    SummaryJobsAccess.seedLocalProvider harness.Root
    let rlStatus, rlBody, _, _ =
        sendRaw client HttpMethod.Post $"/api/projects/{projectId:D}/email-reading/send" (Some "{}") (Some token) origin
    Assert.Equal(HttpStatusCode.TooManyRequests, rlStatus)
    Assert.Equal("rate_limited", ServerTestHelpers.problemCode rlBody)
    Assert.Empty(email.SendRequests)
    let lStatus, lBody, _, _ =
        sendRaw client HttpMethod.Get $"/api/projects/{projectId:D}/email-reading/deliveries" None None None
    Assert.Equal(HttpStatusCode.OK, lStatus)
    use lDoc = JsonDocument.Parse lBody
    Assert.Equal(0, lDoc.RootElement.GetProperty("deliveries").GetArrayLength())

    // Disconnected (client-only record, sources present) -> 409 email_not_connected, zero calls.
    seedClientOnly harness.Root
    let chatBefore = chat.Requests.Length
    let dcStatus, dcBody, _, _ =
        sendRaw client HttpMethod.Post $"/api/projects/{projectId:D}/email-reading/send" (Some "{}") (Some token) origin
    Assert.Equal(HttpStatusCode.Conflict, dcStatus)
    Assert.Equal("email_not_connected", ServerTestHelpers.problemCode dcBody)
    Assert.Equal(chatBefore, chat.Requests.Length)
    Assert.Empty(email.SendRequests)

[<Fact; Trait("Task", "T006")>]
let ``schedule GET PUT DELETE including disconnected rules cloud recurring consent lastSkipReason and delivery ordering`` () =
    use fake = new FakeEmailService()
    use harness = TestHarness.Start(emailHandler = fake)
    let client = harness.Client
    let token = csrfToken client
    let origin = sameOrigin client
    let projectId = createProject client "Projeto Agenda"
    let unknown = Guid.NewGuid()

    // Default schedule: disabled with nulls.
    let gStatus, gBody, gCc, _ =
        sendRaw client HttpMethod.Get $"/api/projects/{projectId:D}/email-reading/schedule" None None None
    Assert.Equal(HttpStatusCode.OK, gStatus)
    Assert.Contains("no-store", gCc, StringComparison.OrdinalIgnoreCase)
    use gDoc = JsonDocument.Parse gBody
    Assert.Equal(projectId, gDoc.RootElement.GetProperty("projectId").GetGuid())
    Assert.False(gDoc.RootElement.GetProperty("enabled").GetBoolean())
    Assert.Equal(JsonValueKind.Null, gDoc.RootElement.GetProperty("timeOfDay").ValueKind)
    Assert.Equal(JsonValueKind.Null, gDoc.RootElement.GetProperty("timezoneId").ValueKind)
    Assert.Equal(JsonValueKind.Null, gDoc.RootElement.GetProperty("lastSkipReason").ValueKind)

    let nfStatus, nfBody, _, _ =
        sendRaw client HttpMethod.Get $"/api/projects/{unknown:D}/email-reading/schedule" None None None
    Assert.Equal(HttpStatusCode.NotFound, nfStatus)
    Assert.Equal("project_not_found", ServerTestHelpers.problemCode nfBody)

    // Enabled while disconnected -> 409 email_not_connected; disabled while disconnected -> 200.
    let enStatus, enBody, _, _ =
        sendRaw client HttpMethod.Put $"/api/projects/{projectId:D}/email-reading/schedule"
            (Some """{"enabled":true,"timeOfDay":"07:00","timezoneId":"UTC"}""") (Some token) origin
    Assert.Equal(HttpStatusCode.Conflict, enStatus)
    Assert.Equal("email_not_connected", ServerTestHelpers.problemCode enBody)

    let disStatus, disBody, _, _ =
        sendRaw client HttpMethod.Put $"/api/projects/{projectId:D}/email-reading/schedule"
            (Some """{"enabled":false,"timeOfDay":"07:00","timezoneId":"UTC"}""") (Some token) origin
    Assert.Equal(HttpStatusCode.OK, disStatus)
    use disDoc = JsonDocument.Parse disBody
    Assert.False(disDoc.RootElement.GetProperty("enabled").GetBoolean())
    Assert.Equal("07:00", disDoc.RootElement.GetProperty("timeOfDay").GetString())

    // Invalid time/zone -> 400 invalid_schedule.
    for payload in [ """{"enabled":false,"timeOfDay":"7:00","timezoneId":"UTC"}"""
                     """{"enabled":false,"timeOfDay":"24:00","timezoneId":"UTC"}"""
                     """{"enabled":false,"timeOfDay":"07:00","timezoneId":"No/Such_Zone_XYZ"}""" ] do
        let bst, bbody, _, _ =
            sendRaw client HttpMethod.Put $"/api/projects/{projectId:D}/email-reading/schedule" (Some payload) (Some token) origin
        Assert.Equal(HttpStatusCode.BadRequest, bst)
        Assert.Equal("invalid_schedule", ServerTestHelpers.problemCode bbody)

    // Connected + loopback AI: enabling needs no confirmation and stores a null snapshot.
    seedConnectedEmail harness.Root
    SummaryJobsAccess.seedLocalProvider harness.Root
    let onStatus, onBody, onCc, _ =
        sendRaw client HttpMethod.Put $"/api/projects/{projectId:D}/email-reading/schedule"
            (Some """{"enabled":true,"timeOfDay":"08:30","timezoneId":"UTC"}""") (Some token) origin
    Assert.Equal(HttpStatusCode.OK, onStatus)
    Assert.Contains("no-store", onCc, StringComparison.OrdinalIgnoreCase)
    use onDoc = JsonDocument.Parse onBody
    Assert.True(onDoc.RootElement.GetProperty("enabled").GetBoolean())
    Assert.Equal(JsonValueKind.Null, onDoc.RootElement.GetProperty("recurringAiProviderLabel").ValueKind)

    // lastSkipReason serialization: seed a skipped schedule row directly, then GET it.
    let coordination = harness.App.Services.GetRequiredService<LibraryCoordination>()
    let skipped : EmailReadingSchedule =
        { ProjectId = projectId
          Enabled = true
          TimeOfDay = "08:30"
          TimeZoneId = "UTC"
          RecurringAiConsentUtc = None
          RecurringAiProviderLabel = None
          RecurringAiServiceHost = None
          RecurringAiModel = None
          LastFiredLocalDate = Some "2026-12-15"
          LastSkipReason = Some ScheduleSkipReason.EmailNotConnected
          CreatedUtc = DateTimeOffset.UtcNow
          UpdatedUtc = DateTimeOffset.UtcNow }
    EmailReadingRepository.upsertSchedule coordination harness.Root skipped
    let skStatus, skBody, _, _ =
        sendRaw client HttpMethod.Get $"/api/projects/{projectId:D}/email-reading/schedule" None None None
    Assert.Equal(HttpStatusCode.OK, skStatus)
    use skDoc = JsonDocument.Parse skBody
    Assert.Equal("email_not_connected", skDoc.RootElement.GetProperty("lastSkipReason").GetString())
    Assert.Equal("2026-12-15", skDoc.RootElement.GetProperty("lastFiredLocalDate").GetString())

    // Delete is idempotent 204; afterwards GET returns the default disabled shape.
    let delStatus, _, delCc, _ =
        sendRaw client HttpMethod.Delete $"/api/projects/{projectId:D}/email-reading/schedule" None (Some token) origin
    Assert.Equal(HttpStatusCode.NoContent, delStatus)
    Assert.Contains("no-store", delCc, StringComparison.OrdinalIgnoreCase)
    let del2Status, _, _, _ =
        sendRaw client HttpMethod.Delete $"/api/projects/{projectId:D}/email-reading/schedule" None (Some token) origin
    Assert.Equal(HttpStatusCode.NoContent, del2Status)

    // Cloud recurring consent: preview without confirm, snapshot persisted with confirm.
    SummaryJobsAccess.seedProvider harness.Root
    let cpStatus, cpBody, _, _ =
        sendRaw client HttpMethod.Put $"/api/projects/{projectId:D}/email-reading/schedule"
            (Some """{"enabled":true,"timeOfDay":"07:00","timezoneId":"UTC","confirmRecurringAi":false}""") (Some token) origin
    Assert.Equal(HttpStatusCode.Conflict, cpStatus)
    Assert.Equal("confirmation_required", ServerTestHelpers.problemCode cpBody)
    use cpDoc = JsonDocument.Parse cpBody
    Assert.Equal("Google Gemini", cpDoc.RootElement.GetProperty("providerLabel").GetString())
    Assert.Equal("gemini-3.5-flash-lite", cpDoc.RootElement.GetProperty("model").GetString())
    // Recurring preview detail is about enabling daily scheduled sends, not
    // composing a reading now.
    let cpDetail = cpDoc.RootElement.GetProperty("detail").GetString()
    Assert.Contains("daily scheduled sends", cpDetail)
    Assert.Contains("no reading is composed or sent now", cpDetail)
    assertNoSecrets cpBody

    let okStatus, okBody, _, _ =
        sendRaw client HttpMethod.Put $"/api/projects/{projectId:D}/email-reading/schedule"
            (Some """{"enabled":true,"timeOfDay":"07:00","timezoneId":"UTC","confirmRecurringAi":true}""") (Some token) origin
    Assert.Equal(HttpStatusCode.OK, okStatus)
    use okDoc = JsonDocument.Parse okBody
    Assert.True(okDoc.RootElement.GetProperty("enabled").GetBoolean())
    Assert.Equal("Google Gemini", okDoc.RootElement.GetProperty("recurringAiProviderLabel").GetString())
    Assert.Equal("generativelanguage.googleapis.com", okDoc.RootElement.GetProperty("recurringAiServiceHost").GetString())
    Assert.Equal("gemini-3.5-flash-lite", okDoc.RootElement.GetProperty("recurringAiModel").GetString())

    // Delivery history ordering: newest attempted first.
    let stamp = DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero)
    let olderId = Guid.Parse("00000000-0000-0000-0000-000000000001")
    let newerId = Guid.Parse("00000000-0000-0000-0000-000000000002")
    let delivery id attempted : EmailReadingDelivery =
        { Id = id
          ProjectId = projectId
          Status = DeliveryStatus.Accepted
          Trigger = DeliveryTrigger.Manual
          AttemptedUtc = attempted
          RecipientMasked = maskedRecipient
          SourceDocumentCount = 1
          ProviderLabel = None
          ServiceHost = None
          Model = None
          GmailMessageId = Some "m-1"
          ErrorCode = None }
    EmailReadingRepository.insertDelivery coordination harness.Root (delivery olderId stamp)
    EmailReadingRepository.insertDelivery coordination harness.Root (delivery newerId (stamp.AddHours(2.0)))
    let lStatus, lBody, _, _ =
        sendRaw client HttpMethod.Get $"/api/projects/{projectId:D}/email-reading/deliveries" None None None
    Assert.Equal(HttpStatusCode.OK, lStatus)
    use lDoc = JsonDocument.Parse lBody
    let ids = [ for d in lDoc.RootElement.GetProperty("deliveries").EnumerateArray() -> d.GetProperty("id").GetGuid() ]
    Assert.Equal<Guid list>([ newerId; olderId ], ids)

    let dlStatus, _, _, _ =
        sendRaw client HttpMethod.Delete $"/api/projects/{projectId:D}/email-reading/deliveries/{newerId:D}" None (Some token) origin
    Assert.Equal(HttpStatusCode.NoContent, dlStatus)
    let dl2Status, _, _, _ =
        sendRaw client HttpMethod.Delete $"/api/projects/{projectId:D}/email-reading/deliveries/{newerId:D}" None (Some token) origin
    Assert.Equal(HttpStatusCode.NoContent, dl2Status)

    let nfDelStatus, nfDelBody, _, _ =
        sendRaw client HttpMethod.Get $"/api/projects/{unknown:D}/email-reading/deliveries" None None None
    Assert.Equal(HttpStatusCode.NotFound, nfDelStatus)
    Assert.Equal("project_not_found", ServerTestHelpers.problemCode nfDelBody)

[<Fact; Trait("Task", "T006")>]
let ``send-now falls back to indexed page text when no saved summary exists`` () =
    let pageTextCanary = "unique indexed page text for email fallback"
    let chat = new FakeChatService(ChatScript.Reply "Leitura a partir do texto indexado.")
    let email = new FakeEmailService()
    use harness = TestHarness.Start(summaryHandler = chat, emailHandler = email)
    seedConnectedEmail harness.Root
    SummaryJobsAccess.seedLocalProvider harness.Root
    let client = harness.Client

    // Document indexed without any saved summary: the page-text-only branch.
    let projectId = createProject client "Projeto Texto Indexado"
    let documentId = uploadPdf client "indexado.pdf" (makePdf [ pageTextCanary ])
    associate client projectId documentId
    Assert.True(
        (SummaryRepository.find harness.Root { Project = projectId; Document = documentId }).IsNone,
        "precondition: no saved summary may exist for the page-text fallback")
    RetrievalIndexerAccess.waitForDocument harness.App documentId |> fun task -> task.GetAwaiter().GetResult()
    Assert.True(
        (SummaryRepository.find harness.Root { Project = projectId; Document = documentId }).IsNone,
        "indexing must not create a saved summary")

    let sStatus, sBody, sCc, _ =
        sendRaw client HttpMethod.Post $"/api/projects/{projectId:D}/email-reading/send"
            (Some """{"confirmSend":false}""") (Some (csrfToken client)) (sameOrigin client)
    Assert.Equal(HttpStatusCode.Created, sStatus)
    Assert.Contains("no-store", sCc, StringComparison.OrdinalIgnoreCase)
    Assert.DoesNotContain(pageTextCanary, sBody)
    assertNoSecrets sBody
    use sDoc = JsonDocument.Parse sBody
    Assert.Equal("accepted", sDoc.RootElement.GetProperty("outcome").GetString())
    Assert.Equal(1, sDoc.RootElement.GetProperty("delivery").GetProperty("sourceDocumentCount").GetInt32())
    Assert.Equal(1, chat.Requests.Length)
    Assert.Contains(pageTextCanary, chat.Requests[0].Body)
    Assert.Equal(1, email.SendRequests.Length)
