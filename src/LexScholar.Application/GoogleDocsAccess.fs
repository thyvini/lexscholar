/// Single-lock coordination for Google Docs OAuth credentials, pending PKCE state,
/// transparent token refresh, live read cancellation, and project links (F007 T002).
module LexScholar.Application.GoogleDocsAccess

open System
open System.Collections.Generic
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open LexScholar.Domain

type GoogleAuthStore =
    { Read: unit -> GoogleDocsAuthRecord option
      Save: GoogleDocsAuthRecord -> unit
      Delete: unit -> unit }

[<RequireQualifiedAccess>]
type GoogleOAuthError =
    | InvalidGrant
    | Rejected
    | Unreachable

type GoogleOAuthClient =
    { Exchange: GoogleOAuthClientConfig -> string -> string -> string -> CancellationToken -> Task<Result<GoogleTokens, GoogleOAuthError>>
      Refresh: GoogleOAuthClientConfig -> string -> CancellationToken -> Task<Result<GoogleTokens, GoogleOAuthError>>
      Revoke: string -> CancellationToken -> Task<bool> }

[<RequireQualifiedAccess>]
type GoogleDocsApiError =
    | Unauthorized
    | AccessDenied
    | NotFound
    | UnsupportedDocument
    | RateLimited
    | ServiceUnavailable

type GoogleDocsApiClient =
    { FetchDocument: string -> string -> CancellationToken -> Task<Result<GoogleDocContent, GoogleDocsApiError>> }

type ProjectGoogleDocStore =
    { ProjectExists: Guid -> bool
      FindLink: Guid -> ProjectGoogleDocLink option
      SaveLink: ProjectGoogleDocLink -> unit
      DeleteLink: Guid -> unit }

[<RequireQualifiedAccess>]
type StartAuthorizationError =
    | ClientNotConfigured

[<RequireQualifiedAccess>]
type CompleteAuthorizationOutcome =
    | Connected
    | ConsentDenied
    | Failed

[<RequireQualifiedAccess>]
type ReadDocumentError =
    | ProjectNotFound
    | NotLinked
    | NotConnected
    | AuthorizationExpired
    | AccessDenied
    | DocumentNotFound
    | UnsupportedDocument
    | RateLimited
    | Disconnected
    | ServiceUnavailable

[<RequireQualifiedAccess>]
type LinkDocumentError =
    | ProjectNotFound
    | InvalidUrl of GoogleDocLinkError

type internal PendingAuth =
    { State: string
      CodeVerifier: string
      RedirectUri: string
      CreatedUtc: DateTimeOffset }

type ReadRun(source: CancellationTokenSource, endedByVault: unit -> bool, release: unit -> unit) =
    let mutable disposed = 0
    member _.Token = source.Token
    member _.EndedByVault = endedByVault ()
    interface IDisposable with
        member _.Dispose() =
            if Interlocked.Exchange(&disposed, 1) = 0 then
                release ()

type Vault(store: GoogleAuthStore, ?clock: unit -> DateTimeOffset) =
    let now = defaultArg clock (fun () -> DateTimeOffset.UtcNow)
    let gate = new SemaphoreSlim(1, 1)
    let runSync = obj ()
    let runs = List<CancellationTokenSource>()
    let mutable generation = 0L
    let mutable pending : PendingAuth option = None

    member _.Now() = now ()

    member _.Locked(work: GoogleAuthStore -> Task<'a>) : Task<'a> = task {
        do! gate.WaitAsync()
        try return! work store
        finally gate.Release() |> ignore }

    member _.BeginRun(outer: CancellationToken) : ReadRun =
        let source = CancellationTokenSource.CreateLinkedTokenSource outer
        let startGen = lock runSync (fun () ->
            runs.Add source
            Volatile.Read(&generation))
        new ReadRun(
            source,
            (fun () -> Volatile.Read(&generation) <> startGen),
            (fun () ->
                lock runSync (fun () ->
                    runs.Remove source |> ignore
                    source.Dispose())))

    member _.EndRuns() : unit =
        lock runSync (fun () ->
            Interlocked.Increment(&generation) |> ignore
            for source in runs do
                source.Cancel()
            runs.Clear())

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

let getStatus (vault: Vault) : Task<GoogleDocsConnectionStatus> =
    vault.Locked(fun store -> Task.FromResult(GoogleDocsAuth.statusOf (store.Read())))

let getClientConfig (vault: Vault) : Task<GoogleOAuthClientConfig option> =
    vault.Locked(fun store -> Task.FromResult(store.Read() |> Option.map _.Client))

let saveClientConfig (vault: Vault) (input: GoogleClientSaveInput) : Task<Result<GoogleDocsConnectionStatus, GoogleClientValidationError>> =
    vault.Locked(fun store -> task {
        let existing = store.Read()
        match GoogleOAuthClientRules.validate (existing |> Option.map _.Client) input with
        | Error err -> return Error err
        | Ok (client, clientChanged) ->
            let updated : GoogleDocsAuthRecord =
                if clientChanged then
                    vault.ClearPending()
                    vault.EndRuns()
                    { Client = client; Tokens = None }
                else
                    { Client = client; Tokens = existing |> Option.bind _.Tokens }
            store.Save updated
            return Ok (GoogleDocsAuth.statusOf (Some updated)) })

let startAuthorizationWithScopes (vault: Vault) (redirectUri: string) (extraScopes: string list) : Task<Result<string, StartAuthorizationError>> =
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
            let scopes = GoogleOAuth.readOnlyScope :: extraScopes
            return Ok (GoogleOAuth.authorizationUrlForScopes scopes auth.Client.ClientId redirectUri state challenge) })

let startAuthorization (vault: Vault) (redirectUri: string) : Task<Result<string, StartAuthorizationError>> =
    startAuthorizationWithScopes vault redirectUri []

let completeAuthorizationWithTokens
    (vault: Vault)
    (oauth: GoogleOAuthClient)
    (state: string option)
    (code: string option)
    (error: string option)
    (cancellation: CancellationToken)
    : Task<CompleteAuthorizationOutcome * (GoogleOAuthClientConfig * GoogleTokens) option> = task {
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
    | Choice3Of3 outcome -> return outcome, None
    | Choice2Of3 () -> return CompleteAuthorizationOutcome.Failed, None
    | Choice1Of3 (client, authCode, pending, run) ->
        use run = run
        let! exchangeResult =
            try oauth.Exchange client authCode pending.CodeVerifier pending.RedirectUri run.Token
            with _ -> Task.FromResult (Error GoogleOAuthError.Unreachable)
        match exchangeResult with
        | Error _ -> return CompleteAuthorizationOutcome.Failed, None
        | Ok tokens when not (GoogleOAuth.validateTokens tokens) ->
            return CompleteAuthorizationOutcome.Failed, None
        | Ok tokens ->
            return! vault.Locked(fun store -> task {
                if run.EndedByVault then
                    return CompleteAuthorizationOutcome.Failed, None
                else
                    match store.Read() with
                    | Some current when String.Equals(current.Client.ClientId, client.ClientId, StringComparison.Ordinal) ->
                        store.Save { current with Tokens = Some tokens }
                        return CompleteAuthorizationOutcome.Connected, Some (client, tokens)
                    | _ ->
                        return CompleteAuthorizationOutcome.Failed, None }) }

let completeAuthorization
    (vault: Vault)
    (oauth: GoogleOAuthClient)
    (state: string option)
    (code: string option)
    (error: string option)
    (cancellation: CancellationToken)
    : Task<CompleteAuthorizationOutcome> = task {
    let! outcome, _ = completeAuthorizationWithTokens vault oauth state code error cancellation
    return outcome }

let private clearTokensIfMatching (vault: Vault) (clientId: string) (refreshToken: string) =
    vault.Locked(fun store -> task {
        match store.Read() with
        | Some current when
            String.Equals(current.Client.ClientId, clientId, StringComparison.Ordinal)
            && (current.Tokens |> Option.map _.RefreshToken) = Some refreshToken ->
            store.Save { current with Tokens = None }
        | _ -> () })

let private refreshTokens
    (vault: Vault)
    (oauth: GoogleOAuthClient)
    (client: GoogleOAuthClientConfig)
    (currentTokens: GoogleTokens)
    (run: ReadRun)
    : Task<Result<GoogleTokens, ReadDocumentError>> = task {
    let! result =
        try oauth.Refresh client currentTokens.RefreshToken run.Token
        with _ -> Task.FromResult (Error GoogleOAuthError.Unreachable)
    if run.EndedByVault then
        return Error ReadDocumentError.Disconnected
    else
        match result with
        | Error GoogleOAuthError.InvalidGrant ->
            do! clearTokensIfMatching vault client.ClientId currentTokens.RefreshToken
            return Error ReadDocumentError.AuthorizationExpired
        | Error _ ->
            return Error ReadDocumentError.ServiceUnavailable
        | Ok refreshed ->
            let normalized =
                if String.IsNullOrWhiteSpace refreshed.RefreshToken then
                    { refreshed with RefreshToken = currentTokens.RefreshToken }
                else refreshed
            if not (GoogleOAuth.validateTokens normalized) then
                return Error ReadDocumentError.ServiceUnavailable
            else
                return! vault.Locked(fun store -> task {
                    if run.EndedByVault then
                        return Error ReadDocumentError.Disconnected
                    else
                        match store.Read() with
                        | Some current when String.Equals(current.Client.ClientId, client.ClientId, StringComparison.Ordinal) ->
                            store.Save { current with Tokens = Some normalized }
                            return Ok normalized
                        | _ ->
                            return Error ReadDocumentError.Disconnected }) }

let private mapDocsError = function
    | GoogleDocsApiError.Unauthorized -> ReadDocumentError.AuthorizationExpired
    | GoogleDocsApiError.AccessDenied -> ReadDocumentError.AccessDenied
    | GoogleDocsApiError.NotFound -> ReadDocumentError.DocumentNotFound
    | GoogleDocsApiError.UnsupportedDocument -> ReadDocumentError.UnsupportedDocument
    | GoogleDocsApiError.RateLimited -> ReadDocumentError.RateLimited
    | GoogleDocsApiError.ServiceUnavailable -> ReadDocumentError.ServiceUnavailable

let readDocument
    (vault: Vault)
    (oauth: GoogleOAuthClient)
    (docsApi: GoogleDocsApiClient)
    (links: ProjectGoogleDocStore)
    (projectId: Guid)
    (cancellation: CancellationToken)
    : Task<Result<GoogleDocContent, ReadDocumentError>> = task {
    if not (links.ProjectExists projectId) then
        return Error ReadDocumentError.ProjectNotFound
    else
        match links.FindLink projectId with
        | None -> return Error ReadDocumentError.NotLinked
        | Some link ->
            let! start =
                vault.Locked(fun store -> task {
                    match store.Read() with
                    | Some { Client = client; Tokens = Some tokens } ->
                        return Ok (client, tokens, vault.BeginRun cancellation)
                    | _ ->
                        return Error ReadDocumentError.NotConnected })
            match start with
            | Error err -> return Error err
            | Ok (client, initialTokens, run) ->
                use run = run
                let needsInitialRefresh = GoogleOAuth.needsRefresh (vault.Now()) initialTokens
                let! activeResult =
                    if needsInitialRefresh then
                        refreshTokens vault oauth client initialTokens run
                    else
                        Task.FromResult (Ok initialTokens)
                match activeResult with
                | Error err -> return Error err
                | Ok activeTokens ->
                    let fetch (token: string) = task {
                        try
                            let! response = docsApi.FetchDocument token link.DocumentId run.Token
                            if run.EndedByVault then return Error (Choice1Of2 ReadDocumentError.Disconnected)
                            else
                                match response with
                                | Ok content -> return Ok content
                                | Error err -> return Error (Choice2Of2 err)
                        with :? OperationCanceledException ->
                            return Error (Choice1Of2 (if run.EndedByVault then ReadDocumentError.Disconnected else ReadDocumentError.ServiceUnavailable)) }
                    match! fetch activeTokens.AccessToken with
                    | Ok content -> return Ok content
                    | Error (Choice1Of2 err) -> return Error err
                    | Error (Choice2Of2 GoogleDocsApiError.Unauthorized) ->
                        if needsInitialRefresh then
                            do! clearTokensIfMatching vault client.ClientId activeTokens.RefreshToken
                            return Error ReadDocumentError.AuthorizationExpired
                        else
                            match! refreshTokens vault oauth client activeTokens run with
                            | Error err -> return Error err
                            | Ok retriedTokens ->
                                match! fetch retriedTokens.AccessToken with
                                | Ok content -> return Ok content
                                | Error (Choice1Of2 err) -> return Error err
                                | Error (Choice2Of2 GoogleDocsApiError.Unauthorized) ->
                                    do! clearTokensIfMatching vault client.ClientId retriedTokens.RefreshToken
                                    return Error ReadDocumentError.AuthorizationExpired
                                | Error (Choice2Of2 apiErr) -> return Error (mapDocsError apiErr)
                    | Error (Choice2Of2 apiErr) -> return Error (mapDocsError apiErr) }

let disconnect (vault: Vault) (oauth: GoogleOAuthClient) (cancellation: CancellationToken) : Task<bool> = task {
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

let getLink (links: ProjectGoogleDocStore) (projectId: Guid) : Result<ProjectGoogleDocLink option, unit> =
    if not (links.ProjectExists projectId) then Error ()
    else Ok (links.FindLink projectId)

let linkDocument (links: ProjectGoogleDocStore) (clock: unit -> DateTimeOffset) (projectId: Guid) (rawUrl: string) : Result<ProjectGoogleDocLink, LinkDocumentError> =
    if not (links.ProjectExists projectId) then
        Error LinkDocumentError.ProjectNotFound
    else
        match GoogleDocUrl.extractId rawUrl with
        | Error err -> Error (LinkDocumentError.InvalidUrl err)
        | Ok documentId ->
            let link : ProjectGoogleDocLink =
                { ProjectId = projectId
                  DocumentId = documentId
                  LinkedUtc = clock () }
            links.SaveLink link
            Ok link

let unlinkDocument (links: ProjectGoogleDocStore) (projectId: Guid) : Result<unit, unit> =
    if not (links.ProjectExists projectId) then Error ()
    else
        links.DeleteLink projectId
        Ok ()
