/// Google Docs v1 read-only document fetcher and recursive multi-tab parser (F007 T004).
/// Requests strictly `GET /v1/documents/{id}?includeTabsContent=true` with no redirects,
/// bounded response size, and zero logging of tokens, titles, or document text.
module LexScholar.Infrastructure.GoogleDocsClient

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Logging
open LexScholar.Application
open LexScholar.Domain

[<Literal>]
let maximumResponseBytes = 10_485_760

let private requestTimeout = TimeSpan.FromSeconds(30.0)

let createHandler () : HttpMessageHandler =
    new SocketsHttpHandler(AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(15.0))

let private readBounded (content: HttpContent) (limit: int) (ct: CancellationToken) : Task<byte array option> = task {
    let! stream = content.ReadAsStreamAsync(ct)
    use _ = stream
    use buffer = new MemoryStream()
    let chunk = Array.zeroCreate<byte> 8192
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

let private extractParagraphText (paragraph: JsonElement) : string =
    match paragraph.TryGetProperty "elements" with
    | true, elements when elements.ValueKind = JsonValueKind.Array ->
        let sb = StringBuilder()
        for el in elements.EnumerateArray() do
            match el.TryGetProperty "textRun" with
            | true, run when run.ValueKind = JsonValueKind.Object ->
                match run.TryGetProperty "content" with
                | true, text when text.ValueKind = JsonValueKind.String ->
                    sb.Append(text.GetString()) |> ignore
                | _ -> ()
            | _ -> ()
        sb.ToString().Replace("\r\n", "\n").Trim()
    | _ -> ""

let private headingLevelOf (paragraph: JsonElement) : int option =
    match paragraph.TryGetProperty "paragraphStyle" with
    | true, style when style.ValueKind = JsonValueKind.Object ->
        match style.TryGetProperty "namedStyleType" with
        | true, kind when kind.ValueKind = JsonValueKind.String ->
            match kind.GetString() with
            | "TITLE" | "HEADING_1" -> Some 1
            | "SUBTITLE" | "HEADING_2" -> Some 2
            | "HEADING_3" -> Some 3
            | "HEADING_4" -> Some 4
            | "HEADING_5" -> Some 5
            | "HEADING_6" -> Some 6
            | _ -> None
        | _ -> None
    | _ -> None

let private listNestingOf (paragraph: JsonElement) : int option =
    match paragraph.TryGetProperty "bullet" with
    | true, bullet when bullet.ValueKind = JsonValueKind.Object ->
        match bullet.TryGetProperty "nestingLevel" with
        | true, level when level.ValueKind = JsonValueKind.Number ->
            match level.TryGetInt32() with
            | true, n when n >= 0 -> Some n
            | _ -> Some 0
        | _ -> Some 0
    | _ -> None

let rec private parseBlocks (contentArray: JsonElement) : GoogleDocBlock list =
    if contentArray.ValueKind <> JsonValueKind.Array then []
    else
        [ for item in contentArray.EnumerateArray() do
            if item.ValueKind = JsonValueKind.Object then
                match item.TryGetProperty "paragraph" with
                | true, para when para.ValueKind = JsonValueKind.Object ->
                    let text = extractParagraphText para
                    if not (String.IsNullOrWhiteSpace text) then
                        match headingLevelOf para with
                        | Some level -> yield GoogleDocBlock.Heading (level, text)
                        | None ->
                            match listNestingOf para with
                            | Some nesting -> yield GoogleDocBlock.ListItem (nesting, text)
                            | None -> yield GoogleDocBlock.Paragraph text
                | _ ->
                    match item.TryGetProperty "table" with
                    | true, table when table.ValueKind = JsonValueKind.Object ->
                        match table.TryGetProperty "tableRows" with
                        | true, rowsEl when rowsEl.ValueKind = JsonValueKind.Array ->
                            let rows =
                                [ for rowEl in rowsEl.EnumerateArray() do
                                    match rowEl.TryGetProperty "tableCells" with
                                    | true, cellsEl when cellsEl.ValueKind = JsonValueKind.Array ->
                                        let cells =
                                            [ for cellEl in cellsEl.EnumerateArray() do
                                                let cellText =
                                                    match cellEl.TryGetProperty "content" with
                                                    | true, cellContent when cellContent.ValueKind = JsonValueKind.Array ->
                                                        [ for cItem in cellContent.EnumerateArray() do
                                                            match cItem.TryGetProperty "paragraph" with
                                                            | true, p when p.ValueKind = JsonValueKind.Object ->
                                                                let t = extractParagraphText p
                                                                if not (String.IsNullOrWhiteSpace t) then yield t
                                                            | _ -> () ]
                                                        |> String.concat " "
                                                    | _ -> ""
                                                yield cellText ]
                                        if not cells.IsEmpty then yield cells
                                    | _ -> () ]
                            if not rows.IsEmpty then yield GoogleDocBlock.Table rows
                        | _ -> ()
                    | _ -> () ]

let rec private parseTab (tabEl: JsonElement) : GoogleDocTab option =
    if tabEl.ValueKind <> JsonValueKind.Object then None
    else
        let tabId, title =
            match tabEl.TryGetProperty "tabProperties" with
            | true, props when props.ValueKind = JsonValueKind.Object ->
                let id =
                    match props.TryGetProperty "tabId" with
                    | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
                    | _ -> "tab"
                let t =
                    match props.TryGetProperty "title" with
                    | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
                    | _ -> ""
                id, t
            | _ -> "tab", ""
        let blocks =
            match tabEl.TryGetProperty "documentTab" with
            | true, docTab when docTab.ValueKind = JsonValueKind.Object ->
                match docTab.TryGetProperty "body" with
                | true, body when body.ValueKind = JsonValueKind.Object ->
                    match body.TryGetProperty "content" with
                    | true, content -> parseBlocks content
                    | _ -> []
                | _ -> []
            | _ -> []
        let children =
            match tabEl.TryGetProperty "childTabs" with
            | true, childArr when childArr.ValueKind = JsonValueKind.Array ->
                [ for child in childArr.EnumerateArray() do
                    match parseTab child with
                    | Some parsed -> yield parsed
                    | None -> () ]
            | _ -> []
        Some
            { TabId = if String.IsNullOrWhiteSpace tabId then "tab" else tabId
              Title = if isNull title then "" else title
              Blocks = blocks
              ChildTabs = children }

let parseDocument (documentId: string) (readAtUtc: DateTimeOffset) (bytes: byte array) : Result<GoogleDocContent, GoogleDocsAccess.GoogleDocsApiError> =
    try
        use doc = JsonDocument.Parse bytes
        let root = doc.RootElement
        if root.ValueKind <> JsonValueKind.Object then
            Error GoogleDocsAccess.GoogleDocsApiError.ServiceUnavailable
        else
            let title =
                match root.TryGetProperty "title" with
                | true, v when v.ValueKind = JsonValueKind.String ->
                    let s = v.GetString()
                    if isNull s then "" else s
                | _ -> ""
            let parsedTabs =
                match root.TryGetProperty "tabs" with
                | true, tabsEl when tabsEl.ValueKind = JsonValueKind.Array ->
                    [ for t in tabsEl.EnumerateArray() do
                        match parseTab t with
                        | Some parsed -> yield parsed
                        | None -> () ]
                | _ -> []
            let tabs =
                if not parsedTabs.IsEmpty then parsedTabs
                else
                    let fallbackBlocks =
                        match root.TryGetProperty "body" with
                        | true, body when body.ValueKind = JsonValueKind.Object ->
                            match body.TryGetProperty "content" with
                            | true, content -> parseBlocks content
                            | _ -> []
                        | _ -> []
                    [ { TabId = "main"; Title = title; Blocks = fallbackBlocks; ChildTabs = [] } ]
            Ok
                { DocumentId = documentId
                  Title = title
                  Url = GoogleDocUrl.canonicalUrl documentId
                  ReadAtUtc = readAtUtc
                  Tabs = tabs }
    with _ ->
        Error GoogleDocsAccess.GoogleDocsApiError.ServiceUnavailable

let fetchDocument
    (logger: ILogger)
    (client: HttpClient)
    (clock: unit -> DateTimeOffset)
    (accessToken: string)
    (documentId: string)
    (ct: CancellationToken)
    : Task<Result<GoogleDocContent, GoogleDocsAccess.GoogleDocsApiError>> = task {
    if not (GoogleDocUrl.isValidDocumentId documentId) then
        return Error GoogleDocsAccess.GoogleDocsApiError.UnsupportedDocument
    else
        use timeout = CancellationTokenSource.CreateLinkedTokenSource ct
        timeout.CancelAfter requestTimeout
        let url = $"https://docs.googleapis.com/v1/documents/{Uri.EscapeDataString documentId}?includeTabsContent=true"
        use request = new HttpRequestMessage(HttpMethod.Get, url)
        request.Headers.Authorization <- AuthenticationHeaderValue("Bearer", accessToken)
        request.Headers.Accept.ParseAdd("application/json")
        try
            let! response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            use response = response
            if response.StatusCode = HttpStatusCode.OK then
                let! bodyBytes = readBounded response.Content maximumResponseBytes timeout.Token
                match bodyBytes with
                | None ->
                    logger.LogWarning("Google Docs response exceeded the maximum allowed size.")
                    return Error GoogleDocsAccess.GoogleDocsApiError.ServiceUnavailable
                | Some bytes ->
                    return parseDocument documentId (clock ()) bytes
            else
                match response.StatusCode with
                | HttpStatusCode.Unauthorized -> return Error GoogleDocsAccess.GoogleDocsApiError.Unauthorized
                | HttpStatusCode.Forbidden -> return Error GoogleDocsAccess.GoogleDocsApiError.AccessDenied
                | HttpStatusCode.NotFound -> return Error GoogleDocsAccess.GoogleDocsApiError.NotFound
                | HttpStatusCode.BadRequest -> return Error GoogleDocsAccess.GoogleDocsApiError.UnsupportedDocument
                | HttpStatusCode.TooManyRequests -> return Error GoogleDocsAccess.GoogleDocsApiError.RateLimited
                | status ->
                    logger.LogWarning("Google Docs request failed with HTTP {StatusCode}.", int status)
                    return Error GoogleDocsAccess.GoogleDocsApiError.ServiceUnavailable
        with
        | :? OperationCanceledException when ct.IsCancellationRequested ->
            return raise (OperationCanceledException(ct))
        | _ ->
            logger.LogWarning("Google Docs request did not complete.")
            return Error GoogleDocsAccess.GoogleDocsApiError.ServiceUnavailable }

let clientFor (logger: ILogger) (client: HttpClient) (clock: unit -> DateTimeOffset) : GoogleDocsAccess.GoogleDocsApiClient =
    { FetchDocument = fetchDocument logger client clock }
