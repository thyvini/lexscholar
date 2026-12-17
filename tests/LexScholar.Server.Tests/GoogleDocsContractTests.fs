/// HTTP contract tests for Read-Only Google Docs routes (F007 T005).
module LexScholar.Server.Tests.GoogleDocsContractTests

open System
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Http
open System.Text
open System.Text.Json
open System.Web
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open LexScholar.Domain
open LexScholar.Infrastructure
open Xunit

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

[<Fact; Trait("Task", "T005")>]
let ``GET /api/google/connection returns unconfigured with no-store and unsafe Google routes enforce Origin and CSRF`` () =
    use harness = TestHarness.Start()
    let status, body, cacheControl, _ = sendRaw harness.Client HttpMethod.Get "/api/google/connection" None None None
    Assert.Equal(HttpStatusCode.OK, status)
    Assert.Contains("no-store", cacheControl, StringComparison.OrdinalIgnoreCase)
    use doc = JsonDocument.Parse body
    Assert.False(doc.RootElement.GetProperty("clientConfigured").GetBoolean())
    Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("clientId").ValueKind)
    Assert.False(doc.RootElement.GetProperty("connected").GetBoolean())

    let projectId = createProject harness.Client "Projeto CSRF"
    let token = csrfToken harness.Client
    let origin = sameOrigin harness.Client

    // Missing CSRF -> 403
    let putNoCsrf, _, _, _ = sendRaw harness.Client HttpMethod.Put "/api/google/client" (Some """{"clientId":"c","clientSecret":"s"}""") None origin
    Assert.Equal(HttpStatusCode.Forbidden, putNoCsrf)
    let connectNoCsrf, _, _, _ = sendRaw harness.Client HttpMethod.Post "/api/google/connect" None None origin
    Assert.Equal(HttpStatusCode.Forbidden, connectNoCsrf)
    let delNoCsrf, _, _, _ = sendRaw harness.Client HttpMethod.Delete "/api/google/connection" None None origin
    Assert.Equal(HttpStatusCode.Forbidden, delNoCsrf)
    let linkNoCsrf, _, _, _ = sendRaw harness.Client HttpMethod.Put $"/api/projects/{projectId:D}/google-doc" (Some """{"url":"https://docs.google.com/document/d/abc123/edit"}""") None origin
    Assert.Equal(HttpStatusCode.Forbidden, linkNoCsrf)
    let readNoCsrf, _, _, _ = sendRaw harness.Client HttpMethod.Post $"/api/projects/{projectId:D}/google-doc/read" None None origin
    Assert.Equal(HttpStatusCode.Forbidden, readNoCsrf)

    // Cross-origin -> 403
    let badOrigin, _, _, _ = sendRaw harness.Client HttpMethod.Put "/api/google/client" (Some """{"clientId":"c","clientSecret":"s"}""") (Some token) (Some "http://evil.example")
    Assert.Equal(HttpStatusCode.Forbidden, badOrigin)

[<Fact; Trait("Task", "T005")>]
let ``PUT /api/google/client validates inputs, never echoes clientSecret, and POST /api/google/connect requires client config`` () =
    use fake = new FakeGoogleDocsService()
    use harness = TestHarness.Start(googleHandler = fake)
    let token = csrfToken harness.Client
    let origin = sameOrigin harness.Client
    let secret = "GOCSPX-SENTINEL-T005-SECRET"

    // Connect before client config -> 409 google_client_not_configured
    let preConnectStatus, preConnectBody, preConnectCc, _ =
        sendRaw harness.Client HttpMethod.Post "/api/google/connect" None (Some token) origin
    Assert.Equal(HttpStatusCode.Conflict, preConnectStatus)
    Assert.Contains("no-store", preConnectCc, StringComparison.OrdinalIgnoreCase)
    Assert.Equal("google_client_not_configured", ServerTestHelpers.problemCode preConnectBody)

    // Validation errors (and never echoing clientSecret)
    let badCases =
        [ "missing_client_id", $"""{{"clientId":"  ","clientSecret":"{secret}"}}"""
          "invalid_client_id", $"""{{"clientId":"has space","clientSecret":"{secret}"}}"""
          "missing_client_secret", """{"clientId":"client-a.apps.googleusercontent.com"}"""
          "invalid_client_secret", $"""{{"clientId":"client-a.apps.googleusercontent.com","clientSecret":"bad {secret}"}}"""
          "invalid_request", "{not json"
          "request_too_large", $"""{{"clientId":"{String('a', 17000)}","clientSecret":"{secret}"}}""" ]
    for expectedReason, payload in badCases do
        let st, respBody, cc, _ =
            sendRaw harness.Client HttpMethod.Put "/api/google/client" (Some payload) (Some token) origin
        Assert.Equal(HttpStatusCode.BadRequest, st)
        Assert.Contains("no-store", cc, StringComparison.OrdinalIgnoreCase)
        Assert.DoesNotContain(secret, respBody)
        use errDoc = JsonDocument.Parse respBody
        Assert.Equal("invalid_google_client", errDoc.RootElement.GetProperty("code").GetString())
        Assert.Equal(expectedReason, errDoc.RootElement.GetProperty("reason").GetString())

    // Save valid client credentials (zero external HTTP calls)
    let okStatus, okBody, okCc, _ =
        sendRaw harness.Client HttpMethod.Put "/api/google/client"
            (Some $"""{{"clientId":"client-a.apps.googleusercontent.com","clientSecret":"{secret}"}}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, okStatus)
    Assert.Contains("no-store", okCc, StringComparison.OrdinalIgnoreCase)
    Assert.DoesNotContain(secret, okBody)
    Assert.Empty(fake.Requests)
    use okDoc = JsonDocument.Parse okBody
    Assert.True(okDoc.RootElement.GetProperty("clientConfigured").GetBoolean())
    Assert.Equal("client-a.apps.googleusercontent.com", okDoc.RootElement.GetProperty("clientId").GetString())
    Assert.False(okDoc.RootElement.GetProperty("connected").GetBoolean())

    // Re-saving exact same clientId with blank secret keeps saved secret
    let keepStatus, keepBody, _, _ =
        sendRaw harness.Client HttpMethod.Put "/api/google/client"
            (Some """{"clientId":"client-a.apps.googleusercontent.com","clientSecret":""}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, keepStatus)
    Assert.DoesNotContain(secret, keepBody)

    // Changing clientId case-sensitively without secret fails with missing_client_secret
    let caseDiffStatus, caseDiffBody, _, _ =
        sendRaw harness.Client HttpMethod.Put "/api/google/client"
            (Some """{"clientId":"Client-A.apps.googleusercontent.com","clientSecret":""}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.BadRequest, caseDiffStatus)
    use caseDoc = JsonDocument.Parse caseDiffBody
    Assert.Equal("missing_client_secret", caseDoc.RootElement.GetProperty("reason").GetString())

[<Fact; Trait("Task", "T005")>]
let ``POST /api/google/connect and GET /api/google/callback complete PKCE OAuth with bound LocalPort, handle denied/invalid state, and persist tokens`` () =
    use workspace = TemporaryWorkspace.Create()
    let secret = "GOCSPX-CALLBACK-SECRET-T005"
    let accessToken = "ya29.ACCESS-SENTINEL-T005"
    let refreshToken = "1//REFRESH-SENTINEL-T005"
    use fake =
        new FakeGoogleDocsService(
            onToken = fun _ _ ->
                Reply(200, $"""{{"access_token":"{accessToken}","refresh_token":"{refreshToken}","expires_in":3600,"scope":"https://www.googleapis.com/auth/documents.readonly"}}"""))

    do
        use harness = TestHarness.Start(workspace = workspace, googleHandler = fake)
        use noRedirect = createNoRedirectClient harness.Client.BaseAddress
        let token = csrfToken noRedirect
        let origin = sameOrigin noRedirect

        let saveStatus, _, _, _ =
            sendRaw noRedirect HttpMethod.Put "/api/google/client"
                (Some $"""{{"clientId":"desk-client.apps.googleusercontent.com","clientSecret":"{secret}"}}""")
                (Some token) origin
        Assert.Equal(HttpStatusCode.OK, saveStatus)

        // Start #1 -> user denies consent
        let c1Status, c1Body, c1Cc, _ =
            sendRaw noRedirect HttpMethod.Post "/api/google/connect" None (Some token) origin
        Assert.Equal(HttpStatusCode.OK, c1Status)
        Assert.Contains("no-store", c1Cc, StringComparison.OrdinalIgnoreCase)
        let authUrl1 =
            use doc = JsonDocument.Parse c1Body
            Uri(doc.RootElement.GetProperty("authorizationUrl").GetString())
        let q1 = HttpUtility.ParseQueryString(authUrl1.Query)
        Assert.Equal("accounts.google.com", authUrl1.Host)
        Assert.Equal("desk-client.apps.googleusercontent.com", q1["client_id"])
        Assert.Equal($"http://127.0.0.1:{harness.Client.BaseAddress.Port}/api/google/callback", q1["redirect_uri"])
        Assert.Equal("code", q1["response_type"])
        Assert.Equal(GoogleOAuth.readOnlyScope, q1["scope"])
        Assert.Equal("offline", q1["access_type"])
        Assert.Equal("consent", q1["prompt"])
        Assert.Equal("S256", q1["code_challenge_method"])
        let state1 = q1["state"]
        Assert.False(String.IsNullOrWhiteSpace state1)

        let denyStatus, _, denyCc, denyLoc =
            sendRaw noRedirect HttpMethod.Get $"/api/google/callback?state={Uri.EscapeDataString state1}&error=access_denied" None None None
        Assert.Equal(HttpStatusCode.Found, denyStatus)
        Assert.Contains("no-store", denyCc, StringComparison.OrdinalIgnoreCase)
        Assert.Equal(Some "/?google=denied", denyLoc)

        // Reusing state1 must fail -> /?google=failed
        let replayStatus, _, _, replayLoc =
            sendRaw noRedirect HttpMethod.Get $"/api/google/callback?state={Uri.EscapeDataString state1}&code=valid-code" None None None
        Assert.Equal(HttpStatusCode.Found, replayStatus)
        Assert.Equal(Some "/?google=failed", replayLoc)

        // Start #2 -> granted consent
        let c2Status, c2Body, _, _ =
            sendRaw noRedirect HttpMethod.Post "/api/google/connect" None (Some token) origin
        Assert.Equal(HttpStatusCode.OK, c2Status)
        let authUrl2 =
            use doc = JsonDocument.Parse c2Body
            Uri(doc.RootElement.GetProperty("authorizationUrl").GetString())
        let state2 = HttpUtility.ParseQueryString(authUrl2.Query)["state"]

        let okCbStatus, okCbBody, okCbCc, okCbLoc =
            sendRaw noRedirect HttpMethod.Get $"/api/google/callback?state={Uri.EscapeDataString state2}&code=auth-code-t005" None None None
        Assert.Equal(HttpStatusCode.Found, okCbStatus)
        Assert.Contains("no-store", okCbCc, StringComparison.OrdinalIgnoreCase)
        Assert.Equal(Some "/?google=connected", okCbLoc)
        Assert.DoesNotContain(accessToken, okCbBody)
        Assert.DoesNotContain(refreshToken, okCbBody)

        let tokenReq = Assert.Single fake.TokenRequests
        Assert.Contains("grant_type=authorization_code", tokenReq.Body)
        Assert.Contains("code=auth-code-t005", tokenReq.Body)
        Assert.Contains("code_verifier=", tokenReq.Body)

        // Status reports connected without leaking any token or secret
        let stStatus, stBody, stCc, _ = sendRaw noRedirect HttpMethod.Get "/api/google/connection" None None None
        Assert.Equal(HttpStatusCode.OK, stStatus)
        Assert.Contains("no-store", stCc, StringComparison.OrdinalIgnoreCase)
        Assert.DoesNotContain(secret, stBody)
        Assert.DoesNotContain(accessToken, stBody)
        Assert.DoesNotContain(refreshToken, stBody)
        use stDoc = JsonDocument.Parse stBody
        Assert.True(stDoc.RootElement.GetProperty("connected").GetBoolean())

    // Persists across restart
    use restarted = TestHarness.Start(workspace = workspace)
    let rStatus, rBody, _, _ = sendRaw restarted.Client HttpMethod.Get "/api/google/connection" None None None
    Assert.Equal(HttpStatusCode.OK, rStatus)
    use rDoc = JsonDocument.Parse rBody
    Assert.True(rDoc.RootElement.GetProperty("clientConfigured").GetBoolean())
    Assert.True(rDoc.RootElement.GetProperty("connected").GetBoolean())

[<Fact; Trait("Task", "T005")>]
let ``Project Google Doc link routes validate URLs, enforce 4 KiB cap, upsert single link, and unlink idempotently`` () =
    use harness = TestHarness.Start()
    let projectId = createProject harness.Client "Dissertação"
    let missingId = Guid.NewGuid()
    let token = csrfToken harness.Client
    let origin = sameOrigin harness.Client

    // Unknown project -> 404 project_not_found
    let nfGet, nfBody, _, _ = sendRaw harness.Client HttpMethod.Get $"/api/projects/{missingId:D}/google-doc" None None None
    Assert.Equal(HttpStatusCode.NotFound, nfGet)
    Assert.Equal("project_not_found", ServerTestHelpers.problemCode nfBody)

    // Initially unlinked
    let initStatus, initBody, _, _ = sendRaw harness.Client HttpMethod.Get $"/api/projects/{projectId:D}/google-doc" None None None
    Assert.Equal(HttpStatusCode.OK, initStatus)
    use initDoc = JsonDocument.Parse initBody
    Assert.Equal(JsonValueKind.Null, initDoc.RootElement.GetProperty("linked").ValueKind)

    // Validation errors
    let badUrls =
        [ "empty_url", """{"url":"   "}"""
          "unsupported_url", """{"url":"https://docs.google.com/spreadsheets/d/1AbCdEf/edit"}"""
          "unsupported_url", """{"url":"http://docs.google.com/document/d/1AbCdEf/edit"}"""
          "invalid_document_id", """{"url":"https://docs.google.com/document/d/bad$id/edit"}"""
          "invalid_request", "{broken"
          "request_too_large", $"""{{"url":"https://docs.google.com/document/d/{String('a', 4500)}/edit"}}""" ]
    for expectedReason, payload in badUrls do
        let st, b, _, _ =
            sendRaw harness.Client HttpMethod.Put $"/api/projects/{projectId:D}/google-doc" (Some payload) (Some token) origin
        Assert.Equal(HttpStatusCode.BadRequest, st)
        use errDoc = JsonDocument.Parse b
        Assert.Equal("invalid_google_doc_url", errDoc.RootElement.GetProperty("code").GetString())
        Assert.Equal(expectedReason, errDoc.RootElement.GetProperty("reason").GetString())

    // Save first link (account-indexed URL) -> canonical URL
    let put1, put1Body, _, _ =
        sendRaw harness.Client HttpMethod.Put $"/api/projects/{projectId:D}/google-doc"
            (Some """{"url":"https://docs.google.com/document/u/1/d/1DocAlpha_01/edit?usp=sharing"}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, put1)
    use d1 = JsonDocument.Parse put1Body
    let linked1 = d1.RootElement.GetProperty("linked")
    Assert.Equal("1DocAlpha_01", linked1.GetProperty("documentId").GetString())
    Assert.Equal("https://docs.google.com/document/d/1DocAlpha_01/edit", linked1.GetProperty("url").GetString())

    // Replace with second link -> single link updated
    let put2, put2Body, _, _ =
        sendRaw harness.Client HttpMethod.Put $"/api/projects/{projectId:D}/google-doc"
            (Some """{"url":"https://docs.google.com/document/d/2DocBeta-99/view"}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, put2)
    use d2 = JsonDocument.Parse put2Body
    Assert.Equal("2DocBeta-99", d2.RootElement.GetProperty("linked").GetProperty("documentId").GetString())

    // Unlink twice -> 204 No Content idempotent
    let del1, _, _, _ = sendRaw harness.Client HttpMethod.Delete $"/api/projects/{projectId:D}/google-doc" None (Some token) origin
    Assert.Equal(HttpStatusCode.NoContent, del1)
    let del2, _, _, _ = sendRaw harness.Client HttpMethod.Delete $"/api/projects/{projectId:D}/google-doc" None (Some token) origin
    Assert.Equal(HttpStatusCode.NoContent, del2)

    let afterStatus, afterBody, _, _ = sendRaw harness.Client HttpMethod.Get $"/api/projects/{projectId:D}/google-doc" None None None
    Assert.Equal(HttpStatusCode.OK, afterStatus)
    use afterDoc = JsonDocument.Parse afterBody
    Assert.Equal(JsonValueKind.Null, afterDoc.RootElement.GetProperty("linked").ValueKind)

[<Fact; Trait("Task", "T005")>]
let ``POST /api/projects/{id}/google-doc/read returns multi-tab content with no-store, refreshes on 401, and handles invalid_grant and upstream errors`` () =
    let docJson =
        """{
          "title": "Tese Completa",
          "tabs": [
            {
              "tabProperties": { "tabId": "t.0", "title": "Introdução" },
              "documentTab": {
                "body": {
                  "content": [
                    { "paragraph": { "paragraphStyle": { "namedStyleType": "HEADING_1" }, "elements": [ { "textRun": { "content": "Título 1\n" } } ] } },
                    { "paragraph": { "bullet": { "nestingLevel": 1 }, "elements": [ { "textRun": { "content": "Item aninhado\n" } } ] } },
                    { "table": { "tableRows": [ { "tableCells": [ { "content": [ { "paragraph": { "elements": [ { "textRun": { "content": "A1\n" } } ] } } ] }, { "content": [ { "paragraph": { "elements": [ { "textRun": { "content": "B1\n" } } ] } } ] } ] } ] } }
                  ]
                }
              },
              "childTabs": [
                {
                  "tabProperties": { "tabId": "t.child", "title": "Notas" },
                  "documentTab": {
                    "body": {
                      "content": [
                        { "paragraph": { "elements": [ { "textRun": { "content": "Texto da subaba.\n" } } ] } }
                      ]
                    }
                  },
                  "childTabs": []
                }
              ]
            }
          ]
        }"""

    let mutable docsCall = 0
    let mutable tokenCall = 0
    use fake =
        new FakeGoogleDocsService(
            onToken = (fun _ _ ->
                tokenCall <- tokenCall + 1
                match tokenCall with
                | 1 -> Reply(200, """{"access_token":"refreshed-access","expires_in":3600,"scope":"https://www.googleapis.com/auth/documents.readonly"}""")
                | _ -> Reply(400, """{"error":"invalid_grant"}""")),
            onDocs = (fun _ _ ->
                docsCall <- docsCall + 1
                match docsCall with
                | 1 -> Status 401 // triggers transparent refresh + single retry
                | 2 -> Reply(200, docJson)
                | 3 -> Status 403
                | 4 -> Status 404
                | 5 -> Status 400
                | 6 -> Status 429
                | 7 -> Status 503
                | _ -> Status 401)
        )

    use harness = TestHarness.Start(googleHandler = fake)
    let projectId = createProject harness.Client "Leitura"
    let token = csrfToken harness.Client
    let origin = sameOrigin harness.Client

    // Read before linking -> 404 google_doc_not_linked
    let rUnlinked, bUnlinked, ccUnlinked, _ =
        sendRaw harness.Client HttpMethod.Post $"/api/projects/{projectId:D}/google-doc/read" None (Some token) origin
    Assert.Equal(HttpStatusCode.NotFound, rUnlinked)
    Assert.Contains("no-store", ccUnlinked, StringComparison.OrdinalIgnoreCase)
    Assert.Equal("google_doc_not_linked", ServerTestHelpers.problemCode bUnlinked)

    // Link doc, read before connecting -> 503 google_not_connected
    let linkSt, _, _, _ =
        sendRaw harness.Client HttpMethod.Put $"/api/projects/{projectId:D}/google-doc"
            (Some """{"url":"https://docs.google.com/document/d/1MultiTabDoc_01/edit"}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, linkSt)

    let rNotConn, bNotConn, _, _ =
        sendRaw harness.Client HttpMethod.Post $"/api/projects/{projectId:D}/google-doc/read" None (Some token) origin
    Assert.Equal(HttpStatusCode.ServiceUnavailable, rNotConn)
    Assert.Equal("google_not_connected", ServerTestHelpers.problemCode bNotConn)

    // Seed valid auth directly into the workspace auth store
    let seededAuth : GoogleDocsAuthRecord =
        { Client = { ClientId = "c.apps.googleusercontent.com"; ClientSecret = "s-secret" }
          Tokens =
            Some
                { AccessToken = "initial-access"
                  RefreshToken = "refresh-tok-1"
                  ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1.0)
                  Scope = GoogleOAuth.readOnlyScope } }
    GoogleDocsAuthStore.save harness.Root seededAuth

    // Call #1 gets 401, transparently refreshes, retries with refreshed-access -> 200 multi-tab JSON
    let rOk, bOk, ccOk, _ =
        sendRaw harness.Client HttpMethod.Post $"/api/projects/{projectId:D}/google-doc/read" None (Some token) origin
    Assert.Equal(HttpStatusCode.OK, rOk)
    Assert.Contains("no-store", ccOk, StringComparison.OrdinalIgnoreCase)
    Assert.DoesNotContain("refreshed-access", bOk)
    Assert.DoesNotContain("refresh-tok-1", bOk)
    use doc = JsonDocument.Parse bOk
    Assert.Equal("1MultiTabDoc_01", doc.RootElement.GetProperty("documentId").GetString())
    Assert.Equal("Tese Completa", doc.RootElement.GetProperty("title").GetString())
    let tab0 = doc.RootElement.GetProperty("tabs").[0]
    Assert.Equal("t.0", tab0.GetProperty("tabId").GetString())
    Assert.Equal("Introdução", tab0.GetProperty("title").GetString())
    let blocks = tab0.GetProperty("blocks")
    Assert.Equal("heading", blocks.[0].GetProperty("kind").GetString())
    Assert.Equal(1, blocks.[0].GetProperty("level").GetInt32())
    Assert.Equal("listItem", blocks.[1].GetProperty("kind").GetString())
    Assert.Equal(1, blocks.[1].GetProperty("nestingLevel").GetInt32())
    Assert.Equal("table", blocks.[2].GetProperty("kind").GetString())
    Assert.Equal("A1", blocks.[2].GetProperty("rows").[0].[0].GetString())
    let childTab = tab0.GetProperty("childTabs").[0]
    Assert.Equal("t.child", childTab.GetProperty("tabId").GetString())
    Assert.Equal("Texto da subaba.", childTab.GetProperty("blocks").[0].GetProperty("text").GetString())

    // Upstream error mappings
    let expectedErrors =
        [ HttpStatusCode.Forbidden, "google_access_denied"
          HttpStatusCode.NotFound, "google_doc_not_found"
          HttpStatusCode.BadRequest, "google_unsupported_doc"
          HttpStatusCode.TooManyRequests, "google_rate_limited"
          HttpStatusCode.BadGateway, "google_unreachable" ]
    for expectedStatus, expectedCode in expectedErrors do
        let st, b, cc, _ =
            sendRaw harness.Client HttpMethod.Post $"/api/projects/{projectId:D}/google-doc/read" None (Some token) origin
        Assert.Equal(expectedStatus, st)
        Assert.Contains("no-store", cc, StringComparison.OrdinalIgnoreCase)
        Assert.Equal(expectedCode, ServerTestHelpers.problemCode b)

    // Final call triggers 401 -> refresh -> invalid_grant -> 401 google_auth_expired; client config & link stay preserved
    let expSt, expBody, _, _ =
        sendRaw harness.Client HttpMethod.Post $"/api/projects/{projectId:D}/google-doc/read" None (Some token) origin
    Assert.Equal(HttpStatusCode.Unauthorized, expSt)
    Assert.Equal("google_auth_expired", ServerTestHelpers.problemCode expBody)

    let _, statusAfter, _, _ = sendRaw harness.Client HttpMethod.Get "/api/google/connection" None None None
    use stDoc = JsonDocument.Parse statusAfter
    Assert.True(stDoc.RootElement.GetProperty("clientConfigured").GetBoolean())
    Assert.False(stDoc.RootElement.GetProperty("connected").GetBoolean())

    let _, linkAfter, _, _ = sendRaw harness.Client HttpMethod.Get $"/api/projects/{projectId:D}/google-doc" None None None
    use lDoc = JsonDocument.Parse linkAfter
    Assert.Equal("1MultiTabDoc_01", lDoc.RootElement.GetProperty("linked").GetProperty("documentId").GetString())

[<Fact; Trait("Task", "T008")>]
let ``DELETE project google-doc removes only that project's link while preserving Google connection and other projects`` () =
    use fake = new FakeGoogleDocsService()
    use harness = TestHarness.Start(googleHandler = fake)
    let projectA = createProject harness.Client "Projeto A"
    let projectB = createProject harness.Client "Projeto B"
    let token = csrfToken harness.Client
    let origin = sameOrigin harness.Client

    GoogleDocsAuthStore.save harness.Root
        { Client = { ClientId = "c-t008.apps.googleusercontent.com"; ClientSecret = "sec-t008" }
          Tokens =
            Some
                { AccessToken = "acc-t008"
                  RefreshToken = "ref-t008"
                  ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1.0)
                  Scope = GoogleOAuth.readOnlyScope } }

    let linkA, _, _, _ = sendRaw harness.Client HttpMethod.Put $"/api/projects/{projectA:D}/google-doc" (Some """{"url":"https://docs.google.com/document/d/1DocA_T008/edit"}""") (Some token) origin
    let linkB, _, _, _ = sendRaw harness.Client HttpMethod.Put $"/api/projects/{projectB:D}/google-doc" (Some """{"url":"https://docs.google.com/document/d/1DocB_T008/edit"}""") (Some token) origin
    Assert.Equal(HttpStatusCode.OK, linkA)
    Assert.Equal(HttpStatusCode.OK, linkB)

    // Unlink project A
    let delA, _, delCc, _ = sendRaw harness.Client HttpMethod.Delete $"/api/projects/{projectA:D}/google-doc" None (Some token) origin
    Assert.Equal(HttpStatusCode.NoContent, delA)
    Assert.Contains("no-store", delCc, StringComparison.OrdinalIgnoreCase)

    // Project A is unlinked, Google stays connected, and Project B still reads cleanly
    let readA, bodyA, _, _ = sendRaw harness.Client HttpMethod.Post $"/api/projects/{projectA:D}/google-doc/read" None (Some token) origin
    Assert.Equal(HttpStatusCode.NotFound, readA)
    Assert.Equal("google_doc_not_linked", ServerTestHelpers.problemCode bodyA)

    let _, connBody, _, _ = sendRaw harness.Client HttpMethod.Get "/api/google/connection" None None None
    use connDoc = JsonDocument.Parse connBody
    Assert.True(connDoc.RootElement.GetProperty("connected").GetBoolean())

    let readB, bodyB, _, _ = sendRaw harness.Client HttpMethod.Post $"/api/projects/{projectB:D}/google-doc/read" None (Some token) origin
    Assert.Equal(HttpStatusCode.OK, readB)
    use bDoc = JsonDocument.Parse bodyB
    Assert.Equal("1DocB_T008", bDoc.RootElement.GetProperty("documentId").GetString())
    Assert.Empty(fake.RevokeRequests)

[<Fact; Trait("Task", "T008")>]
let ``DELETE /api/google/connection cancels a held read with 409 google_disconnected, deletes auth file, revokes refresh token, and is idempotent`` () = task {
    let refreshToken = "1//REFRESH-REVOKE-T008"
    use fake =
        new FakeGoogleDocsService(
            onDocs = (fun _ _ -> WaitUntilCancelled),
            onRevoke = (fun _ _ -> Reply(200, "{}")))
    use harness = TestHarness.Start(googleHandler = fake)
    let projectId = createProject harness.Client "Cancelamento"
    let token = csrfToken harness.Client
    let origin = sameOrigin harness.Client

    GoogleDocsAuthStore.save harness.Root
        { Client = { ClientId = "c-cancel.apps.googleusercontent.com"; ClientSecret = "sec-cancel" }
          Tokens =
            Some
                { AccessToken = "acc-cancel"
                  RefreshToken = refreshToken
                  ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1.0)
                  Scope = GoogleOAuth.readOnlyScope } }

    let authFile = System.IO.Path.Combine(harness.Root, "google-docs-auth.json")
    Assert.True(System.IO.File.Exists authFile)

    let linkSt, _, _, _ =
        sendRaw harness.Client HttpMethod.Put $"/api/projects/{projectId:D}/google-doc"
            (Some """{"url":"https://docs.google.com/document/d/1HeldDoc_T008/edit"}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, linkSt)

    // Start a read in flight and wait for the handshake proving it reached Google Docs
    let readTask =
        System.Threading.Tasks.Task.Run(fun () ->
            sendRaw harness.Client HttpMethod.Post $"/api/projects/{projectId:D}/google-doc/read" None (Some token) origin)
    do! fake.Waiting

    // Disconnect while read is held
    let discStatus, discBody, discCc, _ =
        sendRaw harness.Client HttpMethod.Delete "/api/google/connection" None (Some token) origin
    Assert.Equal(HttpStatusCode.OK, discStatus)
    Assert.Contains("no-store", discCc, StringComparison.OrdinalIgnoreCase)
    Assert.DoesNotContain(refreshToken, discBody)
    use discDoc = JsonDocument.Parse discBody
    Assert.True(discDoc.RootElement.GetProperty("revoked").GetBoolean())

    // Held read cancels immediately and responds with 409 google_disconnected
    do! fake.Cancelled
    let! readStatus, readBody, readCc, _ = readTask
    Assert.Equal(HttpStatusCode.Conflict, readStatus)
    Assert.Contains("no-store", readCc, StringComparison.OrdinalIgnoreCase)
    Assert.Equal("google_disconnected", ServerTestHelpers.problemCode readBody)

    // Local auth file deleted and remote revoke received exact refresh token
    Assert.False(System.IO.File.Exists authFile)
    let revokeReq = Assert.Single fake.RevokeRequests
    Assert.Contains($"token={Uri.EscapeDataString refreshToken}", revokeReq.Body)

    // Idempotent second disconnect returns revoked: true with zero extra revoke requests
    let disc2Status, disc2Body, _, _ =
        sendRaw harness.Client HttpMethod.Delete "/api/google/connection" None (Some token) origin
    Assert.Equal(HttpStatusCode.OK, disc2Status)
    use disc2Doc = JsonDocument.Parse disc2Body
    Assert.True(disc2Doc.RootElement.GetProperty("revoked").GetBoolean())
    Assert.Single fake.RevokeRequests |> ignore
}

[<Fact; Trait("Task", "T008")>]
let ``DELETE /api/google/connection still deletes local credentials and returns revoked false when Google revocation is unreachable`` () =
    use fake = new FakeGoogleDocsService(onRevoke = (fun _ _ -> Status 503))
    use harness = TestHarness.Start(googleHandler = fake)
    let projectId = createProject harness.Client "Revogação Indisponível"
    let token = csrfToken harness.Client
    let origin = sameOrigin harness.Client

    GoogleDocsAuthStore.save harness.Root
        { Client = { ClientId = "c-unreach.apps.googleusercontent.com"; ClientSecret = "sec-unreach" }
          Tokens =
            Some
                { AccessToken = "acc-unreach"
                  RefreshToken = "1//REFRESH-UNREACH-T008"
                  ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1.0)
                  Scope = GoogleOAuth.readOnlyScope } }

    let linkSt, _, _, _ =
        sendRaw harness.Client HttpMethod.Put $"/api/projects/{projectId:D}/google-doc"
            (Some """{"url":"https://docs.google.com/document/d/1UnreachDoc_T008/edit"}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, linkSt)

    let discStatus, discBody, discCc, _ =
        sendRaw harness.Client HttpMethod.Delete "/api/google/connection" None (Some token) origin
    Assert.Equal(HttpStatusCode.OK, discStatus)
    Assert.Contains("no-store", discCc, StringComparison.OrdinalIgnoreCase)
    use discDoc = JsonDocument.Parse discBody
    Assert.False(discDoc.RootElement.GetProperty("revoked").GetBoolean())

    // Auth file removed, connection cleared, and subsequent reads fail with 503 google_not_connected
    Assert.False(System.IO.File.Exists(System.IO.Path.Combine(harness.Root, "google-docs-auth.json")))
    let readSt, readBody, _, _ =
        sendRaw harness.Client HttpMethod.Post $"/api/projects/{projectId:D}/google-doc/read" None (Some token) origin
    Assert.Equal(HttpStatusCode.ServiceUnavailable, readSt)
    Assert.Equal("google_not_connected", ServerTestHelpers.problemCode readBody)

let private readFileUtf8Shared (path: string) =
    try
        use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
        use ms = new MemoryStream()
        stream.CopyTo(ms)
        Encoding.UTF8.GetString(ms.ToArray())
    with
    | :? FileNotFoundException
    | :? DirectoryNotFoundException -> ""

[<Fact; Trait("Task", "T009")>]
let ``zero manuscript persistence on disk, zero secret or text leakage in logs, responses, or ZIP exports, and zero AI provider calls`` () = task {
    let clientSecret = "GOCSPX-CANARY-T009-SECRET"
    let authCode = "AUTH-CODE-CANARY-T009"
    let accessToken = "ya29.ACCESS-CANARY-T009"
    let refreshToken = "1//REFRESH-CANARY-T009"
    let docId = "1HygieneDoc_T009"
    let docTitle = "TITULO-CANARY-T009-CONFIDENCIAL"
    let docBody = "MANUSCRITO-TEXTO-CANARY-T009-SECRETO"
    let childBody = "SUBABA-TEXTO-CANARY-T009-PRIVADO"

    let docJson =
        $"""{{
          "title": "{docTitle}",
          "tabs": [
            {{
              "tabProperties": {{ "tabId": "t.0", "title": "Principal" }},
              "documentTab": {{ "body": {{ "content": [ {{ "paragraph": {{ "elements": [ {{ "textRun": {{ "content": "{docBody}\n" }} }} ] }} }} ] }} }},
              "childTabs": [
                {{
                  "tabProperties": {{ "tabId": "t.0.1", "title": "Notas" }},
                  "documentTab": {{ "body": {{ "content": [ {{ "paragraph": {{ "elements": [ {{ "textRun": {{ "content": "{childBody}\n" }} }} ] }} }} ] }} }},
                  "childTabs": []
                }}
              ]
            }}
          ]
        }}"""

    use fakeGoogle =
        new FakeGoogleDocsService(
            onToken = (fun _ _ ->
                Reply(200, $"""{{"access_token":"{accessToken}","refresh_token":"{refreshToken}","expires_in":3600,"scope":"https://www.googleapis.com/auth/documents.readonly"}}""")),
            onDocs = (fun _ _ -> Reply(200, docJson)))
    use fakeChat = new FakeChatService(ChatScript.Status 500)
    let logs = new ServerTestHelpers.CapturingProvider()
    use harness =
        TestHarness.Start(
            summaryHandler = fakeChat,
            googleHandler = fakeGoogle,
            configure = fun app -> app.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs))

    // Configure a confirmed cloud summary provider and an uploaded PDF so ZIP export runs on real data
    SummaryJobsAccess.seedProvider harness.Root
    let summaryPath = ServerTestHelpers.documentPath harness
    let projectId = Guid.Parse((summaryPath.Split('/', StringSplitOptions.RemoveEmptyEntries)).[2])

    use noRedirect = createNoRedirectClient harness.Client.BaseAddress
    let token = csrfToken noRedirect
    let origin = sameOrigin noRedirect

    // Connect Google via full OAuth PKCE flow
    let s1, b1, _, _ =
        sendRaw noRedirect HttpMethod.Put "/api/google/client"
            (Some $"""{{"clientId":"hygiene-t009.apps.googleusercontent.com","clientSecret":"{clientSecret}"}}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, s1)

    let s2, b2, _, _ = sendRaw noRedirect HttpMethod.Post "/api/google/connect" None (Some token) origin
    Assert.Equal(HttpStatusCode.OK, s2)
    let state =
        use d = JsonDocument.Parse b2
        HttpUtility.ParseQueryString(Uri(d.RootElement.GetProperty("authorizationUrl").GetString()).Query)["state"]

    let cbSt, cbBody, _, cbLoc =
        sendRaw noRedirect HttpMethod.Get $"/api/google/callback?state={Uri.EscapeDataString state}&code={Uri.EscapeDataString authCode}" None None None
    Assert.Equal(HttpStatusCode.Found, cbSt)
    Assert.Equal(Some "/?google=connected", cbLoc)

    // Link Google Doc and read it live in memory twice (initial + refresh)
    let linkSt, linkBody, _, _ =
        sendRaw noRedirect HttpMethod.Put $"/api/projects/{projectId:D}/google-doc"
            (Some $"""{{"url":"https://docs.google.com/document/d/{docId}/edit"}}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, linkSt)

    let read1St, read1Body, _, _ =
        sendRaw noRedirect HttpMethod.Post $"/api/projects/{projectId:D}/google-doc/read" None (Some token) origin
    Assert.Equal(HttpStatusCode.OK, read1St)
    Assert.Contains(docBody, read1Body)
    Assert.Contains(childBody, read1Body)

    let read2St, read2Body, _, _ =
        sendRaw noRedirect HttpMethod.Post $"/api/projects/{projectId:D}/google-doc/read" None (Some token) origin
    Assert.Equal(HttpStatusCode.OK, read2St)

    let _, statusBody, _, _ = sendRaw noRedirect HttpMethod.Get "/api/google/connection" None None None

    // (1) Zero manuscript text or title persisted anywhere in workspace.sqlite or the data directory
    let allWorkspaceFiles = Directory.GetFiles(harness.Root, "*", SearchOption.AllDirectories)
    for filePath in allWorkspaceFiles do
        if Path.GetFileName(filePath) = ".lexscholar.lock" then
            Assert.Equal(0L, FileInfo(filePath).Length)
        else
            let raw = readFileUtf8Shared filePath
            Assert.DoesNotContain(docTitle, raw)
            Assert.DoesNotContain(docBody, raw)
            Assert.DoesNotContain(childBody, raw)

    // (2) Zero secrets in any HTTP response; zero secrets/code/doc text in CapturingProvider host logs
    for secretCanary in [ clientSecret; authCode; accessToken; refreshToken ] do
        for resp in [ b1; b2; cbBody; linkBody; read1Body; read2Body; statusBody ] do
            Assert.DoesNotContain(secretCanary, resp)
    for logCanary in [ clientSecret; authCode; accessToken; refreshToken; docTitle; docBody; childBody ] do
        Assert.DoesNotContain(logs.Lines, fun line -> line.Contains(logCanary))

    // (3) Zero Google credentials, link metadata, or manuscript text in POST /api/library/export ZIP
    use exportReq = new HttpRequestMessage(HttpMethod.Post, "/api/library/export")
    exportReq.Headers.Add("Origin", harness.Client.BaseAddress.GetLeftPart(UriPartial.Authority))
    exportReq.Headers.Add("X-CSRF-TOKEN", token)
    use! exportResp = noRedirect.SendAsync(exportReq)
    Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode)
    use! zipStream = exportResp.Content.ReadAsStreamAsync()
    use zip = new ZipArchive(zipStream, ZipArchiveMode.Read)
    for entry in zip.Entries do
        Assert.DoesNotContain("google-docs-auth", entry.FullName, StringComparison.OrdinalIgnoreCase)
        if not (entry.FullName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) then
            use reader = new StreamReader(entry.Open())
            let entryText = reader.ReadToEnd()
            for canary in [ clientSecret; authCode; accessToken; refreshToken; docId; docTitle; docBody; childBody ] do
                Assert.DoesNotContain(canary, entryText)

    // (4) Strict AI isolation & strictly read-only Google Docs requests
    Assert.Empty(fakeChat.Requests)
    Assert.Equal(2, fakeGoogle.DocsRequests.Length)
    for req in fakeGoogle.DocsRequests do
        Assert.Equal(HttpMethod.Get, req.Method)
        Assert.Equal($"/v1/documents/{docId}", req.Uri.AbsolutePath)
        Assert.Equal("?includeTabsContent=true", req.Uri.Query)
}

