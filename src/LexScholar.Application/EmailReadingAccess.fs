/// Gmail send-only OAuth vault (F009 T002): single-lock coordination for
/// client/recipient config, in-memory single-use PKCE pending auth (10-minute
/// TTL), pre-submission silent refresh, and generation-tracked send-run
/// cancellation. Fully separate from the F007/F013 vaults.
module LexScholar.Application.EmailReadingAccess

open System
open System.Collections.Generic
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open LexScholar.Domain

type EmailAuthStore =
    { Read: unit -> EmailAuthRecord option
      Save: EmailAuthRecord -> unit
      Delete: unit -> unit }

and EmailTokens =
    { AccessToken: string
      RefreshToken: string
      ExpiresAtUtc: DateTimeOffset
      Scope: string }

and EmailAuthRecord =
    { Client: GoogleOAuthClientConfig
      Recipient: RecipientEmail
      Tokens: EmailTokens option }

type EmailConnectionStatus =
    { ClientConfigured: bool
      ClientId: string option
      Connected: bool
      RecipientMasked: string option }

type EmailClientSaveInput =
    { ClientId: string
      ClientSecret: string option
      RecipientEmail: string }

[<RequireQualifiedAccess>]
type EmailClientValidationError =
    | MissingClientId
    | InvalidClientId
    | MissingClientSecret
    | InvalidClientSecret
    | InvalidRecipient of RecipientValidationError

[<RequireQualifiedAccess>]
type EmailOAuthError =
    | InvalidGrant
    | Rejected
    | Unreachable

type EmailOAuthClient =
    { Exchange: GoogleOAuthClientConfig -> string -> string -> string -> CancellationToken -> Task<Result<EmailTokens, EmailOAuthError>>
      Refresh: GoogleOAuthClientConfig -> string -> CancellationToken -> Task<Result<EmailTokens, EmailOAuthError>>
      Revoke: string -> CancellationToken -> Task<bool> }

[<RequireQualifiedAccess>]
type StartAuthorizationError =
    | ClientNotConfigured

[<RequireQualifiedAccess>]
type CompleteAuthorizationOutcome =
    | Connected
    | ConsentDenied
    | Failed

[<RequireQualifiedAccess>]
type PrepareSendError =
    | NotConnected
    | AuthorizationExpired
    | ServiceUnavailable
    | Disconnected

type SendRun(source: CancellationTokenSource, endedByVault: unit -> bool, release: unit -> unit) =
    // Cache the token struct: a cancellation callback may dispose this run
    // inline (via `release`) while `EndRuns` is cancelling it, after which
    // `source.Token` throws ObjectDisposedException. A copied token still
    // reports `IsCancellationRequested` correctly after disposal.
    let token = source.Token
    let mutable disposed = 0
    member _.Token = token
    member _.EndedByVault = endedByVault ()
    interface IDisposable with
        member _.Dispose() =
            if Interlocked.Exchange(&disposed, 1) = 0 then
                release ()

type PreparedSend =
    { Client: GoogleOAuthClientConfig
      Recipient: RecipientEmail
      AccessToken: string
      Run: SendRun }

type internal PendingAuth =
    { State: string
      CodeVerifier: string
      RedirectUri: string
      CreatedUtc: DateTimeOffset }

type Vault(store: EmailAuthStore, ?clock: unit -> DateTimeOffset) =
    let now = defaultArg clock (fun () -> DateTimeOffset.UtcNow)
    let gate = new SemaphoreSlim(1, 1)
    let runSync = obj ()
    let runs = List<CancellationTokenSource>()
    let mutable generation = 0L
    let mutable pending : PendingAuth option = None

    member _.Now() = now ()

    member _.Locked(work: EmailAuthStore -> Task<'a>) : Task<'a> = task {
        do! gate.WaitAsync()
        try return! work store
        finally gate.Release() |> ignore }

    member _.BeginRun(outer: CancellationToken) : SendRun =
        let source = CancellationTokenSource.CreateLinkedTokenSource outer
        let startGen = lock runSync (fun () ->
            runs.Add source
            Volatile.Read(&generation))
        new SendRun(
            source,
            (fun () -> Volatile.Read(&generation) <> startGen),
            (fun () ->
                lock runSync (fun () ->
                    runs.Remove source |> ignore
                    source.Dispose())))

    member _.EndRuns() : unit =
        let snapshot =
            lock runSync (fun () ->
                Interlocked.Increment(&generation) |> ignore
                let sources = runs.ToArray()
                runs.Clear()
                sources)
        for source in snapshot do
            try source.Cancel()
            with :? ObjectDisposedException -> ()

    member internal _.SetPending(auth: PendingAuth) = pending <- Some auth
    member internal _.ClearPending() = pending <- None
    member internal _.TakePending() =
        let current = pending
        pending <- None
        current

let private pendingAuthTtl = TimeSpan.FromMinutes(10.0)

let private constantTimeEquals (a: string) (b: string) =
    let left = Encoding.UTF8.GetBytes a
    let right = Encoding.UTF8.GetBytes b
    left.Length = right.Length && CryptographicOperations.FixedTimeEquals(left, right)

let private statusOf (record: EmailAuthRecord option) : EmailConnectionStatus =
    match record with
    | None ->
        { ClientConfigured = false; ClientId = None; Connected = false; RecipientMasked = None }
    | Some auth ->
        { ClientConfigured = true
          ClientId = Some auth.Client.ClientId
          Connected = auth.Tokens.IsSome
          RecipientMasked = Some (RecipientEmail.mask auth.Recipient) }

let private mapClientValidationError (err: GoogleClientValidationError) : EmailClientValidationError =
    match err with
    | GoogleClientValidationError.MissingClientId -> EmailClientValidationError.MissingClientId
    | GoogleClientValidationError.InvalidClientId -> EmailClientValidationError.InvalidClientId
    | GoogleClientValidationError.MissingClientSecret -> EmailClientValidationError.MissingClientSecret
    | GoogleClientValidationError.InvalidClientSecret -> EmailClientValidationError.InvalidClientSecret

let private isValidTokenString (value: string) =
    not (String.IsNullOrWhiteSpace value)
    && value.Length <= GoogleOAuth.maximumTokenLength
    && not (value |> Seq.exists Char.IsControl)

let private validateTokens (tokens: EmailTokens) : bool =
    isValidTokenString tokens.AccessToken
    && isValidTokenString tokens.RefreshToken
    && GmailSendScope.hasSendScope tokens.Scope

let private needsRefresh (now: DateTimeOffset) (tokens: EmailTokens) : bool =
    tokens.ExpiresAtUtc <= now.AddMinutes(5.0)

let private authorizationUrl (clientId: string) (redirectUri: string) (state: string) (challenge: string) : string =
    let parameters =
        [ "client_id", clientId
          "redirect_uri", redirectUri
          "response_type", "code"
          "scope", GmailSendScope.value
          "access_type", "offline"
          "prompt", "consent"
          "code_challenge", challenge
          "code_challenge_method", "S256"
          "state", state ]
        |> List.map (fun (k, v) -> $"{Uri.EscapeDataString k}={Uri.EscapeDataString v}")
        |> String.concat "&"
    $"{GoogleOAuth.authorizationEndpoint}?{parameters}"

let getStatus (vault: Vault) : Task<EmailConnectionStatus> =
    vault.Locked(fun store -> Task.FromResult(statusOf (store.Read())))

let saveClient (vault: Vault) (input: EmailClientSaveInput) : Task<Result<EmailConnectionStatus, EmailClientValidationError>> =
    vault.Locked(fun store -> task {
        let existing = store.Read()
        let clientInput : GoogleClientSaveInput =
            { ClientId = input.ClientId; ClientSecret = input.ClientSecret }
        match GoogleOAuthClientRules.validate (existing |> Option.map _.Client) clientInput with
        | Error err -> return Error (mapClientValidationError err)
        | Ok (client, clientChanged) ->
            match RecipientEmail.create input.RecipientEmail with
            | Error err -> return Error (EmailClientValidationError.InvalidRecipient err)
            | Ok recipient ->
                let updated : EmailAuthRecord =
                    if clientChanged then
                        vault.ClearPending()
                        vault.EndRuns()
                        { Client = client; Recipient = recipient; Tokens = None }
                    else
                        { Client = client; Recipient = recipient; Tokens = existing |> Option.bind _.Tokens }
                store.Save updated
                return Ok (statusOf (Some updated)) })

/// Stores tokens obtained from a unified Google OAuth flow when `gmail.send`
/// was granted and the email vault already has a matching client and recipient.
let applySharedTokens (vault: Vault) (client: GoogleOAuthClientConfig) (tokens: EmailTokens) : Task<bool> =
    if not (validateTokens tokens) then Task.FromResult false
    else
        vault.Locked(fun store -> task {
            match store.Read() with
            | Some current when String.Equals(current.Client.ClientId, client.ClientId, StringComparison.Ordinal) ->
                store.Save { current with Tokens = Some tokens }
                return true
            | _ -> return false })

let startAuthorization (vault: Vault) (redirectUri: string) : Task<Result<string, StartAuthorizationError>> =
    vault.Locked(fun store -> task {
        match store.Read() with
        | None -> return Error StartAuthorizationError.ClientNotConfigured
        | Some auth ->
            let verifier, challenge = GoogleOAuth.createPkce ()
            let state = GoogleOAuth.createState ()
            vault.SetPending
                { State = state
                  CodeVerifier = verifier
                  RedirectUri = redirectUri
                  CreatedUtc = vault.Now() }
            return Ok (authorizationUrl auth.Client.ClientId redirectUri state challenge) })

let completeAuthorization
    (vault: Vault)
    (oauth: EmailOAuthClient)
    (state: string option)
    (code: string option)
    (error: string option)
    (cancellation: CancellationToken)
    : Task<CompleteAuthorizationOutcome> = task {
    let! validated =
        vault.Locked(fun store -> task {
            match state, vault.TakePending() with
            | Some incomingState, Some pending when
                not (String.IsNullOrWhiteSpace incomingState)
                && constantTimeEquals incomingState pending.State ->
                let age = vault.Now() - pending.CreatedUtc
                if age < TimeSpan.Zero || age > pendingAuthTtl then
                    return Choice3Of3 CompleteAuthorizationOutcome.Failed
                else
                    match error with
                    | Some err when String.Equals(err, "access_denied", StringComparison.OrdinalIgnoreCase) ->
                        return Choice3Of3 CompleteAuthorizationOutcome.ConsentDenied
                    | Some _ ->
                        return Choice3Of3 CompleteAuthorizationOutcome.Failed
                    | None ->
                        match code, store.Read() with
                        | Some authCode, Some auth when not (String.IsNullOrWhiteSpace authCode) ->
                            let run = vault.BeginRun cancellation
                            return Choice1Of3 (auth.Client, authCode.Trim(), pending, run)
                        | _ ->
                            return Choice3Of3 CompleteAuthorizationOutcome.Failed
            | _ ->
                return Choice3Of3 CompleteAuthorizationOutcome.Failed })
    match validated with
    | Choice3Of3 outcome -> return outcome
    | Choice2Of3 () -> return CompleteAuthorizationOutcome.Failed
    | Choice1Of3 (client, authCode, pending, run) ->
        use run = run
        let! exchangeResult =
            task {
                try
                    return! oauth.Exchange client authCode pending.CodeVerifier pending.RedirectUri run.Token
                with _ ->
                    return Error EmailOAuthError.Unreachable }
        match exchangeResult with
        | Error _ -> return CompleteAuthorizationOutcome.Failed
        | Ok tokens when not (validateTokens tokens) ->
            return CompleteAuthorizationOutcome.Failed
        | Ok tokens ->
            return! vault.Locked(fun store -> task {
                if run.EndedByVault then
                    return CompleteAuthorizationOutcome.Failed
                else
                    match store.Read() with
                    | Some current when String.Equals(current.Client.ClientId, client.ClientId, StringComparison.Ordinal) ->
                        store.Save { current with Tokens = Some tokens }
                        return CompleteAuthorizationOutcome.Connected
                    | _ ->
                        return CompleteAuthorizationOutcome.Failed }) }

let private clearTokensIfMatching (vault: Vault) (clientId: string) (refreshToken: string) =
    vault.Locked(fun store -> task {
        match store.Read() with
        | Some current when
            String.Equals(current.Client.ClientId, clientId, StringComparison.Ordinal)
            && (current.Tokens |> Option.map _.RefreshToken) = Some refreshToken ->
            store.Save { current with Tokens = None }
        | _ -> () })

let prepareSend (vault: Vault) (oauth: EmailOAuthClient) (cancellation: CancellationToken) : Task<Result<PreparedSend, PrepareSendError>> = task {
    // Short locked section only: read the stored tokens and register the run.
    // The gate is released before any refresh await, so a concurrent
    // disconnect is never blocked behind an in-flight refresh (and vice versa
    // the run is already registered, so disconnect cancels it).
    let! start =
        vault.Locked(fun store -> task {
            match store.Read() with
            | Some { Client = client; Recipient = recipient; Tokens = Some tokens } ->
                return Ok (client, recipient, tokens, vault.BeginRun cancellation)
            | _ ->
                return Error PrepareSendError.NotConnected })
    match start with
    | Error err -> return Error err
    | Ok (client, recipient, initialTokens, run) ->
        // On success the run is transferred to the caller inside PreparedSend
        // (who disposes it); on every error path it is disposed here.
        let fail (err: PrepareSendError) : Result<PreparedSend, PrepareSendError> =
            (run :> IDisposable).Dispose()
            Error err
        if run.EndedByVault then
            return fail PrepareSendError.Disconnected
        elif not (needsRefresh (vault.Now()) initialTokens) then
            return Ok { Client = client; Recipient = recipient; AccessToken = initialTokens.AccessToken; Run = run }
        else
            let! refreshResult =
                task {
                    try
                        return! oauth.Refresh client initialTokens.RefreshToken run.Token
                    with _ ->
                        return Error EmailOAuthError.Unreachable }
            if run.EndedByVault then
                return fail PrepareSendError.Disconnected
            else
                match refreshResult with
                | Error EmailOAuthError.InvalidGrant ->
                    do! clearTokensIfMatching vault client.ClientId initialTokens.RefreshToken
                    if run.EndedByVault then
                        return fail PrepareSendError.Disconnected
                    else
                        return fail PrepareSendError.AuthorizationExpired
                | Error _ ->
                    return fail PrepareSendError.ServiceUnavailable
                | Ok refreshed ->
                    // Google may omit the refresh token on refresh; retain the old one.
                    let normalized =
                        if String.IsNullOrWhiteSpace refreshed.RefreshToken then
                            { refreshed with RefreshToken = initialTokens.RefreshToken }
                        else
                            refreshed
                    if not (validateTokens normalized) then
                        return fail PrepareSendError.ServiceUnavailable
                    else
                        let! saved =
                            vault.Locked(fun store -> task {
                                if run.EndedByVault then
                                    return Error PrepareSendError.Disconnected
                                else
                                    match store.Read() with
                                    | Some current when String.Equals(current.Client.ClientId, client.ClientId, StringComparison.Ordinal) ->
                                        store.Save { current with Tokens = Some normalized }
                                        return Ok (normalized, current.Recipient)
                                    | _ ->
                                        return Error PrepareSendError.Disconnected })
                        match saved with
                        | Error err -> return fail err
                        | Ok (activeTokens, latestRecipient) ->
                            return Ok { Client = client; Recipient = latestRecipient; AccessToken = activeTokens.AccessToken; Run = run } }

let disconnect (vault: Vault) (oauth: EmailOAuthClient) (cancellation: CancellationToken) : Task<bool> = task {
    let! refreshToken =
        vault.Locked(fun store -> task {
            vault.ClearPending()
            vault.EndRuns()
            let token = store.Read() |> Option.bind _.Tokens |> Option.map _.RefreshToken
            store.Delete()
            return token })
    match refreshToken with
    | None -> return true
    | Some token ->
        try return! oauth.Revoke token cancellation
        with _ -> return false }
