namespace LexScholar.Server.Tests

open System
open System.Collections.Concurrent
open System.Net
open System.Net.Http
open System.Text
open System.Threading
open System.Threading.Tasks

/// What the fake Google OAuth / Docs service answers with.
type GoogleHttpScript =
    | Reply of statusCode: int * jsonBody: string
    | Status of statusCode: int
    | WaitUntilCancelled
    | Hold of statusCode: int * jsonBody: string

/// One outgoing request captured by FakeGoogleDocsService.
type RecordedGoogleRequest =
    { Method: HttpMethod
      Uri: Uri
      Authorization: string option
      Body: string }

/// Stands in for Google OAuth (`oauth2.googleapis.com`) and Docs (`docs.googleapis.com`) APIs (F007 T005).
/// Injected via `GoogleDocsEndpoints.GoogleHttpHandler` so no real sockets are opened and
/// F013's `FakeChatService` can be injected simultaneously without DI collision.
type FakeGoogleDocsService
    (
        ?onToken: int -> RecordedGoogleRequest -> GoogleHttpScript,
        ?onRevoke: int -> RecordedGoogleRequest -> GoogleHttpScript,
        ?onDocs: int -> RecordedGoogleRequest -> GoogleHttpScript
    ) =
    inherit HttpMessageHandler()
    let requests = ConcurrentQueue<RecordedGoogleRequest>()
    let mutable tokenCalls = 0
    let mutable revokeCalls = 0
    let mutable docsCalls = 0
    let waiting = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let cancelled = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let release = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let defaultToken _ _ =
        Reply(200, """{"access_token":"fake-access-token","refresh_token":"fake-refresh-token","expires_in":3600,"scope":"https://www.googleapis.com/auth/documents.readonly"}""")
    let defaultRevoke _ _ = Reply(200, "{}")
    let defaultDocs _ _ =
        Reply(200, """{"title":"Manuscrito de Teste","tabs":[{"tabProperties":{"tabId":"t.0","title":"Introdução"},"documentTab":{"body":{"content":[{"paragraph":{"paragraphStyle":{"namedStyleType":"HEADING_1"},"elements":[{"textRun":{"content":"Capítulo 1\n"}}]}},{"paragraph":{"elements":[{"textRun":{"content":"Texto inicial do manuscrito.\n"}}]}}]}},"childTabs":[]}]}""")

    let tokenHandler = defaultArg onToken defaultToken
    let revokeHandler = defaultArg onRevoke defaultRevoke
    let docsHandler = defaultArg onDocs defaultDocs

    member _.Requests = requests.ToArray() |> Array.toList
    member _.TokenRequests =
        requests.ToArray()
        |> Array.filter (fun r -> r.Uri.Host = "oauth2.googleapis.com" && r.Uri.AbsolutePath = "/token")
        |> Array.toList
    member _.RevokeRequests =
        requests.ToArray()
        |> Array.filter (fun r -> r.Uri.Host = "oauth2.googleapis.com" && r.Uri.AbsolutePath = "/revoke")
        |> Array.toList
    member _.DocsRequests =
        requests.ToArray()
        |> Array.filter (fun r -> r.Uri.Host = "docs.googleapis.com")
        |> Array.toList

    member _.Waiting : Task = waiting.Task
    member _.Cancelled : Task = cancelled.Task
    member _.Release() = release.TrySetResult() |> ignore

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
            elif request.RequestUri.Host = "docs.googleapis.com" && request.RequestUri.AbsolutePath.StartsWith("/v1/documents/", StringComparison.Ordinal) then
                docsHandler (Interlocked.Increment(&docsCalls)) recorded
            else
                Status 404
        match script with
        | Reply (code, json) ->
            return new HttpResponseMessage(enum<HttpStatusCode> code, Content = new StringContent(json, Encoding.UTF8, "application/json"))
        | Status code ->
            return new HttpResponseMessage(enum<HttpStatusCode> code, Content = new StringContent("""{"error":"upstream_error"}""", Encoding.UTF8, "application/json"))
        | Hold (code, json) ->
            waiting.TrySetResult() |> ignore
            try do! release.Task.WaitAsync(cancellation)
            with :? OperationCanceledException as err ->
                cancelled.TrySetResult() |> ignore
                raise err
            return new HttpResponseMessage(enum<HttpStatusCode> code, Content = new StringContent(json, Encoding.UTF8, "application/json"))
        | WaitUntilCancelled ->
            waiting.TrySetResult() |> ignore
            try do! Task.Delay(Timeout.Infinite, cancellation)
            with :? OperationCanceledException as err ->
                cancelled.TrySetResult() |> ignore
                raise err
            return new HttpResponseMessage(HttpStatusCode.OK)
    }
