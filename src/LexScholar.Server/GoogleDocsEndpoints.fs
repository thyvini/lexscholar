/// HTTP routes for Read-Only Google Docs connection, OAuth PKCE callback, project link,
/// and live in-memory multi-tab reading (F007 T005).
/// Never returns client secrets, tokens, or authorization codes, and never persists document text.
module LexScholar.Server.GoogleDocsEndpoints

open System
open System.Globalization
open System.IO
open System.Net.Http
open System.Text.Json
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure

/// Distinct DI wrapper for outgoing Google OAuth/Docs HTTP traffic so tests can inject
/// FakeGoogleDocsService alongside F013's FakeChatService without DI collision.
type GoogleHttpHandler(handler: HttpMessageHandler) =
    member _.Handler = handler

[<Literal>]
let private maximumClientBodyBytes = 16384

[<Literal>]
let private maximumLinkBodyBytes = 4096

let private noStore (context: HttpContext) =
    context.Response.Headers.CacheControl <- "no-store"

let private json (value: obj) : IResult =
    Results.Json(value, JsonSerializerOptions.Web)

let private problem (status: int) (code: string) (title: string) (detail: string) : IResult =
    Results.Problem(statusCode = Nullable status, title = title, detail = detail, extensions = dict [ "code", box code ])

let private validationProblem (code: string) (title: string) (reason: string) (detail: string) : IResult =
    Results.Json(
        {| title = title
           status = 400
           code = code
           reason = reason
           detail = detail |},
        JsonSerializerOptions.Web,
        "application/problem+json",
        400)

let private invalidClient reason detail =
    validationProblem "invalid_google_client" "Invalid Google OAuth client configuration" reason detail

let private invalidUrl reason detail =
    validationProblem "invalid_google_doc_url" "Invalid Google Docs URL" reason detail

let private callbackRedirectUri (context: HttpContext) =
    $"http://127.0.0.1:{context.Connection.LocalPort}/api/google/callback"

let private createGoogleHttpClient (context: HttpContext) (createReal: unit -> HttpMessageHandler) =
    let injected = context.RequestServices.GetService<GoogleHttpHandler>()
    if isNull (box injected) then new HttpClient(createReal (), true)
    else new HttpClient(injected.Handler, false)

let private readBoundedBody (context: HttpContext) (limit: int) : Task<byte array option> = task {
    use buffer = new MemoryStream()
    let chunk = Array.zeroCreate<byte> 4096
    let mutable over = false
    let mutable finished = false
    while not over && not finished do
        let! read = context.Request.Body.ReadAsync(chunk.AsMemory(), context.RequestAborted)
        if read = 0 then finished <- true
        else
            buffer.Write(chunk, 0, read)
            if buffer.Length > int64 limit then over <- true
    return if over then None else Some (buffer.ToArray()) }

let private parseClientInput (bytes: byte array) : Result<GoogleClientSaveInput, string * string> =
    try
        use document = JsonDocument.Parse bytes
        let root = document.RootElement
        if root.ValueKind <> JsonValueKind.Object then
            Error ("invalid_request", "The Google OAuth client request must be a JSON object.")
        else
            let readOptionalString (name: string) : Result<string option, string * string> =
                match root.TryGetProperty name with
                | false, _ -> Ok None
                | true, value when value.ValueKind = JsonValueKind.Null -> Ok None
                | true, value when value.ValueKind = JsonValueKind.String -> Ok (Some (value.GetString()))
                | _ -> Error ("invalid_request", $"Field '{name}' must be a string or null.")
            match readOptionalString "clientId", readOptionalString "clientSecret" with
            | Ok clientId, Ok clientSecret ->
                Ok
                    { ClientId = defaultArg clientId ""
                      ClientSecret = clientSecret }
            | Error err, _
            | _, Error err -> Error err
    with :? JsonException ->
        Error ("invalid_request", "The Google OAuth client request is not valid JSON.")

let private parseLinkInput (bytes: byte array) : Result<string, string * string> =
    try
        use document = JsonDocument.Parse bytes
        let root = document.RootElement
        if root.ValueKind <> JsonValueKind.Object then
            Error ("invalid_request", "The Google Docs link request must be a JSON object.")
        else
            match root.TryGetProperty "url" with
            | false, _ -> Ok ""
            | true, value when value.ValueKind = JsonValueKind.Null -> Ok ""
            | true, value when value.ValueKind = JsonValueKind.String -> Ok (value.GetString())
            | _ -> Error ("invalid_request", "Field 'url' must be a string.")
    with :? JsonException ->
        Error ("invalid_request", "The Google Docs link request is not valid JSON.")

let private clientValidationReasonAndDetail = function
    | GoogleClientValidationError.MissingClientId ->
        "missing_client_id", "Enter a Google Cloud Desktop OAuth Client ID."
    | GoogleClientValidationError.InvalidClientId ->
        "invalid_client_id", "The Google Cloud OAuth Client ID is too long or contains unsupported characters."
    | GoogleClientValidationError.MissingClientSecret ->
        "missing_client_secret", "Enter the Google Cloud Desktop OAuth Client Secret."
    | GoogleClientValidationError.InvalidClientSecret ->
        "invalid_client_secret", "The Google Cloud OAuth Client Secret is too long or contains unsupported characters."

let private linkValidationReasonAndDetail = function
    | GoogleDocLinkError.EmptyUrl ->
        "empty_url", "Paste a Google Docs URL."
    | GoogleDocLinkError.UnsupportedUrl ->
        "unsupported_url", "Only native Google Docs links (https://docs.google.com/document/d/...) are supported."
    | GoogleDocLinkError.InvalidDocumentId ->
        "invalid_document_id", "The Google Docs document identifier in the link is not valid."

let private statusDto (status: GoogleDocsConnectionStatus) =
    {| clientConfigured = status.ClientConfigured
       clientId = Option.toObj status.ClientId
       connected = status.Connected |}

let private linkDto (link: ProjectGoogleDocLink) =
    {| documentId = link.DocumentId
       url = GoogleDocUrl.canonicalUrl link.DocumentId
       linkedUtc = link.LinkedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) |}

let private linkedPayloadDto (link: ProjectGoogleDocLink option) =
    let linkedObj : obj =
        match link with
        | None -> null
        | Some item -> box (linkDto item)
    {| linked = linkedObj |}

let private blockDto : GoogleDocBlock -> obj = function
    | GoogleDocBlock.Heading (level, text) -> box {| kind = "heading"; level = level; text = text |}
    | GoogleDocBlock.Paragraph text -> box {| kind = "paragraph"; text = text |}
    | GoogleDocBlock.ListItem (nestingLevel, text) -> box {| kind = "listItem"; nestingLevel = nestingLevel; text = text |}
    | GoogleDocBlock.Table rows -> box {| kind = "table"; rows = rows |}

let rec private tabDto (tab: GoogleDocTab) : obj =
    box
        {| tabId = tab.TabId
           title = tab.Title
           blocks = tab.Blocks |> List.map blockDto
           childTabs = tab.ChildTabs |> List.map tabDto |}

let private contentDto (content: GoogleDocContent) =
    {| documentId = content.DocumentId
       title = content.Title
       url = content.Url
       readAtUtc = content.ReadAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
       tabs = content.Tabs |> List.map tabDto |}

let private readErrorProblem = function
    | GoogleDocsAccess.ReadDocumentError.ProjectNotFound ->
        problem 404 "project_not_found" "Project not found" null
    | GoogleDocsAccess.ReadDocumentError.NotLinked ->
        problem 404 "google_doc_not_linked" "No Google Doc linked" "Link a Google Doc to this project before reading it."
    | GoogleDocsAccess.ReadDocumentError.NotConnected ->
        problem 503 "google_not_connected" "Google Docs not connected" "Connect your Google account before reading a linked Google Doc."
    | GoogleDocsAccess.ReadDocumentError.AuthorizationExpired ->
        problem 401 "google_auth_expired" "Google authorization expired" "Your Google Docs authorization expired or was revoked. Reconnect to read this document."
    | GoogleDocsAccess.ReadDocumentError.AccessDenied ->
        problem 403 "google_access_denied" "Google Doc access denied" "The connected Google account does not have permission to read this document."
    | GoogleDocsAccess.ReadDocumentError.DocumentNotFound ->
        problem 404 "google_doc_not_found" "Google Doc not found" "The linked Google Doc could not be found or is no longer accessible."
    | GoogleDocsAccess.ReadDocumentError.UnsupportedDocument ->
        problem 400 "google_unsupported_doc" "Unsupported document" "Only native Google Docs are supported."
    | GoogleDocsAccess.ReadDocumentError.RateLimited ->
        problem 429 "google_rate_limited" "Google Docs rate limit exceeded" "Google Docs temporarily rate-limited requests. Wait a moment and try again."
    | GoogleDocsAccess.ReadDocumentError.Disconnected ->
        problem 409 "google_disconnected" "Google Docs disconnected" "The read stopped because Google Docs was disconnected or its client configuration changed."
    | GoogleDocsAccess.ReadDocumentError.ServiceUnavailable ->
        problem 502 "google_unreachable" "Google Docs unavailable" "Could not reach Google Docs right now. Try again later."

let private tryQuery (context: HttpContext) (name: string) =
    match context.Request.Query.TryGetValue name with
    | true, values when values.Count > 0 -> Some (string values.[0])
    | _ -> None

let mapWithEmailVault (app: WebApplication) (configuration: WorkspaceConfiguration) (emailVault: EmailReadingAccess.Vault option) : GoogleDocsAccess.Vault =
    let clock () = DateTimeOffset.UtcNow
    let vault = GoogleDocsAccess.Vault(GoogleDocsAuthStore.storeFor configuration.DataDirectory, clock)
    let links = ProjectGoogleDocRepository.storeFor configuration.DataDirectory

    app.MapGet("/api/google/connection", Func<HttpContext, Task<IResult>>(fun context -> task {
        noStore context
        let! status = GoogleDocsAccess.getStatus vault
        return json (statusDto status) })) |> ignore

    app.MapPut("/api/google/client", Func<HttpContext, Task<IResult>>(fun context -> task {
        noStore context
        match! readBoundedBody context maximumClientBodyBytes with
        | None ->
            return invalidClient "request_too_large" "The Google OAuth client request exceeds the maximum allowed size."
        | Some bytes ->
            match parseClientInput bytes with
            | Error (reason, detail) -> return invalidClient reason detail
            | Ok input ->
                match! GoogleDocsAccess.saveClientConfig vault input with
                | Ok status -> return json (statusDto status)
                | Error err ->
                    let reason, detail = clientValidationReasonAndDetail err
                    return invalidClient reason detail })) |> ignore

    app.MapPost("/api/google/connect", Func<HttpContext, Task<IResult>>(fun context -> task {
        noStore context
        let includeEmail =
            match tryQuery context "includeEmail" with
            | Some "true" | Some "1" -> true
            | _ -> false
        let extraScopes =
            if includeEmail then [ GmailSendScope.value ] else []
        match! GoogleDocsAccess.startAuthorizationWithScopes vault (callbackRedirectUri context) extraScopes with
        | Ok url -> return json {| authorizationUrl = url |}
        | Error GoogleDocsAccess.StartAuthorizationError.ClientNotConfigured ->
            return problem 409 "google_client_not_configured" "Google OAuth client not configured" "Configure your Google Cloud Desktop OAuth Client ID and Client Secret before connecting." })) |> ignore

    app.MapGet("/api/google/callback", Func<HttpContext, Task<IResult>>(fun context -> task {
        noStore context
        let state = tryQuery context "state"
        let code = tryQuery context "code"
        let error = tryQuery context "error"
        use http = createGoogleHttpClient context GoogleOAuthClient.createHandler
        let oauth = GoogleOAuthClient.clientFor http clock
        let! outcome, granted = GoogleDocsAccess.completeAuthorizationWithTokens vault oauth state code error context.RequestAborted
        let logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger "LexScholar.GoogleDocs"
        let mutable emailSynced = false
        match granted, emailVault with
        | Some (client, tokens), Some ev when GmailSendScope.hasSendScope tokens.Scope ->
            let emailTokens : EmailReadingAccess.EmailTokens =
                { AccessToken = tokens.AccessToken
                  RefreshToken = tokens.RefreshToken
                  ExpiresAtUtc = tokens.ExpiresAtUtc
                  Scope = tokens.Scope }
            let! synced = EmailReadingAccess.applySharedTokens ev client emailTokens
            emailSynced <- synced
        | _ -> ()
        logger.LogInformation("Google OAuth callback completed: {Outcome} (emailSynced={EmailSynced})", outcome, emailSynced)
        let target =
            match outcome with
            | GoogleDocsAccess.CompleteAuthorizationOutcome.Connected -> "/?google=connected"
            | GoogleDocsAccess.CompleteAuthorizationOutcome.ConsentDenied -> "/?google=denied"
            | GoogleDocsAccess.CompleteAuthorizationOutcome.Failed -> "/?google=failed"
        return Results.Redirect(target, permanent = false) })) |> ignore

    app.MapDelete("/api/google/connection", Func<HttpContext, Task<IResult>>(fun context -> task {
        noStore context
        use http = createGoogleHttpClient context GoogleOAuthClient.createHandler
        let oauth = GoogleOAuthClient.clientFor http clock
        let! revoked = GoogleDocsAccess.disconnect vault oauth context.RequestAborted
        return json {| revoked = revoked |} })) |> ignore

    app.MapGet("/api/projects/{projectId:guid}/google-doc", Func<Guid, HttpContext, IResult>(fun projectId context ->
        noStore context
        match GoogleDocsAccess.getLink links projectId with
        | Error () -> problem 404 "project_not_found" "Project not found" null
        | Ok linkOpt -> json (linkedPayloadDto linkOpt))) |> ignore

    app.MapPut("/api/projects/{projectId:guid}/google-doc", Func<Guid, HttpContext, Task<IResult>>(fun projectId context -> task {
        noStore context
        match! readBoundedBody context maximumLinkBodyBytes with
        | None ->
            return invalidUrl "request_too_large" "The Google Docs link request exceeds the maximum allowed size."
        | Some bytes ->
            match parseLinkInput bytes with
            | Error (reason, detail) -> return invalidUrl reason detail
            | Ok rawUrl ->
                match GoogleDocsAccess.linkDocument links clock projectId rawUrl with
                | Ok link -> return json (linkedPayloadDto (Some link))
                | Error GoogleDocsAccess.LinkDocumentError.ProjectNotFound ->
                    return problem 404 "project_not_found" "Project not found" null
                | Error (GoogleDocsAccess.LinkDocumentError.InvalidUrl err) ->
                    let reason, detail = linkValidationReasonAndDetail err
                    return invalidUrl reason detail })) |> ignore

    app.MapPost("/api/projects/{projectId:guid}/google-doc/read", Func<Guid, HttpContext, Task<IResult>>(fun projectId context -> task {
        noStore context
        use oauthHttp = createGoogleHttpClient context GoogleOAuthClient.createHandler
        use docsHttp = createGoogleHttpClient context GoogleDocsClient.createHandler
        let oauth = GoogleOAuthClient.clientFor oauthHttp clock
        let logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger "LexScholar.GoogleDocs"
        let docsApi = GoogleDocsClient.clientFor logger docsHttp clock
        match! GoogleDocsAccess.readDocument vault oauth docsApi links projectId context.RequestAborted with
        | Ok content -> return json (contentDto content)
        | Error err ->
            logger.LogWarning("Google Doc read failed for project {ProjectId}: {Error}", projectId, err)
            return readErrorProblem err })) |> ignore

    app.MapDelete("/api/projects/{projectId:guid}/google-doc", Func<Guid, HttpContext, IResult>(fun projectId context ->
        noStore context
        match GoogleDocsAccess.unlinkDocument links projectId with
        | Ok () -> Results.NoContent()
        | Error () -> problem 404 "project_not_found" "Project not found" null)) |> ignore
    vault

let map (app: WebApplication) (configuration: WorkspaceConfiguration) =
    mapWithEmailVault app configuration None |> ignore
