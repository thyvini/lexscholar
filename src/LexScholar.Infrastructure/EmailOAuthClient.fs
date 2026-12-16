/// Gmail send-only OAuth 2.0 token exchange, refresh, and best-effort
/// revocation adapter (F009 T004). Mirrors the proven F007 HTTP hygiene
/// (redirects off, 1 MB response cap, 30s timeout, caller-cancellation
/// re-raise, secret-free expected errors) while staying 100% isolated from
/// `GoogleOAuthClient`: this module only ever requests/accepts the exact
/// `https://www.googleapis.com/auth/gmail.send` scope and never logs tokens,
/// client secrets, or email addresses.
module LexScholar.Infrastructure.EmailOAuthClient

open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open LexScholar.Application
open LexScholar.Domain

[<Literal>]
let maximumResponseBytes = 1_048_576

[<Literal>]
let tokenEndpoint = "https://oauth2.googleapis.com/token"

[<Literal>]
let revocationEndpoint = "https://oauth2.googleapis.com/revoke"

let private requestTimeout = TimeSpan.FromSeconds(30.0)

let createHandler () : HttpMessageHandler =
    new SocketsHttpHandler(AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(15.0))

let private readBounded (content: HttpContent) (limit: int) (ct: CancellationToken) : Task<byte array option> = task {
    let! stream = content.ReadAsStreamAsync(ct)
    use _ = stream
    use buffer = new MemoryStream()
    let chunk = Array.zeroCreate<byte> 4096
    let mutable total = 0
    let mutable over = false
    let mutable finished = false
    while not over && not finished do
        let! read = stream.ReadAsync(chunk.AsMemory(), ct)
        if read = 0 then finished <- true
        else
            total <- total + read
            if total > limit then over <- true
            else buffer.Write(chunk, 0, read)
    return if over then None else Some (buffer.ToArray()) }

let private parseErrorCode (bytes: byte array) : string option =
    try
        use doc = JsonDocument.Parse bytes
        if doc.RootElement.ValueKind = JsonValueKind.Object then
            match doc.RootElement.TryGetProperty "error" with
            | true, v when v.ValueKind = JsonValueKind.String -> Some (v.GetString())
            | _ -> None
        else None
    with _ -> None

let private isValidTokenString (value: string) =
    not (String.IsNullOrWhiteSpace value)
    && value.Length <= GoogleOAuth.maximumTokenLength
    && not (value |> Seq.exists Char.IsControl)

let private validateTokens (tokens: EmailReadingAccess.EmailTokens) : bool =
    isValidTokenString tokens.AccessToken
    && isValidTokenString tokens.RefreshToken
    && GmailSendScope.hasSendScope tokens.Scope

let private parseTokenResponse
    (nowUtc: DateTimeOffset)
    (fallbackRefreshToken: string option)
    (fallbackScope: string option)
    (bytes: byte array)
    : EmailReadingAccess.EmailTokens option =
    try
        use doc = JsonDocument.Parse bytes
        let root = doc.RootElement
        if root.ValueKind <> JsonValueKind.Object then None
        else
            let tryStr (name: string) =
                match root.TryGetProperty name with
                | true, v when v.ValueKind = JsonValueKind.String ->
                    let s = v.GetString()
                    if String.IsNullOrWhiteSpace s then None else Some s
                | _ -> None
            let expiresIn =
                match root.TryGetProperty "expires_in" with
                | true, v when v.ValueKind = JsonValueKind.Number ->
                    match v.TryGetInt32() with
                    | true, secs when secs > 0 -> Some secs
                    | _ -> None
                | _ -> None
            match tryStr "access_token", (tryStr "refresh_token" |> Option.orElse fallbackRefreshToken), expiresIn, (tryStr "scope" |> Option.orElse fallbackScope) with
            | Some accessToken, Some refreshToken, Some secs, Some scope ->
                let tokens : EmailReadingAccess.EmailTokens =
                    { AccessToken = accessToken
                      RefreshToken = refreshToken
                      ExpiresAtUtc = nowUtc.AddSeconds(float secs)
                      Scope = scope }
                if validateTokens tokens then Some tokens else None
            | _ -> None
    with _ -> None

let private classifyTokenResponse
    (nowUtc: DateTimeOffset)
    (fallbackRefreshToken: string option)
    (fallbackScope: string option)
    (status: HttpStatusCode)
    (bodyBytes: byte array option)
    : Result<EmailReadingAccess.EmailTokens, EmailReadingAccess.EmailOAuthError> =
    match bodyBytes with
    | None -> Error EmailReadingAccess.EmailOAuthError.Unreachable
    | Some bytes ->
        if status = HttpStatusCode.OK then
            match parseTokenResponse nowUtc fallbackRefreshToken fallbackScope bytes with
            | Some tokens -> Ok tokens
            | None -> Error EmailReadingAccess.EmailOAuthError.Rejected
        else
            match parseErrorCode bytes with
            | Some code when String.Equals(code, "invalid_grant", StringComparison.OrdinalIgnoreCase) ->
                Error EmailReadingAccess.EmailOAuthError.InvalidGrant
            | _ when int status >= 400 && int status < 500 ->
                Error EmailReadingAccess.EmailOAuthError.Rejected
            | _ ->
                Error EmailReadingAccess.EmailOAuthError.Unreachable

let private postTokenForm
    (client: HttpClient)
    (clock: unit -> DateTimeOffset)
    (fields: (string * string) list)
    (fallbackRefreshToken: string option)
    (fallbackScope: string option)
    (ct: CancellationToken)
    : Task<Result<EmailReadingAccess.EmailTokens, EmailReadingAccess.EmailOAuthError>> = task {
    use timeout = CancellationTokenSource.CreateLinkedTokenSource ct
    timeout.CancelAfter requestTimeout
    use request = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
    request.Headers.Accept.ParseAdd("application/json")
    request.Content <- new FormUrlEncodedContent(fields |> List.map KeyValuePair)
    try
        let! response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
        use response = response
        let! bodyBytes = readBounded response.Content maximumResponseBytes timeout.Token
        return classifyTokenResponse (clock ()) fallbackRefreshToken fallbackScope response.StatusCode bodyBytes
    with
    | :? OperationCanceledException when ct.IsCancellationRequested ->
        return raise (OperationCanceledException(ct))
    | _ ->
        return Error EmailReadingAccess.EmailOAuthError.Unreachable }

let exchange
    (client: HttpClient)
    (clock: unit -> DateTimeOffset)
    (cfg: GoogleOAuthClientConfig)
    (code: string)
    (verifier: string)
    (redirectUri: string)
    (ct: CancellationToken)
    : Task<Result<EmailReadingAccess.EmailTokens, EmailReadingAccess.EmailOAuthError>> =
    let fields =
        [ "grant_type", "authorization_code"
          "code", code
          "code_verifier", verifier
          "redirect_uri", redirectUri
          "client_id", cfg.ClientId
          "client_secret", cfg.ClientSecret ]
    postTokenForm client clock fields None None ct

let refresh
    (client: HttpClient)
    (clock: unit -> DateTimeOffset)
    (cfg: GoogleOAuthClientConfig)
    (refreshToken: string)
    (ct: CancellationToken)
    : Task<Result<EmailReadingAccess.EmailTokens, EmailReadingAccess.EmailOAuthError>> =
    let fields =
        [ "grant_type", "refresh_token"
          "refresh_token", refreshToken
          "client_id", cfg.ClientId
          "client_secret", cfg.ClientSecret ]
    postTokenForm client clock fields (Some refreshToken) (Some GmailSendScope.value) ct

/// Best-effort revocation: `true` only on an explicit HTTP 200 acknowledgement
/// (`revocationConfirmed`), `false` on any non-2xx, transport, or timeout path.
let revoke (client: HttpClient) (refreshToken: string) (ct: CancellationToken) : Task<bool> = task {
    use timeout = CancellationTokenSource.CreateLinkedTokenSource ct
    timeout.CancelAfter requestTimeout
    try
        use request = new HttpRequestMessage(HttpMethod.Post, revocationEndpoint)
        request.Content <- new FormUrlEncodedContent([ KeyValuePair("token", refreshToken) ])
        let! response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
        use _ = response
        return response.StatusCode = HttpStatusCode.OK
    with _ ->
        return false }

let clientFor (client: HttpClient) (clock: unit -> DateTimeOffset) : EmailReadingAccess.EmailOAuthClient =
    { Exchange = exchange client clock
      Refresh = refresh client clock
      Revoke = revoke client }
