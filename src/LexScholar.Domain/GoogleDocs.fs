namespace LexScholar.Domain

open System
open System.Security.Cryptography
open System.Text

type GoogleOAuthClientConfig =
    { ClientId: string
      ClientSecret: string }

type GoogleClientSaveInput =
    { ClientId: string
      ClientSecret: string option }

[<RequireQualifiedAccess>]
type GoogleClientValidationError =
    | MissingClientId
    | InvalidClientId
    | MissingClientSecret
    | InvalidClientSecret

type GoogleTokens =
    { AccessToken: string
      RefreshToken: string
      ExpiresAtUtc: DateTimeOffset
      Scope: string }

type GoogleDocsAuthRecord =
    { Client: GoogleOAuthClientConfig
      Tokens: GoogleTokens option }

type GoogleDocsConnectionStatus =
    { ClientConfigured: bool
      ClientId: string option
      Connected: bool }

[<RequireQualifiedAccess>]
type GoogleDocLinkError =
    | EmptyUrl
    | UnsupportedUrl
    | InvalidDocumentId

type ProjectGoogleDocLink =
    { ProjectId: Guid
      DocumentId: string
      LinkedUtc: DateTimeOffset }

[<RequireQualifiedAccess>]
type GoogleDocBlock =
    | Heading of level: int * text: string
    | Paragraph of text: string
    | ListItem of nestingLevel: int * text: string
    | Table of rows: string list list

type GoogleDocTab =
    { TabId: string
      Title: string
      Blocks: GoogleDocBlock list
      ChildTabs: GoogleDocTab list }

type GoogleDocContent =
    { DocumentId: string
      Title: string
      Url: string
      ReadAtUtc: DateTimeOffset
      Tabs: GoogleDocTab list }

module GoogleOAuthClientRules =
    [<Literal>]
    let maximumClientIdLength = 256

    [<Literal>]
    let maximumClientSecretLength = 512

    let private hasControlChar (value: string) = value |> Seq.exists Char.IsControl
    let private hasWhitespace (value: string) = value |> Seq.exists Char.IsWhiteSpace

    /// Validates researcher-supplied Google Cloud Desktop OAuth client credentials.
    /// Compares ClientId case-sensitively against any existing saved config:
    /// - Exact same ClientId + blank/omitted secret retains the saved secret and reports clientChanged = false.
    /// - Exact same ClientId + new secret updates the secret and reports clientChanged = false.
    /// - Different ClientId requires a non-empty secret and reports clientChanged = true.
    let validate (existing: GoogleOAuthClientConfig option) (input: GoogleClientSaveInput) : Result<GoogleOAuthClientConfig * bool, GoogleClientValidationError> =
        let rawId = if isNull input.ClientId then "" else input.ClientId
        if hasControlChar rawId then
            Error GoogleClientValidationError.InvalidClientId
        else
            let clientId = rawId.Trim()
            if String.IsNullOrEmpty clientId then
                Error GoogleClientValidationError.MissingClientId
            elif clientId.Length > maximumClientIdLength || hasWhitespace clientId then
                Error GoogleClientValidationError.InvalidClientId
            else
                let sameClient, retainedSecret =
                    match existing with
                    | Some prev when String.Equals(prev.ClientId, clientId, StringComparison.Ordinal) -> true, Some prev.ClientSecret
                    | _ -> false, None
                let secretResult =
                    match input.ClientSecret with
                    | None ->
                        match retainedSecret with
                        | Some saved -> Ok saved
                        | None -> Error GoogleClientValidationError.MissingClientSecret
                    | Some rawSecret ->
                        let rawSecret = if isNull rawSecret then "" else rawSecret
                        if hasControlChar rawSecret then
                            Error GoogleClientValidationError.InvalidClientSecret
                        else
                            let trimmed = rawSecret.Trim()
                            if String.IsNullOrEmpty trimmed then
                                match retainedSecret with
                                | Some saved -> Ok saved
                                | None -> Error GoogleClientValidationError.MissingClientSecret
                            elif trimmed.Length > maximumClientSecretLength || hasWhitespace trimmed then
                                Error GoogleClientValidationError.InvalidClientSecret
                            else
                                Ok trimmed
                secretResult
                |> Result.map (fun secret ->
                    { ClientId = clientId; ClientSecret = secret }, not sameClient)

module GoogleDocsAuth =
    let statusOf (record: GoogleDocsAuthRecord option) : GoogleDocsConnectionStatus =
        match record with
        | None -> { ClientConfigured = false; ClientId = None; Connected = false }
        | Some auth ->
            { ClientConfigured = true
              ClientId = Some auth.Client.ClientId
              Connected = auth.Tokens.IsSome }

module GoogleOAuth =
    [<Literal>]
    let readOnlyScope = "https://www.googleapis.com/auth/documents.readonly"

    [<Literal>]
    let authorizationEndpoint = "https://accounts.google.com/o/oauth2/v2/auth"

    [<Literal>]
    let tokenEndpoint = "https://oauth2.googleapis.com/token"

    [<Literal>]
    let revocationEndpoint = "https://oauth2.googleapis.com/revoke"

    [<Literal>]
    let maximumTokenLength = 8192

    let private refreshLeadMinutes = 5.0

    let base64UrlEncode (bytes: byte array) : string =
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')

    let challengeOf (verifier: string) : string =
        let hash = SHA256.HashData(Encoding.ASCII.GetBytes verifier)
        base64UrlEncode hash

    let createPkce () : string * string =
        let verifier = base64UrlEncode (RandomNumberGenerator.GetBytes 32)
        verifier, challengeOf verifier

    let createState () : string =
        base64UrlEncode (RandomNumberGenerator.GetBytes 32)

    let authorizationUrlForScopes (scopes: string list) (clientId: string) (redirectUri: string) (state: string) (challenge: string) : string =
        let scopeValue = scopes |> List.filter (String.IsNullOrWhiteSpace >> not) |> List.distinct |> String.concat " "
        let parameters =
            [ "client_id", clientId
              "redirect_uri", redirectUri
              "response_type", "code"
              "scope", scopeValue
              "access_type", "offline"
              "prompt", "consent"
              "code_challenge", challenge
              "code_challenge_method", "S256"
              "state", state ]
            |> List.map (fun (k, v) -> $"{Uri.EscapeDataString k}={Uri.EscapeDataString v}")
            |> String.concat "&"
        $"{authorizationEndpoint}?{parameters}"

    let authorizationUrl (clientId: string) (redirectUri: string) (state: string) (challenge: string) : string =
        authorizationUrlForScopes [ readOnlyScope ] clientId redirectUri state challenge

    let hasReadOnlyScope (scope: string) : bool =
        if String.IsNullOrWhiteSpace scope then false
        else
            scope.Split([| ' '; '\t'; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.exists (fun token -> String.Equals(token, readOnlyScope, StringComparison.Ordinal))

    let needsRefresh (nowUtc: DateTimeOffset) (tokens: GoogleTokens) : bool =
        tokens.ExpiresAtUtc <= nowUtc.AddMinutes(refreshLeadMinutes)

    let private isValidTokenString (value: string) =
        not (String.IsNullOrWhiteSpace value)
        && value.Length <= maximumTokenLength
        && not (value |> Seq.exists Char.IsControl)

    let validateTokens (tokens: GoogleTokens) : bool =
        isValidTokenString tokens.AccessToken
        && isValidTokenString tokens.RefreshToken
        && hasReadOnlyScope tokens.Scope

module GoogleDocUrl =
    [<Literal>]
    let maximumDocumentIdLength = 128

    let canonicalUrl (documentId: string) : string =
        $"https://docs.google.com/document/d/{documentId}/edit"

    let isValidDocumentId (id: string) : bool =
        not (String.IsNullOrEmpty id)
        && id.Length <= maximumDocumentIdLength
        && id |> Seq.forall (fun c ->
            (c >= 'a' && c <= 'z')
            || (c >= 'A' && c <= 'Z')
            || (c >= '0' && c <= '9')
            || c = '_'
            || c = '-')

    let private isDigits (segment: string) =
        not (String.IsNullOrEmpty segment) && segment |> Seq.forall (fun c -> c >= '0' && c <= '9')

    /// Extracts and validates the canonical Google Doc ID locally from a pasted Google Docs URL.
    let extractId (rawUrl: string) : Result<string, GoogleDocLinkError> =
        if String.IsNullOrWhiteSpace rawUrl then
            Error GoogleDocLinkError.EmptyUrl
        else
            let trimmed = rawUrl.Trim()
            match Uri.TryCreate(trimmed, UriKind.Absolute) with
            | false, _ -> Error GoogleDocLinkError.UnsupportedUrl
            | true, uri ->
                if not (String.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                   || not (String.Equals(uri.Host, "docs.google.com", StringComparison.OrdinalIgnoreCase))
                   || not uri.IsDefaultPort
                   || not (String.IsNullOrEmpty uri.UserInfo) then
                    Error GoogleDocLinkError.UnsupportedUrl
                else
                    let segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
                    let candidate =
                        match segments with
                        | [| "document"; "d" |] -> Some ""
                        | [| "document"; "u"; account; "d" |] when isDigits account -> Some ""
                        | _ when segments.Length >= 3 && segments.[0] = "document" && segments.[1] = "d" ->
                            Some segments.[2]
                        | _ when segments.Length >= 5 && segments.[0] = "document" && segments.[1] = "u" && isDigits segments.[2] && segments.[3] = "d" ->
                            Some segments.[4]
                        | _ -> None
                    match candidate with
                    | None -> Error GoogleDocLinkError.UnsupportedUrl
                    | Some id when isValidDocumentId id -> Ok id
                    | Some _ -> Error GoogleDocLinkError.InvalidDocumentId
