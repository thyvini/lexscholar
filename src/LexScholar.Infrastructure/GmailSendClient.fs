/// Pure-F# Gmail send client (F009 T004): exactly one `messages.send`
/// submission per call, never auto-retried. MIME composition delegates to the
/// canonical pure builder in Domain (`Mime.buildMessage` /
/// `Mime.base64UrlEncodeUtf8`, T001) so there is a single source of truth for
/// RFC 2822/2045 `multipart/alternative` framing, RFC 2047 subjects, CRLF
/// header sanitization, strict `WebUtility.HtmlEncode` escaping, and
/// base64url-without-padding encoding; this module only adapts that text to
/// the Gmail `{"raw": "<base64url>"}` submission and classifies the outcome.
///
/// Outcome classification (research R4 / A3, never retry):
/// - 2xx with a parseable message `id` -> `Sent` (Domain `AcceptedResponse`)
/// - definite pre-send / deterministic 4xx (`400`/`401`/`403`/`404`/`409`/
///   `422`/`429`/...) -> `DefiniteFailure statusCode` (Domain
///   `CertainRejection`; the Domain classifier distinguishes `401`
///   auth-expired from generic rejection, and `403`/`429` keep their codes)
/// - caller cancellation observed *before* dispatch -> `CancelledBeforeSend`
///   (definitely not sent; maps to no Domain `SendOutcome`, no delivery row)
/// - ambiguous / post-dispatch failures (timeout or caller cancellation after
///   dispatch, `HttpRequestException`/dropped connection, `5xx`, `3xx`, `408`,
///   oversized or malformed/unparseable `2xx` without a confirming id) ->
///   `Uncertain` (Domain `Ambiguous`): the message may already have been
///   accepted, so it must never be auto-retried.
///
/// Zero logging of access tokens, recipient addresses, reading content, or
/// provider error bodies anywhere in this module.
module LexScholar.Infrastructure.GmailSendClient

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open LexScholar.Domain

[<Literal>]
let maximumResponseBytes = 1_048_576

[<Literal>]
let sendEndpoint = "https://gmail.googleapis.com/gmail/v1/users/me/messages/send"

let private requestTimeout = TimeSpan.FromSeconds(30.0)

/// Closed client-level outcome of the single submission. `DefiniteFailure`
/// carries the HTTP status code so `401` (revoked/expired), `403`
/// (scope/permission), and `429` (rate limit) stay distinguishable downstream.
[<RequireQualifiedAccess>]
type GmailSendOutcome =
    | Sent of messageId: string
    | DefiniteFailure of statusCode: int
    | Uncertain
    | CancelledBeforeSend

/// Maps the closed client outcome onto the Domain classifier input. Returns
/// `None` only for `CancelledBeforeSend`, which never reached Gmail and must
/// not produce a delivery row (pre-submission failure, research R4).
let toSendOutcome (outcome: GmailSendOutcome) : SendOutcome option =
    match outcome with
    | GmailSendOutcome.Sent messageId -> Some (SendOutcome.AcceptedResponse (Some messageId))
    | GmailSendOutcome.DefiniteFailure statusCode -> Some (SendOutcome.CertainRejection statusCode)
    | GmailSendOutcome.Uncertain -> Some SendOutcome.Ambiguous
    | GmailSendOutcome.CancelledBeforeSend -> None

let createHandler () : HttpMessageHandler =
    new SocketsHttpHandler(AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(15.0))

/// Base64url (no padding) of UTF-8 text, delegating to Domain `Mime`.
let base64UrlEncodeUtf8 (value: string) : string = Mime.base64UrlEncodeUtf8 value

/// Builds the full RFC 2822/2045 message text via Domain `Mime.buildMessage`.
/// `To` is the validated `recipient` (PR #301); no `From` is set (Gmail
/// applies the authenticated sender); every dynamic string is
/// header-sanitized or HTML-encoded by the Domain builder.
let buildMessage
    (boundary: string)
    (recipient: RecipientEmail)
    (subjectProjectName: string)
    (readingBodyText: string)
    (sources: ReadingSource list)
    : string =
    Mime.buildMessage boundary recipient subjectProjectName readingBodyText sources

/// Builds the Gmail API `raw` value: base64url-without-padding of the message.
let buildRawMessage
    (boundary: string)
    (recipient: RecipientEmail)
    (subjectProjectName: string)
    (readingBodyText: string)
    (sources: ReadingSource list)
    : string =
    Mime.base64UrlEncodeUtf8 (buildMessage boundary recipient subjectProjectName readingBodyText sources)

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

let private parseMessageId (bytes: byte array) : string option =
    try
        use doc = JsonDocument.Parse bytes
        let root = doc.RootElement
        if root.ValueKind <> JsonValueKind.Object then None
        else
            match root.TryGetProperty "id" with
            | true, v when v.ValueKind = JsonValueKind.String ->
                let id = v.GetString()
                if String.IsNullOrWhiteSpace id then None else Some (id.Trim())
            | _ -> None
    with _ -> None

let private classifyStatus (status: HttpStatusCode) : GmailSendOutcome =
    let code = int status
    if code >= 200 && code <= 299 then
        // Caller refines a 2xx by parsing the body for a confirming id.
        GmailSendOutcome.Uncertain
    elif code = 408 then
        // Request-timeout is not a certain rejection (cf. Domain classifier).
        GmailSendOutcome.Uncertain
    elif code >= 400 && code <= 499 then
        GmailSendOutcome.DefiniteFailure code
    else
        // 3xx (redirects off), 5xx, and any out-of-range code: unverifiable.
        GmailSendOutcome.Uncertain

/// Submits exactly one Gmail `messages.send` request. There is deliberately
/// no retry loop, backoff, or resubmission on any branch.
let send
    (client: HttpClient)
    (accessToken: string)
    (raw: string)
    (ct: CancellationToken)
    : Task<GmailSendOutcome> = task {
    if ct.IsCancellationRequested then
        return GmailSendOutcome.CancelledBeforeSend
    elif String.IsNullOrWhiteSpace accessToken || String.IsNullOrWhiteSpace raw then
        // Local pre-send validation failure: nothing was dispatched.
        return GmailSendOutcome.DefiniteFailure 400
    else
        use timeout = CancellationTokenSource.CreateLinkedTokenSource ct
        timeout.CancelAfter requestTimeout
        use request = new HttpRequestMessage(HttpMethod.Post, sendEndpoint)
        request.Headers.Authorization <- AuthenticationHeaderValue("Bearer", accessToken)
        request.Headers.Accept.ParseAdd("application/json")
        let payload =
            let obj = System.Text.Json.Nodes.JsonObject()
            obj.["raw"] <- System.Text.Json.Nodes.JsonValue.Create(raw)
            obj.ToJsonString()
        request.Content <- new StringContent(payload, Encoding.UTF8, "application/json")
        try
            let! response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            use response = response
            let code = int response.StatusCode
            if code >= 200 && code <= 299 then
                let! bodyBytes = readBounded response.Content maximumResponseBytes timeout.Token
                match bodyBytes with
                | None -> return GmailSendOutcome.Uncertain
                | Some bytes ->
                    match parseMessageId bytes with
                    | Some messageId -> return GmailSendOutcome.Sent messageId
                    | None -> return GmailSendOutcome.Uncertain
            else
                return classifyStatus response.StatusCode
        with
        | :? OperationCanceledException ->
            // Either the internal 30s timeout fired, or the caller cancelled
            // after dispatch began: the message may already have been
            // accepted, so this is ambiguous and must never be retried.
            // (Pre-dispatch caller cancellation is handled above.)
            return GmailSendOutcome.Uncertain
        | _ ->
            // Transport failure / dropped connection after dispatch began.
            return GmailSendOutcome.Uncertain }

/// Convenience composition: build `raw` via Domain `Mime`, then submit once.
let sendReading
    (client: HttpClient)
    (accessToken: string)
    (boundary: string)
    (recipient: RecipientEmail)
    (subjectProjectName: string)
    (readingBodyText: string)
    (sources: ReadingSource list)
    (ct: CancellationToken)
    : Task<GmailSendOutcome> =
    if ct.IsCancellationRequested then
        Task.FromResult GmailSendOutcome.CancelledBeforeSend
    else
        send client accessToken (buildRawMessage boundary recipient subjectProjectName readingBodyText sources) ct
