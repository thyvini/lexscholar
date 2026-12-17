namespace LexScholar.Server.Tests

open System
open System.Collections.Concurrent
open System.Net
open System.Net.Http
open System.Text
open System.Threading
open System.Threading.Tasks

/// What the fake Gmail OAuth / Gmail send service answers with.
type EmailHttpScript =
    | EmailReply of statusCode: int * jsonBody: string
    | EmailStatus of statusCode: int

/// One outgoing request captured by FakeEmailService.
type RecordedEmailRequest =
    { Method: HttpMethod
      Uri: Uri
      Authorization: string option
      Body: string }

/// Stands in for Gmail OAuth (`oauth2.googleapis.com`) and the Gmail send API
/// (`gmail.googleapis.com`) (F009 T006). Injected via the server's distinct
/// `EmailHttpHandler` wrapper so no real sockets are opened and the F013
/// `FakeChatService` / F007 `FakeGoogleDocsService` can be injected
/// simultaneously without DI collision.
type FakeEmailService
    (
        ?onToken: int -> RecordedEmailRequest -> EmailHttpScript,
        ?onRevoke: int -> RecordedEmailRequest -> EmailHttpScript,
        ?onSend: int -> RecordedEmailRequest -> EmailHttpScript
    ) =
    inherit HttpMessageHandler()
    let requests = ConcurrentQueue<RecordedEmailRequest>()
    let mutable tokenCalls = 0
    let mutable revokeCalls = 0
    let mutable sendCalls = 0

    let defaultToken _ _ =
        EmailReply(200, """{"access_token":"fake-email-access-token","refresh_token":"fake-email-refresh-token","expires_in":3600,"scope":"https://www.googleapis.com/auth/gmail.send"}""")
    let defaultRevoke _ _ = EmailReply(200, "{}")
    let defaultSend _ _ = EmailReply(200, """{"id":"gmail-message-1","threadId":"gmail-thread-1"}""")

    let tokenHandler = defaultArg onToken defaultToken
    let revokeHandler = defaultArg onRevoke defaultRevoke
    let sendHandler = defaultArg onSend defaultSend

    member _.Requests = requests.ToArray() |> Array.toList
    member _.TokenRequests =
        requests.ToArray()
        |> Array.filter (fun r -> r.Uri.Host = "oauth2.googleapis.com" && r.Uri.AbsolutePath = "/token")
        |> Array.toList
    member _.RevokeRequests =
        requests.ToArray()
        |> Array.filter (fun r -> r.Uri.Host = "oauth2.googleapis.com" && r.Uri.AbsolutePath = "/revoke")
        |> Array.toList
    member _.SendRequests =
        requests.ToArray()
        |> Array.filter (fun r -> r.Uri.Host = "gmail.googleapis.com" && r.Uri.AbsolutePath = "/gmail/v1/users/me/messages/send")
        |> Array.toList

    override _.SendAsync(request, cancellation) = task {
        let! body = if isNull request.Content then Task.FromResult "" else request.Content.ReadAsStringAsync(cancellation)
        let recorded =
            { Method = request.Method
              Uri = request.RequestUri
              Authorization = request.Headers.Authorization |> Option.ofObj |> Option.map string
              Body = body }
        requests.Enqueue recorded
        let script =
            if request.RequestUri.Host = "oauth2.googleapis.com" && request.RequestUri.AbsolutePath = "/token" then
                tokenHandler (Interlocked.Increment(&tokenCalls)) recorded
            elif request.RequestUri.Host = "oauth2.googleapis.com" && request.RequestUri.AbsolutePath = "/revoke" then
                revokeHandler (Interlocked.Increment(&revokeCalls)) recorded
            elif request.RequestUri.Host = "gmail.googleapis.com" && request.RequestUri.AbsolutePath = "/gmail/v1/users/me/messages/send" then
                sendHandler (Interlocked.Increment(&sendCalls)) recorded
            else
                EmailStatus 404
        match script with
        | EmailReply (code, json) ->
            return new HttpResponseMessage(enum<HttpStatusCode> code, Content = new StringContent(json, Encoding.UTF8, "application/json"))
        | EmailStatus code ->
            return new HttpResponseMessage(enum<HttpStatusCode> code, Content = new StringContent("""{"error":"upstream_error"}""", Encoding.UTF8, "application/json"))
    }
