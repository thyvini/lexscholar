module LexScholar.Application.Tests.GoogleDocsAccessTests

open System
open System.Threading
open System.Threading.Tasks
open LexScholar.Application
open LexScholar.Application.GoogleDocsAccess
open LexScholar.Domain
open Xunit

let private memoryStore (initial: GoogleDocsAuthRecord option) =
    let mutable current = initial
    let mutable deleteCalls = 0
    let store : GoogleAuthStore =
        { Read = fun () -> current
          Save = fun record -> current <- Some record
          Delete = fun () -> deleteCalls <- deleteCalls + 1; current <- None }
    store, (fun () -> current), (fun () -> deleteCalls)

let private memoryLinks (projects: Set<Guid>) =
    let mutable map = Map.empty<Guid, ProjectGoogleDocLink>
    let store : ProjectGoogleDocStore =
        { ProjectExists = fun id -> projects.Contains id
          FindLink = fun id -> map |> Map.tryFind id
          SaveLink = fun link -> map <- map |> Map.add link.ProjectId link
          DeleteLink = fun id -> map <- map |> Map.remove id }
    store

let private noopOAuth : GoogleOAuthClient =
    { Exchange = fun _ _ _ _ _ -> Task.FromResult (Error GoogleOAuthError.Unreachable)
      Refresh = fun _ _ _ -> Task.FromResult (Error GoogleOAuthError.Unreachable)
      Revoke = fun _ _ -> Task.FromResult true }

let private sampleDoc (docId: string) (title: string) (now: DateTimeOffset) : GoogleDocContent =
    { DocumentId = docId
      Title = title
      Url = GoogleDocUrl.canonicalUrl docId
      ReadAtUtc = now
      Tabs = [ { TabId = "t.0"; Title = "Principal"; Blocks = [ GoogleDocBlock.Paragraph "Texto" ]; ChildTabs = [] } ] }

let private extractQueryParam (url: string) (name: string) =
    let query = Uri(url).Query.TrimStart('?')
    query.Split('&', StringSplitOptions.RemoveEmptyEntries)
    |> Array.tryPick (fun pair ->
        let parts = pair.Split('=', 2)
        if parts.Length = 2 && parts.[0] = name then Some (Uri.UnescapeDataString parts.[1]) else None)
    |> Option.get

[<Fact; Trait("Task", "T002")>]
let ``saveClientConfig keeps tokens on same case-sensitive ClientId and clears tokens on ClientId change`` () = task {
    let now = DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero)
    let tokens : GoogleTokens =
        { AccessToken = "at-1"; RefreshToken = "rt-1"; ExpiresAtUtc = now.AddHours(1.0); Scope = GoogleOAuth.readOnlyScope }
    let initial : GoogleDocsAuthRecord =
        { Client = { ClientId = "cid-1"; ClientSecret = "sec-1" }; Tokens = Some tokens }
    let store, readCurrent, _ = memoryStore (Some initial)
    let vault = Vault(store, fun () -> now)

    // Same ClientId with blank secret keeps secret and tokens
    let! res1 = saveClientConfig vault { ClientId = "cid-1"; ClientSecret = None }
    match res1 with
    | Ok status ->
        Assert.True(status.ClientConfigured)
        Assert.True(status.Connected)
        Assert.Equal(Some "cid-1", status.ClientId)
        Assert.Equal("sec-1", (readCurrent ()).Value.Client.ClientSecret)
    | Error err -> failwith $"Unexpected error: {err}"

    // Changing ClientId clears tokens
    let! res2 = saveClientConfig vault { ClientId = "cid-2"; ClientSecret = Some "sec-2" }
    match res2 with
    | Ok status ->
        Assert.True(status.ClientConfigured)
        Assert.False(status.Connected)
        Assert.Equal(Some "cid-2", status.ClientId)
        Assert.Equal(None, (readCurrent ()).Value.Tokens)
    | Error err -> failwith $"Unexpected error: {err}"
}

[<Fact; Trait("Task", "T002")>]
let ``authorization flow enforces single-use state, handles consent denial, verifies readOnlyScope, and saves tokens`` () = task {
    let mutable clock = DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero)
    let store, readCurrent, _ = memoryStore None
    let vault = Vault(store, fun () -> clock)

    // Cannot connect before client is configured
    let! unconfigured = startAuthorization vault "http://127.0.0.1:5000/api/google/callback"
    Assert.Equal(Error StartAuthorizationError.ClientNotConfigured, unconfigured)

    let! _ = saveClientConfig vault { ClientId = "cid-1"; ClientSecret = Some "sec-1" }

    // Denied consent consumes state and saves nothing
    let! authUrl1 = startAuthorization vault "http://127.0.0.1:5000/api/google/callback"
    let state1 = extractQueryParam (Result.defaultWith (fun _ -> failwith "expected url") authUrl1) "state"
    let! denied = completeAuthorization vault noopOAuth (Some state1) None (Some "access_denied") CancellationToken.None
    Assert.Equal(CompleteAuthorizationOutcome.ConsentDenied, denied)
    Assert.Equal(None, (readCurrent ()).Value.Tokens)

    // Replaying consumed state fails
    let! replay = completeAuthorization vault noopOAuth (Some state1) (Some "code-1") None CancellationToken.None
    Assert.Equal(CompleteAuthorizationOutcome.Failed, replay)

    // Expired pending auth (> 10 min) fails
    let! authUrlExpired = startAuthorization vault "http://127.0.0.1:5000/api/google/callback"
    let stateExpired = extractQueryParam (Result.defaultWith (fun _ -> failwith "expected url") authUrlExpired) "state"
    clock <- clock.AddMinutes(11.0)
    let! expiredResult = completeAuthorization vault noopOAuth (Some stateExpired) (Some "code-2") None CancellationToken.None
    Assert.Equal(CompleteAuthorizationOutcome.Failed, expiredResult)

    // Successful exchange saves tokens when scope matches readOnlyScope
    let! authUrl2 = startAuthorization vault "http://127.0.0.1:5000/api/google/callback"
    let url2 = Result.defaultWith (fun _ -> failwith "expected url") authUrl2
    let state2 = extractQueryParam url2 "state"
    let mutable receivedVerifier = ""
    let oauth : GoogleOAuthClient =
        { noopOAuth with
            Exchange = fun _ code verifier redirect _ ->
                receivedVerifier <- verifier
                Assert.Equal("code-ok", code)
                Assert.Equal("http://127.0.0.1:5000/api/google/callback", redirect)
                Task.FromResult (Ok { AccessToken = "at-ok"; RefreshToken = "rt-ok"; ExpiresAtUtc = clock.AddHours(1.0); Scope = GoogleOAuth.readOnlyScope }) }
    let! connected = completeAuthorization vault oauth (Some state2) (Some "code-ok") None CancellationToken.None
    Assert.Equal(CompleteAuthorizationOutcome.Connected, connected)
    Assert.Equal(extractQueryParam url2 "code_challenge", GoogleOAuth.challengeOf receivedVerifier)
    Assert.Equal(Some "rt-ok", (readCurrent ()).Value.Tokens |> Option.map _.RefreshToken)
}

[<Fact; Trait("Task", "T002")>]
let ``readDocument refreshes expiring tokens transparently, retries once on 401, and clears only tokens on invalid_grant`` () = task {
    let now = DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero)
    let projectId = Guid.NewGuid()
    let links = memoryLinks (Set.singleton projectId)
    Assert.True((linkDocument links (fun () -> now) projectId "https://docs.google.com/document/d/doc_123/edit").IsOk)

    let expiringTokens : GoogleTokens =
        { AccessToken = "at-old"; RefreshToken = "rt-1"; ExpiresAtUtc = now.AddMinutes(2.0); Scope = GoogleOAuth.readOnlyScope }
    let store, readCurrent, _ =
        memoryStore (Some { Client = { ClientId = "cid-1"; ClientSecret = "sec-1" }; Tokens = Some expiringTokens })
    let vault = Vault(store, fun () -> now)

    let mutable refreshCount = 0
    let oauthOk : GoogleOAuthClient =
        { noopOAuth with
            Refresh = fun _ rt _ ->
                refreshCount <- refreshCount + 1
                Assert.Equal("rt-1", rt)
                Task.FromResult (Ok { AccessToken = "at-fresh"; RefreshToken = "rt-1"; ExpiresAtUtc = now.AddHours(1.0); Scope = GoogleOAuth.readOnlyScope }) }
    let docsOk : GoogleDocsApiClient =
        { FetchDocument = fun token docId _ ->
            Assert.Equal("at-fresh", token)
            Assert.Equal("doc_123", docId)
            Task.FromResult (Ok (sampleDoc docId "Meu Manuscrito" now)) }

    let! read1 = readDocument vault oauthOk docsOk links projectId CancellationToken.None
    Assert.Equal(1, refreshCount)
    match read1 with
    | Ok content -> Assert.Equal("Meu Manuscrito", content.Title)
    | Error err -> failwith $"Unexpected error: {err}"

    // On 401 followed by invalid_grant refresh, clear ONLY tokens while keeping Client config
    let oauthExpired : GoogleOAuthClient =
        { noopOAuth with Refresh = fun _ _ _ -> Task.FromResult (Error GoogleOAuthError.InvalidGrant) }
    let docs401 : GoogleDocsApiClient =
        { FetchDocument = fun _ _ _ -> Task.FromResult (Error GoogleDocsApiError.Unauthorized) }
    let! read2 = readDocument vault oauthExpired docs401 links projectId CancellationToken.None
    Assert.Equal(Error ReadDocumentError.AuthorizationExpired, read2)
    let after = (readCurrent ()).Value
    Assert.Equal("cid-1", after.Client.ClientId)
    Assert.Equal(None, after.Tokens)
}

[<Fact; Trait("Task", "T002")>]
let ``disconnect cancels in-flight reads, deletes auth store immediately, and reports best-effort revocation result`` () = task {
    let now = DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero)
    let projectId = Guid.NewGuid()
    let links = memoryLinks (Set.singleton projectId)
    Assert.True((linkDocument links (fun () -> now) projectId "https://docs.google.com/document/d/doc_live/edit").IsOk)

    let tokens : GoogleTokens =
        { AccessToken = "at-live"; RefreshToken = "rt-live"; ExpiresAtUtc = now.AddHours(1.0); Scope = GoogleOAuth.readOnlyScope }
    let store, readCurrent, deleteCalls =
        memoryStore (Some { Client = { ClientId = "cid-1"; ClientSecret = "sec-1" }; Tokens = Some tokens })
    let vault = Vault(store, fun () -> now)

    let entered = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let docsHeld : GoogleDocsApiClient =
        { FetchDocument = fun _ _ ct -> task {
            entered.TrySetResult() |> ignore
            try
                do! Task.Delay(Timeout.Infinite, ct)
                return Ok (sampleDoc "doc_live" "Never" now)
            with :? OperationCanceledException ->
                return Error GoogleDocsApiError.ServiceUnavailable } }

    let readTask = readDocument vault noopOAuth docsHeld links projectId CancellationToken.None
    do! entered.Task

    let mutable revokedToken = None
    let oauthRevokeFails : GoogleOAuthClient =
        { noopOAuth with
            Revoke = fun rt _ ->
                revokedToken <- Some rt
                Task.FromResult false }

    let! revoked = disconnect vault oauthRevokeFails CancellationToken.None
    Assert.False(revoked)
    Assert.Equal(Some "rt-live", revokedToken)
    Assert.Equal(None, readCurrent ())
    Assert.Equal(1, deleteCalls ())

    let! readResult = readTask
    Assert.Equal(Error ReadDocumentError.Disconnected, readResult)
}

[<Fact; Trait("Task", "T002")>]
let ``linkDocument, getLink, and unlinkDocument enforce project existence and URL validation`` () =
    let now = DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero)
    let projectId = Guid.NewGuid()
    let missingId = Guid.NewGuid()
    let links = memoryLinks (Set.singleton projectId)

    Assert.Equal(Error (), getLink links missingId)
    Assert.Equal(Error LinkDocumentError.ProjectNotFound, linkDocument links (fun () -> now) missingId "https://docs.google.com/document/d/abc/edit")
    Assert.Equal(Error (LinkDocumentError.InvalidUrl GoogleDocLinkError.UnsupportedUrl), linkDocument links (fun () -> now) projectId "https://docs.google.com/spreadsheets/d/abc/edit")

    match linkDocument links (fun () -> now) projectId "https://docs.google.com/document/d/abc_123/edit?usp=sharing" with
    | Ok link ->
        Assert.Equal(projectId, link.ProjectId)
        Assert.Equal("abc_123", link.DocumentId)
        Assert.Equal(Ok (Some link), getLink links projectId)
    | Error err -> failwith $"Unexpected error: {err}"

    Assert.Equal(Ok (), unlinkDocument links projectId)
    Assert.Equal(Ok None, getLink links projectId)
