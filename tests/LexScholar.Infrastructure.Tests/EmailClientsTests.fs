module LexScholar.Infrastructure.Tests.EmailClientsTests

open System
open System.Collections.Concurrent
open System.Net
open System.Net.Http
open System.Text
open System.Threading
open System.Threading.Tasks
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure
open Xunit

type private StubHandler(respond: HttpRequestMessage -> string -> HttpResponseMessage) =
    inherit HttpMessageHandler()
    let requests = ConcurrentQueue<Uri * string option * string>()
    member _.Requests = requests.ToArray() |> Array.toList
    member _.Count = requests.Count
    override _.SendAsync(request, ct) = task {
        let! body = if isNull request.Content then Task.FromResult "" else request.Content.ReadAsStringAsync(ct)
        let auth = request.Headers.Authorization |> Option.ofObj |> Option.map string
        requests.Enqueue(request.RequestUri, auth, body)
        return respond request body }

let private jsonResponse (status: HttpStatusCode) (body: string) =
    new HttpResponseMessage(status, Content = new StringContent(body, Encoding.UTF8, "application/json"))

let private recipient : RecipientEmail = { Value = "pesquisador@exemplo.org" }

let private sources =
    [ { DocumentId = Guid.NewGuid()
        FileName = "dissertacao.pdf"
        Text = "texto da fonte"
        Provenance = ReadingSourceProvenance.PageText } ]

let private decodePart (boundary: string) (kind: string) (message: string) : string =
    let lines = message.Split([| "\r\n" |], StringSplitOptions.None)
    let startMarker = kind
    let mutable collecting = false
    let parts = ResizeArray<string>()
    for line in lines do
        if line.Contains(startMarker) then collecting <- true
        elif collecting && line.StartsWith("--" + boundary) then collecting <- false
        elif collecting then parts.Add(line)
    // Parts include transfer-encoding header + blank line before base64; keep only base64-looking lines.
    let base64Lines =
        parts
        |> Seq.skipWhile (fun l -> l = "" || l.StartsWith("Content-"))
        |> Seq.filter (fun l -> l <> "" && not (l.StartsWith("Content-")))
        |> Seq.toArray
    let joined = String.concat "" base64Lines
    Encoding.UTF8.GetString(Convert.FromBase64String(joined))

let private decodeBase64Url (value: string) : string =
    let padded =
        match value.Length % 4 with
        | 2 -> value + "=="
        | 3 -> value + "="
        | _ -> value
    Encoding.UTF8.GetString(Convert.FromBase64String(padded.Replace('-', '+').Replace('_', '/')))

[<Fact; Trait("Task", "T004")>]
let ``EmailOAuthClient exchanges code with PKCE verifier and validates gmail.send scope`` () = task {
    let now = DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero)
    let cfg : GoogleOAuthClientConfig = { ClientId = "cid-email-1"; ClientSecret = "GOCSPX-email-secret" }

    use handler =
        new StubHandler(fun _ _ ->
            jsonResponse HttpStatusCode.OK """{"access_token":"at-email-1","refresh_token":"rt-email-1","expires_in":3600,"scope":"https://www.googleapis.com/auth/gmail.send"}""")
    use http = new HttpClient(handler, false)
    let! exchanged =
        EmailOAuthClient.exchange http (fun () -> now) cfg "auth-code" "pkce-verifier" "http://127.0.0.1:5000/api/email/callback" CancellationToken.None
    match exchanged with
    | Ok tokens ->
        Assert.Equal("at-email-1", tokens.AccessToken)
        Assert.Equal("rt-email-1", tokens.RefreshToken)
        Assert.Equal(now.AddSeconds(3600.0), tokens.ExpiresAtUtc)
        Assert.Equal(GmailSendScope.value, tokens.Scope)
    | Error err -> failwith $"Unexpected error: {err}"
    let uri, _, body = Assert.Single handler.Requests
    Assert.Equal("https://oauth2.googleapis.com/token", uri.AbsoluteUri)
    Assert.Contains("grant_type=authorization_code", body)
    Assert.Contains("code_verifier=pkce-verifier", body)
    Assert.Contains("code=auth-code", body)

    // Wrong scope (Docs only) is rejected, never stored.
    use wrongScope =
        new StubHandler(fun _ _ ->
            jsonResponse HttpStatusCode.OK """{"access_token":"at-x","refresh_token":"rt-x","expires_in":3600,"scope":"https://www.googleapis.com/auth/documents.readonly"}""")
    use wrongHttp = new HttpClient(wrongScope, false)
    let! wrong =
        EmailOAuthClient.exchange wrongHttp (fun () -> now) cfg "c" "v" "http://127.0.0.1:5000/api/email/callback" CancellationToken.None
    Assert.Equal(Error EmailReadingAccess.EmailOAuthError.Rejected, wrong)

    // Missing refresh token on exchange is rejected.
    use noRefresh =
        new StubHandler(fun _ _ ->
            jsonResponse HttpStatusCode.OK """{"access_token":"at-y","expires_in":3600,"scope":"https://www.googleapis.com/auth/gmail.send"}""")
    use noRefreshHttp = new HttpClient(noRefresh, false)
    let! missing =
        EmailOAuthClient.exchange noRefreshHttp (fun () -> now) cfg "c" "v" "http://127.0.0.1:5000/api/email/callback" CancellationToken.None
    Assert.Equal(Error EmailReadingAccess.EmailOAuthError.Rejected, missing)
}

[<Fact; Trait("Task", "T004")>]
let ``EmailOAuthClient refreshes silently, maps invalid_grant and network errors, and revokes`` () = task {
    let now = DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero)
    let cfg : GoogleOAuthClientConfig = { ClientId = "cid-email-1"; ClientSecret = "GOCSPX-email-secret" }

    use refreshOk =
        new StubHandler(fun _ _ ->
            jsonResponse HttpStatusCode.OK """{"access_token":"at-email-2","expires_in":1800}""")
    use refreshOkHttp = new HttpClient(refreshOk, false)
    let! refreshed = EmailOAuthClient.refresh refreshOkHttp (fun () -> now) cfg "rt-email-1" CancellationToken.None
    match refreshed with
    | Ok tokens ->
        Assert.Equal("at-email-2", tokens.AccessToken)
        Assert.Equal("rt-email-1", tokens.RefreshToken)
        Assert.Equal(GmailSendScope.value, tokens.Scope)
        Assert.Equal(now.AddSeconds(1800.0), tokens.ExpiresAtUtc)
    | Error err -> failwith $"Unexpected error: {err}"
    let _, _, refreshBody = Assert.Single refreshOk.Requests
    Assert.Contains("grant_type=refresh_token", refreshBody)
    Assert.Contains("refresh_token=rt-email-1", refreshBody)

    use invalidGrant =
        new StubHandler(fun _ _ ->
            jsonResponse HttpStatusCode.BadRequest """{"error":"invalid_grant","error_description":"Token has been expired or revoked."}""")
    use invalidGrantHttp = new HttpClient(invalidGrant, false)
    let! expired = EmailOAuthClient.refresh invalidGrantHttp (fun () -> now) cfg "rt-email-1" CancellationToken.None
    Assert.Equal(Error EmailReadingAccess.EmailOAuthError.InvalidGrant, expired)

    use networkFail =
        new StubHandler(fun _ _ -> raise (HttpRequestException("connection refused")))
    use networkHttp = new HttpClient(networkFail, false)
    let! unreachable = EmailOAuthClient.refresh networkHttp (fun () -> now) cfg "rt-email-1" CancellationToken.None
    Assert.Equal(Error EmailReadingAccess.EmailOAuthError.Unreachable, unreachable)

    use serverFail =
        new StubHandler(fun _ _ -> jsonResponse HttpStatusCode.InternalServerError """{"error":"server_error"}""")
    use serverHttp = new HttpClient(serverFail, false)
    let! serverErr = EmailOAuthClient.refresh serverHttp (fun () -> now) cfg "rt-email-1" CancellationToken.None
    Assert.Equal(Error EmailReadingAccess.EmailOAuthError.Unreachable, serverErr)

    // revocationConfirmed: 200 -> true; non-2xx / network -> false (bool returned by Revoke).
    use revokeOk = new StubHandler(fun _ _ -> new HttpResponseMessage(HttpStatusCode.OK))
    use revokeOkHttp = new HttpClient(revokeOk, false)
    let! okRevoked = EmailOAuthClient.revoke revokeOkHttp "rt-email-1" CancellationToken.None
    Assert.True(okRevoked)
    let revokeUri, _, revokeBody = Assert.Single revokeOk.Requests
    Assert.Equal("https://oauth2.googleapis.com/revoke", revokeUri.AbsoluteUri)
    Assert.Equal("token=rt-email-1", revokeBody)

    use revokeFail = new StubHandler(fun _ _ -> new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))
    use revokeFailHttp = new HttpClient(revokeFail, false)
    let! failRevoked = EmailOAuthClient.revoke revokeFailHttp "rt-email-1" CancellationToken.None
    Assert.False(failRevoked)

    use revokeNet = new StubHandler(fun _ _ -> raise (HttpRequestException("dropped")))
    use revokeNetHttp = new HttpClient(revokeNet, false)
    let! netRevoked = EmailOAuthClient.revoke revokeNetHttp "rt-email-1" CancellationToken.None
    Assert.False(netRevoked)

    // clientFor wires the T002 capability record.
    use wired = new StubHandler(fun _ _ -> new HttpResponseMessage(HttpStatusCode.OK))
    use wiredHttp = new HttpClient(wired, false)
    let capability = EmailOAuthClient.clientFor wiredHttp (fun () -> now)
    let! wiredRevoked = capability.Revoke "rt-email-1" CancellationToken.None
    Assert.True(wiredRevoked)

    use oauthHandler = EmailOAuthClient.createHandler () :?> SocketsHttpHandler
    Assert.False(oauthHandler.AllowAutoRedirect)
}

[<Fact; Trait("Task", "T004")>]
let ``Gmail MIME builder escapes HTML, encodes UTF-8 subject, prevents CRLF injection, and base64url-encodes`` () =
    let boundary = "LexScholarTestBoundary123"
    let hostileBody = "<script>alert(1)</script> & \"aspas\" 'simples'\n\nSegundo parágrafo — Dissertação e Ação."
    let hostileSources =
        [ { DocumentId = Guid.NewGuid()
            FileName = "<script>evil</script>.pdf"
            Text = "fonte"
            Provenance = ReadingSourceProvenance.SavedSummary } ]

    let message = Mime.buildMessage boundary recipient "Dissertação — Ação" hostileBody hostileSources

    Assert.Contains($"To: {recipient.Value}", message)
    Assert.Contains("multipart/alternative", message)
    Assert.Contains($"boundary=\"{boundary}\"", message)
    Assert.Contains("Content-Type: text/plain; charset=utf-8", message)
    Assert.Contains("Content-Type: text/html; charset=utf-8", message)

    // RFC 2047 subject for non-ASCII project (PR #301: `=?UTF-8?B?`
    // encoded-words, chunked at <=75 chars, joined by folding whitespace).
    let subjectHeader =
        let start = message.IndexOf("Subject: ", StringComparison.Ordinal) + "Subject: ".Length
        let endIndex = message.IndexOf("\r\nMIME-Version:", StringComparison.Ordinal)
        message.Substring(start, endIndex - start)
    let subjectTokens =
        subjectHeader.Split([| ' '; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
    Assert.NotEmpty(subjectTokens)
    for token in subjectTokens do
        Assert.True(token.Length <= 75, $"encoded-word of {token.Length} chars: {token}")
        Assert.StartsWith("=?UTF-8?B?", token)
        Assert.EndsWith("?=", token)
    let decodedSubjectBytes =
        subjectTokens
        |> Array.collect (fun token ->
            Convert.FromBase64String(token.Substring("=?UTF-8?B?".Length, token.Length - "=?UTF-8?B?".Length - "?=".Length)))
    Assert.Equal("Leitura LexScholar: Dissertação — Ação", Encoding.UTF8.GetString(decodedSubjectBytes))

    let plain = decodePart boundary "text/plain" message
    let html = decodePart boundary "text/html" message
    Assert.Contains("Dissertação", plain)
    Assert.Contains("Ação", plain)
    Assert.Contains("<script>alert(1)</script>", plain) // literal in plain text part is safe

    // HTML part: every dynamic string strictly escaped, zero injection.
    Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html)
    Assert.Contains("&amp;", html)
    Assert.Contains("&quot;aspas&quot;", html)
    Assert.Contains("&#39;simples&#39;", html)
    Assert.Contains("Segundo par", html) // accents are entity-encoded by HtmlEncode; structure/text survives
    Assert.Contains("&lt;script&gt;evil&lt;/script&gt;.pdf", html)
    Assert.DoesNotContain("<script>alert(1)</script>", html)
    Assert.DoesNotContain("<script>evil</script>", html)

    // CRLF/header injection via project name is stripped.
    let injected = Mime.buildMessage boundary recipient "Projeto\r\nBcc: evil@example.com\r\nX-Injected: 1" "Corpo" sources
    Assert.DoesNotContain("\r\nBcc:", injected)
    Assert.DoesNotContain("\r\nX-Injected:", injected)
    let headers = injected.Split([| "\r\n\r\n" |], StringSplitOptions.None)[0]
    // The injected address may appear only as inert text inside the (encoded) subject
    // value on the single Subject line, never as its own header line.
    Assert.DoesNotContain(headers.Split([| "\r\n" |], StringSplitOptions.None), fun (line: string) -> line.StartsWith("Bcc:") || line.StartsWith("X-Injected:"))

    // base64url without padding via the Gmail client composition boundary.
    let raw = GmailSendClient.buildRawMessage boundary recipient "Dissertação" "Corpo não-ascii" sources
    Assert.DoesNotContain("=", raw)
    Assert.DoesNotContain("+", raw)
    Assert.DoesNotContain("/", raw)
    let decoded = decodeBase64Url raw
    Assert.Contains($"To: {recipient.Value}", decoded)
    Assert.Contains("multipart/alternative", decoded)
    Assert.Equal(Mime.buildMessage boundary recipient "Dissertação" "Corpo não-ascii" sources, decoded)
    Assert.Equal(decoded, GmailSendClient.buildMessage boundary recipient "Dissertação" "Corpo não-ascii" sources)
    Assert.Equal(decoded, decodeBase64Url (GmailSendClient.base64UrlEncodeUtf8 decoded))

[<Fact; Trait("Task", "T004")>]
let ``GmailSendClient 200 with id is Sent and definite 4xx are DefiniteFailure with exactly one request`` () = task {
    let raw = GmailSendClient.buildRawMessage "b1" recipient "Projeto" "Corpo" sources

    use okHandler =
        new StubHandler(fun _ _ -> jsonResponse HttpStatusCode.OK """{"id":"msg-123","threadId":"thr-1"}""")
    use okHttp = new HttpClient(okHandler, false)
    let! sent = GmailSendClient.send okHttp "ya29.token-1" raw CancellationToken.None
    Assert.Equal(GmailSendClient.GmailSendOutcome.Sent "msg-123", sent)
    Assert.Equal(Some(SendOutcome.AcceptedResponse(Some "msg-123")), GmailSendClient.toSendOutcome sent)
    let uri, auth, body = Assert.Single okHandler.Requests
    Assert.Equal("https://gmail.googleapis.com/gmail/v1/users/me/messages/send", uri.AbsoluteUri)
    Assert.Equal(Some "Bearer ya29.token-1", auth)
    Assert.Contains($"\"raw\":\"{raw}\"", body)
    Assert.Equal(1, okHandler.Count)

    for status, code in [ HttpStatusCode.BadRequest, 400; HttpStatusCode.Unauthorized, 401; HttpStatusCode.Forbidden, 403; HttpStatusCode.TooManyRequests, 429 ] do
        use handler = new StubHandler(fun _ _ -> jsonResponse status """{"error":{"code":400,"message":"SECRET_BODY_SHOULD_NOT_SURFACE"}}""")
        use http = new HttpClient(handler, false)
        let! outcome = GmailSendClient.send http "ya29.token-1" raw CancellationToken.None
        Assert.Equal(GmailSendClient.GmailSendOutcome.DefiniteFailure code, outcome)
        Assert.Equal(Some(SendOutcome.CertainRejection code), GmailSendClient.toSendOutcome outcome)
        Assert.Equal(1, handler.Count)

    // Domain classifier distinguishes 401 (auth-expired) from generic rejection.
    let _, err401 = SendOutcome.classify (SendOutcome.CertainRejection 401)
    let _, err429 = SendOutcome.classify (SendOutcome.CertainRejection 429)
    Assert.Equal(Some SendOutcome.authExpiredErrorCode, err401)
    Assert.Equal(Some SendOutcome.rejectedErrorCode, err429)

    use sendHandler = GmailSendClient.createHandler () :?> SocketsHttpHandler
    Assert.False(sendHandler.AllowAutoRedirect)
}

[<Fact; Trait("Task", "T004")>]
let ``GmailSendClient ambiguous failures are Uncertain with exactly one attempt and zero retries`` () = task {
    let raw = GmailSendClient.buildRawMessage "b1" recipient "Projeto" "Corpo" sources

    let cases: (string * (unit -> StubHandler)) list =
        [ "500", fun () -> new StubHandler(fun _ _ -> jsonResponse HttpStatusCode.InternalServerError """{"error":"boom"}""")
          "503", fun () -> new StubHandler(fun _ _ -> jsonResponse HttpStatusCode.ServiceUnavailable """{"error":"boom"}""")
          "302 redirect", fun () ->
              new StubHandler(fun _ _ ->
                  let r = jsonResponse HttpStatusCode.Redirect ""
                  r.Headers.Location <- Uri("https://example.invalid/next")
                  r)
          "408", fun () -> new StubHandler(fun _ _ -> jsonResponse HttpStatusCode.RequestTimeout """{"error":"timeout"}""")
          "malformed-200", fun () -> new StubHandler(fun _ _ -> jsonResponse HttpStatusCode.OK "not json at all")
          "200-no-id", fun () -> new StubHandler(fun _ _ -> jsonResponse HttpStatusCode.OK """{"threadId":"t1"}""")
          "200-blank-id", fun () -> new StubHandler(fun _ _ -> jsonResponse HttpStatusCode.OK """{"id":"   "}""")
          "timeout-after-dispatch", fun () -> new StubHandler(fun _ _ -> raise (TaskCanceledException("simulated timeout after dispatch")))
          "dropped-connection", fun () -> new StubHandler(fun _ _ -> raise (HttpRequestException("connection dropped"))) ]

    for name, make in cases do
        use handler = make ()
        use http = new HttpClient(handler, false)
        let! outcome = GmailSendClient.send http "ya29.token-1" raw CancellationToken.None
        Assert.True(GmailSendClient.GmailSendOutcome.Uncertain = outcome, $"case {name}: expected Uncertain, got {outcome}")
        Assert.Equal(Some SendOutcome.Ambiguous, GmailSendClient.toSendOutcome outcome)
        let status, _ = SendOutcome.classify SendOutcome.Ambiguous
        Assert.Equal(DeliveryStatus.Uncertain, status)
        Assert.Equal(1, handler.Count)

    // Oversized 2xx cannot be trusted as acceptance -> Uncertain, one attempt.
    let bigBody = "{\"id\":\"msg-big\",\"pad\":\"" + String('x', 1_100_000) + "\"}"
    use bigHandler = new StubHandler(fun _ _ -> jsonResponse HttpStatusCode.OK bigBody)
    use bigHttp = new HttpClient(bigHandler, false)
    let! bigOutcome = GmailSendClient.send bigHttp "ya29.token-1" raw CancellationToken.None
    Assert.Equal(GmailSendClient.GmailSendOutcome.Uncertain, bigOutcome)
    Assert.Equal(1, bigHandler.Count)
}

[<Fact; Trait("Task", "T004")>]
let ``GmailSendClient caller cancellation before send is definite non-submission with zero requests`` () = task {
    let raw = GmailSendClient.buildRawMessage "b1" recipient "Projeto" "Corpo" sources
    use handler = new StubHandler(fun _ _ -> jsonResponse HttpStatusCode.OK """{"id":"never"}""")
    use http = new HttpClient(handler, false)
    use cts = new CancellationTokenSource()
    cts.Cancel()
    let! outcome = GmailSendClient.send http "ya29.token-1" raw cts.Token
    Assert.Equal(GmailSendClient.GmailSendOutcome.CancelledBeforeSend, outcome)
    Assert.Equal(None, GmailSendClient.toSendOutcome outcome)
    Assert.Equal(0, handler.Count)
}
