module LexScholar.Application.Tests.EmailReadingAccessTests

open System
open System.Threading
open System.Threading.Tasks
open LexScholar.Application.EmailReadingAccess
open LexScholar.Domain
open Xunit

let private memoryStore (initial: EmailAuthRecord option) =
    let mutable current = initial
    let mutable deleteCalls = 0
    let store : EmailAuthStore =
        { Read = fun () -> current
          Save = fun record -> current <- Some record
          Delete = fun () -> deleteCalls <- deleteCalls + 1; current <- None }
    store, (fun () -> current), (fun () -> deleteCalls)

let private noopOAuth : EmailOAuthClient =
    { Exchange = fun _ _ _ _ _ -> Task.FromResult (Error EmailOAuthError.Unreachable)
      Refresh = fun _ _ _ -> Task.FromResult (Error EmailOAuthError.Unreachable)
      Revoke = fun _ _ -> Task.FromResult true }

let private tokens (now: DateTimeOffset) (expires: DateTimeOffset) : EmailTokens =
    { AccessToken = "at-1"; RefreshToken = "rt-1"; ExpiresAtUtc = expires; Scope = GmailSendScope.value }

let private record (now: DateTimeOffset) (expires: DateTimeOffset) : EmailAuthRecord =
    { Client = { ClientId = "cid-1"; ClientSecret = "sec-1" }
      Recipient = { Value = "pesquisador@exemplo.org" }
      Tokens = Some (tokens now expires) }

let private extractQueryParam (url: string) (name: string) =
    let query = Uri(url).Query.TrimStart('?')
    query.Split('&', StringSplitOptions.RemoveEmptyEntries)
    |> Array.tryPick (fun pair ->
        let parts = pair.Split('=', 2)
        if parts.Length = 2 && parts.[0] = name then Some (Uri.UnescapeDataString parts.[1]) else None)
    |> Option.get

let private challengeOf (verifier: string) =
    let hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes verifier)
    Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_')

[<Fact; Trait("Task", "T002")>]
let ``getStatus reports masked recipient only, never the full address or secret`` () = task {
    let now = DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero)

    let emptyStore, _, _ = memoryStore None
    let emptyVault = Vault(emptyStore, fun () -> now)
    let! unconfigured = getStatus emptyVault
    Assert.False(unconfigured.ClientConfigured)
    Assert.False(unconfigured.Connected)
    Assert.Equal(None, unconfigured.ClientId)
    Assert.Equal(None, unconfigured.RecipientMasked)

    let store, _, _ = memoryStore (Some (record now (now.AddHours(1.0))))
    let vault = Vault(store, fun () -> now)
    let! status = getStatus vault
    Assert.True(status.ClientConfigured)
    Assert.True(status.Connected)
    Assert.Equal(Some "cid-1", status.ClientId)
    Assert.Equal(Some "p***@exemplo.org", status.RecipientMasked)
    Assert.DoesNotContain("pesquisador", status.RecipientMasked.Value, StringComparison.Ordinal)
    Assert.DoesNotContain("sec-1", status.RecipientMasked.Value, StringComparison.Ordinal)
}

[<Fact; Trait("Task", "T002")>]
let ``saveClient keeps tokens on same ClientId and recipient-only change, clears tokens and cancels runs on ClientId change`` () = task {
    let now = DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero)
    let store, readCurrent, _ = memoryStore (Some (record now (now.AddHours(1.0))))
    let vault = Vault(store, fun () -> now)

    // A live run registered before the saves, to observe cancellation.
    let mutable runBox : SendRun option = None
    let! prepared =
        prepareSend vault noopOAuth CancellationToken.None
    match prepared with
    | Ok p -> runBox <- Some p.Run
    | Error err -> failwith $"Unexpected prepare error: {err}"
    let liveRun = runBox.Value
    Assert.False(liveRun.Token.IsCancellationRequested)

    // Same ClientId + blank secret + recipient-only change: secret and tokens retained.
    let! res1 =
        saveClient vault
            { ClientId = "cid-1"; ClientSecret = None; RecipientEmail = "outro@exemplo.org" }
    match res1 with
    | Ok status ->
        Assert.True(status.Connected)
        Assert.Equal(Some "o***@exemplo.org", status.RecipientMasked)
    | Error err -> failwith $"Unexpected error: {err}"
    let afterSame = (readCurrent ()).Value
    Assert.Equal("sec-1", afterSame.Client.ClientSecret)
    Assert.Equal("outro@exemplo.org", afterSame.Recipient.Value)
    Assert.Equal(Some "rt-1", afterSame.Tokens |> Option.map _.RefreshToken)
    Assert.False(liveRun.Token.IsCancellationRequested)

    // Different ClientId: secret required, tokens cleared, in-flight run cancelled.
    let! res2 =
        saveClient vault
            { ClientId = "cid-2"; ClientSecret = Some "sec-2"; RecipientEmail = "outro@exemplo.org" }
    match res2 with
    | Ok status ->
        Assert.True(status.ClientConfigured)
        Assert.False(status.Connected)
    | Error err -> failwith $"Unexpected error: {err}"
    Assert.Equal(None, (readCurrent ()).Value.Tokens)
    Assert.True(liveRun.Token.IsCancellationRequested)
    (liveRun :> IDisposable).Dispose()

    // New ClientId without a secret is rejected; invalid recipient is rejected.
    let! res3 =
        saveClient vault
            { ClientId = "cid-3"; ClientSecret = None; RecipientEmail = "outro@exemplo.org" }
    Assert.Equal(Error EmailClientValidationError.MissingClientSecret, res3)

    let! res4 =
        saveClient vault
            { ClientId = "cid-2"; ClientSecret = None; RecipientEmail = "not-an-email" }
    Assert.Equal(
        Error (EmailClientValidationError.InvalidRecipient RecipientValidationError.InvalidRecipient),
        res4)
}

[<Fact; Trait("Task", "T002")>]
let ``authorization flow enforces single-use state, 10-minute TTL, consent denial, and gmail.send scope`` () = task {
    let mutable clock = DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero)
    let store, readCurrent, _ = memoryStore None
    let vault = Vault(store, fun () -> clock)
    let redirect = "http://127.0.0.1:5000/api/email/callback"

    let! unconfigured = startAuthorization vault redirect
    Assert.Equal(Error StartAuthorizationError.ClientNotConfigured, unconfigured)

    let! saved =
        saveClient vault
            { ClientId = "cid-1"; ClientSecret = Some "sec-1"; RecipientEmail = "pesquisador@exemplo.org" }
    Assert.True(saved.IsOk)

    // Consent denied consumes the state and saves nothing.
    let! authUrl1 = startAuthorization vault redirect
    let url1 = Result.defaultWith (fun _ -> failwith "expected url") authUrl1
    Assert.Equal(GmailSendScope.value, extractQueryParam url1 "scope")
    let state1 = extractQueryParam url1 "state"
    let! denied = completeAuthorization vault noopOAuth (Some state1) None (Some "access_denied") CancellationToken.None
    Assert.Equal(CompleteAuthorizationOutcome.ConsentDenied, denied)
    Assert.Equal(None, (readCurrent ()).Value.Tokens)

    // Replaying the consumed state fails.
    let! replay = completeAuthorization vault noopOAuth (Some state1) (Some "code-1") None CancellationToken.None
    Assert.Equal(CompleteAuthorizationOutcome.Failed, replay)

    // A wrong state fails and consumes the pending entry.
    let! authUrl2 = startAuthorization vault redirect
    let state2 = extractQueryParam (Result.defaultWith (fun _ -> failwith "expected url") authUrl2) "state"
    let! wrong = completeAuthorization vault noopOAuth (Some "bogus-state") (Some "code-1") None CancellationToken.None
    Assert.Equal(CompleteAuthorizationOutcome.Failed, wrong)

    // Expired pending auth (> 10 min) fails.
    let! authUrl3 = startAuthorization vault redirect
    let state3 = extractQueryParam (Result.defaultWith (fun _ -> failwith "expected url") authUrl3) "state"
    clock <- clock.AddMinutes(11.0)
    let! expired = completeAuthorization vault noopOAuth (Some state3) (Some "code-2") None CancellationToken.None
    Assert.Equal(CompleteAuthorizationOutcome.Failed, expired)

    // Tokens without the gmail.send scope are rejected and nothing is saved.
    let! authUrl4 = startAuthorization vault redirect
    let state4 = extractQueryParam (Result.defaultWith (fun _ -> failwith "expected url") authUrl4) "state"
    let docsOnlyOAuth : EmailOAuthClient =
        { noopOAuth with
            Exchange = fun _ _ _ _ _ ->
                Task.FromResult (Ok { AccessToken = "at-x"; RefreshToken = "rt-x"; ExpiresAtUtc = clock.AddHours(1.0); Scope = GoogleOAuth.readOnlyScope }) }
    let! wrongScope = completeAuthorization vault docsOnlyOAuth (Some state4) (Some "code-x") None CancellationToken.None
    Assert.Equal(CompleteAuthorizationOutcome.Failed, wrongScope)
    Assert.Equal(None, (readCurrent ()).Value.Tokens)

    // Successful exchange (gmail.send scope, PKCE verifier matches challenge) saves tokens.
    let! authUrl5 = startAuthorization vault redirect
    let url5 = Result.defaultWith (fun _ -> failwith "expected url") authUrl5
    let state5 = extractQueryParam url5 "state"
    let mutable receivedVerifier = ""
    let oauth : EmailOAuthClient =
        { noopOAuth with
            Exchange = fun _ code verifier redirectUri _ ->
                receivedVerifier <- verifier
                Assert.Equal("code-ok", code)
                Assert.Equal(redirect, redirectUri)
                Task.FromResult (Ok { AccessToken = "at-ok"; RefreshToken = "rt-ok"; ExpiresAtUtc = clock.AddHours(1.0); Scope = GmailSendScope.value }) }
    let! connected = completeAuthorization vault oauth (Some state5) (Some "code-ok") None CancellationToken.None
    Assert.Equal(CompleteAuthorizationOutcome.Connected, connected)
    Assert.Equal(extractQueryParam url5 "code_challenge", challengeOf receivedVerifier)
    Assert.Equal(Some "rt-ok", (readCurrent ()).Value.Tokens |> Option.map _.RefreshToken)
}

[<Fact; Trait("Task", "T002")>]
let ``prepareSend refreshes tokens expiring within five minutes and clears only tokens on invalid_grant`` () = task {
    let now = DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero)

    // Fresh tokens: no refresh call.
    let store1, _, _ = memoryStore (Some (record now (now.AddHours(1.0))))
    let vault1 = Vault(store1, fun () -> now)
    let mutable refreshCalls1 = 0
    let countingOAuth : EmailOAuthClient =
        { noopOAuth with
            Refresh = fun _ _ _ ->
                refreshCalls1 <- refreshCalls1 + 1
                Task.FromResult (Error EmailOAuthError.Unreachable) }
    let! fresh = prepareSend vault1 countingOAuth CancellationToken.None
    match fresh with
    | Ok p ->
        Assert.Equal("at-1", p.AccessToken)
        Assert.Equal("pesquisador@exemplo.org", p.Recipient.Value)
        (p.Run :> IDisposable).Dispose()
    | Error err -> failwith $"Unexpected error: {err}"
    Assert.Equal(0, refreshCalls1)

    // Expiring within 5 minutes: silent refresh before submission.
    let store2, readCurrent2, _ = memoryStore (Some (record now (now.AddMinutes(2.0))))
    let vault2 = Vault(store2, fun () -> now)
    let refreshingOAuth : EmailOAuthClient =
        { noopOAuth with
            Refresh = fun _ rt _ ->
                Assert.Equal("rt-1", rt)
                Task.FromResult (Ok { AccessToken = "at-fresh"; RefreshToken = ""; ExpiresAtUtc = now.AddHours(1.0); Scope = GmailSendScope.value }) }
    let! refreshed = prepareSend vault2 refreshingOAuth CancellationToken.None
    match refreshed with
    | Ok p ->
        Assert.Equal("at-fresh", p.AccessToken)
        (p.Run :> IDisposable).Dispose()
    | Error err -> failwith $"Unexpected error: {err}"
    // Blank refreshed refresh-token retains the previous one (Google omits it on refresh).
    Assert.Equal(Some "rt-1", (readCurrent2 ()).Value.Tokens |> Option.map _.RefreshToken)
    Assert.Equal(Some "at-fresh", (readCurrent2 ()).Value.Tokens |> Option.map _.AccessToken)

    // invalid_grant: tokens cleared, client + recipient kept.
    let store3, readCurrent3, _ = memoryStore (Some (record now (now.AddMinutes(2.0))))
    let vault3 = Vault(store3, fun () -> now)
    let expiredOAuth : EmailOAuthClient =
        { noopOAuth with Refresh = fun _ _ _ -> Task.FromResult (Error EmailOAuthError.InvalidGrant) }
    let! expired = prepareSend vault3 expiredOAuth CancellationToken.None
    Assert.Equal(Error PrepareSendError.AuthorizationExpired, expired)
    let after = (readCurrent3 ()).Value
    Assert.Equal("cid-1", after.Client.ClientId)
    Assert.Equal("pesquisador@exemplo.org", after.Recipient.Value)
    Assert.Equal(None, after.Tokens)

    // Other refresh failures: ServiceUnavailable, tokens retained.
    let store4, readCurrent4, _ = memoryStore (Some (record now (now.AddMinutes(2.0))))
    let vault4 = Vault(store4, fun () -> now)
    let! unavailable = prepareSend vault4 noopOAuth CancellationToken.None
    Assert.Equal(Error PrepareSendError.ServiceUnavailable, unavailable)
    Assert.True((readCurrent4 ()).Value.Tokens.IsSome)

    // No tokens at all: NotConnected, zero refresh calls.
    let store5, _, _ =
        memoryStore (Some { (record now (now.AddHours(1.0))) with Tokens = None })
    let vault5 = Vault(store5, fun () -> now)
    let! notConnected = prepareSend vault5 countingOAuth CancellationToken.None
    Assert.Equal(Error PrepareSendError.NotConnected, notConnected)
    Assert.Equal(0, refreshCalls1)
}

[<Fact; Trait("Task", "T002")>]
let ``disconnect cancels in-flight sends under snapshot-before-cancel, deletes the store, and reports revocation`` () = task {
    let now = DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero)
    let store, readCurrent, deleteCalls = memoryStore (Some (record now (now.AddHours(1.0))))
    let vault = Vault(store, fun () -> now)

    // A run whose token callback disposes itself inline (the F011 T009 hazard):
    // EndRuns must snapshot + clear first, then cancel outside the lock.
    let mutable runRef : SendRun option = None
    let! prepared = prepareSend vault noopOAuth CancellationToken.None
    let run =
        match prepared with
        | Ok p -> p.Run
        | Error err -> failwith $"Unexpected error: {err}"
    runRef <- Some run
    use _registration =
        run.Token.Register(fun () -> runRef |> Option.iter (fun r -> (r :> IDisposable).Dispose()))

    let mutable revokedToken = None
    let revokeFails : EmailOAuthClient =
        { noopOAuth with
            Revoke = fun rt _ ->
                revokedToken <- Some rt
                Task.FromResult false }

    // Must not throw despite the inline dispose during cancellation.
    let! revoked = disconnect vault revokeFails CancellationToken.None
    Assert.False(revoked)
    Assert.Equal(Some "rt-1", revokedToken)
    Assert.True(run.Token.IsCancellationRequested)
    Assert.Equal(None, readCurrent ())
    Assert.Equal(1, deleteCalls ())

    // A run begun after disconnect is not ended by the earlier generation bump.
    let later = vault.BeginRun(CancellationToken.None)
    Assert.False(later.Token.IsCancellationRequested)
    (later :> IDisposable).Dispose()

    // Disconnect with no stored token revokes nothing and reports confirmed.
    let! revokedAgain = disconnect vault revokeFails CancellationToken.None
    Assert.True(revokedAgain)
}

[<Fact; Trait("Task", "T002")>]
let ``disconnect during an in-flight refresh reports Disconnected and saves nothing`` () = task {
    let now = DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero)
    let store, readCurrent, _ = memoryStore (Some (record now (now.AddMinutes(2.0))))
    let vault = Vault(store, fun () -> now)

    let entered = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let releaseRefresh = TaskCompletionSource<Result<EmailTokens, EmailOAuthError>>(TaskCreationOptions.RunContinuationsAsynchronously)
    let heldOAuth : EmailOAuthClient =
        { noopOAuth with
            Refresh = fun _ _ _ ->
                entered.TrySetResult() |> ignore
                releaseRefresh.Task }

    let prepareTask = prepareSend vault heldOAuth CancellationToken.None
    do! entered.Task.WaitAsync(TimeSpan.FromSeconds 5.0)

    let! revoked = disconnect vault noopOAuth CancellationToken.None
    Assert.True(revoked)
    Assert.Equal(None, readCurrent ())

    releaseRefresh.TrySetResult(
        Ok { AccessToken = "at-late"; RefreshToken = "rt-late"; ExpiresAtUtc = now.AddHours(1.0); Scope = GmailSendScope.value })
    |> ignore

    let! result = prepareTask.WaitAsync(TimeSpan.FromSeconds 5.0)
    Assert.Equal(Error PrepareSendError.Disconnected, result)
    Assert.Equal(None, readCurrent ())
}

[<Fact; Trait("Task", "T002")>]
let ``prepareSend after refresh uses the recipient updated during refresh, not the stale snapshot`` () = task {
    let now = DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero)
    let store, readCurrent, _ = memoryStore (Some (record now (now.AddMinutes(2.0))))
    let vault = Vault(store, fun () -> now)

    let entered = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let releaseRefresh = TaskCompletionSource<Result<EmailTokens, EmailOAuthError>>(TaskCreationOptions.RunContinuationsAsynchronously)
    let heldOAuth : EmailOAuthClient =
        { noopOAuth with
            Refresh = fun _ _ _ ->
                entered.TrySetResult() |> ignore
                releaseRefresh.Task }

    let prepareTask = prepareSend vault heldOAuth CancellationToken.None
    do! entered.Task.WaitAsync(TimeSpan.FromSeconds 5.0)

    // Recipient-only saveClient during the unlocked refresh await: same
    // ClientId, so tokens (and the in-flight run) are retained.
    let! saved =
        saveClient vault
            { ClientId = "cid-1"; ClientSecret = None; RecipientEmail = "novo@exemplo.org" }
    Assert.True(saved.IsOk)

    releaseRefresh.TrySetResult(
        Ok { AccessToken = "at-fresh"; RefreshToken = "rt-fresh"; ExpiresAtUtc = now.AddHours(1.0); Scope = GmailSendScope.value })
    |> ignore

    let! result = prepareTask.WaitAsync(TimeSpan.FromSeconds 5.0)
    match result with
    | Ok p ->
        Assert.Equal("at-fresh", p.AccessToken)
        Assert.Equal("novo@exemplo.org", p.Recipient.Value)
        (p.Run :> IDisposable).Dispose()
    | Error err -> failwith $"Unexpected error: {err}"
    let current = (readCurrent ()).Value
    Assert.Equal("novo@exemplo.org", current.Recipient.Value)
    Assert.Equal(Some "at-fresh", current.Tokens |> Option.map _.AccessToken)
}

[<Fact; Trait("Task", "T002")>]
let ``prepareSend maps a refresh faulted with OperationCanceledException on disconnect to Disconnected`` () = task {
    let now = DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero)
    let store, readCurrent, _ = memoryStore (Some (record now (now.AddMinutes(2.0))))
    let vault = Vault(store, fun () -> now)

    let entered = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let heldOAuth : EmailOAuthClient =
        { noopOAuth with
            Refresh = fun _ _ ct ->
                entered.TrySetResult() |> ignore
                task {
                    do! Task.Delay(Timeout.InfiniteTimeSpan, ct)
                    return Error EmailOAuthError.Unreachable } }

    let prepareTask = prepareSend vault heldOAuth CancellationToken.None
    do! entered.Task.WaitAsync(TimeSpan.FromSeconds 5.0)

    // Disconnect cancels the run token the refresh is awaiting, so the
    // refresh task faults with OperationCanceledException.
    let! revoked = disconnect vault noopOAuth CancellationToken.None
    Assert.True(revoked)

    let! result = prepareTask.WaitAsync(TimeSpan.FromSeconds 5.0)
    Assert.Equal(Error PrepareSendError.Disconnected, result)
    Assert.Equal(None, readCurrent ())
}
