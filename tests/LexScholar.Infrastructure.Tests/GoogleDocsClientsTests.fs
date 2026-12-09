module LexScholar.Infrastructure.Tests.GoogleDocsClientsTests

open System
open System.Collections.Concurrent
open System.Net
open System.Net.Http
open System.Text
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Logging
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure
open Xunit

type private StubHandler(respond: HttpRequestMessage -> string -> HttpResponseMessage) =
    inherit HttpMessageHandler()
    let requests = ConcurrentQueue<Uri * string option * string>()
    member _.Requests = requests.ToArray() |> Array.toList
    override _.SendAsync(request, ct) = task {
        let! body = if isNull request.Content then Task.FromResult "" else request.Content.ReadAsStringAsync(ct)
        let auth = request.Headers.Authorization |> Option.ofObj |> Option.map string
        requests.Enqueue(request.RequestUri, auth, body)
        return respond request body }

type private MemoryLogger() =
    let lines = ConcurrentQueue<string>()
    member _.Lines = lines.ToArray() |> Array.toList
    interface ILogger with
        member _.BeginScope(_state) = null
        member _.IsEnabled(_level) = true
        member _.Log(_level, _eventId, state, ex, formatter) = lines.Enqueue(formatter.Invoke(state, ex))

[<Fact; Trait("Task", "T004")>]
let ``GoogleOAuthClient exchanges, refreshes, maps invalid_grant, and revokes tokens without redirects`` () = task {
    let now = DateTimeOffset(2026, 12, 8, 18, 0, 0, TimeSpan.Zero)
    let cfg : GoogleOAuthClientConfig = { ClientId = "cid-1"; ClientSecret = "GOCSPX-secret-1" }

    // Exchange success
    use exchangeHandler =
        new StubHandler(fun _ _ ->
            new HttpResponseMessage(
                HttpStatusCode.OK,
                Content = new StringContent("""{"access_token":"at-1","refresh_token":"rt-1","expires_in":3600,"scope":"https://www.googleapis.com/auth/documents.readonly"}""", Encoding.UTF8, "application/json")))
    use exchangeHttp = new HttpClient(exchangeHandler, false)
    let! exchanged = GoogleOAuthClient.exchange exchangeHttp (fun () -> now) cfg "auth-code" "pkce-verifier" "http://127.0.0.1:5000/api/google/callback" CancellationToken.None
    match exchanged with
    | Ok tokens ->
        Assert.Equal("at-1", tokens.AccessToken)
        Assert.Equal("rt-1", tokens.RefreshToken)
        Assert.Equal(now.AddSeconds(3600.0), tokens.ExpiresAtUtc)
        Assert.Equal(GoogleOAuth.readOnlyScope, tokens.Scope)
    | Error err -> failwith $"Unexpected error: {err}"
    let uri, _, body = Assert.Single exchangeHandler.Requests
    Assert.Equal(GoogleOAuth.tokenEndpoint, uri.AbsoluteUri)
    Assert.Contains("grant_type=authorization_code", body)
    Assert.Contains("code_verifier=pkce-verifier", body)

    // Refresh preserves refreshToken when Google omits it and maps invalid_grant cleanly
    use refreshOkHandler =
        new StubHandler(fun _ _ ->
            new HttpResponseMessage(
                HttpStatusCode.OK,
                Content = new StringContent("""{"access_token":"at-2","expires_in":1800}""", Encoding.UTF8, "application/json")))
    use refreshOkHttp = new HttpClient(refreshOkHandler, false)
    let! refreshed = GoogleOAuthClient.refresh refreshOkHttp (fun () -> now) cfg "rt-1" CancellationToken.None
    match refreshed with
    | Ok tokens ->
        Assert.Equal("at-2", tokens.AccessToken)
        Assert.Equal("rt-1", tokens.RefreshToken)
    | Error err -> failwith $"Unexpected error: {err}"

    use invalidGrantHandler =
        new StubHandler(fun _ _ ->
            new HttpResponseMessage(
                HttpStatusCode.BadRequest,
                Content = new StringContent("""{"error":"invalid_grant","error_description":"Token has been expired or revoked."}""", Encoding.UTF8, "application/json")))
    use invalidGrantHttp = new HttpClient(invalidGrantHandler, false)
    let! expired = GoogleOAuthClient.refresh invalidGrantHttp (fun () -> now) cfg "rt-1" CancellationToken.None
    Assert.Equal(Error GoogleDocsAccess.GoogleOAuthError.InvalidGrant, expired)

    // Revoke returns true on 200 and false on 500
    use revokeOkHandler = new StubHandler(fun _ _ -> new HttpResponseMessage(HttpStatusCode.OK))
    use revokeOkHttp = new HttpClient(revokeOkHandler, false)
    let! okRevoked = GoogleOAuthClient.revoke revokeOkHttp "rt-1" CancellationToken.None
    Assert.True(okRevoked)
    let revokeUri, _, revokeBody = Assert.Single revokeOkHandler.Requests
    Assert.Equal(GoogleOAuth.revocationEndpoint, revokeUri.AbsoluteUri)
    Assert.Equal("token=rt-1", revokeBody)

    use revokeFailHandler = new StubHandler(fun _ _ -> new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))
    use revokeFailHttp = new HttpClient(revokeFailHandler, false)
    let! failRevoked = GoogleOAuthClient.revoke revokeFailHttp "rt-1" CancellationToken.None
    Assert.False(failRevoked)

    // Redirects are disabled on production handlers
    use oauthHandler = GoogleOAuthClient.createHandler () :?> SocketsHttpHandler
    Assert.False(oauthHandler.AllowAutoRedirect)
}

[<Fact; Trait("Task", "T004")>]
let ``GoogleDocsClient requests includeTabsContent=true, parses recursive tabs/childTabs/blocks, and never logs content or tokens`` () = task {
    let now = DateTimeOffset(2026, 12, 8, 18, 0, 0, TimeSpan.Zero)
    let logger = MemoryLogger()
    let secretToken = "ya29.SECRET_TOKEN_T004"
    let secretText = "CONTEUDO_CONFIDENCIAL_DO_MANUSCRITO_T004"
    let docJson =
        $$"""
        {
          "documentId": "doc_tabs_1",
          "title": "Dissertação — {{secretText}}",
          "tabs": [
            {
              "tabProperties": { "tabId": "t.0", "title": "Capítulo 1" },
              "documentTab": {
                "body": {
                  "content": [
                    {
                      "paragraph": {
                        "paragraphStyle": { "namedStyleType": "HEADING_1" },
                        "elements": [ { "textRun": { "content": "Introdução\n" } } ]
                      }
                    },
                    {
                      "paragraph": {
                        "elements": [ { "textRun": { "content": "{{secretText}}\n" } } ]
                      }
                    },
                    {
                      "paragraph": {
                        "bullet": { "nestingLevel": 1 },
                        "elements": [ { "textRun": { "content": "Item de lista\n" } } ]
                      }
                    },
                    {
                      "table": {
                        "tableRows": [
                          {
                            "tableCells": [
                              { "content": [ { "paragraph": { "elements": [ { "textRun": { "content": "Col A\n" } } ] } } ] },
                              { "content": [ { "paragraph": { "elements": [ { "textRun": { "content": "Col B\n" } } ] } } ] }
                            ]
                          }
                        ]
                      }
                    }
                  ]
                }
              },
              "childTabs": [
                {
                  "tabProperties": { "tabId": "t.child", "title": "Notas" },
                  "documentTab": {
                    "body": {
                      "content": [
                        {
                          "paragraph": {
                            "elements": [ { "textRun": { "content": "S001_CHILD\n" } } ]
                          }
                        }
                      ]
                    }
                  },
                  "childTabs": []
                }
              ]
            },
            {
              "tabProperties": { "tabId": "t.1", "title": "Capítulo 2" },
              "documentTab": {
                "body": {
                  "content": [
                    {
                      "paragraph": {
                        "elements": [ { "textRun": { "content": "S001_TOP_TWO\n" } } ]
                      }
                    }
                  ]
                }
              }
            }
          ]
        }
        """

    use handler = new StubHandler(fun _ _ -> new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(docJson, Encoding.UTF8, "application/json")))
    use http = new HttpClient(handler, false)
    let! result = GoogleDocsClient.fetchDocument logger http (fun () -> now) secretToken "doc_tabs_1" CancellationToken.None
    match result with
    | Error err -> failwith $"Unexpected error: {err}"
    | Ok doc ->
        Assert.Equal("doc_tabs_1", doc.DocumentId)
        Assert.Equal($"Dissertação — {secretText}", doc.Title)
        Assert.Equal(2, doc.Tabs.Length)
        let tab1 = doc.Tabs.[0]
        Assert.Equal("t.0", tab1.TabId)
        Assert.Equal("Capítulo 1", tab1.Title)
        Assert.Equal<GoogleDocBlock list>(
            [ GoogleDocBlock.Heading (1, "Introdução")
              GoogleDocBlock.Paragraph secretText
              GoogleDocBlock.ListItem (1, "Item de lista")
              GoogleDocBlock.Table [ [ "Col A"; "Col B" ] ] ],
            tab1.Blocks)
        let child = Assert.Single tab1.ChildTabs
        Assert.Equal("t.child", child.TabId)
        Assert.Equal("Notas", child.Title)
        Assert.Equal<GoogleDocBlock list>([ GoogleDocBlock.Paragraph "S001_CHILD" ], child.Blocks)
        Assert.Equal("Capítulo 2", doc.Tabs.[1].Title)
        Assert.Equal<GoogleDocBlock list>([ GoogleDocBlock.Paragraph "S001_TOP_TWO" ], doc.Tabs.[1].Blocks)

    let uri, auth, _ = Assert.Single handler.Requests
    Assert.Equal("https://docs.googleapis.com/v1/documents/doc_tabs_1?includeTabsContent=true", uri.AbsoluteUri)
    Assert.Equal(Some $"Bearer {secretToken}", auth)
    Assert.DoesNotContain(logger.Lines, fun line -> line.Contains(secretToken) || line.Contains(secretText))
}

[<Fact; Trait("Task", "T004")>]
let ``GoogleDocsClient maps HTTP status errors accurately and rejects redirects`` () = task {
    let now = DateTimeOffset(2026, 12, 8, 18, 0, 0, TimeSpan.Zero)
    let logger = MemoryLogger()
    let cases =
        [ HttpStatusCode.Unauthorized, GoogleDocsAccess.GoogleDocsApiError.Unauthorized
          HttpStatusCode.Forbidden, GoogleDocsAccess.GoogleDocsApiError.AccessDenied
          HttpStatusCode.NotFound, GoogleDocsAccess.GoogleDocsApiError.NotFound
          HttpStatusCode.BadRequest, GoogleDocsAccess.GoogleDocsApiError.UnsupportedDocument
          HttpStatusCode.TooManyRequests, GoogleDocsAccess.GoogleDocsApiError.RateLimited
          HttpStatusCode.InternalServerError, GoogleDocsAccess.GoogleDocsApiError.ServiceUnavailable ]
    for status, expected in cases do
        use handler = new StubHandler(fun _ _ -> new HttpResponseMessage(status))
        use http = new HttpClient(handler, false)
        let! result = GoogleDocsClient.fetchDocument logger http (fun () -> now) "at" "doc_err" CancellationToken.None
        Assert.Equal(Error expected, result)

    use docsHandler = GoogleDocsClient.createHandler () :?> SocketsHttpHandler
    Assert.False(docsHandler.AllowAutoRedirect)
}
