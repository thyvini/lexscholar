namespace LexScholar.Client

open System
open System.Net
open System.Net.Http
open System.Text
open System.Text.Json
open Bolero
open Bolero.Html
open Elmish
open Microsoft.AspNetCore.Components
open Microsoft.AspNetCore.Components.Forms
open Microsoft.AspNetCore.Components.WebAssembly.Http
open Microsoft.JSInterop
open LexScholar.Domain
open LexScholar.Client.Projects

module Api =
    let private deletionJson = JsonSerializerOptions(JsonSerializerDefaults.Web)
    let private deletionRequest (http: HttpClient) (method: HttpMethod) (path: string) body parse = async {
        try
            use request = new HttpRequestMessage(method, path)
            if method = HttpMethod.Post then
                use! tokenResponse = http.GetAsync("api/antiforgery") |> Async.AwaitTask
                tokenResponse.EnsureSuccessStatusCode() |> ignore
                let! tokenBody = tokenResponse.Content.ReadAsStringAsync() |> Async.AwaitTask
                use token = JsonDocument.Parse(tokenBody)
                request.Headers.Add("X-CSRF-TOKEN", token.RootElement.GetProperty("requestToken").GetString())
                request.Content <- new StringContent(body, Encoding.UTF8, "application/json")
            use! response = http.SendAsync(request) |> Async.AwaitTask
            let! text = response.Content.ReadAsStringAsync() |> Async.AwaitTask
            if response.IsSuccessStatusCode then return Ok (parse text)
            else
                use json = JsonDocument.Parse(text)
                if int response.StatusCode = 409 && json.RootElement.GetProperty("code").GetString() = "impact_changed" then
                    return Error (Library.Deletion.ImpactChanged
                        (JsonSerializer.Deserialize<Library.Deletion.Preview>(json.RootElement.GetProperty("preview").GetRawText(), deletionJson)))
                elif method = HttpMethod.Post && path = "api/library/deletions" then
                    return Error (Library.Deletion.admissionFailure (int response.StatusCode) text)
                else return Error Library.Deletion.Unavailable
        with _ -> return Error Library.Deletion.Unavailable }

    let deletionPreview http ids =
        deletionRequest http HttpMethod.Post "api/library/deletions/preview"
            (JsonSerializer.Serialize({| documentIds = ids |}, deletionJson))
            (fun text -> JsonSerializer.Deserialize<Library.Deletion.Preview>(text, deletionJson))

    let private pendingDeletionKey = "lexscholar.pending-deletion"
    let forgetDeletion (javascript: IJSRuntime) (pending: Library.Deletion.Confirmation) = async {
        try
            return! javascript.InvokeAsync<bool>("lexScholarLibraryDeletion.clearIfMatching",
                        JsonSerializer.Serialize(pending, deletionJson)).AsTask() |> Async.AwaitTask
        with _ -> return false }

    let confirmDeletion http (javascript: IJSRuntime) (pending: Library.Deletion.Confirmation) = async {
        try
            let body = JsonSerializer.Serialize(pending, deletionJson)
            // Persist BEFORE the request. If this fails, no destructive request
            // is sent; after a lost response/reload the exact UUID is retained.
            do! javascript.InvokeVoidAsync("sessionStorage.setItem", pendingDeletionKey, body).AsTask() |> Async.AwaitTask
            let! result = deletionRequest http HttpMethod.Post "api/library/deletions" body ignore
            match result with
            | Ok () | Error Library.Deletion.NoIntent | Error (Library.Deletion.ImpactChanged _) ->
                let! cleared = forgetDeletion javascript pending
                return if cleared then result else Error Library.Deletion.Unavailable
            | _ -> return result
        with _ -> return Error Library.Deletion.Unavailable }

    let deletions http (javascript: IJSRuntime) = async {
        let! restored = async {
            try
                let! body = javascript.InvokeAsync<string>("sessionStorage.getItem", pendingDeletionKey).AsTask() |> Async.AwaitTask
                return Ok (if String.IsNullOrWhiteSpace body then None else Some (JsonSerializer.Deserialize<Library.Deletion.Confirmation>(body, deletionJson)))
            with _ -> return Error Library.Deletion.Unavailable }
        match restored with
        | Error failure -> return Error failure, None
        | Ok restored ->
            let! result = deletionRequest http HttpMethod.Get "api/library/deletions" ""
                              (fun text -> JsonSerializer.Deserialize<Library.Deletion.Outcome list>(text, deletionJson))
            return result, restored }

    let mutateDeletion http id action =
        deletionRequest http HttpMethod.Post $"api/library/deletions/{id:D}/{action}" "{}" ignore

    let exportLibrary (javascript: IJSRuntime) = async {
        try
            let! result = javascript.InvokeAsync<string>("lexScholarLibraryExport.download").AsTask() |> Async.AwaitTask
            if result = "received" then return Ok ()
            else
                use json = JsonDocument.Parse(result)
                let root = json.RootElement
                return Error (Library.parseExportFailure (root.GetProperty("status").GetInt32()) (root.GetProperty("body").GetString()))
        with _ -> return Error Library.ExportRequestFailed
    }

    let parseFailure (status: HttpStatusCode) (body: string) =
        try
            use json = JsonDocument.Parse(body)
            let mutable code = Unchecked.defaultof<JsonElement>
            if json.RootElement.TryGetProperty("code", &code) then
                match int status, code.GetString() with
                | 400, "invalid_name" -> InvalidName
                | 409, "duplicate_project_name" -> DuplicateName
                | 404, "not_found" -> NotFound
                | _ -> RequestFailed
            else RequestFailed
        with _ -> RequestFailed

    let load (http: HttpClient) = async {
        try
            use! response = http.GetAsync("api/projects") |> Async.AwaitTask
            if not response.IsSuccessStatusCode then return Error RequestFailed
            else
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
                use json = JsonDocument.Parse(body)
                let root = json.RootElement
                let active = root.GetProperty("activeProjectId")
                let projects =
                    root.GetProperty("projects").EnumerateArray()
                    |> Seq.map (fun p -> { Id = p.GetProperty("id").GetGuid(); Name = p.GetProperty("name").GetString() })
                    |> Seq.toList
                return Ok { Projects = projects; Active = if active.ValueKind = JsonValueKind.Null then None else Some(active.GetGuid()) }
        with _ -> return Error RequestFailed }

    let mutate (http: HttpClient) (method: HttpMethod) (path: string) (body: string option) = async {
        try
            use! tokenResponse = http.GetAsync("api/antiforgery") |> Async.AwaitTask
            if not tokenResponse.IsSuccessStatusCode then return Error RequestFailed
            else
                let! tokenBody = tokenResponse.Content.ReadAsStringAsync() |> Async.AwaitTask
                use tokenJson = JsonDocument.Parse(tokenBody)
                let token = tokenJson.RootElement.GetProperty("requestToken").GetString()
                use request = new HttpRequestMessage(method, path)
                request.Headers.Add("X-CSRF-TOKEN", token)
                body |> Option.iter (fun value -> request.Content <- new StringContent(value, Encoding.UTF8, "application/json"))
                use! response = http.SendAsync(request) |> Async.AwaitTask
                if response.IsSuccessStatusCode then return Ok ()
                else
                    let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
                    return Error (parseFailure response.StatusCode body)
        with _ -> return Error RequestFailed }

    // Library requests. Failures map through Library.parseFailure, which never
    // shows response details.

    let private libraryDocument (element: JsonElement) : Library.Document =
        { Id = element.GetProperty("id").GetGuid()
          FileName = element.GetProperty("originalFileName").GetString()
          PageCount = element.GetProperty("pageCount").GetInt32()
          ContentUrl = element.GetProperty("contentUrl").GetString() }

    let private role (value: string) =
        match value with
        | "FocusedSource" -> FocusedSource
        | "ReferenceSource" -> ReferenceSource
        | other -> failwithf "Unknown role %s" other

    let private roleName = function
        | FocusedSource -> "FocusedSource"
        | ReferenceSource -> "ReferenceSource"

    let private getArray (http: HttpClient) (path: string) (parse: JsonElement -> 'a) = async {
        try
            use! response = http.GetAsync(path) |> Async.AwaitTask
            let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
            if not response.IsSuccessStatusCode then return Error (Library.parseFailure (int response.StatusCode) body)
            else
                use json = JsonDocument.Parse(body)
                return Ok (json.RootElement.EnumerateArray() |> Seq.map parse |> Seq.toList)
        with _ -> return Error Library.RequestFailed }

    /// Sends one unsafe request with a fresh antiforgery token; returns the
    /// success status and body.
    let private send (http: HttpClient) (method: HttpMethod) (path: string) (content: HttpContent option) = async {
        try
            use! tokenResponse = http.GetAsync("api/antiforgery") |> Async.AwaitTask
            if not tokenResponse.IsSuccessStatusCode then return Error Library.RequestFailed
            else
                let! tokenBody = tokenResponse.Content.ReadAsStringAsync() |> Async.AwaitTask
                use tokenJson = JsonDocument.Parse(tokenBody)
                use request = new HttpRequestMessage(method, path)
                request.Headers.Add("X-CSRF-TOKEN", tokenJson.RootElement.GetProperty("requestToken").GetString())
                content |> Option.iter (fun body -> request.Content <- body)
                use! response = http.SendAsync(request) |> Async.AwaitTask
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
                if response.IsSuccessStatusCode then return Ok (response.StatusCode, body)
                else return Error (Library.parseFailure (int response.StatusCode) body)
        with _ -> return Error Library.RequestFailed }

    let libraryDocuments (http: HttpClient) = getArray http "api/documents" libraryDocument

    let projectDocuments (http: HttpClient) (projectId: Guid) =
        getArray http $"api/projects/{projectId:D}/documents" (fun item ->
            { Library.Association.Document = libraryDocument (item.GetProperty("document"))
              Library.Association.Role = role (item.GetProperty("role").GetString()) })

    let upload (http: HttpClient) (file: IBrowserFile) = async {
        try
            // The server enforces the configured byte limit, so the client does not cap the upload.
            use stream = file.OpenReadStream(Int64.MaxValue)
            use content = new MultipartFormDataContent()
            let part = new StreamContent(stream)
            part.Headers.ContentType <- Headers.MediaTypeHeaderValue("application/pdf")
            content.Add(part, "file", file.Name)
            match! send http HttpMethod.Post "api/documents" (Some (content :> HttpContent)) with
            | Error error -> return Error error
            | Ok (status, body) ->
                use json = JsonDocument.Parse(body)
                let document = libraryDocument json.RootElement
                return Ok (if status = HttpStatusCode.Created then Library.Imported document else Library.Reused document)
        with _ -> return Error Library.RequestFailed }

    let associate (http: HttpClient) (projectId: Guid) (documentId: Guid) (documentRole: DocumentRole) = async {
        let body = JsonSerializer.Serialize({| documentId = documentId; role = roleName documentRole |})
        let content = new StringContent(body, Encoding.UTF8, "application/json") :> HttpContent
        let! result = send http HttpMethod.Post $"api/projects/{projectId:D}/documents" (Some content)
        return result |> Result.map ignore }

    let removeAssociation (http: HttpClient) (projectId: Guid) (documentId: Guid) = async {
        let! result = send http HttpMethod.Delete $"api/projects/{projectId:D}/documents/{documentId:D}" None
        return result |> Result.map ignore }

    let changeRole (http: HttpClient) (projectId: Guid) (documentId: Guid) documentRole = async {
        let body = JsonSerializer.Serialize({| role = roleName documentRole |})
        let content = new StringContent(body, Encoding.UTF8, "application/json") :> HttpContent
        let! result = send http HttpMethod.Patch $"api/projects/{projectId:D}/documents/{documentId:D}" (Some content)
        return result |> Result.map ignore |> Result.mapError (function
            | Library.NotFound -> Library.NotFound
            | Library.InvalidRole -> Library.InvalidRole
            | _ -> Library.RequestFailed) }

    /// Requests a summary. The server answers with the job's state (202, or 200 when one exists); nothing is streamed and
    /// leaving the document does not abort the request. Failures never show response details.
    /// The state of the pair's summary job: None when the server has nothing (404); Error when it could not be asked.
    let summaryStateAt suffix (http: HttpClient) (projectId: Guid) (documentId: Guid) : Async<Result<Summary.Remote option, unit>> = async {
        try
            use! response = http.GetAsync($"api/projects/{projectId:D}/documents/{documentId:D}/summary{suffix}") |> Async.AwaitTask
            if response.StatusCode = HttpStatusCode.NotFound then return Ok None
            elif not response.IsSuccessStatusCode then return Error ()
            else
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
                match SummaryStatus.parseRemote body with
                | Some remote -> return Ok (Some remote)
                | None -> return Error ()
        with _ -> return Error () }

    let summaryState http project document = summaryStateAt "" http project document

    /// The status of every summary, for the list markers; Error when it could not be read.
    let summaryStatuses (http: HttpClient) : Async<Result<SummaryStatus.StatusEntry list, unit>> = async {
        try
            use! response = http.GetAsync("api/summaries") |> Async.AwaitTask
            if not response.IsSuccessStatusCode then return Error ()
            else
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
                match SummaryStatus.parseStatuses body with
                | Some entries -> return Ok entries
                | None -> return Error ()
        with _ -> return Error () }

    /// Deletes the pair's finished or failed summary on the server (idempotent); false when it could not be deleted.
    let dismissSummaryAt replacement (http: HttpClient) (projectId: Guid) (documentId: Guid) : Async<bool> = async {
        try
            use! tokenResponse = http.GetAsync("api/antiforgery") |> Async.AwaitTask
            if not tokenResponse.IsSuccessStatusCode then return false
            else
                let! tokenBody = tokenResponse.Content.ReadAsStringAsync() |> Async.AwaitTask
                use tokenJson = JsonDocument.Parse(tokenBody)
                let suffix = if replacement then "/cancel" else ""
                let method = if replacement then HttpMethod.Post else HttpMethod.Delete
                use request = new HttpRequestMessage(method, $"api/projects/{projectId:D}/documents/{documentId:D}/summary{suffix}")
                request.Headers.Add("X-CSRF-TOKEN", tokenJson.RootElement.GetProperty("requestToken").GetString())
                use! response = http.SendAsync request |> Async.AwaitTask
                return response.IsSuccessStatusCode
        with _ -> return false }

    let dismissSummary http project document = dismissSummaryAt false http project document

    let summarize replacement (http: HttpClient) (projectId: Guid) (documentId: Guid) (confirmSend: bool) (instruction: string option) (selectedPages: int list) (cancellation: Threading.CancellationToken) : Async<Result<Summary.Remote, Summary.Failure>> = async {
        try
            use! tokenResponse = http.GetAsync("api/antiforgery", cancellation) |> Async.AwaitTask
            if not tokenResponse.IsSuccessStatusCode then return Error Summary.RequestFailed
            else
                let! tokenBody = tokenResponse.Content.ReadAsStringAsync() |> Async.AwaitTask
                use tokenJson = JsonDocument.Parse(tokenBody)
                let suffix = if replacement then "/regenerate" else ""
                use request = new HttpRequestMessage(HttpMethod.Post, $"api/projects/{projectId:D}/documents/{documentId:D}/summary{suffix}")
                request.Headers.Add("X-CSRF-TOKEN", tokenJson.RootElement.GetProperty("requestToken").GetString())
                request.Content <- new StringContent(SummaryStatus.requestBodyWithInstructionAndPages confirmSend instruction selectedPages, Encoding.UTF8, "application/json")
                use! response = http.SendAsync(request, cancellation) |> Async.AwaitTask
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
                if not response.IsSuccessStatusCode then return Error (SummaryStatus.failureOfBody body)
                else
                    match SummaryStatus.parseRemote body with
                    | Some remote -> return Ok remote
                    | None -> return Error Summary.RequestFailed
        with _ -> return Error Summary.RequestFailed }

module ProviderApi =
    let private parsePayload (body: string) : SummaryProvider.Payload =
        use document = JsonDocument.Parse(body)
        let root = document.RootElement
        let presets : SummaryProvider.Preset list =
            [ for item in root.GetProperty("presets").EnumerateArray() ->
                { Provider = item.GetProperty("provider").GetString()
                  Label = item.GetProperty("label").GetString()
                  Endpoint = item.GetProperty("endpoint").GetString()
                  DefaultModel = item.GetProperty("defaultModel").GetString()
                  RequiresApiKey = item.GetProperty("requiresApiKey").GetBoolean()
                  IsLocal = item.GetProperty("isLocal").GetBoolean() } ]
        let activeElement = root.GetProperty("active")
        let active : SummaryProvider.Active option =
            if activeElement.ValueKind = JsonValueKind.Null then None
            else
                Some
                    { Provider = activeElement.GetProperty("provider").GetString()
                      Label = activeElement.GetProperty("label").GetString()
                      Endpoint = activeElement.GetProperty("endpoint").GetString()
                      Host = activeElement.GetProperty("host").GetString()
                      Model = activeElement.GetProperty("model").GetString()
                      IsLocal = activeElement.GetProperty("isLocal").GetBoolean()
                      HasApiKey = activeElement.GetProperty("hasApiKey").GetBoolean()
                      Confirmed = activeElement.GetProperty("confirmed").GetBoolean() }
        { SummaryProvider.Presets = presets; SummaryProvider.Active = active }

    let fetch (http: HttpClient) : Async<Result<SummaryProvider.Payload, unit>> = async {
        try
            use! response = http.GetAsync("api/summary/provider") |> Async.AwaitTask
            if not response.IsSuccessStatusCode then return Error ()
            else
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
                return Ok (parsePayload body)
        with _ -> return Error () }

    let private sendUnsafe (http: HttpClient) (method: HttpMethod) (path: string) (content: HttpContent option) = async {
        try
            use! tokenResponse = http.GetAsync("api/antiforgery") |> Async.AwaitTask
            if not tokenResponse.IsSuccessStatusCode then return None
            else
                let! tokenBody = tokenResponse.Content.ReadAsStringAsync() |> Async.AwaitTask
                use tokenJson = JsonDocument.Parse(tokenBody)
                use request = new HttpRequestMessage(method, path)
                request.Headers.Add("X-CSRF-TOKEN", tokenJson.RootElement.GetProperty("requestToken").GetString())
                content |> Option.iter (fun body -> request.Content <- body)
                use! response = http.SendAsync(request) |> Async.AwaitTask
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
                return Some (int response.StatusCode, body)
        with _ -> return None }

    let save (http: HttpClient) (req: SummaryProvider.SaveRequest) : Async<Result<SummaryProvider.Payload, SummaryProvider.ValidationProblem>> = async {
        let fields = Collections.Generic.Dictionary<string, obj>()
        fields["provider"] <- box req.Provider
        req.Endpoint |> Option.iter (fun ep -> fields["endpoint"] <- box ep)
        fields["model"] <- box req.Model
        req.ApiKey |> Option.iter (fun key -> fields["apiKey"] <- box key)
        if req.ClearApiKey then fields["clearApiKey"] <- box true
        let json = JsonSerializer.Serialize fields
        use content = new StringContent(json, Encoding.UTF8, "application/json")
        match! sendUnsafe http HttpMethod.Put "api/summary/provider" (Some (content :> HttpContent)) with
        | Some (200, body) ->
            try return Ok (parsePayload body)
            with _ -> return Error SummaryProvider.RequestFailed
        | Some (400, body) ->
            try
                use doc = JsonDocument.Parse(body)
                let mutable reason = Unchecked.defaultof<JsonElement>
                let value =
                    if doc.RootElement.TryGetProperty("reason", &reason) && reason.ValueKind = JsonValueKind.String then
                        Some (reason.GetString())
                    else None
                return Error (SummaryProvider.problemOfReason value)
            with _ -> return Error SummaryProvider.RequestFailed
        | _ -> return Error SummaryProvider.RequestFailed }

    let remove (http: HttpClient) : Async<Result<unit, unit>> = async {
        match! sendUnsafe http HttpMethod.Delete "api/summary/provider" None with
        | Some (status, _) when status >= 200 && status < 300 -> return Ok ()
        | _ -> return Error () }

module GoogleDocsApi =
    let private parseStatus (body: string) : GoogleDocs.ConnectionStatus =
        use document = JsonDocument.Parse(body)
        let root = document.RootElement
        let clientId =
            match root.TryGetProperty("clientId") with
            | true, v when v.ValueKind = JsonValueKind.String -> Some (v.GetString())
            | _ -> None
        { ClientConfigured = root.GetProperty("clientConfigured").GetBoolean()
          ClientId = clientId
          Connected = root.GetProperty("connected").GetBoolean() }

    let private parseLink (element: JsonElement) : GoogleDocs.LinkedDoc =
        { DocumentId = element.GetProperty("documentId").GetString()
          Url = element.GetProperty("url").GetString()
          LinkedUtc = DateTimeOffset.Parse(element.GetProperty("linkedUtc").GetString(), Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.RoundtripKind) }

    let private parseBlock (element: JsonElement) : GoogleDocBlock option =
        match element.GetProperty("kind").GetString() with
        | "heading" ->
            Some (GoogleDocBlock.Heading (element.GetProperty("level").GetInt32(), element.GetProperty("text").GetString()))
        | "paragraph" ->
            Some (GoogleDocBlock.Paragraph (element.GetProperty("text").GetString()))
        | "listItem" ->
            Some (GoogleDocBlock.ListItem (element.GetProperty("nestingLevel").GetInt32(), element.GetProperty("text").GetString()))
        | "table" ->
            let rows =
                [ for row in element.GetProperty("rows").EnumerateArray() ->
                    [ for cell in row.EnumerateArray() -> cell.GetString() ] ]
            Some (GoogleDocBlock.Table rows)
        | _ -> None

    let rec private parseTab (element: JsonElement) : GoogleDocTab =
        let blocks =
            [ for item in element.GetProperty("blocks").EnumerateArray() do
                match parseBlock item with
                | Some block -> yield block
                | None -> () ]
        let children =
            [ for child in element.GetProperty("childTabs").EnumerateArray() -> parseTab child ]
        { TabId = element.GetProperty("tabId").GetString()
          Title = element.GetProperty("title").GetString()
          Blocks = blocks
          ChildTabs = children }

    let private parseContent (body: string) : GoogleDocContent =
        use document = JsonDocument.Parse(body)
        let root = document.RootElement
        let tabs = [ for tab in root.GetProperty("tabs").EnumerateArray() -> parseTab tab ]
        { DocumentId = root.GetProperty("documentId").GetString()
          Title = root.GetProperty("title").GetString()
          Url = root.GetProperty("url").GetString()
          ReadAtUtc = DateTimeOffset.Parse(root.GetProperty("readAtUtc").GetString(), Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.RoundtripKind)
          Tabs = tabs }

    let private tryJsonString (body: string) (propertyName: string) : string option =
        try
            use doc = JsonDocument.Parse(body)
            let mutable prop = Unchecked.defaultof<JsonElement>
            if doc.RootElement.TryGetProperty(propertyName, &prop) && prop.ValueKind = JsonValueKind.String then
                Some (prop.GetString())
            else None
        with _ -> None

    let private sendUnsafe (http: HttpClient) (method: HttpMethod) (path: string) (content: HttpContent option) = async {
        try
            use! tokenResponse = http.GetAsync("api/antiforgery") |> Async.AwaitTask
            if not tokenResponse.IsSuccessStatusCode then return None
            else
                let! tokenBody = tokenResponse.Content.ReadAsStringAsync() |> Async.AwaitTask
                use tokenJson = JsonDocument.Parse(tokenBody)
                use request = new HttpRequestMessage(method, path)
                request.Headers.Add("X-CSRF-TOKEN", tokenJson.RootElement.GetProperty("requestToken").GetString())
                content |> Option.iter (fun body -> request.Content <- body)
                use! response = http.SendAsync(request) |> Async.AwaitTask
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
                return Some (int response.StatusCode, body)
        with _ -> return None }

    let fetchConnection (http: HttpClient) : Async<Result<GoogleDocs.ConnectionStatus, unit>> = async {
        try
            use! response = http.GetAsync("api/google/connection") |> Async.AwaitTask
            if not response.IsSuccessStatusCode then return Error ()
            else
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
                return Ok (parseStatus body)
        with _ -> return Error () }

    let saveClient (http: HttpClient) (req: GoogleDocs.ClientSaveRequest) : Async<Result<GoogleDocs.ConnectionStatus, GoogleDocs.ClientProblem>> = async {
        let fields = Collections.Generic.Dictionary<string, obj>()
        fields["clientId"] <- box req.ClientId
        req.ClientSecret |> Option.iter (fun s -> fields["clientSecret"] <- box s)
        use content = new StringContent(JsonSerializer.Serialize fields, Encoding.UTF8, "application/json")
        match! sendUnsafe http HttpMethod.Put "api/google/client" (Some (content :> HttpContent)) with
        | Some (200, body) ->
            try return Ok (parseStatus body)
            with _ -> return Error GoogleDocs.ClientProblem.RequestFailed
        | Some (400, body) ->
            return Error (GoogleDocs.clientProblemOfReason (tryJsonString body "reason"))
        | _ -> return Error GoogleDocs.ClientProblem.RequestFailed }

    let requestAuthorizationUrl (http: HttpClient) (includeEmail: bool) : Async<Result<string, unit>> = async {
        let path = if includeEmail then "api/google/connect?includeEmail=true" else "api/google/connect"
        match! sendUnsafe http HttpMethod.Post path None with
        | Some (200, body) ->
            match tryJsonString body "authorizationUrl" with
            | Some url when not (String.IsNullOrWhiteSpace url) -> return Ok url
            | _ -> return Error ()
        | _ -> return Error () }

    let disconnect (http: HttpClient) : Async<Result<bool, unit>> = async {
        match! sendUnsafe http HttpMethod.Delete "api/google/connection" None with
        | Some (200, body) ->
            try
                use doc = JsonDocument.Parse(body)
                return Ok (doc.RootElement.GetProperty("revoked").GetBoolean())
            with _ -> return Error ()
        | _ -> return Error () }

    let fetchProjectLink (http: HttpClient) (projectId: Guid) : Async<Result<GoogleDocs.LinkedDoc option, unit>> = async {
        try
            use! response = http.GetAsync($"api/projects/{projectId:D}/google-doc") |> Async.AwaitTask
            if not response.IsSuccessStatusCode then return Error ()
            else
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
                use doc = JsonDocument.Parse(body)
                let linked = doc.RootElement.GetProperty("linked")
                if linked.ValueKind = JsonValueKind.Null then return Ok None
                else return Ok (Some (parseLink linked))
        with _ -> return Error () }

    let saveProjectLink (http: HttpClient) (projectId: Guid) (url: string) : Async<Result<GoogleDocs.LinkedDoc, GoogleDocs.LinkProblem>> = async {
        use content = new StringContent(JsonSerializer.Serialize({| url = url |}), Encoding.UTF8, "application/json")
        match! sendUnsafe http HttpMethod.Put $"api/projects/{projectId:D}/google-doc" (Some (content :> HttpContent)) with
        | Some (200, body) ->
            try
                use doc = JsonDocument.Parse(body)
                return Ok (parseLink (doc.RootElement.GetProperty("linked")))
            with _ -> return Error GoogleDocs.LinkProblem.RequestFailed
        | Some (404, _) -> return Error GoogleDocs.LinkProblem.ProjectNotFound
        | Some (400, body) -> return Error (GoogleDocs.linkProblemOfReason (tryJsonString body "reason"))
        | _ -> return Error GoogleDocs.LinkProblem.RequestFailed }

    let deleteProjectLink (http: HttpClient) (projectId: Guid) : Async<Result<unit, unit>> = async {
        match! sendUnsafe http HttpMethod.Delete $"api/projects/{projectId:D}/google-doc" None with
        | Some (status, _) when status >= 200 && status < 300 -> return Ok ()
        | _ -> return Error () }

    let readDocument (http: HttpClient) (projectId: Guid) : Async<Result<GoogleDocContent, GoogleDocs.ReadProblem>> = async {
        match! sendUnsafe http HttpMethod.Post $"api/projects/{projectId:D}/google-doc/read" None with
        | Some (200, body) ->
            try return Ok (parseContent body)
            with _ -> return Error GoogleDocs.ReadProblem.RequestFailed
        | Some (_, body) ->
            return Error (GoogleDocs.readProblemOfCode (tryJsonString body "code"))
        | None -> return Error GoogleDocs.ReadProblem.RequestFailed }

/// HTTP client for the local retrieval endpoints (F008 US1): search, coverage,
/// per-document index status and reindex. Failures never carry response details.
module RetrievalApi =
    let private scopeQuery (scope: Retrieval.Scope) =
        match scope with
        | Retrieval.Scope.Library -> "scope=library"
        | Retrieval.Scope.Project projectId -> $"scope=project&projectId={projectId:D}"
        | Retrieval.Scope.Document documentId -> $"scope=document&documentId={documentId:D}"

    let private scopeOf (name: string) (projectId: string) (documentId: string) =
        match name, projectId, documentId with
        | "project", id, _ when not (isNull id) -> Retrieval.Scope.Project (Guid.Parse id)
        | "document", _, id when not (isNull id) -> Retrieval.Scope.Document (Guid.Parse id)
        | _ -> Retrieval.Scope.Library

    let private coverageOf (element: JsonElement) : Retrieval.Coverage =
        { TotalDocuments = element.GetProperty("totalDocuments").GetInt32()
          IndexedDocuments = element.GetProperty("indexedDocuments").GetInt32()
          PendingDocuments = element.GetProperty("pendingDocuments").GetInt32()
          FailedDocuments = element.GetProperty("failedDocuments").GetInt32()
          UnreadablePages = element.GetProperty("unreadablePages").GetInt32()
          DocumentsWithUnreadablePages = element.GetProperty("documentsWithUnreadablePages").GetInt32()
          FullyUnreadableDocuments = element.GetProperty("fullyUnreadableDocuments").GetInt32() }

    let private snippetSegment (element: JsonElement) : Retrieval.SnippetSegment =
        { Text = element.GetProperty("text").GetString()
          IsMatch = element.GetProperty("isMatch").GetBoolean() }

    let private hit (element: JsonElement) : Retrieval.SearchHit =
        { DocumentId = element.GetProperty("documentId").GetGuid()
          OriginalFileName = element.GetProperty("originalFileName").GetString()
          PageCount = element.GetProperty("pageCount").GetInt32()
          PageNumber = element.GetProperty("pageNumber").GetInt32()
          ContentUrl = element.GetProperty("contentUrl").GetString()
          PageUrl = element.GetProperty("pageUrl").GetString()
          Score = element.GetProperty("score").GetDouble()
          Snippet = element.GetProperty("snippet").EnumerateArray() |> Seq.map snippetSegment |> Seq.toList }

    let private optionalString (element: JsonElement) (name: string) =
        let mutable value = Unchecked.defaultof<JsonElement>
        if element.TryGetProperty(name, &value) && value.ValueKind = JsonValueKind.String then Some (value.GetString())
        else None

    let private problemOf (status: int) (body: string) =
        try
            use json = JsonDocument.Parse(body)
            let root = json.RootElement
            let code = optionalString root "code"
            let reason = optionalString root "reason"
            match status, code with
            | 404, Some "not_found" -> Retrieval.RetrievalProblem.DocumentNotFound
            | _ -> Retrieval.problemOfCode code reason
        with _ -> Retrieval.RetrievalProblem.Transport

    let search (http: HttpClient) (scope: Retrieval.Scope) (query: string) (limit: int) (offset: int) = async {
        try
            let path = $"api/retrieval/search?q={Uri.EscapeDataString query}&{scopeQuery scope}&limit={limit}&offset={offset}"
            use! response = http.GetAsync(path) |> Async.AwaitTask
            let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
            if not response.IsSuccessStatusCode then return Error (problemOf (int response.StatusCode) body)
            else
                use json = JsonDocument.Parse(body)
                let root = json.RootElement
                let parsed : Retrieval.SearchResponse =
                    { Query = root.GetProperty("query").GetString()
                      Scope =
                        scopeOf
                            (root.GetProperty("scope").GetString())
                            (optionalString root "projectId" |> Option.defaultValue null)
                            (optionalString root "documentId" |> Option.defaultValue null)
                      TotalHits = root.GetProperty("totalHits").GetInt32()
                      Limit = root.GetProperty("limit").GetInt32()
                      Offset = root.GetProperty("offset").GetInt32()
                      Hits = root.GetProperty("hits").EnumerateArray() |> Seq.map hit |> Seq.toList
                      Coverage = coverageOf (root.GetProperty("coverage")) }
                return Ok parsed
        with _ -> return Error Retrieval.RetrievalProblem.Transport }

    let status (http: HttpClient) (scope: Retrieval.Scope) = async {
        try
            use! response = http.GetAsync($"api/retrieval/status?{scopeQuery scope}") |> Async.AwaitTask
            let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
            if not response.IsSuccessStatusCode then return Error (problemOf (int response.StatusCode) body)
            else
                use json = JsonDocument.Parse(body)
                return Ok (coverageOf (json.RootElement.GetProperty("coverage")))
        with _ -> return Error Retrieval.RetrievalProblem.Transport }

    let documentIndex (http: HttpClient) (documentId: Guid) = async {
        try
            use! response = http.GetAsync($"api/documents/{documentId:D}/index") |> Async.AwaitTask
            let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
            if not response.IsSuccessStatusCode then return Error (problemOf (int response.StatusCode) body)
            else
                use json = JsonDocument.Parse(body)
                let root = json.RootElement
                let status =
                    match root.GetProperty("status").GetString(), optionalString root "errorCode" with
                    | "pending", _ -> Retrieval.IndexStatus.Pending
                    | "failed", code -> Retrieval.IndexStatus.Failed (defaultArg code "index_failed")
                    | _ -> Retrieval.IndexStatus.Indexed
                let parsed : Retrieval.DocumentIndex =
                    { DocumentId = root.GetProperty("documentId").GetGuid()
                      Status = status
                      TotalPages = root.GetProperty("totalPages").GetInt32()
                      IndexedPages = root.GetProperty("indexedPages").GetInt32()
                      ReadablePages = root.GetProperty("readablePages").GetInt32()
                      UnreadablePages = root.GetProperty("unreadablePages").GetInt32()
                      UnreadablePageNumbers =
                        root.GetProperty("unreadablePageNumbers").EnumerateArray() |> Seq.map _.GetInt32() |> Seq.toList
                      UpdatedUtc =
                        optionalString root "updatedUtc"
                        |> Option.bind (fun value ->
                            match DateTimeOffset.TryParse value with
                            | true, instant -> Some instant
                            | false, _ -> None) }
                return Ok parsed
        with _ -> return Error Retrieval.RetrievalProblem.Transport }

    let reindex (http: HttpClient) (documentId: Guid option) = async {
        try
            use! tokenResponse = http.GetAsync("api/antiforgery") |> Async.AwaitTask
            if not tokenResponse.IsSuccessStatusCode then return Error Retrieval.RetrievalProblem.Transport
            else
                let! tokenBody = tokenResponse.Content.ReadAsStringAsync() |> Async.AwaitTask
                use tokenJson = JsonDocument.Parse(tokenBody)
                use request = new HttpRequestMessage(HttpMethod.Post, "api/retrieval/reindex")
                request.Headers.Add("X-CSRF-TOKEN", tokenJson.RootElement.GetProperty("requestToken").GetString())
                let payload =
                    documentId |> Option.map (fun id -> JsonSerializer.Serialize({| documentId = id |})) |> Option.defaultValue "{}"
                request.Content <- new StringContent(payload, Encoding.UTF8, "application/json")
                use! response = http.SendAsync(request) |> Async.AwaitTask
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
                if not response.IsSuccessStatusCode then return Error (problemOf (int response.StatusCode) body)
                else
                    use json = JsonDocument.Parse(body)
                    return Ok (json.RootElement.GetProperty("enqueued").GetInt32())
        with _ -> return Error Retrieval.RetrievalProblem.Transport }

/// HTTP client for the project notebook endpoints (F010 US1): note CRUD under
/// `/api/projects/{id}/notes`, with antiforgery tokens on unsafe requests.
/// Failures map through `Notebook.problemOfCode`; no response details leak.
module NotebookApi =
    let private optionalString (element: JsonElement) (name: string) =
        let mutable value = Unchecked.defaultof<JsonElement>
        if element.TryGetProperty(name, &value) && value.ValueKind = JsonValueKind.String then Some (value.GetString())
        else None

    let private instantOf (element: JsonElement) (name: string) : DateTimeOffset =
        match optionalString element name with
        | Some value ->
            match DateTimeOffset.TryParse(value, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.RoundtripKind) with
            | true, instant -> instant
            | false, _ -> DateTimeOffset.MinValue
        | None -> DateTimeOffset.MinValue

    let private citationOf (element: JsonElement) : ResolvedNoteCitation =
        let status =
            match optionalString element "status" with
            | Some "available" -> CitationStatus.Available
            | Some "unassociated" -> CitationStatus.Unassociated
            | _ -> CitationStatus.DocumentDeleted
        { DocumentId = element.GetProperty("documentId").GetGuid()
          DocumentFileName = element.GetProperty("documentFileName").GetString()
          PageNumber = element.GetProperty("pageNumber").GetInt32()
          Label = optionalString element "label"
          Status = status
          ContentUrl = optionalString element "contentUrl" }

    let private noteOf (element: JsonElement) : ProjectNote =
        { Id = element.GetProperty("id").GetGuid()
          ProjectId = element.GetProperty("projectId").GetGuid()
          Title = element.GetProperty("title").GetString()
          Body = element.GetProperty("body").GetString()
          Citations = element.GetProperty("citations").EnumerateArray() |> Seq.map citationOf |> Seq.toList
          CreatedUtc = instantOf element "createdUtc"
          UpdatedUtc = instantOf element "updatedUtc" }

    let private problemOf (body: string) : Notebook.Problem =
        try
            use doc = JsonDocument.Parse(body)
            Notebook.problemOfCode (optionalString doc.RootElement "code") (optionalString doc.RootElement "reason")
        with _ -> Notebook.Problem.Transport

    let private sendUnsafe (http: HttpClient) (method: HttpMethod) (path: string) (content: HttpContent option) = async {
        try
            use! tokenResponse = http.GetAsync("api/antiforgery") |> Async.AwaitTask
            if not tokenResponse.IsSuccessStatusCode then return None
            else
                let! tokenBody = tokenResponse.Content.ReadAsStringAsync() |> Async.AwaitTask
                use tokenJson = JsonDocument.Parse(tokenBody)
                use request = new HttpRequestMessage(method, path)
                request.Headers.Add("X-CSRF-TOKEN", tokenJson.RootElement.GetProperty("requestToken").GetString())
                content |> Option.iter (fun body -> request.Content <- body)
                use! response = http.SendAsync(request) |> Async.AwaitTask
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
                return Some (int response.StatusCode, body)
        with _ -> return None }

    let loadNotes (http: HttpClient) (projectId: Guid) : Async<Result<ProjectNote list, Notebook.Problem>> = async {
        try
            use! response = http.GetAsync($"api/projects/{projectId:D}/notes") |> Async.AwaitTask
            let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
            if not response.IsSuccessStatusCode then return Error (problemOf body)
            else
                use doc = JsonDocument.Parse(body)
                return Ok (doc.RootElement.GetProperty("notes").EnumerateArray() |> Seq.map noteOf |> Seq.toList)
        with _ -> return Error Notebook.Problem.Transport }

    let private payload (input: ValidatedNoteInput) : string =
        JsonSerializer.Serialize(
            {| title = input.Title
               body = input.Body
               citations =
                input.Citations
                |> List.map (fun citation ->
                    {| documentId = citation.DocumentId
                       pageNumber = citation.PageNumber
                       label = match citation.Label with | Some value -> value | None -> null |}) |})

    let private saveNote (http: HttpClient) (method: HttpMethod) (path: string) (input: ValidatedNoteInput) : Async<Result<ProjectNote, Notebook.Problem>> = async {
        use content = new StringContent(payload input, Encoding.UTF8, "application/json")
        match! sendUnsafe http method path (Some (content :> HttpContent)) with
        | Some (status, body) when status >= 200 && status < 300 ->
            try
                use doc = JsonDocument.Parse(body)
                return Ok (noteOf doc.RootElement)
            with _ -> return Error Notebook.Problem.Transport
        | Some (_, body) -> return Error (problemOf body)
        | None -> return Error Notebook.Problem.Transport }

    let createNote (http: HttpClient) (projectId: Guid) (input: ValidatedNoteInput) =
        saveNote http HttpMethod.Post $"api/projects/{projectId:D}/notes" input

    let updateNote (http: HttpClient) (projectId: Guid) (noteId: Guid) (input: ValidatedNoteInput) =
        saveNote http HttpMethod.Put $"api/projects/{projectId:D}/notes/{noteId:D}" input

    let deleteNote (http: HttpClient) (projectId: Guid) (noteId: Guid) : Async<Result<Guid, Notebook.Problem>> = async {
        match! sendUnsafe http HttpMethod.Delete $"api/projects/{projectId:D}/notes/{noteId:D}" None with
        | Some (status, _) when status >= 200 && status < 300 -> return Ok noteId
        | Some (_, body) -> return Error (problemOf body)
        | None -> return Error Notebook.Problem.Transport }

/// HTTP client for the grounded Q&A endpoints (F011 US1): history list,
/// ask (with the cloud-confirmation preview handshake), and confirmed
/// deletion, with antiforgery tokens on unsafe requests. Ask honours the
/// caller's cancellation token so `CancelAsk` aborts the in-flight send;
/// every outcome is translated to the pure `Questions.AskOutcome` cases and
/// failures map through `FailureTexts.questionsCode` — no response details leak.
module QuestionsApi =
    let private optionalString (element: JsonElement) (name: string) =
        let mutable value = Unchecked.defaultof<JsonElement>
        if element.TryGetProperty(name, &value) && value.ValueKind = JsonValueKind.String then Some (value.GetString())
        else None

    let private optionalGuid (element: JsonElement) (name: string) : Guid option =
        optionalString element name |> Option.bind (fun value ->
            match Guid.TryParse(value) with
            | true, parsed -> Some parsed
            | false, _ -> None)

    let private instantOf (element: JsonElement) (name: string) : DateTimeOffset =
        match optionalString element name with
        | Some value ->
            match DateTimeOffset.TryParse(value, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.RoundtripKind) with
            | true, instant -> instant
            | false, _ -> DateTimeOffset.MinValue
        | None -> DateTimeOffset.MinValue

    let private problemInfo (body: string) : string option * string option =
        try
            use doc = JsonDocument.Parse(body)
            optionalString doc.RootElement "code", optionalString doc.RootElement "reason"
        with _ -> None, None

    let private failedText (body: string) : string =
        let code, reason = problemInfo body
        FailureTexts.questionsCode (code |> Option.defaultValue "") reason

    let private coverageOf (element: JsonElement) : Questions.QaCoverage =
        { TotalDocuments = element.GetProperty("totalDocuments").GetInt32()
          IndexedDocuments = element.GetProperty("indexedDocuments").GetInt32()
          PendingDocuments = element.GetProperty("pendingDocuments").GetInt32()
          FailedDocuments = element.GetProperty("failedDocuments").GetInt32()
          UnreadablePages = element.GetProperty("unreadablePages").GetInt32() }

    let private citationOf (element: JsonElement) : Questions.QaCitation =
        let status =
            match optionalString element "status" with
            | Some "available" -> Questions.QaCitationStatus.Available
            | Some "unassociated" -> Questions.QaCitationStatus.Unassociated
            | _ -> Questions.QaCitationStatus.DocumentDeleted
        { DocumentId = element.GetProperty("documentId").GetGuid()
          OriginalFileName = element.GetProperty("originalFileName").GetString()
          PageNumber = element.GetProperty("pageNumber").GetInt32()
          Status = status
          ContentUrl = optionalString element "contentUrl" }

    let private pointOf (element: JsonElement) : Questions.QaPoint =
        { Text = element.GetProperty("text").GetString()
          Citations = element.GetProperty("citations").EnumerateArray() |> Seq.map citationOf |> Seq.toList }

    let private provenanceOf (element: JsonElement) : Questions.QaProvenance =
        { ProviderLabel = element.GetProperty("providerLabel").GetString()
          ServiceHost = element.GetProperty("serviceHost").GetString()
          Model = element.GetProperty("model").GetString()
          InspectedPassageCount = element.GetProperty("inspectedPassageCount").GetInt32()
          InspectedDocumentCount = element.GetProperty("inspectedDocumentCount").GetInt32() }

    let private stringOf (element: JsonElement) (name: string) : string =
        optionalString element name |> Option.defaultValue ""

    let private scopeOfEntry (element: JsonElement) : Questions.ScopeChoice =
        match optionalString element "scope" with
        | Some "project" ->
            match optionalGuid element "projectId" with
            | Some projectId -> Questions.ScopeChoice.Project projectId
            | None -> Questions.ScopeChoice.Library
        | Some "document" ->
            match optionalGuid element "documentId" with
            | Some documentId -> Questions.ScopeChoice.Document documentId
            | None -> Questions.ScopeChoice.Library
        | _ -> Questions.ScopeChoice.Library

    let private entryOf (element: JsonElement) : Questions.QaEntry =
        { Id = element.GetProperty("id").GetGuid()
          Scope = scopeOfEntry element
          ScopeDocumentFileName = optionalString element "scopeDocumentFileName"
          Question = element.GetProperty("question").GetString()
          InsufficientEvidence =
            let mutable value = Unchecked.defaultof<JsonElement>
            element.TryGetProperty("insufficientEvidence", &value) && value.ValueKind = JsonValueKind.True
          Points = element.GetProperty("points").EnumerateArray() |> Seq.map pointOf |> Seq.toList
          DroppedCitationsCount = element.GetProperty("droppedCitationsCount").GetInt32()
          Coverage = coverageOf (element.GetProperty("coverage"))
          Provenance = provenanceOf (element.GetProperty("provenance"))
          CreatedUtc = instantOf element "createdUtc" }

    let private scopeQuery (scope: Questions.ScopeChoice) =
        match scope with
        | Questions.ScopeChoice.Library -> "scope=library"
        | Questions.ScopeChoice.Project projectId -> $"scope=project&projectId={projectId:D}"
        | Questions.ScopeChoice.Document documentId -> $"scope=document&documentId={documentId:D}"

    let private sendUnsafe (http: HttpClient) (method: HttpMethod) (path: string) (content: HttpContent option) = async {
        try
            use! tokenResponse = http.GetAsync("api/antiforgery") |> Async.AwaitTask
            if not tokenResponse.IsSuccessStatusCode then return None
            else
                let! tokenBody = tokenResponse.Content.ReadAsStringAsync() |> Async.AwaitTask
                use tokenJson = JsonDocument.Parse(tokenBody)
                use request = new HttpRequestMessage(method, path)
                request.Headers.Add("X-CSRF-TOKEN", tokenJson.RootElement.GetProperty("requestToken").GetString())
                content |> Option.iter (fun body -> request.Content <- body)
                use! response = http.SendAsync(request) |> Async.AwaitTask
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
                return Some (int response.StatusCode, body)
        with _ -> return None }

    let loadHistory (http: HttpClient) (scope: Questions.ScopeChoice option) : Async<Result<Questions.QaEntry list, string>> = async {
        try
            let path =
                match scope with
                | Some choice -> $"api/questions?{scopeQuery choice}"
                | None -> "api/questions"
            use! response = http.GetAsync(path) |> Async.AwaitTask
            let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
            if not response.IsSuccessStatusCode then return Error (failedText body)
            else
                use doc = JsonDocument.Parse(body)
                return Ok (doc.RootElement.GetProperty("entries").EnumerateArray() |> Seq.map entryOf |> Seq.toList)
        with _ -> return Error Texts.questionsErrorLoadFailed }

    let private askPayload
        (scope: Questions.ScopeChoice)
        (question: string)
        (confirmSend: bool)
        (approvedPassages: (Guid * int) list option)
        : string =
        let fields = Collections.Generic.Dictionary<string, obj>()
        match scope with
        | Questions.ScopeChoice.Library ->
            fields["scope"] <- box "library"
            fields["projectId"] <- null
            fields["documentId"] <- null
        | Questions.ScopeChoice.Project projectId ->
            fields["scope"] <- box "project"
            fields["projectId"] <- box $"{projectId:D}"
            fields["documentId"] <- null
        | Questions.ScopeChoice.Document documentId ->
            fields["scope"] <- box "document"
            fields["projectId"] <- null
            fields["documentId"] <- box $"{documentId:D}"
        fields["question"] <- box question
        fields["confirmSend"] <- box confirmSend
        fields["approvedPassages"] <-
            match approvedPassages with
            | None -> null
            | Some passages ->
                box [ for documentId, pageNumber in passages ->
                        {| documentId = $"{documentId:D}"; pageNumber = pageNumber |} ]
        JsonSerializer.Serialize fields

    let ask
        (http: HttpClient)
        (scope: Questions.ScopeChoice)
        (question: string)
        (confirmSend: bool)
        (approvedPassages: (Guid * int) list option)
        (cancellation: Threading.CancellationToken)
        : Async<Questions.AskOutcome> = async {
        try
            use! tokenResponse = http.GetAsync("api/antiforgery", cancellation) |> Async.AwaitTask
            if not tokenResponse.IsSuccessStatusCode then
                return Questions.AskOutcome.Failed Texts.questionsErrorTransport
            else
                let! tokenBody = tokenResponse.Content.ReadAsStringAsync() |> Async.AwaitTask
                use tokenJson = JsonDocument.Parse(tokenBody)
                use request = new HttpRequestMessage(HttpMethod.Post, "api/questions/ask")
                request.Headers.Add("X-CSRF-TOKEN", tokenJson.RootElement.GetProperty("requestToken").GetString())
                request.Content <- new StringContent(askPayload scope question confirmSend approvedPassages, Encoding.UTF8, "application/json")
                use! response = http.SendAsync(request, cancellation) |> Async.AwaitTask
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
                let status = int response.StatusCode
                let code, _reason = problemInfo body
                match status, code with
                | 201, _ ->
                    try
                        use doc = JsonDocument.Parse(body)
                        return Questions.AskOutcome.Answered (entryOf (doc.RootElement.GetProperty("entry")))
                    with _ -> return Questions.AskOutcome.Failed Texts.questionsErrorTransport
                | 200, _ ->
                    try
                        use doc = JsonDocument.Parse(body)
                        return Questions.AskOutcome.NoEvidence (coverageOf (doc.RootElement.GetProperty("coverage")))
                    with _ -> return Questions.AskOutcome.Failed Texts.questionsErrorTransport
                | 409, Some "confirmation_required" ->
                    try
                        use doc = JsonDocument.Parse(body)
                        let root = doc.RootElement
                        let preview : Questions.ConfirmationPreview =
                            { ProviderLabel = stringOf root "providerLabel"
                              ServiceHost = stringOf root "serviceHost"
                              Model = stringOf root "model"
                              Coverage = coverageOf (root.GetProperty("coverage"))
                              Passages =
                                root.GetProperty("passages").EnumerateArray()
                                |> Seq.map (fun passage ->
                                    { DocumentId = passage.GetProperty("documentId").GetGuid()
                                      FileName = passage.GetProperty("fileName").GetString()
                                      PageNumber = passage.GetProperty("pageNumber").GetInt32() } : Questions.PreviewPassage)
                                |> Seq.toList
                              Question = question
                              Scope = scope }
                        return Questions.AskOutcome.NeedsConfirmation preview
                    with _ -> return Questions.AskOutcome.Failed Texts.questionsErrorTransport
                | 409, Some "provider_changed" -> return Questions.AskOutcome.ProviderChanged
                | 503, Some "summary_not_configured" -> return Questions.AskOutcome.ProviderNotConfigured
                | _ -> return Questions.AskOutcome.Failed (failedText body)
        with
        | :? OperationCanceledException -> return Questions.AskOutcome.Cancelled
        | _ -> return Questions.AskOutcome.Failed Texts.questionsErrorTransport }

    let deleteEntry (http: HttpClient) (entryId: Guid) : Async<Result<unit, string>> = async {
        match! sendUnsafe http HttpMethod.Delete $"api/questions/{entryId:D}" None with
        | Some (status, _) when status >= 200 && status < 300 -> return Ok ()
        | Some (_, body) -> return Error (failedText body)
        | None -> return Error Texts.questionsErrorDeleteFailed }

/// HTTP client for the email-readings endpoints (F009 US1/US2): Gmail
/// send-only connection/client/connect/disconnect, per-project send-now
/// (with the cloud-confirmation preview handshake and exactly one submission),
/// schedule CRUD, and delivery history, with antiforgery tokens on unsafe
/// requests. Every outcome is translated to the pure `EmailReadings` cases and
/// failures map through `FailureTexts.emailCode` — no response details leak.
/// The connect call asks for `Accept: application/json` so the server answers
/// `{ authorizationUrl }` (like F007) instead of its default cross-origin 302,
/// which a fetch caller cannot read.
module EmailReadingsApi =
    let private optionalString (element: JsonElement) (name: string) =
        let mutable value = Unchecked.defaultof<JsonElement>
        if element.TryGetProperty(name, &value) && value.ValueKind = JsonValueKind.String then Some (value.GetString())
        else None

    let private stringOf (element: JsonElement) (name: string) : string =
        optionalString element name |> Option.defaultValue ""

    let private instantOptionOf (element: JsonElement) (name: string) : DateTimeOffset option =
        optionalString element name
        |> Option.bind (fun value ->
            match DateTimeOffset.TryParse(value, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.RoundtripKind) with
            | true, instant -> Some instant
            | false, _ -> None)

    let private problemCode (body: string) : string =
        try
            use doc = JsonDocument.Parse(body)
            optionalString doc.RootElement "code" |> Option.defaultValue ""
        with _ -> ""

    let private failedText (body: string) : string =
        FailureTexts.emailCode (problemCode body)

    let private parseConnection (body: string) : EmailReadings.ConnectionStatus =
        use doc = JsonDocument.Parse(body)
        let root = doc.RootElement
        { ClientConfigured = root.GetProperty("clientConfigured").GetBoolean()
          ClientId = optionalString root "clientId"
          Connected = root.GetProperty("connected").GetBoolean()
          RecipientMasked = optionalString root "recipientMasked" }

    let private deliveryOf (element: JsonElement) : EmailReadings.SendDelivery =
        let status =
            match optionalString element "status" with
            | Some "uncertain" -> DeliveryStatus.Uncertain
            | Some "failed" -> DeliveryStatus.Failed
            | _ -> DeliveryStatus.Accepted
        let trigger =
            match optionalString element "trigger" with
            | Some "scheduled" -> DeliveryTrigger.Scheduled
            | _ -> DeliveryTrigger.Manual
        { Id = element.GetProperty("id").GetGuid()
          ProjectId = element.GetProperty("projectId").GetGuid()
          Status = status
          Trigger = trigger
          AttemptedUtc =
            instantOptionOf element "attemptedUtc" |> Option.defaultValue DateTimeOffset.MinValue
          RecipientMasked = stringOf element "recipientMasked"
          SourceDocumentCount = element.GetProperty("sourceDocumentCount").GetInt32()
          ProviderLabel = optionalString element "providerLabel"
          ServiceHost = optionalString element "serviceHost"
          Model = optionalString element "model"
          GmailMessageId = optionalString element "gmailMessageId"
          ErrorCode = optionalString element "errorCode" }

    let private scheduleOf (element: JsonElement) : EmailReadings.ScheduleState =
        { ProjectId = element.GetProperty("projectId").GetGuid()
          Enabled = element.GetProperty("enabled").GetBoolean()
          TimeOfDay = optionalString element "timeOfDay"
          TimezoneId = optionalString element "timezoneId"
          RecurringAiConsentUtc = instantOptionOf element "recurringAiConsentUtc"
          RecurringAiProviderLabel = optionalString element "recurringAiProviderLabel"
          RecurringAiServiceHost = optionalString element "recurringAiServiceHost"
          RecurringAiModel = optionalString element "recurringAiModel"
          LastFiredLocalDate = optionalString element "lastFiredLocalDate"
          LastSkipReason =
            optionalString element "lastSkipReason" |> Option.bind ScheduleSkipReason.tryParse }

    let private sendUnsafe (http: HttpClient) (method: HttpMethod) (path: string) (content: HttpContent option) = async {
        try
            use! tokenResponse = http.GetAsync("api/antiforgery") |> Async.AwaitTask
            if not tokenResponse.IsSuccessStatusCode then return None
            else
                let! tokenBody = tokenResponse.Content.ReadAsStringAsync() |> Async.AwaitTask
                use tokenJson = JsonDocument.Parse(tokenBody)
                use request = new HttpRequestMessage(method, path)
                request.Headers.Add("X-CSRF-TOKEN", tokenJson.RootElement.GetProperty("requestToken").GetString())
                content |> Option.iter (fun body -> request.Content <- body)
                use! response = http.SendAsync(request) |> Async.AwaitTask
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
                return Some (int response.StatusCode, body)
        with _ -> return None }

    let fetchConnection (http: HttpClient) : Async<Result<EmailReadings.ConnectionStatus, string>> = async {
        try
            use! response = http.GetAsync("api/email/connection") |> Async.AwaitTask
            if not response.IsSuccessStatusCode then return Error Texts.emailReadingErrorLoadFailed
            else
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
                return Ok (parseConnection body)
        with _ -> return Error Texts.emailReadingErrorLoadFailed }

    let saveClient (http: HttpClient) (req: EmailReadings.ClientSaveRequest) : Async<Result<EmailReadings.ConnectionStatus, EmailReadings.ClientProblem>> = async {
        let fields = Collections.Generic.Dictionary<string, obj>()
        fields["clientId"] <- box req.ClientId
        req.ClientSecret |> Option.iter (fun secret -> fields["clientSecret"] <- box secret)
        fields["recipientEmail"] <- box req.RecipientEmail
        use content = new StringContent(JsonSerializer.Serialize fields, Encoding.UTF8, "application/json")
        match! sendUnsafe http HttpMethod.Put "api/email/client" (Some (content :> HttpContent)) with
        | Some (200, body) ->
            try return Ok (parseConnection body)
            with _ -> return Error EmailReadings.ClientProblem.RequestFailed
        | Some (413, _) -> return Error EmailReadings.ClientProblem.RequestTooLarge
        | _ -> return Error EmailReadings.ClientProblem.RequestFailed }

    let requestAuthorizationUrl (http: HttpClient) : Async<Result<string, string>> = async {
        try
            use! tokenResponse = http.GetAsync("api/antiforgery") |> Async.AwaitTask
            if not tokenResponse.IsSuccessStatusCode then return Error Texts.emailReadingConnectFailed
            else
                let! tokenBody = tokenResponse.Content.ReadAsStringAsync() |> Async.AwaitTask
                use tokenJson = JsonDocument.Parse(tokenBody)
                use request = new HttpRequestMessage(HttpMethod.Post, "api/email/connect")
                request.Headers.Add("X-CSRF-TOKEN", tokenJson.RootElement.GetProperty("requestToken").GetString())
                request.Headers.Accept.Add(Headers.MediaTypeWithQualityHeaderValue("application/json"))
                request.Content <- new StringContent("{}", Encoding.UTF8, "application/json")
                use! response = http.SendAsync(request) |> Async.AwaitTask
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
                if int response.StatusCode = 200 then
                    try
                        use doc = JsonDocument.Parse(body)
                        match optionalString doc.RootElement "authorizationUrl" with
                        | Some url when not (String.IsNullOrWhiteSpace url) -> return Ok url
                        | _ -> return Error Texts.emailReadingConnectFailed
                    with _ -> return Error Texts.emailReadingConnectFailed
                else return Error Texts.emailReadingConnectFailed
        with _ -> return Error Texts.emailReadingConnectFailed }

    let disconnect (http: HttpClient) : Async<Result<EmailReadings.DisconnectOutcome, string>> = async {
        match! sendUnsafe http HttpMethod.Delete "api/email/connection" None with
        | Some (200, body) ->
            try
                use doc = JsonDocument.Parse(body)
                return Ok
                    { RevocationConfirmed = doc.RootElement.GetProperty("revocationConfirmed").GetBoolean()
                      DisabledSchedules = doc.RootElement.GetProperty("disabledSchedules").GetInt32() }
            with _ -> return Error Texts.emailReadingDisconnectFailed
        | _ -> return Error Texts.emailReadingDisconnectFailed }

    let loadSchedule (http: HttpClient) (projectId: Guid) : Async<Result<EmailReadings.ScheduleState, string>> = async {
        try
            use! response = http.GetAsync($"api/projects/{projectId:D}/email-reading/schedule") |> Async.AwaitTask
            let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
            if not response.IsSuccessStatusCode then return Error (failedText body)
            else
                use doc = JsonDocument.Parse(body)
                return Ok (scheduleOf doc.RootElement)
        with _ -> return Error Texts.emailReadingErrorTransport }

    let saveSchedule (http: HttpClient) (projectId: Guid) (draft: EmailReadings.ScheduleDraft) (confirmRecurringAi: bool) : Async<EmailReadings.ScheduleOutcome> = async {
        let fields = Collections.Generic.Dictionary<string, obj>()
        fields["enabled"] <- box draft.Enabled
        fields["timeOfDay"] <- box draft.TimeOfDay
        fields["timezoneId"] <- box draft.TimezoneId
        fields["confirmRecurringAi"] <- box confirmRecurringAi
        use content = new StringContent(JsonSerializer.Serialize fields, Encoding.UTF8, "application/json")
        match! sendUnsafe http HttpMethod.Put $"api/projects/{projectId:D}/email-reading/schedule" (Some (content :> HttpContent)) with
        | Some (200, body) ->
            try return EmailReadings.ScheduleOutcome.Saved (scheduleOf (JsonDocument.Parse(body).RootElement))
            with _ -> return EmailReadings.ScheduleOutcome.Failed Texts.emailReadingErrorTransport
        | Some (409, body) when problemCode body = "confirmation_required" ->
            try
                use doc = JsonDocument.Parse(body)
                let root = doc.RootElement
                return EmailReadings.ScheduleOutcome.NeedsRecurringConfirmation
                    { ProviderLabel = stringOf root "providerLabel"
                      ServiceHost = stringOf root "serviceHost"
                      Model = stringOf root "model" }
            with _ -> return EmailReadings.ScheduleOutcome.Failed Texts.emailReadingErrorTransport
        | Some (_, body) -> return EmailReadings.ScheduleOutcome.Failed (failedText body)
        | None -> return EmailReadings.ScheduleOutcome.Failed Texts.emailReadingErrorTransport }

    let deleteSchedule (http: HttpClient) (projectId: Guid) : Async<Result<unit, string>> = async {
        match! sendUnsafe http HttpMethod.Delete $"api/projects/{projectId:D}/email-reading/schedule" None with
        | Some (status, _) when status >= 200 && status < 300 -> return Ok ()
        | Some (_, body) -> return Error (failedText body)
        | None -> return Error Texts.emailReadingErrorTransport }

    let loadDeliveries (http: HttpClient) (projectId: Guid) : Async<Result<EmailReadings.SendDelivery list, string>> = async {
        try
            use! response = http.GetAsync($"api/projects/{projectId:D}/email-reading/deliveries") |> Async.AwaitTask
            let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
            if not response.IsSuccessStatusCode then return Error (failedText body)
            else
                use doc = JsonDocument.Parse(body)
                return Ok (doc.RootElement.GetProperty("deliveries").EnumerateArray() |> Seq.map deliveryOf |> Seq.toList)
        with _ -> return Error Texts.emailReadingErrorTransport }

    let sendReading (http: HttpClient) (projectId: Guid) (confirmSend: bool) (cancellation: Threading.CancellationToken) : Async<EmailReadings.SendOutcome> = async {
        try
            use! tokenResponse = http.GetAsync("api/antiforgery", cancellation) |> Async.AwaitTask
            if not tokenResponse.IsSuccessStatusCode then
                return EmailReadings.SendOutcome.Failed(Texts.emailReadingErrorTransport, None)
            else
                let! tokenBody = tokenResponse.Content.ReadAsStringAsync(cancellation) |> Async.AwaitTask
                use tokenJson = JsonDocument.Parse(tokenBody)
                use request = new HttpRequestMessage(HttpMethod.Post, $"api/projects/{projectId:D}/email-reading/send")
                request.Headers.Add("X-CSRF-TOKEN", tokenJson.RootElement.GetProperty("requestToken").GetString())
                request.Content <- new StringContent(JsonSerializer.Serialize({| confirmSend = confirmSend |}), Encoding.UTF8, "application/json")
                use! response = http.SendAsync(request, cancellation) |> Async.AwaitTask
                let! body = response.Content.ReadAsStringAsync(cancellation) |> Async.AwaitTask
                let status = int response.StatusCode
                let code = problemCode body
                match status, code with
                | 201, _ ->
                    try
                        use doc = JsonDocument.Parse(body)
                        return EmailReadings.SendOutcome.Accepted (deliveryOf (doc.RootElement.GetProperty("delivery")))
                    with _ -> return EmailReadings.SendOutcome.Failed(Texts.emailReadingErrorTransport, None)
                | 202, _ ->
                    try
                        use doc = JsonDocument.Parse(body)
                        return EmailReadings.SendOutcome.Uncertain (deliveryOf (doc.RootElement.GetProperty("delivery")))
                    with _ -> return EmailReadings.SendOutcome.Failed(Texts.emailReadingErrorTransport, None)
                | 409, "confirmation_required" ->
                    try
                        use doc = JsonDocument.Parse(body)
                        let root = doc.RootElement
                        let preview : EmailReadings.SendPreview =
                            { ProviderLabel = stringOf root "providerLabel"
                              ServiceHost = stringOf root "serviceHost"
                              Model = stringOf root "model"
                              Sources =
                                [ for source in root.GetProperty("sources").EnumerateArray() ->
                                    { DocumentId = source.GetProperty("documentId").GetGuid()
                                      FileName = source.GetProperty("fileName").GetString() } ]
                              RecipientMasked = optionalString root "recipientMasked" }
                        return EmailReadings.SendOutcome.NeedsConfirmation preview
                    with _ -> return EmailReadings.SendOutcome.Failed(Texts.emailReadingErrorTransport, None)
                | _ -> return EmailReadings.SendOutcome.Failed(FailureTexts.emailCode code, None)
        with
        | :? OperationCanceledException -> return EmailReadings.SendOutcome.Cancelled
        | _ -> return EmailReadings.SendOutcome.Failed(Texts.emailReadingErrorTransport, None) }

    let deleteDelivery (http: HttpClient) (projectId: Guid) (deliveryId: Guid) : Async<Result<unit, string>> = async {
        match! sendUnsafe http HttpMethod.Delete $"api/projects/{projectId:D}/email-reading/deliveries/{deliveryId:D}" None with
        | Some (status, _) when status >= 200 && status < 300 -> return Ok ()
        | Some (_, body) -> return Error (failedText body)
        | None -> return Error Texts.emailReadingErrorDeleteFailed }

/// The whole page: projects, shared library, summary provider setup, Google Docs, and the opened document's summary.
type State = { Projects: Model; Library: Library.Model; Summary: Summary.Model; Provider: SummaryProvider.Model; GoogleDocs: GoogleDocs.Model; Statuses: SummaryStatus.Statuses; Retrieval: Retrieval.Model; Notebook: Notebook.Model; Questions: Questions.Model; EmailReadings: EmailReadings.Model; ShowLibrary: bool; ShowRetrieval: bool; ShowNotebook: bool; ShowQuestions: bool; ShowEmailReadings: bool; ShowGoogleAccount: bool; ShowProviderSettings: bool; PendingProjectOpen: bool; ProjectMenuOpen: bool; NavCollapsed: bool; Onboarding: bool option }

type Msg =
    | FinishOnboarding
    | ShowLibrary
    | ShowRetrieval
    | ShowQuestions
    | ShowEmailReadings
    | ShowGoogleAccount
    | ShowProviderSettings
    | SaveSharedEmailRecipient
    | ToggleNavCollapsed
    | ToggleProjectMenu
    | CloseProjectMenu
    | ProjectsMsg of Message
    | LibraryMsg of Library.Message
    | SummaryMsg of Summary.Message
    | ProviderMsg of SummaryProvider.Message
    | GoogleDocsMsg of GoogleDocs.Message
    | StatusMsg of SummaryStatus.StatusMessage
    | RetrievalMsg of Retrieval.Message
    | NotebookMsg of Notebook.Message
    | QuestionsMsg of Questions.Message
    | EmailReadingsMsg of EmailReadings.Message

module private Ui =
    let command http = function
        | Fetch -> Cmd.OfAsync.perform Api.load http Loaded
        | SendCreate name ->
            Cmd.OfAsync.perform (fun () -> Api.mutate http HttpMethod.Post "api/projects" (Some (JsonSerializer.Serialize({| name = name |})))) () Created
        | SendSelect id ->
            Cmd.OfAsync.perform (fun () -> Api.mutate http HttpMethod.Put $"api/projects/{id:D}/active" None) () Selected

    let libraryCommand http javascript effect : Cmd<Msg> =
        let perform work toMessage = Cmd.OfAsync.perform work () (toMessage >> LibraryMsg)
        let fetchLibrary request =
            perform (fun () -> Api.libraryDocuments http) (fun result -> Library.LibraryLoaded (request, result))
        let fetchProject projectId request =
            perform (fun () -> Api.projectDocuments http projectId) (fun result -> Library.ProjectLoaded (projectId, request, result))
        match effect with
        | Library.DeleteEffect effect ->
            let performDeletion work toMessage =
                perform work (toMessage >> Library.DeletionMsg)
            match effect with
            | Library.Deletion.FetchPreview ids ->
                performDeletion (fun () -> Api.deletionPreview http ids) Library.Deletion.Previewed
            | Library.Deletion.Submit pending ->
                performDeletion (fun () -> Api.confirmDeletion http javascript pending)
                    (fun result -> Library.Deletion.Confirmed (pending.OperationId, result))
            | Library.Deletion.Fetch (request, delayed) ->
                performDeletion (fun () -> async {
                    if delayed then do! Async.Sleep 1000
                    return! Api.deletions http javascript })
                    (fun (result, restored) -> Library.Deletion.Loaded (request, result, restored))
            | Library.Deletion.RetryOperation id ->
                performDeletion (fun () -> Api.mutateDeletion http id "retry") Library.Deletion.Mutated
            | Library.Deletion.AcknowledgeOperation id ->
                performDeletion (fun () -> Api.mutateDeletion http id "acknowledge") Library.Deletion.Mutated
            | Library.Deletion.ForgetConfirmation pending ->
                performDeletion (fun () -> Api.forgetDeletion javascript pending)
                    (fun cleared -> Library.Deletion.Reconciled (pending.OperationId, cleared))
        | Library.SendExport -> perform (fun () -> Api.exportLibrary javascript) Library.Exported
        | Library.FetchLibrary request -> fetchLibrary request
        | Library.FetchProject (projectId, request) -> fetchProject projectId request
        | Library.FetchAll (library, project) ->
            Cmd.batch [ fetchLibrary library
                        match project with
                        | Some (projectId, request) -> fetchProject projectId request
                        | None -> Cmd.none ]
        | Library.SendUpload file -> perform (fun () -> Api.upload http file) Library.Uploaded
        | Library.SendAssociate (projectId, documentId, role) ->
            perform (fun () -> Api.associate http projectId documentId role) (fun result -> Library.Associated (projectId, result))
        | Library.SendRemove (projectId, documentId) ->
            perform (fun () -> Api.removeAssociation http projectId documentId) (fun result -> Library.Removed (projectId, documentId, result))
        | Library.SendRole (projectId, documentId, role) ->
            perform (fun () -> Api.changeRole http projectId documentId role) (fun result -> Library.RoleChanged (projectId, result))

    let private updateLibrary http javascript message state =
        let library, effect = Library.update message state.Library
        let changedResults =
            match message with
            | Library.DeletionMsg (Library.Deletion.Loaded (_, Ok _, _)) ->
                library.Deletion.Outcomes <> state.Library.Deletion.Outcomes
            | Library.DeletionMsg (Library.Deletion.Confirmed (_, Error Library.Deletion.NoIntent)) ->
                library.Deletion.Rejected
            | _ -> false
        let library, refresh =
            if changedResults then Library.update Library.Refresh library
            else library, None
        let showLibrary = match message with Library.OpenDocument _ when library.Opened.IsSome -> false | _ -> state.ShowLibrary
        let showRetrieval = match message with Library.OpenDocument _ when library.Opened.IsSome -> false | _ -> state.ShowRetrieval
        let showNotebook = match message with Library.OpenDocument _ when library.Opened.IsSome -> false | _ -> state.ShowNotebook
        let showQuestions = match message with Library.OpenDocument _ when library.Opened.IsSome -> false | _ -> state.ShowQuestions
        let showEmailReadings = match message with Library.OpenDocument _ when library.Opened.IsSome -> false | _ -> state.ShowEmailReadings
        let showGoogleAccount = match message with Library.OpenDocument _ when library.Opened.IsSome -> false | _ -> state.ShowGoogleAccount
        let showProviderSettings = match message with Library.OpenDocument _ when library.Opened.IsSome -> false | _ -> state.ShowProviderSettings
        let pendingProjectOpen = match message with Library.OpenDocument _ when library.Opened.IsSome -> false | _ -> state.PendingProjectOpen
        { state with Library = library; ShowLibrary = showLibrary; ShowRetrieval = showRetrieval; ShowNotebook = showNotebook; ShowQuestions = showQuestions; ShowEmailReadings = showEmailReadings; ShowGoogleAccount = showGoogleAccount; ShowProviderSettings = showProviderSettings; PendingProjectOpen = pendingProjectOpen },
        Cmd.batch [
            effect |> Option.map (libraryCommand http javascript) |> Option.defaultValue Cmd.none
            refresh |> Option.map (libraryCommand http javascript) |> Option.defaultValue Cmd.none ]

    /// How often the open document's running summary is asked for (research §4).
    let private summaryPollMilliseconds = 2000

    let private summaryCommand http (effect: Summary.Effect option) : Cmd<Msg> =
        let send request projectId documentId confirmSend instruction selectedPages =
            Cmd.ofEffect (fun dispatch ->
                Async.StartImmediate(async {
                    match! Api.summarize false http projectId documentId confirmSend instruction selectedPages Threading.CancellationToken.None with
                    | Ok remote -> dispatch (SummaryMsg (Summary.Accepted (request, projectId, documentId, remote)))
                    | Error failure -> dispatch (SummaryMsg (Summary.Responded (request, Error failure))) }))
        match effect with
        | Some (Summary.RegenerateSummary (request, project, document, feedback, confirmSend, selectedPages)) ->
            Cmd.ofEffect (fun dispatch ->
                Async.StartImmediate(async {
                    let! result = Api.summarize true http project document confirmSend (LexScholar.Domain.SummaryInstruction.normalize feedback) selectedPages Threading.CancellationToken.None
                    dispatch (SummaryMsg (Summary.ReplacementAnswered (request, project, document, result))) }))
        | Some (Summary.FetchReplacement (watch, project, document, delay)) ->
            Cmd.ofEffect (fun dispatch ->
                Async.StartImmediate(async {
                    if delay then do! Async.Sleep summaryPollMilliseconds
                    let! remote = Api.summaryStateAt "/regenerate" http project document
                    let state = match remote with Ok value -> value | Error () -> Some (Summary.RemoteRunning None)
                    dispatch (SummaryMsg (Summary.ReplacementPolled (watch, state))) }))
        | Some (Summary.CancelRegeneration (watch, project, document)) ->
            Cmd.ofEffect (fun dispatch ->
                Async.StartImmediate(async {
                    let! succeeded = Api.dismissSummaryAt true http project document
                    dispatch (SummaryMsg (Summary.ReplacementCancelled (watch, project, document, succeeded))) }))
        | Some (Summary.Send (request, project, document, confirmSend, selectedPages)) ->
            send request project document confirmSend None selectedPages
        | Some (Summary.SendWithInstruction (request, project, document, confirmSend, instruction, selectedPages)) ->
            send request project document confirmSend (Some instruction) selectedPages
        | Some (Summary.Fetch (watch, projectId, documentId, delay)) ->
            Cmd.ofEffect (fun dispatch ->
                Async.StartImmediate(async {
                    if delay then do! Async.Sleep summaryPollMilliseconds
                    let! remote = Api.summaryState http projectId documentId
                    let remote = match remote with Ok state -> state | Error () -> (if delay then Some (Summary.RemoteRunning None) else None)
                    dispatch (SummaryMsg (Summary.Polled (watch, remote))) }))
        | Some (Summary.DeleteSummary (projectId, documentId)) ->
            Cmd.ofEffect (fun dispatch ->
                Async.StartImmediate(async {
                    let! succeeded = Api.dismissSummary http projectId documentId
                    dispatch (SummaryMsg (Summary.Dismissed (projectId, documentId, succeeded))) }))
        | None -> Cmd.none

    /// Reads the status list, after the polling delay when the effect says so (a loop that runs while any summary does).
    let statusCommand http (effect: SummaryStatus.StatusEffect option) : Cmd<Msg> =
        match effect with
        | Some (SummaryStatus.FetchStatuses (watch, delay)) ->
            Cmd.ofEffect (fun dispatch ->
                Async.StartImmediate(async {
                    if delay then do! Async.Sleep summaryPollMilliseconds
                    let! result = Api.summaryStatuses http
                    dispatch (StatusMsg (SummaryStatus.StatusesLoaded (watch, result))) }))
        | None -> Cmd.none

    let retrievalCommand (http: HttpClient) (effect: Retrieval.Effect option) : Cmd<Msg> =
        let toMessage message = RetrievalMsg message
        let perform work toResult =
            Cmd.OfAsync.perform work () (toResult >> toMessage)
        match effect with
        | Some (Retrieval.Effect.Search (request, scope, query, limit, offset)) ->
            perform (fun () -> RetrievalApi.search http scope query limit offset) (fun result -> Retrieval.Message.SearchCompleted (request, result))
        | Some (Retrieval.Effect.LoadCoverage (scope, request)) ->
            perform (fun () -> RetrievalApi.status http scope) (fun result -> Retrieval.Message.CoverageLoaded (request, result))
        | Some (Retrieval.Effect.ScheduleCoveragePoll (scope, request)) ->
            perform (fun () -> async {
                do! Async.Sleep 1000
                return scope, request }) (fun (scope, request) -> Retrieval.Message.CoveragePollTick (scope, request))
        | Some (Retrieval.Effect.Reindex documentId) ->
            perform (fun () -> RetrievalApi.reindex http documentId) (fun result -> Retrieval.Message.Reindexed result)
        | Some (Retrieval.Effect.LoadDocumentIndex (documentId, request)) ->
            perform (fun () -> RetrievalApi.documentIndex http documentId) (fun result -> Retrieval.Message.DocumentIndexLoaded (documentId, request, result))
        | None -> Cmd.none

    let notebookCommand (http: HttpClient) (effect: Notebook.Effect option) : Cmd<Msg> =
        let perform work toResult =
            Cmd.OfAsync.perform work () (toResult >> NotebookMsg)
        match effect with
        | Some (Notebook.Effect.LoadNotes (request, projectId)) ->
            perform (fun () -> NotebookApi.loadNotes http projectId) (fun result -> Notebook.Message.NotesLoaded (request, projectId, result))
        | Some (Notebook.Effect.CreateNote (request, projectId, input)) ->
            perform (fun () -> NotebookApi.createNote http projectId input) (fun result -> Notebook.Message.NoteSaved (request, result))
        | Some (Notebook.Effect.UpdateNote (request, projectId, noteId, input)) ->
            perform (fun () -> NotebookApi.updateNote http projectId noteId input) (fun result -> Notebook.Message.NoteSaved (request, result))
        | Some (Notebook.Effect.DeleteNote (request, projectId, noteId)) ->
            perform (fun () -> NotebookApi.deleteNote http projectId noteId) (fun result -> Notebook.Message.NoteDeleted (request, result))
        | None -> Cmd.none

    /// In-flight ask cancellation sources by request number, so the pure
    /// `CancelAsk` effect can abort exactly the HTTP request it fences.
    let private questionsAskCancellations =
        Collections.Generic.Dictionary<int, Threading.CancellationTokenSource>()

    let private questionsAskLock = obj()

    let questionsCommand (http: HttpClient) (effect: Questions.Effect option) : Cmd<Msg> =
        let perform work toResult =
            Cmd.OfAsync.perform work () (toResult >> QuestionsMsg)
        match effect with
        | Some (Questions.Effect.LoadHistory (request, scope)) ->
            perform (fun () -> QuestionsApi.loadHistory http scope) (fun result -> Questions.Message.HistoryLoaded (request, result))
        | Some (Questions.Effect.SubmitQuestion (request, scope, question, confirmSend, approvedPassages)) ->
            Cmd.ofEffect (fun dispatch ->
                Async.StartImmediate(async {
                    let cancellation = new Threading.CancellationTokenSource()
                    lock questionsAskLock (fun () -> questionsAskCancellations[request] <- cancellation)
                    try
                        let! outcome = QuestionsApi.ask http scope question confirmSend approvedPassages cancellation.Token
                        dispatch (QuestionsMsg (Questions.Message.AskCompleted (request, outcome)))
                    finally
                        lock questionsAskLock (fun () -> questionsAskCancellations.Remove(request) |> ignore)
                        cancellation.Dispose() }))
        | Some (Questions.Effect.CancelAsk request) ->
            Cmd.ofEffect (fun _ ->
                lock questionsAskLock (fun () ->
                    match questionsAskCancellations.TryGetValue(request) with
                    | true, cancellation -> cancellation.Cancel()
                    | false, _ -> ()))
        | Some (Questions.Effect.DeleteEntry entryId) ->
            perform (fun () -> QuestionsApi.deleteEntry http entryId) (fun result -> Questions.Message.EntryDeleted (entryId, result))
        | None -> Cmd.none

    /// In-flight email-send cancellation sources by request number, mirroring
    /// the questions ask cancellation: `CancelSend` aborts exactly the HTTP
    /// request its pure effect fences, and project/provider changes discard
    /// late responses through the state machine's request counter.
    let private emailSendCancellations =
        Collections.Generic.Dictionary<int, Threading.CancellationTokenSource>()

    let private emailSendLock = obj()

    let emailReadingsCommand (http: HttpClient) (navigation: NavigationManager) (effect: EmailReadings.Effect option) : Cmd<Msg> =
        let perform work toResult =
            Cmd.OfAsync.perform work () (toResult >> EmailReadingsMsg)
        match effect with
        | Some (EmailReadings.Effect.FetchConnection request) ->
            perform (fun () -> EmailReadingsApi.fetchConnection http) (fun result -> EmailReadings.Message.ConnectionLoaded (request, result))
        | Some (EmailReadings.Effect.SaveClient request) ->
            perform (fun () -> EmailReadingsApi.saveClient http request) EmailReadings.Message.ClientSavedResult
        | Some EmailReadings.Effect.RequestAuthorizationUrl ->
            perform (fun () -> EmailReadingsApi.requestAuthorizationUrl http) EmailReadings.Message.ConnectStarted
        | Some (EmailReadings.Effect.NavigateToAuthorization url) ->
            Cmd.ofEffect (fun _ -> navigation.NavigateTo(url, forceLoad = true))
        | Some EmailReadings.Effect.DisconnectEmail ->
            perform (fun () -> EmailReadingsApi.disconnect http) EmailReadings.Message.DisconnectedResult
        | Some (EmailReadings.Effect.LoadProjectData (projectId, scheduleRequest, deliveryRequest)) ->
            Cmd.batch
                [ perform (fun () -> EmailReadingsApi.loadSchedule http projectId) (fun result -> EmailReadings.Message.ScheduleLoaded (scheduleRequest, projectId, result))
                  perform (fun () -> EmailReadingsApi.loadDeliveries http projectId) (fun result -> EmailReadings.Message.DeliveriesLoaded (deliveryRequest, projectId, result)) ]
        | Some (EmailReadings.Effect.SaveSchedule (projectId, request, draft, confirmRecurringAi)) ->
            perform (fun () -> EmailReadingsApi.saveSchedule http projectId draft confirmRecurringAi) (fun outcome -> EmailReadings.Message.ScheduleSaveCompleted (request, outcome))
        | Some (EmailReadings.Effect.DeleteSchedule (projectId, request)) ->
            perform (fun () -> EmailReadingsApi.deleteSchedule http projectId) (fun result -> EmailReadings.Message.ScheduleDeleted (request, result))
        | Some (EmailReadings.Effect.SendReading (projectId, request, confirmSend)) ->
            Cmd.ofEffect (fun dispatch ->
                Async.StartImmediate(async {
                    let cancellation = new Threading.CancellationTokenSource()
                    lock emailSendLock (fun () -> emailSendCancellations[request] <- cancellation)
                    try
                        let! outcome = EmailReadingsApi.sendReading http projectId confirmSend cancellation.Token
                        dispatch (EmailReadingsMsg (EmailReadings.Message.SendCompleted (request, outcome)))
                    finally
                        lock emailSendLock (fun () -> emailSendCancellations.Remove(request) |> ignore)
                        cancellation.Dispose() }))
        | Some (EmailReadings.Effect.CancelSend request) ->
            Cmd.ofEffect (fun _ ->
                lock emailSendLock (fun () ->
                    match emailSendCancellations.TryGetValue(request) with
                    | true, cancellation -> cancellation.Cancel()
                    | false, _ -> ()))
        | Some (EmailReadings.Effect.DeleteDelivery (projectId, request, deliveryId)) ->
            perform (fun () -> EmailReadingsApi.deleteDelivery http projectId deliveryId) (fun result -> EmailReadings.Message.DeliveryDeleted (request, projectId, deliveryId, result))
        | None -> Cmd.none

    let providerCommand http (effect: SummaryProvider.Effect option) : Cmd<Msg> =
        let toMessage message = ProviderMsg message
        match effect with
        | Some (SummaryProvider.FetchProvider request) ->
            Cmd.OfAsync.perform ProviderApi.fetch http (fun result -> toMessage (SummaryProvider.Loaded (request, result)))
        | Some (SummaryProvider.SaveProvider request) ->
            Cmd.OfAsync.perform (ProviderApi.save http) request (SummaryProvider.SavedResult >> toMessage)
        | Some SummaryProvider.DeleteProvider ->
            Cmd.OfAsync.perform ProviderApi.remove http (SummaryProvider.RemovedResult >> toMessage)
        | None -> Cmd.none

    let googleDocsCommand http (navigation: NavigationManager) (includeEmail: bool) (effect: GoogleDocs.Effect option) : Cmd<Msg> =
        let toMessage message = GoogleDocsMsg message
        match effect with
        | Some (GoogleDocs.FetchConnection request) ->
            Cmd.OfAsync.perform GoogleDocsApi.fetchConnection http (fun result -> toMessage (GoogleDocs.ConnectionLoaded (request, result)))
        | Some (GoogleDocs.SaveClient request) ->
            Cmd.OfAsync.perform (GoogleDocsApi.saveClient http) request (GoogleDocs.ClientSavedResult >> toMessage)
        | Some GoogleDocs.RequestAuthorizationUrl ->
            Cmd.OfAsync.perform (GoogleDocsApi.requestAuthorizationUrl http) includeEmail (GoogleDocs.ConnectStarted >> toMessage)
        | Some (GoogleDocs.NavigateToAuthorization url) ->
            Cmd.ofEffect (fun _ -> navigation.NavigateTo(url, forceLoad = true))
        | Some GoogleDocs.DisconnectGoogle ->
            Cmd.OfAsync.perform GoogleDocsApi.disconnect http (GoogleDocs.DisconnectedResult >> toMessage)
        | Some (GoogleDocs.FetchProjectLink (projectId, request)) ->
            Cmd.OfAsync.perform (GoogleDocsApi.fetchProjectLink http) projectId (fun result -> toMessage (GoogleDocs.ProjectLinkLoaded (projectId, request, result)))
        | Some (GoogleDocs.SaveProjectLink (projectId, url)) ->
            Cmd.OfAsync.perform (fun () -> GoogleDocsApi.saveProjectLink http projectId url) () (fun result -> toMessage (GoogleDocs.LinkSavedResult (projectId, result)))
        | Some (GoogleDocs.DeleteProjectLink projectId) ->
            Cmd.OfAsync.perform (GoogleDocsApi.deleteProjectLink http) projectId (fun result -> toMessage (GoogleDocs.UnlinkedResult (projectId, result)))
        | Some (GoogleDocs.ReadDocument (projectId, request)) ->
            Cmd.OfAsync.perform (GoogleDocsApi.readDocument http) projectId (fun result -> toMessage (GoogleDocs.DocumentReadResult (projectId, request, result)))
        | None -> Cmd.none

    let private updateCore http javascript navigation msg state =
        match msg with
        | FinishOnboarding when state.Projects.HasLoaded && state.Projects.Busy.IsNone && state.Library.Busy.IsNone && not state.Provider.Busy ->
            { state with Onboarding = Some false }, Cmd.none
        | FinishOnboarding -> state, Cmd.none
        | ShowLibrary ->
            let library, _ = Library.update Library.HideOptions state.Library
            let googleDocs, _ = GoogleDocs.update GoogleDocs.CloseManuscript state.GoogleDocs
            updateLibrary http javascript (Library.DeletionMsg Library.Deletion.Load)
                { state with ShowLibrary = true; ShowRetrieval = false; ShowNotebook = false; ShowQuestions = false; ShowEmailReadings = false; ShowGoogleAccount = false; ShowProviderSettings = false; Library = library; GoogleDocs = googleDocs; PendingProjectOpen = false; ProjectMenuOpen = false }
        | ShowRetrieval ->
            let googleDocs, _ = GoogleDocs.update GoogleDocs.CloseManuscript state.GoogleDocs
            let retrieval, effect = Retrieval.update Retrieval.Message.LoadCoverage state.Retrieval
            { state with ShowRetrieval = true; ShowLibrary = false; ShowNotebook = false; ShowQuestions = false; ShowEmailReadings = false; ShowGoogleAccount = false; ShowProviderSettings = false; GoogleDocs = googleDocs; PendingProjectOpen = false; ProjectMenuOpen = false; Retrieval = retrieval },
            retrievalCommand http effect
        | ShowQuestions ->
            let googleDocs, _ = GoogleDocs.update GoogleDocs.CloseManuscript state.GoogleDocs
            let questions, effect = Questions.update Questions.Message.Refresh state.Questions
            { state with ShowQuestions = true; ShowLibrary = false; ShowRetrieval = false; ShowNotebook = false; ShowEmailReadings = false; ShowGoogleAccount = false; ShowProviderSettings = false; GoogleDocs = googleDocs; PendingProjectOpen = false; ProjectMenuOpen = false; Questions = questions },
            questionsCommand http effect
        | ShowEmailReadings ->
            let googleDocs, _ = GoogleDocs.update GoogleDocs.CloseManuscript state.GoogleDocs
            { state with ShowEmailReadings = true; ShowLibrary = false; ShowRetrieval = false; ShowNotebook = false; ShowQuestions = false; ShowGoogleAccount = false; ShowProviderSettings = false; GoogleDocs = googleDocs; PendingProjectOpen = false; ProjectMenuOpen = false },
            Cmd.none
        | ShowGoogleAccount ->
            let googleDocs, _ = GoogleDocs.update GoogleDocs.CloseManuscript state.GoogleDocs
            { state with ShowGoogleAccount = true; ShowProviderSettings = false; ShowLibrary = false; ShowRetrieval = false; ShowNotebook = false; ShowQuestions = false; ShowEmailReadings = false; GoogleDocs = googleDocs; PendingProjectOpen = false; ProjectMenuOpen = false },
            Cmd.none
        | ShowProviderSettings ->
            let googleDocs, _ = GoogleDocs.update GoogleDocs.CloseManuscript state.GoogleDocs
            { state with ShowProviderSettings = true; ShowGoogleAccount = false; ShowLibrary = false; ShowRetrieval = false; ShowNotebook = false; ShowQuestions = false; ShowEmailReadings = false; GoogleDocs = googleDocs; PendingProjectOpen = false; ProjectMenuOpen = false },
            Cmd.none
        | SaveSharedEmailRecipient ->
            let recipient = state.EmailReadings.ClientDraft.RecipientEmail.Trim()
            if String.IsNullOrWhiteSpace recipient then
                let emailReadings, _ = EmailReadings.update (EmailReadings.Message.ClientSavedResult (Error EmailReadings.ClientProblem.BlankRecipient)) state.EmailReadings
                { state with EmailReadings = emailReadings }, Cmd.none
            elif state.EmailReadings.ConnectionBusy then
                state, Cmd.none
            else
                let request : EmailReadings.ClientSaveRequest =
                    { ClientId = ""; ClientSecret = None; RecipientEmail = recipient }
                let emailReadings = { state.EmailReadings with ConnectionBusy = true; ConnectionNotice = None }
                { state with EmailReadings = emailReadings },
                Cmd.OfAsync.perform (fun () -> EmailReadingsApi.saveClient http request) () (EmailReadings.Message.ClientSavedResult >> EmailReadingsMsg)
        | ToggleNavCollapsed ->
            { state with NavCollapsed = not state.NavCollapsed }, Cmd.none
        | ToggleProjectMenu ->
            { state with ProjectMenuOpen = not state.ProjectMenuOpen }, Cmd.none
        | CloseProjectMenu ->
            { state with ProjectMenuOpen = false }, Cmd.none
        | EmailReadingsMsg message ->
            let emailReadings, effect = EmailReadings.update message state.EmailReadings
            { state with EmailReadings = emailReadings }, emailReadingsCommand http navigation effect
        | QuestionsMsg message ->
            let questions, effect = Questions.update message state.Questions
            { state with Questions = questions }, questionsCommand http effect
        | RetrievalMsg message ->
            let retrieval, effect = Retrieval.update message state.Retrieval
            { state with Retrieval = retrieval }, retrievalCommand http effect
        | NotebookMsg message ->
            let notebook, effect = Notebook.update message state.Notebook
            let opening = message = Notebook.Message.SetViewerOpen true
            let closing = message = Notebook.Message.SetViewerOpen false
            let googleDocs =
                if opening then fst (GoogleDocs.update GoogleDocs.CloseManuscript state.GoogleDocs)
                else state.GoogleDocs
            { state with
                Notebook = notebook
                ShowNotebook = if opening then true elif closing then false else state.ShowNotebook
                ShowLibrary = if opening then false else state.ShowLibrary
                ShowRetrieval = if opening then false else state.ShowRetrieval
                ShowQuestions = if opening then false else state.ShowQuestions
                ShowEmailReadings = if opening then false else state.ShowEmailReadings
                ShowGoogleAccount = if opening then false else state.ShowGoogleAccount
                ShowProviderSettings = if opening then false else state.ShowProviderSettings
                PendingProjectOpen = if opening then false else state.PendingProjectOpen
                GoogleDocs = googleDocs },
            notebookCommand http effect
        | ProviderMsg message ->
            let provider, effect = SummaryProvider.update message state.Provider
            let openingSettings = message = SummaryProvider.OpenPanel
            let closingSettings = message = SummaryProvider.ClosePanel
            let googleDocs =
                if provider.Open && state.GoogleDocs.PanelOpen then
                    fst (GoogleDocs.update GoogleDocs.ClosePanel state.GoogleDocs)
                else state.GoogleDocs
            { state with
                Provider = provider
                GoogleDocs = googleDocs
                ShowProviderSettings = if openingSettings then true elif closingSettings then false else state.ShowProviderSettings
                ShowGoogleAccount = if openingSettings then false else state.ShowGoogleAccount
                ShowLibrary = if openingSettings then false else state.ShowLibrary
                ShowRetrieval = if openingSettings then false else state.ShowRetrieval
                ShowNotebook = if openingSettings then false else state.ShowNotebook
                ShowQuestions = if openingSettings then false else state.ShowQuestions
                ShowEmailReadings = if openingSettings then false else state.ShowEmailReadings },
            providerCommand http effect
        | GoogleDocsMsg message ->
            let googleDocs, effect = GoogleDocs.update message state.GoogleDocs
            let openingGoogle = message = GoogleDocs.OpenPanel
            let closingGoogle = message = GoogleDocs.ClosePanel
            let provider =
                if googleDocs.PanelOpen && state.Provider.Open then
                    fst (SummaryProvider.update SummaryProvider.ClosePanel state.Provider)
                else state.Provider
            let hideOthers = googleDocs.Project.ViewerOpen || openingGoogle
            let showLibrary = if hideOthers then false else state.ShowLibrary
            let showRetrieval = if hideOthers then false else state.ShowRetrieval
            let showNotebook = if hideOthers then false else state.ShowNotebook
            let showQuestions = if hideOthers then false else state.ShowQuestions
            let showEmailReadings = if hideOthers then false else state.ShowEmailReadings
            let showProviderSettings = if hideOthers then false else state.ShowProviderSettings
            let showGoogleAccount =
                if googleDocs.Project.ViewerOpen || closingGoogle then false
                elif openingGoogle then true
                else state.ShowGoogleAccount
            let includeEmail =
                match EmailReadings.statusOf state.EmailReadings with
                | Some s -> s.ClientConfigured && not s.Connected
                | None -> false
            { state with GoogleDocs = googleDocs; Provider = provider; ShowLibrary = showLibrary; ShowRetrieval = showRetrieval; ShowNotebook = showNotebook; ShowQuestions = showQuestions; ShowEmailReadings = showEmailReadings; ShowGoogleAccount = showGoogleAccount; ShowProviderSettings = showProviderSettings },
            googleDocsCommand http navigation includeEmail effect
        | StatusMsg message ->
            let statuses, effect = SummaryStatus.updateStatuses message state.Statuses
            { state with Statuses = statuses }, statusCommand http effect
        | SummaryMsg message ->
            let summary, effect = Summary.update message state.Summary
            let reload =
                match message with
                | Summary.Responded (request, Error failure) when state.Summary.State = Summary.Generating request && Summary.reloadsProvider failure -> true
                | Summary.Accepted (_, _, _, Summary.RemoteFailed failure)
                | Summary.Polled (_, Some (Summary.RemoteFailed failure)) ->
                    summary.State = Summary.Failed failure && state.Summary.State <> summary.State && Summary.reloadsProvider failure
                | Summary.ReplacementAnswered (_, _, _, Error failure)
                | Summary.ReplacementAnswered (_, _, _, Ok (Summary.RemoteFailed failure))
                | Summary.ReplacementPolled (_, Some (Summary.RemoteFailed failure)) ->
                    summary.Replacement = Some (Summary.ReplacementFailed failure) && summary.Replacement <> state.Summary.Replacement && Summary.reloadsProvider failure
                | _ -> false
            let provider, providerEffect = if reload then SummaryProvider.update SummaryProvider.Load state.Provider else state.Provider, None
            { state with Summary = summary; Provider = provider },
            Cmd.batch [ summaryCommand http effect; providerCommand http providerEffect ]
        | ProjectsMsg message ->
            let projects, effect = Projects.update message state.Projects
            let onboarding =
                if state.Onboarding.IsNone && projects.HasLoaded then Some projects.Snapshot.Projects.IsEmpty
                else state.Onboarding
            let showLibrary =
                match message with
                | Select id when state.Projects.Busy.IsNone && state.Projects.Snapshot.Active = Some id -> false
                | Selected (Ok ()) when state.Projects.Busy = Some Selecting && state.PendingProjectOpen -> false
                | _ -> state.ShowLibrary
            let pendingProjectOpen =
                // A selection response may update the active project, but may
                // navigate only while its original open intent is still current.
                match message, effect with
                | _, Some (SendSelect _) -> true
                | Selected _, _ when state.Projects.Busy = Some Selecting -> false
                | _ -> state.PendingProjectOpen
            let projectMenuOpen =
                match message with
                | Select id when state.Projects.Busy.IsNone && state.Projects.Snapshot.Active = Some id -> false
                | Selected (Ok ()) when state.Projects.Busy = Some Selecting -> false
                | Created (Ok _) -> false
                | _ -> state.ProjectMenuOpen
            let state = { state with Projects = projects; Onboarding = onboarding; ShowLibrary = showLibrary; PendingProjectOpen = pendingProjectOpen; ProjectMenuOpen = projectMenuOpen }
            let projectCommand = effect |> Option.map (command http >> Cmd.map ProjectsMsg) |> Option.defaultValue Cmd.none
            // The page's Refresh button also reloads both library lists, so a
            // failed load can be retried.
            let state, projectCommand =
                match message with
                | Reload ->
                    let state, libraryCommand = updateLibrary http javascript Library.Refresh state
                    state, Cmd.batch [ projectCommand; libraryCommand ]
                | _ -> state, projectCommand
            // Follow the active project once the project list has loaded.
            if projects.HasLoaded && projects.Snapshot.Active <> state.Library.Project then
                let state, libraryCommand = updateLibrary http javascript (Library.ActiveProjectChanged projects.Snapshot.Active) state
                state, Cmd.batch [ projectCommand; libraryCommand ]
            else state, projectCommand
        | LibraryMsg message ->
            let next, cmd = updateLibrary http javascript message state
            let googleDocs =
                match message with
                | Library.OpenDocument _ when next.Library.Opened.IsSome ->
                    fst (GoogleDocs.update GoogleDocs.CloseManuscript next.GoogleDocs)
                | _ -> next.GoogleDocs
            { next with GoogleDocs = googleDocs }, cmd

    /// The summary and Google Docs project link follow the active project and open document after every message.
    let update http javascript navigation msg state =
        let viewOf (state: State) = state.Library.Project, state.Library.Opened
        let before = viewOf state
        let state, command = updateCore http javascript navigation msg state
        let googleDocs, googleSyncEffect =
            if state.Projects.HasLoaded && state.Projects.Snapshot.Active <> state.GoogleDocs.Project.ProjectId then
                GoogleDocs.update (GoogleDocs.ActiveProjectChanged state.Projects.Snapshot.Active) state.GoogleDocs
            else state.GoogleDocs, None
        let state = { state with GoogleDocs = googleDocs }
        let command = Cmd.batch [ command; googleDocsCommand http navigation false googleSyncEffect ]
        // The retrieval scope follows the active project, and any import or confirmed
        // deletion can change what is indexed, so coverage is reloaded while searching.
        let retrieval, retrievalEffects =
            let activeChanged =
                state.Projects.HasLoaded && state.Retrieval.ActiveProjectId <> state.Projects.Snapshot.Active
            let reloadCoverage =
                match msg with
                | LibraryMsg (Library.Uploaded (Ok (Library.Imported _)))
                | LibraryMsg (Library.DeletionMsg (Library.Deletion.Loaded (_, Ok _, _))) -> state.ShowRetrieval
                | _ -> false
            if activeChanged then
                let retrieval, effect =
                    Retrieval.update (Retrieval.Message.SetActiveProject state.Projects.Snapshot.Active) state.Retrieval
                if reloadCoverage then
                    let retrieval, coverageEffect = Retrieval.update Retrieval.Message.LoadCoverage retrieval
                    retrieval, [ effect; coverageEffect ]
                else
                    retrieval, [ effect ]
            elif reloadCoverage then
                let retrieval, effect = Retrieval.update Retrieval.Message.LoadCoverage state.Retrieval
                retrieval, [ effect ]
            else
                state.Retrieval, []

        // A newly opened document loads its per-document index when large
        // (>100 pages) and clears the retrieval selection otherwise, so a
        // selection never leaks across documents (F008 US2).
        let retrieval, retrievalEffects =
            if before = viewOf state then
                retrieval, retrievalEffects
            else
                match snd (viewOf state) with
                | Some documentId ->
                    match state.Library.Associations |> List.tryFind (fun item -> item.Document.Id = documentId) with
                    | Some association when association.Document.PageCount > PageSelection.maximumPages ->
                        let retrieval, effect = Retrieval.update (Retrieval.Message.LoadDocumentIndex documentId) retrieval
                        retrieval, retrievalEffects @ [ effect ]
                    | Some _ ->
                        let retrieval, effect = Retrieval.update Retrieval.Message.ClearDocumentScope retrieval
                        retrieval, retrievalEffects @ [ effect ]
                    | None -> retrieval, retrievalEffects
                | None -> retrieval, retrievalEffects
        let state = { state with Retrieval = retrieval }
        let command =
            Cmd.batch [ command; yield! retrievalEffects |> List.map (retrievalCommand http) ]
        let statuses, statusEffect =
            match msg with
            | SummaryMsg (Summary.Accepted _ | Summary.Responded _ | Summary.Dismissed _)
            | ProviderMsg (SummaryProvider.SavedResult (Ok _) | SummaryProvider.RemovedResult (Ok _))
            | LibraryMsg (Library.Removed _)
            | LibraryMsg (Library.DeletionMsg (Library.Deletion.Loaded (_, Ok _, _))) ->
                SummaryStatus.updateStatuses SummaryStatus.Refresh state.Statuses
            | _ -> SummaryStatus.followView before (viewOf state) state.Statuses
        let state = { state with Statuses = statuses }
        let command = Cmd.batch [ command; statusCommand http statusEffect ]
        // The notebook follows the active project and its documents, and is
        // refreshed after a project reload, a document removal, or a completed
        // library deletion (citation statuses may have changed). Its viewer
        // flag mirrors the main-area switch, so opening any other area (which
        // clears ShowNotebook above) also closes the notebook view state.
        let notebook, notebookEffects =
            let notebook, projectEffect =
                if state.Projects.HasLoaded && state.Notebook.ProjectId <> state.Projects.Snapshot.Active then
                    Notebook.update (Notebook.Message.ActiveProjectChanged state.Projects.Snapshot.Active) state.Notebook
                else
                    state.Notebook, None
            let notebook, viewerEffect =
                if notebook.ViewerOpen = state.ShowNotebook then
                    notebook, None
                else
                    Notebook.update (Notebook.Message.SetViewerOpen state.ShowNotebook) notebook
            let documents : Notebook.CitationDocument list =
                if state.Projects.HasLoaded && state.Library.HasLoadedProject && state.Library.Project = state.Projects.Snapshot.Active && state.Projects.Snapshot.Active.IsSome then
                    state.Library.Associations
                    |> List.map (fun association ->
                        { DocumentId = association.Document.Id
                          FileName = association.Document.FileName
                          PageCount = association.Document.PageCount })
                else
                    []
            let notebook =
                if notebook.ProjectDocuments = documents then notebook
                else fst (Notebook.update (Notebook.Message.SetProjectDocuments documents) notebook)
            let refresh =
                match msg with
                | ProjectsMsg Reload -> true
                | LibraryMsg (Library.Removed (_, _, Ok ())) -> true
                | LibraryMsg (Library.DeletionMsg (Library.Deletion.Loaded (_, Ok _, _))) -> true
                | _ -> false
            let notebook, refreshEffect =
                if refresh then Notebook.update Notebook.Message.Refresh notebook
                else notebook, None
            notebook, [ projectEffect; viewerEffect; refreshEffect ]
        let state = { state with Notebook = notebook }
        // Perguntas follows the active project (fencing any in-flight ask and
        // reloading that scope's history) and the summary-provider
        // configuration (cancelling a stale ask/preview or clearing the
        // unconfigured notice while preserving the question draft).
        let questions, questionsEffects =
            let projectCancelEffect =
                if state.Projects.HasLoaded
                   && state.Questions.ActiveProjectId <> state.Projects.Snapshot.Active
                   && state.Questions.Asking then
                    Some (Questions.Effect.CancelAsk state.Questions.AskRequest)
                else
                    None
            let questions, projectEffect =
                if state.Projects.HasLoaded && state.Questions.ActiveProjectId <> state.Projects.Snapshot.Active then
                    Questions.update (Questions.Message.SetActiveProject state.Projects.Snapshot.Active) state.Questions
                else
                    state.Questions, None
            let questions, providerEffect =
                match msg with
                | ProviderMsg (SummaryProvider.SavedResult (Ok _) | SummaryProvider.RemovedResult (Ok _)) ->
                    Questions.update Questions.Message.ProviderConfigChanged questions
                | _ -> questions, None
            // Mirror the notebook refresh: a project reload, a document
            // removal, or a completed library deletion can change resolved
            // citation statuses, so reload the history in the background
            // instead of requiring a manual reload.
            let questions, refreshEffect =
                let refresh =
                    match msg with
                    | ProjectsMsg Reload -> true
                    | LibraryMsg (Library.Removed (_, _, Ok ())) -> true
                    | LibraryMsg (Library.DeletionMsg (Library.Deletion.Loaded (_, Ok _, _))) -> true
                    | _ -> false
                if refresh then Questions.update Questions.Message.Refresh questions
                else questions, None
            questions, [ projectCancelEffect; projectEffect; providerEffect; refreshEffect ]
        let state = { state with Questions = questions }
        // Email readings follow the active project (fencing any in-flight send
        // and reloading that project's schedule + delivery history, while the
        // workspace-global Gmail connection survives) and the summary-provider
        // configuration (cancelling a stale send/preview tied to the old
        // provider while preserving setup drafts and finished outcomes).
        let emailReadings, emailEffects =
            let emailReadings, projectEffect =
                if state.Projects.HasLoaded && state.EmailReadings.ActiveProjectId <> state.Projects.Snapshot.Active then
                    EmailReadings.update (EmailReadings.Message.SetActiveProject state.Projects.Snapshot.Active) state.EmailReadings
                else
                    state.EmailReadings, None
            let emailReadings, providerEffect =
                match msg with
                | ProviderMsg (SummaryProvider.SavedResult (Ok _) | SummaryProvider.RemovedResult (Ok _)) ->
                    EmailReadings.update EmailReadings.Message.ProviderConfigChanged emailReadings
                | _ -> emailReadings, None
            // US2 (T011): a finished manual send and a successful disconnect
            // refresh the active project's schedule + delivery history from
            // the server, so server-side changes (a certain-rejection delivery
            // recorded on a 502, schedules disabled by the disconnect, a
            // scheduled fire claimed by a tick) surface without a manual
            // reload. The pure state machine already prepends the returned
            // delivery and disables the local schedule, so this reload is
            // reconciliation only; it is skipped while a load is in flight
            // (the `Refresh` guard) and for stale/needs-confirmation send
            // responses, which leave `Send` non-terminal.
            let emailReadings, refreshEffect =
                let refresh =
                    match msg with
                    | EmailReadingsMsg (EmailReadings.Message.DisconnectedResult (Ok _)) ->
                        match emailReadings.ConnectionNotice with
                        | Some (EmailReadings.ConnectionNotice.Disconnected _) -> true
                        | _ -> false
                    | EmailReadingsMsg (EmailReadings.Message.SendCompleted (_, _)) ->
                        match emailReadings.Send with
                        | EmailReadings.SendState.Accepted _
                        | EmailReadings.SendState.Uncertain _
                        | EmailReadings.SendState.Failed _ -> true
                        | _ -> false
                    | _ -> false
                if refresh then EmailReadings.update EmailReadings.Message.Refresh emailReadings
                else emailReadings, None
            emailReadings, [ projectEffect; providerEffect; refreshEffect ]
        let state = { state with EmailReadings = emailReadings }
        let active = SummaryProvider.activeOf state.Provider
        let available : Summary.Available =
            { Configured = active.IsSome
              IsLocal = active |> Option.map (fun a -> a.IsLocal) |> Option.defaultValue false }
        let summary, _ = Summary.update (Summary.AvailabilityChanged available) state.Summary
        let state = { state with Summary = summary }
        let summary, effects = Summary.followOpened state.Library state.Summary
        // Keep the summary's large-document flag and selected pages in step
        // with the opened document and the retrieval selection (F008 US2).
        // Summary ignores these while a send is frozen, so consent always
        // matches what is sent.
        let isLarge =
            match state.Library.Opened with
            | Some documentId ->
                state.Library.Associations
                |> List.exists (fun item -> item.Document.Id = documentId && item.Document.PageCount > PageSelection.maximumPages)
            | None -> false
        let summary =
            let summary =
                if summary.IsLargeDocument = isLarge then summary
                else fst (Summary.update (Summary.SetLargeDocument isLarge) summary)
            let selectedPages = Retrieval.selectedPagesList state.Retrieval
            if summary.SelectedPages = selectedPages then summary
            else fst (Summary.update (Summary.SetSelectedPages selectedPages) summary)
        { state with Summary = summary }, Cmd.batch [ command; yield! effects |> List.map (Some >> summaryCommand http); yield! notebookEffects |> List.map (notebookCommand http); yield! questionsEffects |> List.map (questionsCommand http); yield! emailEffects |> List.map (emailReadingsCommand http navigation) ]

    let roleLabel = function
        | FocusedSource -> Texts.focusedSource
        | ReferenceSource -> Texts.referenceSource

    /// The marker of a running, finished or failed summary (FR-008); nothing when there is none.
    let summaryMarker (status: SummaryStatus.Status option) =
        cond status <| function
            | Some status ->
                let word = match status with SummaryStatus.Status.Running -> Texts.summaryRunning | SummaryStatus.Status.Finished -> Texts.summaryReady | SummaryStatus.Status.Failed -> Texts.summaryFailed
                small { attr.``class`` "summary-marker"; attr.title word; text word }
            | None -> empty ()

    let private deletionView (model: Library.Deletion.Model) dispatch =
        let send message = dispatch (Library.DeletionMsg message)
        concat {
            cond (not model.Selected.IsEmpty) <| function
                | false -> empty ()
                | true ->
                    div {
                        attr.``class`` "library-deletion-bar"
                        span {
                            attr.``class`` "library-deletion-count"
                            text (if model.Selected.Count = 1 then "1 selecionado" else $"{model.Selected.Count} selecionados")
                        }
                        button {
                            attr.``type`` "button"
                            attr.``class`` "library-deletion-action"
                            attr.disabled (not model.Restored || model.Busy || model.Pending.IsSome || model.Preview.IsSome)
                            on.click (fun _ -> send Library.Deletion.Preview)
                            text Texts.deleteSelection
                        }
                    }
            cond model.Error <| function
                | true -> p { "role" => "alert"; text (FailureTexts.deletion ()) }
                | false -> empty ()
            cond model.Rejected <| function
                | true -> p { "role" => "alert"; text Texts.deletionRejected }
                | false -> empty ()
            cond model.Pending <| function
                | Some _ -> concat {
                    p { "role" => "status"; text Texts.deletionUnknown }
                    button {
                        attr.``type`` "button"; attr.disabled model.Busy
                        on.click (fun _ -> send Library.Deletion.RepeatConfirmation)
                        text Texts.deletionRepeat
                    }
                    }
                | None -> empty ()
            cond model.Preview <| function
                | Some preview when model.Pending.IsNone ->
                    section {
                        "role" => "region"; "aria-label" => Texts.deletionImpact
                        h3 { text Texts.deletionImpact }
                        p { text Texts.deletionWarning }
                        p { text Texts.deletionCopies }
                        cond model.Changed <| function
                            | true -> p { "role" => "alert"; text Texts.deletionChanged }
                            | false -> empty ()
                        ul {
                            forEach preview.Documents <| fun document ->
                                li {
                                    strong { text document.Name }
                                    cond document.Projects.IsEmpty <| function
                                        | true -> p { text Texts.deletionNoProjects }
                                        | false -> empty ()
                                    ul {
                                        forEach document.Projects <| fun project ->
                                            li {
                                                text project.Name; text " — "
                                                text (if project.Role = "FocusedSource" then Texts.focusedSources else Texts.referenceSources)
                                                text " — "
                                                text (if project.HasSummary then Texts.deletionSummary else Texts.deletionNoSummary)
                                            }
                                    }
                                }
                        }
                        button {
                            attr.``type`` "button"; attr.disabled model.Busy
                            on.click (fun _ -> send Library.Deletion.Cancel); text Texts.deletionCancel
                        }
                        button {
                            attr.``type`` "button"; attr.disabled model.Busy
                            on.click (fun _ -> send (Library.Deletion.Confirm (Guid.NewGuid()))); text Texts.deletionConfirm
                        }
                    }
                | _ -> empty ()
            cond (not model.Outcomes.IsEmpty || model.Pending.IsSome || model.Busy) <| function
                | false -> empty ()
                | true ->
                    concat {
                        h3 { text Texts.deletionResults }
                        button {
                            attr.``type`` "button"
                            on.click (fun _ -> send Library.Deletion.Load); text Texts.deletionRefresh
                        }
                    }
            forEach model.Outcomes <| fun outcome ->
                section {
                    "aria-label" => (string outcome.OperationId)
                    p {
                        "role" => "status"
                        text (match outcome.Status with
                              | "complete" -> Texts.deletionComplete
                              | "running" -> Texts.deletionRunning
                              | _ -> Texts.deletionPartial)
                    }
                    ul {
                        forEach outcome.Items <| fun item ->
                            li {
                                span { text item.Name; text " — "; text (if item.Outcome = "deleted" then Texts.deletionDeleted else Texts.deletionIncomplete) }
                                cond (item.Outcome <> "deleted") <| function
                                    | true -> small { text (if item.Reason = "storage_error" then Texts.deletionStorageError else Texts.deletionPending) }
                                    | false -> empty ()
                            }
                    }
                    cond (match outcome.Status with "partial" -> Some false | "complete" -> Some true | _ -> None) <| function
                        | Some false ->
                            button {
                                attr.``type`` "button"; attr.disabled model.Busy
                                on.click (fun _ -> send (Library.Deletion.Retry outcome.OperationId)); text Texts.deletionRetry
                            }
                        | Some true ->
                            button {
                                attr.``type`` "button"; attr.disabled (model.Busy || model.Pending.IsSome)
                                on.click (fun _ -> send (Library.Deletion.Acknowledge outcome.OperationId)); text Texts.deletionAcknowledge
                            }
                        | _ -> empty ()
                }
        }

    let private pdfIcon () =
        svg {
            "width" => "18"
            "height" => "18"
            "viewBox" => "0 0 24 24"
            "fill" => "none"
            "stroke" => "currentColor"
            "stroke-width" => "1.75"
            "stroke-linecap" => "round"
            "stroke-linejoin" => "round"
            "aria-hidden" => "true"
            attr.``class`` "library-pdf-icon"
            elt "path" { "d" => "M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z" }
            elt "polyline" { "points" => "14 2 14 8 20 8" }
            elt "line" { "x1" => "16"; "y1" => "13"; "x2" => "8"; "y2" => "13" }
            elt "line" { "x1" => "16"; "y1" => "17"; "x2" => "8"; "y2" => "17" }
        }

    let libraryView (library: Library.Model) dispatch =
        let busy = library.Busy.IsSome
        let associated = library.Associations |> List.map (fun item -> item.Document.Id) |> Set.ofList
        section {
            attr.``class`` "library-view"
            "data-testid" => "library-view"
            div {
                attr.``class`` "library-header"
                div {
                    h2 { text Texts.library }
                    cond library.HasLoadedLibrary <| function
                        | true ->
                            p {
                                attr.``class`` "library-subtitle"
                                text $"{Texts.documentCount library.Documents.Length} · biblioteca compartilhada"
                            }
                        | false -> empty ()
                }
                div {
                    attr.``class`` "library-header-actions"
                    label {
                        attr.``class`` "library-import-button"
                        "for" => "library-file"
                        text (if library.Busy = Some Library.Uploading then Texts.importing else "+ Importar PDF")
                    }
                    comp<InputFile> {
                        "id" => "library-file"
                        "class" => "onboarding-file"
                        "aria-label" => Texts.importPdf
                        "accept" => ".pdf,application/pdf"
                        "disabled" => busy
                        attr.callback "OnChange" (fun (event: InputFileChangeEventArgs) -> dispatch (Library.Upload event.File))
                    }
                }
            }
            cond library.Notice <| function
                | Some (Library.Imported document) -> p { "role" => "status"; attr.``class`` "library-notice"; text (Texts.imported document.FileName) }
                | Some (Library.Reused document) ->
                    p { "role" => "status"; attr.``class`` "library-notice"; text (Texts.reused document.FileName) }
                | None -> empty ()
            cond library.Error <| function
                | Some error -> p { attr.``class`` "error"; "role" => "alert"; text (FailureTexts.library error) }
                | None -> empty ()
            cond (library.HasLoadedLibrary && library.Documents.IsEmpty) <| function
                | true ->
                    div {
                        attr.``class`` "settings-card library-empty"
                        p { text Texts.emptyLibrary }
                    }
                | false ->
                    ul {
                        attr.``class`` "documents library-list"
                        forEach library.Documents <| fun document ->
                            li {
                                attr.``class`` "library-row"
                                input {
                                    attr.``type`` "checkbox"
                                    attr.``class`` "library-checkbox"
                                    "aria-label" => $"{Texts.deletionSelection}: {document.FileName}"
                                    attr.``checked`` (library.Deletion.Selected.Contains document.Id)
                                    attr.disabled (not library.Deletion.Restored || library.Deletion.Busy || library.Deletion.Preview.IsSome || library.Deletion.Pending.IsSome)
                                    on.change (fun _ -> dispatch (Library.DeletionMsg (Library.Deletion.Select document.Id)))
                                }
                                pdfIcon ()
                                div {
                                    attr.``class`` "library-doc-meta"
                                    span { attr.``class`` "library-doc-name"; text document.FileName }
                                    small { attr.``class`` "library-doc-pages"; text $"{document.PageCount} p." }
                                }
                                cond library.Project <| function
                                    | None -> empty ()
                                    | Some _ ->
                                        cond (associated.Contains document.Id) <| function
                                            | true -> span { attr.``class`` "library-chip"; text Texts.inThisProject }
                                            | false ->
                                                span {
                                                    attr.``class`` "actions"
                                                    forEach [ FocusedSource; ReferenceSource ] <| fun role ->
                                                        button {
                                                            attr.``type`` "button"
                                                            attr.``class`` "library-add-btn"
                                                            attr.disabled busy
                                                            on.click (fun _ -> dispatch (Library.Associate (document.Id, role)))
                                                            text (if role = FocusedSource then "+ Principal" else "+ Referência")
                                                        }
                                                }
                            }
                    }
            deletionView library.Deletion dispatch
        }

    let projectDocuments (library: Library.Model) showLibrary (statuses: SummaryStatus.StatusEntry list) dispatch =
        let busy = library.Busy.IsSome
        section {
            attr.``class`` "project-document-list"
            cond library.Project <| function
                | None -> p { text Texts.noProject }
                | Some project ->
                    concat {
                        cond library.LoadingProject <| function
                            | true -> p { "role" => "status"; text Texts.loadingDocuments }
                            | false -> empty ()
                        cond (library.HasLoadedProject && library.Associations.IsEmpty) <| function
                            | true -> p { text Texts.noDocuments }
                            | false -> empty ()
                        forEach [ FocusedSource, Texts.focusedSources; ReferenceSource, Texts.referenceSources ] <| fun (role, heading) ->
                            concat {
                                h3 { text heading }
                                ul {
                                    attr.``class`` "project-documents"
                                    "aria-label" => heading
                                    forEach (library.Associations |> List.filter (fun association -> association.Role = role)) <| fun association ->
                                        li {
                                            attr.``class`` (if not showLibrary && library.Opened = Some association.Document.Id then "selected" else "")
                                            button {
                                                attr.``type`` "button"
                                                attr.``class`` "item-open"
                                                "aria-current" => (if not showLibrary && library.Opened = Some association.Document.Id then "true" else "false")
                                                "aria-expanded" => (if library.Options = Some association.Document.Id then "true" else "false")
                                                on.click (fun _ ->
                                                    if not showLibrary && library.Opened = Some association.Document.Id then
                                                        dispatch (Library.RevealOptions association.Document.Id)
                                                    else dispatch (Library.OpenDocument association.Document.Id))
                                                text association.Document.FileName
                                            }
                                            small { text (Texts.pageCount association.Document.PageCount) }
                                            summaryMarker (SummaryStatus.documentStatus statuses project association.Document.Id)
                                            strong { attr.``class`` "role"; text (roleLabel association.Role) }
                                            cond (library.Options = Some association.Document.Id) <| function
                                                | true ->
                                                    div {
                                                        attr.``class`` "item-options"
                                                        button {
                                                            attr.``type`` "button"
                                                            attr.disabled (busy || library.ChangingRole.IsSome)
                                                            let role = if association.Role = FocusedSource then ReferenceSource else FocusedSource
                                                            on.click (fun _ -> dispatch (Library.ChangeRole (association.Document.Id, role)))
                                                            text (if role = FocusedSource then Texts.makeFocused else Texts.makeReference)
                                                        }
                                                        button {
                                                            attr.``type`` "button"
                                                            attr.disabled busy
                                                            on.click (fun _ -> dispatch (Library.Remove association.Document.Id))
                                                            text Texts.remove
                                                        }
                                                    }
                                                | false -> empty ()
                                        }
                                }
                            }
                    }
        }

    /// The context needed to understand and reproduce a summary (FR-008).
    let summaryContext (document: Library.Document) (generated: Summary.Generated) =
        let generatedAt = Texts.dateTime generated.GeneratedAt
        let unreadable = if generated.UnreadablePages.IsEmpty then "" else Texts.unreadable (Texts.pages (generated.UnreadablePages |> List.distinct |> List.sort))
        let omitted = if generated.OmittedPoints = 0 then "" else Texts.omittedPoints generated.OmittedPoints
        Texts.covered document.FileName (Texts.pages (generated.PagesCovered |> List.distinct |> List.sort)) + unreadable + Texts.provenance generatedAt generated.Model generated.ServiceHost + omitted

    let private plainButton label (cssClass: string option) onClick =
        button {
            attr.``type`` "button"
            match cssClass with
            | Some name -> attr.``class`` name
            | None -> attr.empty ()
            on.click onClick
            text label
        }

    let private progressText progress =
        match progress with
        | Some Summary.Queued -> span { attr.``class`` "summary-progress summary-queued"; text Texts.summaryQueued }
        | Some (Summary.PagesProcessed (processed, total)) ->
            span { attr.``class`` "summary-progress"; text (Texts.processedPages processed total) }
        | Some Summary.Combining -> span { attr.``class`` "summary-progress"; text Texts.combining }
        | None -> empty ()

    let private confirmDialog (document: Library.Document) (target: Summary.ConfirmTarget) replacement dispatch =
        let title = Texts.providerConfirmTitle target.ProviderLabel
        elt "dialog" {
            attr.id "send-confirmation"
            attr.``class`` "send-dialog"
            "role" => "alertdialog"
            "aria-label" => title
            "aria-modal" => "true"
            "aria-describedby" => "send-disclosure send-information"
            on.event "cancel" (fun _ -> dispatch Summary.CancelSend)
            h3 { text title }
            p {
                attr.id "send-disclosure"
                text (Texts.providerConfirmBody document.FileName document.PageCount target.ProviderLabel target.ServiceHost target.Model)
                if replacement then
                    text Texts.space
                    text (Texts.providerFeedbackPrivacy target.ProviderLabel target.ServiceHost target.Model)
            }
            cond target.SelectedPageCount <| function
                | Some count -> p { attr.``class`` "send-selected-pages"; text (Texts.selectedPageCountNotice count) }
                | None -> empty ()
            p { attr.id "send-information"; attr.``class`` "send-info"; text Texts.providerConfirmPrivacyNote }
            div {
                attr.``class`` "send-actions"
                button {
                    attr.``type`` "button"
                    attr.``class`` "send-cancel"
                    "autofocus" => "autofocus"
                    on.click (fun _ -> dispatch Summary.CancelSend)
                    text Texts.cancel
                }
                plainButton Texts.sendAndSummarize (Some "send-confirm") (fun _ -> dispatch Summary.ConfirmSend)
            }
        }

    /// One link per consecutive run of validated pages, always for the open document.
    let private citations contentUrl pages =
        let runs =
            pages
            |> List.fold (fun groups page ->
                match groups with
                | current :: rest when page = List.head current + 1 -> (page :: current) :: rest
                | _ -> [page] :: groups) []
            |> List.rev
            |> List.map List.rev
        forEach (List.indexed runs) <| fun (index, run) -> concat {
            if index > 0 then text Texts.citationSeparator
            a {
                attr.``class`` "citation"
                attr.href $"{contentUrl}#page={List.head run}"
                "target" => "_blank"
                "rel" => "noopener"
                text (Texts.pages run)
            }
        }

    let private summaryPanel (document: Library.Document) (generated: Summary.Generated) replacing dispatch =
        section {
            attr.``class`` "summary card"
            div {
                attr.style "display: flex; justify-content: space-between; align-items: center"
                h3 { text Texts.summaryReady }
                button {
                    attr.``type`` "button"
                    attr.disabled replacing
                    attr.style "color: var(--danger)"
                    on.click (fun _ -> dispatch Summary.Delete)
                    text Texts.delete
                }
            }
            p {
                attr.``class`` "summary-label"
                strong { text Texts.generated }
            }
            p { attr.``class`` "summary-context"; text (summaryContext document generated) }
            ul {
                attr.``class`` "summary-points"
                forEach generated.Points <| fun point ->
                    li {
                        span { attr.``class`` "point-text"; text point.Text }
                        text Texts.space
                        citations document.ContentUrl point.Pages
                    }
            }
        }

    let private providerSetupForm (provider: SummaryProvider.Model) (inlineMode: bool) dispatch =
        let prefix = if inlineMode then "onboarding-provider" else "provider"
        div {
            attr.``class`` "provider-form"
            cond provider.Status <| function
                | SummaryProvider.Unavailable ->
                    p {
                        attr.``class`` "error"
                        "role" => "alert"
                        text Texts.providerLoadFailed
                        text Texts.space
                        plainButton Texts.retry None (fun _ -> dispatch SummaryProvider.Load)
                    }
                | _ ->
                    form {
                        "novalidate" => true
                        on.submit (fun _ -> dispatch SummaryProvider.Submit)
                        "onsubmit:preventDefault" => true
                        div {
                            attr.``class`` "provider-field"
                            label { "for" => $"{prefix}-select"; text Texts.providerLabel }
                            select {
                                attr.id $"{prefix}-select"
                                attr.disabled provider.Busy
                                attr.value provider.Draft.Provider
                                on.change (fun event -> dispatch (SummaryProvider.SelectProvider (string event.Value)))
                                forEach provider.Presets <| fun preset ->
                                    option {
                                        attr.value preset.Provider
                                        attr.selected (preset.Provider = provider.Draft.Provider)
                                        text preset.Label
                                    }
                                option {
                                    attr.value "custom"
                                    attr.selected ("custom" = provider.Draft.Provider)
                                    text Texts.customProviderLabel
                                }
                            }
                        }
                        cond (SummaryProvider.showsEndpointField provider) <| function
                            | true ->
                                div {
                                    attr.``class`` "provider-field"
                                    label { "for" => $"{prefix}-endpoint"; text Texts.providerEndpointLabel }
                                    input {
                                        attr.id $"{prefix}-endpoint"
                                        attr.``type`` "url"
                                        attr.placeholder Texts.providerEndpointPlaceholder
                                        attr.disabled provider.Busy
                                        attr.value provider.Draft.Endpoint
                                        on.input (fun event -> dispatch (SummaryProvider.EditEndpoint (string event.Value)))
                                    }
                                }
                            | false -> empty ()
                        div {
                            attr.``class`` "provider-field"
                            label { "for" => $"{prefix}-model"; text Texts.providerModelLabel }
                            input {
                                attr.id $"{prefix}-model"
                                attr.``type`` "text"
                                attr.disabled provider.Busy
                                attr.value provider.Draft.Model
                                on.input (fun event -> dispatch (SummaryProvider.EditModel (string event.Value)))
                            }
                        }
                        cond (SummaryProvider.showsApiKeyField provider) <| function
                            | true ->
                                div {
                                    attr.``class`` "provider-field"
                                    let keyLabel = if SummaryProvider.requiresApiKey provider then Texts.providerApiKeyLabel else Texts.providerApiKeyOptionalLabel
                                    label { "for" => $"{prefix}-api-key"; text keyLabel }
                                    input {
                                        attr.id $"{prefix}-api-key"
                                        attr.``type`` "password"
                                        "autocomplete" => "off"
                                        attr.disabled (provider.Busy || provider.Draft.ClearApiKey)
                                        attr.value provider.Draft.ApiKey
                                        on.input (fun event -> dispatch (SummaryProvider.EditApiKey (string event.Value)))
                                    }
                                    cond (SummaryProvider.retainsExistingKey provider) <| function
                                        | true -> small { text Texts.providerApiKeySavedHint }
                                        | false -> empty ()
                                    cond (SummaryProvider.canClearApiKey provider) <| function
                                        | true ->
                                            label {
                                                attr.``class`` "provider-clear-key"
                                                input {
                                                    attr.``type`` "checkbox"
                                                    attr.``checked`` provider.Draft.ClearApiKey
                                                    attr.disabled provider.Busy
                                                    on.change (fun event -> dispatch (SummaryProvider.ToggleClearApiKey (event.Value :?> bool)))
                                                }
                                                text Texts.providerClearApiKey
                                            }
                                        | false -> empty ()
                                }
                            | false ->
                                p { attr.``class`` "muted"; text Texts.providerOllamaNoKey }
                        cond provider.Notice <| function
                            | Some (SummaryProvider.ValidationFailed _ as notice)
                            | Some (SummaryProvider.RemoveFailed as notice) ->
                                p { attr.``class`` "error"; "role" => "alert"; text (FailureTexts.providerNotice notice) }
                            | _ -> empty ()
                        div {
                            attr.``class`` "provider-actions"
                            button {
                                attr.``type`` "submit"
                                attr.``class`` "summary-primary"
                                attr.disabled provider.Busy
                                text (if provider.Busy then Texts.providerSaving else Texts.providerSave)
                            }
                            cond (SummaryProvider.isConfigured provider) <| function
                                | true ->
                                    button {
                                        attr.``type`` "button"
                                        attr.disabled provider.Busy
                                        on.click (fun _ -> dispatch SummaryProvider.Remove)
                                        text (if provider.Busy then Texts.providerRemoving else Texts.providerRemove)
                                    }
                                | false -> empty ()
                            cond (not inlineMode) <| function
                                | true ->
                                    button {
                                        attr.``type`` "button"
                                        attr.disabled provider.Busy
                                        on.click (fun _ -> dispatch SummaryProvider.ClosePanel)
                                        text Texts.close
                                    }
                                | false -> empty ()
                        }
                    }
        }

    let private providerBanner (provider: SummaryProvider.Model) dispatch =
        cond provider.Notice <| function
            | Some (SummaryProvider.Saved _ as notice)
            | Some (SummaryProvider.Removed as notice) when not provider.Open ->
                section {
                    attr.``class`` "card provider-notice"
                    "role" => "status"
                    p { text (FailureTexts.providerNotice notice) }
                    plainButton Texts.close None (fun _ -> dispatch SummaryProvider.DismissNotice)
                }
            | _ -> empty ()

    let private googleDocsBanner (google: GoogleDocs.Model) dispatch =
        cond google.ConnectionNotice <| function
            | Some (GoogleDocs.ConnectionNotice.ReturnConnected as notice)
            | Some (GoogleDocs.ConnectionNotice.ReturnDenied as notice)
            | Some (GoogleDocs.ConnectionNotice.ReturnFailed as notice)
            | Some (GoogleDocs.ConnectionNotice.Disconnected _ as notice) when not google.PanelOpen ->
                section {
                    attr.``class`` "card google-docs-notice"
                    "role" => "status"
                    p { text (FailureTexts.googleConnectionNotice notice) }
                    cond (notice = GoogleDocs.ConnectionNotice.Disconnected false) <| function
                        | true ->
                            p {
                                a {
                                    attr.href Texts.googleDocsPermissionsUrl
                                    "target" => "_blank"
                                    "rel" => "noopener"
                                    text Texts.googleDocsPermissionsLinkText
                                }
                            }
                        | false -> empty ()
                    plainButton Texts.close None (fun _ -> dispatch GoogleDocs.DismissConnectionNotice)
                }
            | _ -> empty ()

    let private googleDocsPanel (google: GoogleDocs.Model) dispatch =
        let secretLabel =
            if GoogleDocs.requiresClientSecret google then Texts.googleDocsClientSecretLabel
            else Texts.googleDocsClientSecretOptionalLabel
        div {
            attr.``class`` "google-docs-form"
            section {
                attr.``class`` "google-docs-disclosure"
                h3 { text Texts.googleDocsScopeDisclosureTitle }
                ul {
                    li { text Texts.googleDocsScopeDisclosureBroad }
                    li { text Texts.googleDocsScopeDisclosureExplicit }
                    li { text Texts.googleDocsScopeDisclosureNoWriteOrDrive }
                    li { text Texts.googleDocsScopeDisclosureNoAi }
                }
            }
            cond google.Connection <| function
                | GoogleDocs.Unavailable ->
                    p {
                        attr.``class`` "error"
                        "role" => "alert"
                        text Texts.googleDocsLoadFailed
                        text Texts.space
                        plainButton Texts.retry None (fun _ -> dispatch GoogleDocs.LoadConnection)
                    }
                | _ ->
                    concat {
                        h4 { text Texts.googleDocsClientHeading }
                        elt "details" {
                            attr.``class`` "oauth-help"
                            "data-testid" => "google-docs-oauth-help"
                            elt "summary" { text Texts.googleDocsClientHelpSummary }
                            p { attr.``class`` "muted"; text Texts.googleDocsClientHelpIntro }
                            ol {
                                li { text Texts.googleDocsClientHelpStep1 }
                                li { text Texts.googleDocsClientHelpStep2 }
                                li { text Texts.googleDocsClientHelpStep3 }
                                li { text Texts.googleDocsClientHelpStep4 }
                            }
                            p {
                                a {
                                    attr.href Texts.googleDocsClientHelpCredentialsUrl
                                    attr.target "_blank"
                                    attr.rel "noopener noreferrer"
                                    text Texts.googleDocsClientHelpCredentialsLink
                                }
                                text " · "
                                a {
                                    attr.href Texts.googleDocsClientHelpDocsApiUrl
                                    attr.target "_blank"
                                    attr.rel "noopener noreferrer"
                                    text Texts.googleDocsClientHelpDocsApiLink
                                }
                            }
                        }
                        form {
                            "novalidate" => true
                            on.submit (fun _ -> dispatch GoogleDocs.SubmitClient)
                            "onsubmit:preventDefault" => true
                            div {
                                attr.``class`` "provider-field"
                                label { "for" => "google-client-id"; text Texts.googleDocsClientIdLabel }
                                input {
                                    attr.id "google-client-id"
                                    attr.``type`` "text"
                                    "autocomplete" => "off"
                                    attr.disabled google.ConnectionBusy
                                    attr.value google.ClientDraft.ClientId
                                    on.input (fun event -> dispatch (GoogleDocs.EditClientId (string event.Value)))
                                }
                            }
                            div {
                                attr.``class`` "provider-field"
                                label { "for" => "google-client-secret"; text secretLabel }
                                input {
                                    attr.id "google-client-secret"
                                    attr.``type`` "password"
                                    "autocomplete" => "off"
                                    attr.disabled google.ConnectionBusy
                                    attr.value google.ClientDraft.ClientSecret
                                    on.input (fun event -> dispatch (GoogleDocs.EditClientSecret (string event.Value)))
                                }
                                cond (GoogleDocs.retainsExistingClientSecret google) <| function
                                    | true -> small { text Texts.googleDocsClientSecretSavedHint }
                                    | false -> empty ()
                            }
                            cond google.ConnectionNotice <| function
                                | Some (GoogleDocs.ConnectionNotice.ClientValidationFailed _ as notice)
                                | Some (GoogleDocs.ConnectionNotice.ConnectFailed as notice)
                                | Some (GoogleDocs.ConnectionNotice.DisconnectFailed as notice) ->
                                    p { attr.``class`` "error"; "role" => "alert"; text (FailureTexts.googleConnectionNotice notice) }
                                | Some (GoogleDocs.ConnectionNotice.ClientSaved as notice) ->
                                    p { "role" => "status"; text (FailureTexts.googleConnectionNotice notice) }
                                | _ -> empty ()
                            div {
                                attr.``class`` "provider-actions"
                                button {
                                    attr.``type`` "submit"
                                    attr.disabled google.ConnectionBusy
                                    text (if google.ConnectionBusy then Texts.googleDocsSavingClient else Texts.googleDocsSaveClient)
                                }
                                cond (GoogleDocs.isClientConfigured google && not (GoogleDocs.isConnected google)) <| function
                                    | true ->
                                        button {
                                            attr.``type`` "button"
                                            attr.``class`` "summary-primary google-docs-connect"
                                            attr.disabled google.ConnectionBusy
                                            on.click (fun _ -> dispatch GoogleDocs.StartConnect)
                                            text (if google.ConnectionBusy then Texts.googleDocsConnecting else Texts.googleDocsConnect)
                                        }
                                    | false -> empty ()
                                cond (GoogleDocs.isConnected google || GoogleDocs.isClientConfigured google) <| function
                                    | true ->
                                        button {
                                            attr.``type`` "button"
                                            attr.``class`` "google-docs-disconnect"
                                            attr.disabled google.ConnectionBusy
                                            on.click (fun _ -> dispatch GoogleDocs.Disconnect)
                                            text (if google.ConnectionBusy then Texts.googleDocsDisconnecting else Texts.googleDocsDisconnect)
                                        }
                                    | false -> empty ()
                            }
                            cond (GoogleDocs.isConnected google) <| function
                                | true -> p { attr.``class`` "muted"; text Texts.googleDocsDisconnectNote }
                                | false -> empty ()
                        }
                    }
        }

    let private manuscriptLinkForm (project: GoogleDocs.ProjectState) (isReplace: bool) dispatch =
        let inputId = if isReplace then "google-doc-url-replace" else "google-doc-url"
        form {
            attr.``class`` "manuscript-link-form"
            "novalidate" => true
            on.submit (fun _ -> dispatch GoogleDocs.SubmitLink)
            "onsubmit:preventDefault" => true
            label { "for" => inputId; text Texts.googleDocsLinkUrlLabel }
            input {
                attr.id inputId
                attr.``type`` "url"
                attr.placeholder Texts.googleDocsLinkUrlPlaceholder
                attr.disabled (project.SavingLink || project.Unlinking)
                attr.value project.LinkDraft
                on.input (fun event -> dispatch (GoogleDocs.EditLinkUrl (string event.Value)))
            }
            button {
                attr.``type`` "submit"
                attr.disabled (project.SavingLink || project.Unlinking)
                text (if project.SavingLink then Texts.googleDocsLinking
                      elif isReplace then Texts.googleDocsReplaceLinkAction
                      else Texts.googleDocsLinkAction)
            }
        }

    let private projectManuscriptSidebar (google: GoogleDocs.Model) (showLibrary: bool) dispatch =
        let project = google.Project
        cond project.ProjectId <| function
            | None -> empty ()
            | Some _ ->
                let hasLink = project.Link.IsSome
                let expandByDefault = project.ViewerOpen || project.ConfirmingUnlink || project.LinkError.IsSome || project.LinkLoadFailed || project.UnlinkError
                elt "details" {
                    attr.``class`` "manuscript-section manuscript-disclosure"
                    "aria-label" => Texts.googleDocsManuscriptHeading
                    if expandByDefault then "open" => "open" else attr.empty ()
                    elt "summary" {
                        attr.``class`` "manuscript-summary"
                        span { text Texts.googleDocsManuscriptHeading }
                        small {
                            attr.``class`` (if hasLink then "manuscript-summary-state connected" else "manuscript-summary-state")
                            text (if hasLink then "Vinculado" else "Opcional")
                        }
                    }
                    cond project.Link <| function
                        | Some link ->
                            div {
                                attr.``class`` (if not showLibrary && project.ViewerOpen then "manuscript-item selected" else "manuscript-item")
                                button {
                                    attr.``type`` "button"
                                    attr.``class`` "item-open manuscript-open"
                                    "aria-current" => (if not showLibrary && project.ViewerOpen then "true" else "false")
                                    on.click (fun _ -> dispatch GoogleDocs.OpenManuscript)
                                    text Texts.googleDocsOpenManuscript
                                }
                                small { attr.``class`` "manuscript-doc-id"; text link.DocumentId }
                                cond project.ConfirmingUnlink <| function
                                    | true ->
                                        div {
                                            attr.``class`` "manuscript-unlink-confirm"
                                            "role" => "alertdialog"
                                            "aria-label" => Texts.googleDocsUnlinkConfirmPrompt
                                            p { text Texts.googleDocsUnlinkConfirmPrompt }
                                            div {
                                                attr.``class`` "item-options"
                                                button {
                                                    attr.``type`` "button"
                                                    attr.disabled project.Unlinking
                                                    on.click (fun _ -> dispatch GoogleDocs.ConfirmUnlink)
                                                    text (if project.Unlinking then Texts.googleDocsUnlinking else Texts.googleDocsUnlinkConfirm)
                                                }
                                                button {
                                                    attr.``type`` "button"
                                                    attr.disabled project.Unlinking
                                                    on.click (fun _ -> dispatch GoogleDocs.CancelUnlink)
                                                    text Texts.cancel
                                                }
                                            }
                                        }
                                    | false ->
                                        div {
                                            attr.``class`` "item-options"
                                            button {
                                                attr.``type`` "button"
                                                attr.``class`` "manuscript-unlink"
                                                attr.disabled (project.Unlinking || project.SavingLink)
                                                on.click (fun _ -> dispatch GoogleDocs.RequestUnlink)
                                                text Texts.googleDocsUnlinkAction
                                            }
                                        }
                                elt "details" {
                                    attr.``class`` "manuscript-replace"
                                    elt "summary" { text Texts.googleDocsReplaceLinkAction }
                                    manuscriptLinkForm project true dispatch
                                }
                            }
                        | None ->
                            concat {
                                cond (not project.LoadingLink) <| function
                                    | true -> p { attr.``class`` "muted"; text Texts.googleDocsNoLink }
                                    | false -> empty ()
                                manuscriptLinkForm project false dispatch
                            }
                    cond project.LinkError <| function
                        | Some err -> p { attr.``class`` "error"; "role" => "alert"; text (FailureTexts.googleLinkProblem err) }
                        | None -> empty ()
                    cond project.LinkLoadFailed <| function
                        | true -> p { attr.``class`` "error"; "role" => "alert"; text Texts.googleDocsLinkLoadFailed }
                        | false -> empty ()
                    cond project.UnlinkError <| function
                        | true -> p { attr.``class`` "error"; "role" => "alert"; text Texts.googleDocsUnlinkFailed }
                        | false -> empty ()
                }

    let private renderDocBlock (block: GoogleDocBlock) =
        match block with
        | GoogleDocBlock.Heading (level, content) ->
            match level with
            | 1 -> h2 { text content }
            | 2 -> h3 { text content }
            | 3 -> h4 { text content }
            | 4 -> h5 { text content }
            | _ -> h6 { text content }
        | GoogleDocBlock.Paragraph content ->
            p { text content }
        | GoogleDocBlock.ListItem (nesting, content) ->
            let indent = 1.25 + float (max 0 nesting) * 1.25
            p {
                attr.``class`` "manuscript-list-item"
                attr.style $"margin-left: {indent.ToString(Globalization.CultureInfo.InvariantCulture)}rem"
                text $"• {content}"
            }
        | GoogleDocBlock.Table rows ->
            table {
                attr.``class`` "manuscript-table"
                tbody {
                    forEach rows <| fun row ->
                        tr {
                            forEach row <| fun cell ->
                                td { text cell }
                        }
                }
            }

    let private manuscriptView (google: GoogleDocs.Model) dispatch =
        let project = google.Project
        let headingTitle, readAtOpt, docUrlOpt =
            match project.Read, project.Link with
            | GoogleDocs.Loaded (content, _), _ ->
                let t = if String.IsNullOrWhiteSpace content.Title then Texts.googleDocsUntitled else content.Title
                t, Some content.ReadAtUtc, Some content.Url
            | _, Some link -> Texts.googleDocsManuscriptHeading, None, Some link.Url
            | _, None -> Texts.googleDocsManuscriptHeading, None, None
        let busy = project.Refreshing || project.Read = GoogleDocs.Loading
        section {
            attr.``class`` "manuscript-workspace card"
            "aria-label" => Texts.googleDocsManuscriptHeading
            div {
                attr.``class`` "document-heading manuscript-heading"
                div {
                    h2 { text headingTitle }
                    p {
                        attr.``class`` "manuscript-meta"
                        span { attr.``class`` "manuscript-readonly-badge"; text Texts.googleDocsReadOnlyBadge }
                        cond readAtOpt <| function
                            | Some readAt ->
                                span {
                                    attr.``class`` "manuscript-read-at"
                                    text Texts.detailSeparator
                                    text (Texts.googleDocsReadAt (Texts.dateTime readAt))
                                }
                            | None -> empty ()
                    }
                }
                div {
                    attr.``class`` "manuscript-actions"
                    button {
                        attr.``type`` "button"
                        attr.``class`` "manuscript-refresh"
                        attr.disabled busy
                        on.click (fun _ -> dispatch GoogleDocs.RefreshManuscript)
                        text (if busy then Texts.googleDocsRefreshing else Texts.refresh)
                    }
                    cond docUrlOpt <| function
                        | Some url ->
                            a {
                                attr.``class`` "open-pdf open-google-doc"
                                attr.href url
                                "target" => "_blank"
                                "rel" => "noopener"
                                text Texts.googleDocsOpenInGoogle
                                span { "aria-hidden" => "true"; text "↗" }
                            }
                        | None -> empty ()
                    button {
                        attr.``type`` "button"
                        on.click (fun _ -> dispatch GoogleDocs.CloseManuscript)
                        text Texts.googleDocsCloseManuscript
                    }
                }
            }
            cond project.Read <| function
                | GoogleDocs.Closed -> empty ()
                | GoogleDocs.Loading ->
                    p { "role" => "status"; text Texts.googleDocsReading }
                | GoogleDocs.Failed problem ->
                    div {
                        attr.``class`` "manuscript-error"
                        p { attr.``class`` "error"; "role" => "alert"; text (FailureTexts.googleReadProblem problem) }
                        cond (problem = GoogleDocs.ReadProblem.NotConnected || problem = GoogleDocs.ReadProblem.AuthorizationExpired) <| function
                            | true ->
                                plainButton Texts.googleDocsConnect (Some "summary-primary") (fun _ -> dispatch GoogleDocs.OpenPanel)
                            | false ->
                                plainButton Texts.retry None (fun _ -> dispatch GoogleDocs.RefreshManuscript)
                    }
                | GoogleDocs.Loaded (content, selectedTabId) ->
                    let flatTabs = GoogleDocs.flattenTabs content.Tabs
                    let activeTab =
                        GoogleDocs.findTab selectedTabId content.Tabs
                        |> Option.orElse (content.Tabs |> List.tryHead)
                    concat {
                        cond project.Refreshing <| function
                            | true -> p { "role" => "status"; text Texts.googleDocsRefreshing }
                            | false -> empty ()
                        div {
                            attr.``class`` "manuscript-body"
                            nav {
                                attr.``class`` "manuscript-tabs"
                                "aria-label" => Texts.googleDocsTabsHeading
                                ul {
                                    forEach flatTabs <| fun (depth, tab) ->
                                        let label = if String.IsNullOrWhiteSpace tab.Title then Texts.googleDocsUntitledTab else tab.Title
                                        let indent = 0.65 + float depth * 1.0
                                        li {
                                            button {
                                                attr.``type`` "button"
                                                attr.``class`` (if tab.TabId = selectedTabId then "manuscript-tab selected" else "manuscript-tab")
                                                attr.style $"padding-left: {indent.ToString(Globalization.CultureInfo.InvariantCulture)}rem"
                                                "data-tab-id" => tab.TabId
                                                "data-depth" => string depth
                                                "aria-current" => (if tab.TabId = selectedTabId then "true" else "false")
                                                on.click (fun _ -> dispatch (GoogleDocs.SelectTab tab.TabId))
                                                text label
                                            }
                                        }
                                }
                            }
                            article {
                                attr.``class`` "manuscript-content"
                                match activeTab with
                                | Some tab when not tab.Blocks.IsEmpty ->
                                    forEach tab.Blocks renderDocBlock
                                | _ ->
                                    p { attr.``class`` "muted"; text Texts.googleDocsEmptyTab }
                            }
                        }
                    }
        }

    let summaryView (document: Library.Document) (summary: Summary.Model) (provider: SummaryProvider.Model) (retrieval: Retrieval.Model) dispatchRetrieval dispatch dispatchProvider =
        let activeProvider = SummaryProvider.activeOf provider
        let isLarge = document.PageCount > PageSelection.maximumPages
        let selectedCount = retrieval.SelectedPages.Count
        let requestButtonLabel =
            if selectedCount > 0 then Texts.summarizeSelectedPages selectedCount
            elif isLarge then Texts.summarizeWholeDocument
            else Texts.summarize
        concat {
            cond summary.State <| function
                | Summary.Generating _ ->
                    div {
                        attr.``class`` "summary-status-bar"
                        "role" => "status"
                        strong { text Texts.summarizing }
                        progressText summary.Progress
                        plainButton Texts.close None (fun _ -> dispatch Summary.Dismiss)
                    }
                | Summary.Running ->
                    div {
                        attr.``class`` "summary-status-bar"
                        "role" => "status"
                        strong { text Texts.summarizing }
                        progressText summary.Progress
                        plainButton Texts.stop None (fun _ -> dispatch Summary.Stop)
                    }
                | Summary.Shown _ -> empty ()
                | Summary.ConfirmingDelete _ ->
                    div {
                        attr.``class`` "summary-confirm"
                        "role" => "alertdialog"
                        "aria-label" => Texts.confirmDelete
                        p { text Texts.confirmDelete }
                        plainButton Texts.delete None (fun _ -> dispatch Summary.ConfirmDelete)
                        plainButton Texts.cancel None (fun _ -> dispatch Summary.CancelDelete)
                    }
                | Summary.Dismissing Summary.Running -> span { "role" => "status"; text Texts.stopping }
                | Summary.Dismissing _ -> span { "role" => "status"; text Texts.dismissing }
                | Summary.Confirming target -> confirmDialog document target false dispatch
                | Summary.Idle ->
                    section {
                        attr.``class`` "summary-request card"
                        h3 { text Texts.requestSummary }
                        p { text Texts.requestDescription }
                        cond isLarge <| function
                            | true -> p { attr.``class`` "muted large-doc-note"; text (Texts.largeDocumentSummaryNote document.PageCount) }
                            | false -> empty ()
                        label { attr.``for`` "summary-instruction"; text Texts.instructionLabel }
                        textarea {
                            attr.id "summary-instruction"
                            attr.``class`` "summary-instruction"
                            "maxlength" => string LexScholar.Domain.SummaryInstruction.maximumCharacters
                            "rows" => "3"
                            "aria-describedby" => "summary-instruction-privacy"
                            attr.placeholder Texts.instructionPlaceholder
                            attr.value summary.Instruction
                            on.input (fun event -> dispatch (Summary.EditInstruction (string event.Value)))
                        }
                        p { attr.id "summary-instruction-privacy"; attr.``class`` "muted"; text Texts.instructionPrivacy }
                        cond summary.Available.Configured <| function
                            | true ->
                                div {
                                    attr.``class`` "summary-request-actions"
                                    button {
                                        attr.``type`` "button"
                                        attr.id "summary-request"
                                        attr.``class`` "summary-primary"
                                        on.click (fun _ -> dispatch Summary.Summarize)
                                        text requestButtonLabel
                                    }
                                }
                            | false ->
                                div {
                                    attr.``class`` "summary-unconfigured"
                                    p { attr.``class`` "muted"; text Texts.summaryProviderNotConfigured }
                                    plainButton Texts.configureSummaryProvider (Some "summary-primary") (fun _ -> dispatchProvider SummaryProvider.OpenPanel)
                                }
                        cond isLarge <| function
                            | true ->
                                details {
                                    attr.``class`` "large-doc-disclosure"
                                    "data-testid" => "large-doc-disclosure"
                                    elt "summary" { text Texts.chooseSpecificPages }
                                    RetrievalView.largeDocumentSelector document.Id document.PageCount retrieval retrieval.DocumentIndex dispatchRetrieval
                                }
                            | false -> empty ()
                    }
                | Summary.Failed failure ->
                    div {
                        attr.``class`` "summary-failed-actions"
                        cond (Summary.offersSetup failure) <| function
                            | true -> plainButton Texts.configureSummaryProvider None (fun _ -> dispatchProvider SummaryProvider.OpenPanel)
                            | false -> empty ()
                        button {
                            attr.``type`` "button"
                            attr.``class`` "summary-retry"
                            attr.disabled (not summary.Available.Configured)
                            on.click (fun _ -> dispatch Summary.Summarize)
                            text Texts.retry
                        }
                        plainButton Texts.close None (fun _ -> dispatch Summary.Close)
                    }
            cond summary.State <| function
                | Summary.Failed failure -> p { attr.``class`` "error"; "role" => "alert"; text (FailureTexts.summary failure) }
                | _ -> empty ()
            cond summary.DismissFailed <| function
                | true -> p { attr.``class`` "error"; "role" => "alert"; text Texts.dismissFailed }
                | false -> empty ()
            cond summary.State <| function
                | Summary.Shown generated ->
                    concat {
                        summaryPanel document generated (match summary.Replacement with None | Some (Summary.ReplacementFailed _) -> false | _ -> true) dispatch
                        RetrievalView.partialCoverageBanner generated.PagesCovered.Length document.PageCount
                        cond isLarge <| function
                            | true ->
                                details {
                                    attr.``class`` "large-doc-disclosure"
                                    "data-testid" => "large-doc-disclosure"
                                    elt "summary" { text Texts.chooseSpecificPages }
                                    RetrievalView.largeDocumentSelector document.Id document.PageCount retrieval retrieval.DocumentIndex dispatchRetrieval
                                }
                            | false -> empty ()
                    }
                | Summary.ConfirmingDelete generated -> summaryPanel document generated false dispatch
                | _ -> empty ()
            cond summary.State <| function
                | Summary.Shown _ ->
                    section {
                        attr.``class`` "summary-feedback card"
                        cond summary.Replacement <| function
                            | Some (Summary.AwaitingConsent target) -> confirmDialog document target true dispatch
                            | Some (Summary.Submitting _ | Summary.Replacing) ->
                                concat {
                                    p { "role" => "status"; text Texts.replacing; progressText summary.Progress }
                                    plainButton Texts.stop None (fun _ -> dispatch Summary.CancelReplacement)
                                }
                            | Some Summary.Cancelling -> p { "role" => "status"; text Texts.stopping }
                            | Some Summary.Reconciling -> p { "role" => "status"; text Texts.reconcilingReplacement }
                            | Some Summary.CancellationFailed ->
                                concat {
                                    p { "role" => "alert"; text Texts.cancellationUncertain }
                                    plainButton Texts.stop None (fun _ -> dispatch Summary.CancelReplacement)
                                }
                            | Some (Summary.ReplacementFailed failure) ->
                                concat {
                                    p { "role" => "alert"; text Texts.replacementFailed; text Texts.space; text (FailureTexts.summary failure) }
                                    if Summary.offersSetup failure then
                                        plainButton Texts.configureSummaryProvider None (fun _ -> dispatchProvider SummaryProvider.OpenPanel)
                                }
                            | None -> empty ()
                        if (match summary.Replacement with None | Some Summary.Reconciling | Some (Summary.ReplacementFailed _) -> true | _ -> false) then
                            label { attr.``for`` "summary-feedback"; text Texts.feedbackLabel }
                            textarea {
                                attr.id "summary-feedback"
                                attr.``class`` "summary-instruction"
                                "maxlength" => string LexScholar.Domain.SummaryInstruction.maximumCharacters
                                "rows" => "3"
                                "aria-describedby" => "summary-feedback-privacy"
                                attr.value summary.Feedback
                                on.input (fun event -> dispatch (Summary.EditFeedback (string event.Value)))
                            }
                            let privacyNote =
                                match activeProvider with
                                | Some active when active.IsLocal -> Texts.providerLocalFeedbackPrivacy active.Model
                                | Some active -> Texts.providerFeedbackPrivacy active.Label active.Host active.Model
                                | None -> Texts.summaryProviderNotConfigured
                            p { attr.id "summary-feedback-privacy"; attr.``class`` "muted"; text privacyNote }
                            button {
                                attr.``type`` "button"
                                attr.id "summary-request"
                                attr.disabled (not summary.Available.Configured || summary.Replacement = Some Summary.Reconciling || Summary.replacementBusy summary)
                                on.click (fun _ ->
                                    match activeProvider with
                                    | Some active when active.IsLocal -> dispatch (Summary.Regenerate None)
                                    | Some active ->
                                        let pages = Summary.regenerationPages summary.IsLargeDocument summary.SelectedPages summary.State
                                        let count = if pages.IsEmpty then None else Some pages.Length
                                        dispatch (Summary.Regenerate (Some { ProviderLabel = active.Label; ServiceHost = active.Host; Model = active.Model; SelectedPageCount = count }))
                                    | None -> ())
                                text Texts.regenerate
                            }
                    }
                | _ -> empty ()
        }

    let private projectForm (model: Projects.Model) dispatch =
        let busy = model.Busy.IsSome
        section {
            attr.``class`` "create-project"
            h2 { text Texts.createProject }
            form {
                on.submit (fun _ -> dispatch Create)
                "onsubmit:preventDefault" => true
                label { "for" => "project-name"; text Texts.projectName }
                input {
                    attr.id "project-name"
                    attr.``type`` "text"
                    attr.placeholder Texts.projectNameExample
                    bind.input.string model.Name (dispatch << NameChanged)
                    attr.disabled busy
                }
                button { attr.``type`` "submit"; attr.disabled busy; text Texts.createProject }
            }
            cond model.Error <| function
                | Some error -> p { attr.``class`` "error"; "role" => "alert"; text (FailureTexts.project error) }
                | None -> empty ()
        }

    let private onboardingView (state: State) dispatch =
        section {
            attr.``class`` "onboarding"
            h2 { text Texts.welcome }
            p { attr.``class`` "onboarding-intro"; text Texts.welcomeIntro }
            section {
                attr.``class`` "onboarding-step"
                span { attr.``class`` "step-number"; text "1" }
                div {
                    h3 { text Texts.firstProject }
                    p { text Texts.firstProjectHelp }
                    cond state.Projects.Snapshot.Projects <| function
                        | project :: _ -> p { "role" => "status"; text (Texts.projectCreated project.Name) }
                        | [] -> projectForm state.Projects (ProjectsMsg >> dispatch)
                }
            }
            section {
                attr.``class`` "onboarding-step"
                span { attr.``class`` "step-number"; text "2" }
                div {
                    h3 { text Texts.importPdfs }
                    p { text Texts.importPdfsHelp }
                    label { attr.``class`` "file-button"; "for" => "onboarding-file"; text Texts.choosePdfs }
                    comp<InputFile> {
                        "id" => "onboarding-file"
                        "class" => "onboarding-file"
                        "aria-label" => Texts.choosePdfs
                        "accept" => ".pdf,application/pdf"
                        "disabled" => state.Library.Busy.IsSome
                        attr.callback "OnChange" (fun (event: InputFileChangeEventArgs) -> dispatch (LibraryMsg (Library.Upload event.File)))
                    }
                    cond state.Library.Busy <| function
                        | Some Library.Uploading -> p { "role" => "status"; text Texts.importing }
                        | _ -> empty ()
                    cond state.Library.Notice <| function
                        | Some (Library.Imported doc) -> p { "role" => "status"; text (Texts.imported doc.FileName) }
                        | Some (Library.Reused doc) -> p { "role" => "status"; text (Texts.reused doc.FileName) }
                        | None -> empty ()
                    cond state.Library.Error <| function
                        | Some failure -> p { "role" => "alert"; text (FailureTexts.library failure) }
                        | None -> empty ()
                }
            }
            section {
                attr.``class`` "onboarding-step"
                span { attr.``class`` "step-number"; text "3" }
                div {
                    h3 { text Texts.configureSummaryForSummaries }
                    p { text Texts.summaryProviderSetupHelp }
                    div {
                        attr.``class`` "onboarding-provider"
                        cond (SummaryProvider.activeOf state.Provider) <| function
                            | Some active ->
                                p { "role" => "status"; text (Texts.summaryProviderReady active.Label active.Model) }
                            | None ->
                                cond (not state.Provider.Presets.IsEmpty || state.Provider.Status = SummaryProvider.Unavailable) <| function
                                    | true -> providerSetupForm state.Provider true (ProviderMsg >> dispatch)
                                    | false -> empty ()
                    }
                }
            }
            div {
                attr.``class`` "onboarding-actions"
                button {
                    attr.``type`` "button"
                    attr.disabled (state.Projects.Busy.IsSome || state.Library.Busy.IsSome || state.Provider.Busy)
                    on.click (fun _ -> dispatch FinishOnboarding)
                    text (if state.Projects.Snapshot.Projects.IsEmpty then Texts.skipOnboarding else Texts.finishOnboarding)
                }
            }
        }

    let private googleAccountPage (state: State) dispatch =
        let google = state.GoogleDocs
        let email = state.EmailReadings
        let docsConnected = GoogleDocs.isConnected google
        let gmailConnected = EmailReadings.isConnected email
        let docsConfigured = GoogleDocs.isClientConfigured google
        let gmailConfigured = EmailReadings.isClientConfigured email
        let secretLabel =
            if GoogleDocs.requiresClientSecret google then Texts.googleDocsClientSecretLabel
            else Texts.googleDocsClientSecretOptionalLabel
        section {
            attr.``class`` "settings-page"
            "data-testid" => "google-account-view"
            "aria-label" => "Conta Google"
            div {
                attr.``class`` "settings-page-header"
                h2 { text "Conta Google" }
                p { attr.``class`` "muted"; text "Use uma única credencial do Google Cloud para ler manuscritos no Google Docs e enviar leituras pelo Gmail." }
            }
            div {
                attr.``class`` "google-status-grid"
                div {
                    attr.``class`` "settings-card google-status-card"
                    span { attr.``class`` "settings-card-label"; text "Google Docs (leitura)" }
                    span {
                        attr.``class`` (if docsConnected then "status-pill status-pill-ok" else "status-pill status-pill-off")
                        text (if docsConnected then "Conectado" else "Desconectado")
                    }
                }
                div {
                    attr.``class`` "settings-card google-status-card"
                    span { attr.``class`` "settings-card-label"; text "Gmail (envio de leituras)" }
                    span {
                        attr.``class`` (if gmailConnected then "status-pill status-pill-ok" else "status-pill status-pill-off")
                        text (if gmailConnected then "Conectado" else "Desconectado")
                    }
                }
            }
            div {
                attr.``class`` "settings-card google-unified-card"
                cond google.Connection <| function
                    | GoogleDocs.Unavailable ->
                        p {
                            attr.``class`` "error"
                            "role" => "alert"
                            text Texts.googleDocsLoadFailed
                            text Texts.space
                            plainButton Texts.retry None (fun _ -> dispatch (GoogleDocsMsg GoogleDocs.LoadConnection))
                        }
                    | _ ->
                        concat {
                            div {
                                attr.``class`` "google-unified-section"
                                h3 { text Texts.googleDocsClientHeading }
                                elt "details" {
                                    attr.``class`` "oauth-help"
                                    "data-testid" => "google-docs-oauth-help"
                                    elt "summary" { text Texts.googleDocsClientHelpSummary }
                                    p { attr.``class`` "muted"; text Texts.googleDocsClientHelpIntro }
                                    ol {
                                        li { text Texts.googleDocsClientHelpStep1 }
                                        li { text Texts.googleDocsClientHelpStep2 }
                                        li { text "Ative as APIs \"Google Docs API\" e \"Gmail API\" no mesmo projeto." }
                                        li { text Texts.googleDocsClientHelpStep3 }
                                        li { text Texts.googleDocsClientHelpStep4 }
                                    }
                                    p {
                                        a { attr.href Texts.googleDocsClientHelpCredentialsUrl; attr.target "_blank"; attr.rel "noopener noreferrer"; text Texts.googleDocsClientHelpCredentialsLink }
                                        text " · "
                                        a { attr.href Texts.googleDocsClientHelpDocsApiUrl; attr.target "_blank"; attr.rel "noopener noreferrer"; text Texts.googleDocsClientHelpDocsApiLink }
                                        text " · "
                                        a { attr.href Texts.emailReadingClientHelpGmailApiUrl; attr.target "_blank"; attr.rel "noopener noreferrer"; text Texts.emailReadingClientHelpGmailApiLink }
                                    }
                                }
                                form {
                                    "novalidate" => true
                                    on.submit (fun _ -> dispatch (GoogleDocsMsg GoogleDocs.SubmitClient))
                                    "onsubmit:preventDefault" => true
                                    div {
                                        attr.``class`` "provider-field"
                                        label { "for" => "google-client-id"; text Texts.googleDocsClientIdLabel }
                                        input {
                                            attr.id "google-client-id"
                                            attr.``type`` "text"
                                            "autocomplete" => "off"
                                            attr.disabled google.ConnectionBusy
                                            attr.value google.ClientDraft.ClientId
                                            on.input (fun event -> dispatch (GoogleDocsMsg (GoogleDocs.EditClientId (string event.Value))))
                                        }
                                    }
                                    div {
                                        attr.``class`` "provider-field"
                                        label { "for" => "google-client-secret"; text secretLabel }
                                        input {
                                            attr.id "google-client-secret"
                                            attr.``type`` "password"
                                            "autocomplete" => "off"
                                            attr.disabled google.ConnectionBusy
                                            attr.value google.ClientDraft.ClientSecret
                                            on.input (fun event -> dispatch (GoogleDocsMsg (GoogleDocs.EditClientSecret (string event.Value))))
                                        }
                                        cond (GoogleDocs.retainsExistingClientSecret google) <| function
                                            | true -> small { text Texts.googleDocsClientSecretSavedHint }
                                            | false -> empty ()
                                    }
                                    cond google.ConnectionNotice <| function
                                        | Some (GoogleDocs.ConnectionNotice.ClientValidationFailed _ as notice)
                                        | Some (GoogleDocs.ConnectionNotice.ConnectFailed as notice)
                                        | Some (GoogleDocs.ConnectionNotice.DisconnectFailed as notice) ->
                                            p { attr.``class`` "error"; "role" => "alert"; text (FailureTexts.googleConnectionNotice notice) }
                                        | Some (GoogleDocs.ConnectionNotice.ClientSaved as notice) ->
                                            p { "role" => "status"; text (FailureTexts.googleConnectionNotice notice) }
                                        | _ -> empty ()
                                    div {
                                        attr.``class`` "provider-actions"
                                        button {
                                            attr.``type`` "submit"
                                            attr.disabled google.ConnectionBusy
                                            text (if google.ConnectionBusy then Texts.googleDocsSavingClient else Texts.googleDocsSaveClient)
                                        }
                                        cond (docsConfigured && (not docsConnected || (gmailConfigured && not gmailConnected))) <| function
                                            | true ->
                                                button {
                                                    attr.``type`` "button"
                                                    attr.``class`` "summary-primary google-docs-connect"
                                                    attr.disabled google.ConnectionBusy
                                                    on.click (fun _ -> dispatch (GoogleDocsMsg GoogleDocs.StartConnect))
                                                    text (if google.ConnectionBusy then Texts.googleDocsConnecting else "Conectar Conta Google")
                                                }
                                            | false -> empty ()
                                        cond (docsConnected || docsConfigured) <| function
                                            | true ->
                                                button {
                                                    attr.``type`` "button"
                                                    attr.``class`` "google-docs-disconnect"
                                                    attr.disabled google.ConnectionBusy
                                                    on.click (fun _ -> dispatch (GoogleDocsMsg GoogleDocs.Disconnect))
                                                    text (if google.ConnectionBusy then Texts.googleDocsDisconnecting else Texts.googleDocsDisconnect)
                                                }
                                            | false -> empty ()
                                    }
                                }
                            }
                            div {
                                attr.``class`` "google-unified-divider"
                                h3 { text "E-mail para leituras diárias (opcional)" }
                                p { attr.``class`` "muted"; text "Reutiliza automaticamente o Client ID e o Client Secret salvos acima." }
                                cond (EmailReadings.maskedRecipient email) <| function
                                    | Some masked ->
                                        p { attr.``class`` "email-readings-recipient"; "data-testid" => "email-readings-recipient-masked"; text $"{Texts.emailReadingRecipientMaskedLabel}: {masked}" }
                                    | None -> empty ()
                                form {
                                    "novalidate" => true
                                    on.submit (fun _ -> dispatch SaveSharedEmailRecipient)
                                    "onsubmit:preventDefault" => true
                                    div {
                                        attr.``class`` "provider-field"
                                        label { "for" => "email-recipient"; text Texts.emailReadingRecipientLabel }
                                        input {
                                            attr.id "email-recipient"
                                            attr.``type`` "email"
                                            "data-testid" => "email-recipient-email"
                                            "autocomplete" => "off"
                                            attr.placeholder Texts.emailReadingRecipientPlaceholder
                                            attr.disabled (email.ConnectionBusy || not docsConfigured)
                                            attr.value email.ClientDraft.RecipientEmail
                                            on.input (fun event -> dispatch (EmailReadingsMsg (EmailReadings.Message.EditRecipientEmail (string event.Value))))
                                        }
                                        cond (not docsConfigured) <| function
                                            | true -> small { text "Salve primeiro o Client ID e o Client Secret acima para habilitar o envio por e-mail." }
                                            | false -> small { text Texts.emailReadingRecipientHint }
                                    }
                                    cond email.ConnectionNotice <| function
                                        | Some (EmailReadings.ConnectionNotice.ClientValidationFailed _ as notice) ->
                                            p { attr.``class`` "error"; "role" => "alert"; text (FailureTexts.emailConnectionNotice notice) }
                                        | Some EmailReadings.ConnectionNotice.ClientSaved ->
                                            p { "role" => "status"; text "E-mail do destinatário salvo. Clique em \"Conectar Conta Google\" acima para ativar o envio pelo Gmail." }
                                        | _ -> empty ()
                                    div {
                                        attr.``class`` "provider-actions"
                                        button {
                                            attr.``type`` "submit"
                                            "data-testid" => "email-client-save"
                                            attr.disabled (email.ConnectionBusy || not docsConfigured)
                                            text (if email.ConnectionBusy then Texts.emailReadingSavingClient else "Salvar e-mail")
                                        }
                                    }
                                }
                            }
                        }
            }
            elt "details" {
                attr.``class`` "settings-card google-scopes-disclosure"
                elt "summary" { text "Ver detalhes sobre permissões e privacidade" }
                ul {
                    li { text Texts.googleDocsScopeDisclosureBroad }
                    li { text Texts.googleDocsScopeDisclosureExplicit }
                    li { text Texts.googleDocsScopeDisclosureNoWriteOrDrive }
                    li { text Texts.googleDocsScopeDisclosureNoAi }
                    li { text Texts.emailReadingScopeSendOnly }
                    li { text Texts.emailReadingScopeRevocationCaveat }
                }
            }
        }

    let private providerSettingsPage (state: State) dispatch =
        section {
            attr.``class`` "settings-page"
            "data-testid" => "provider-settings-view"
            "aria-label" => Texts.summaryProviderTitle
            div {
                attr.``class`` "settings-page-header"
                h2 { text Texts.summaryProviderTitle }
                p { attr.``class`` "muted"; text Texts.summaryProviderSetupHelp }
            }
            div {
                attr.``class`` "settings-card"
                providerSetupForm state.Provider true (ProviderMsg >> dispatch)
            }
        }

    let private navIcon (d: string) =
        svg {
            "width" => "18"
            "height" => "18"
            "viewBox" => "0 0 24 24"
            "fill" => "none"
            "stroke" => "currentColor"
            "stroke-width" => "1.75"
            "stroke-linecap" => "round"
            "stroke-linejoin" => "round"
            "aria-hidden" => "true"
            attr.``class`` "nav-icon"
            elt "path" { "d" => d }
        }

    let private libraryIcon () = navIcon "M4 19.5A2.5 2.5 0 0 1 6.5 17H20 M6.5 2H20v20H6.5A2.5 2.5 0 0 1 4 19.5v-15A2.5 2.5 0 0 1 6.5 2z"
    let private searchIcon () = navIcon "M11 19a8 8 0 1 0 0-16 8 8 0 0 0 0 16z M21 21l-4.35-4.35"
    let private questionsIcon () = navIcon "M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z"
    let private emailIcon () = navIcon "M4 4h16c1.1 0 2 .9 2 2v12c0 1.1-.9 2-2 2H4c-1.1 0-2-.9-2-2V6c0-1.1.9-2 2-2z M22 6l-10 7L2 6"
    let private googleIcon () = navIcon "M20 21v-2a4 4 0 0 0-4-4H8a4 4 0 0 0-4 4v2 M12 11a4 4 0 1 0 0-8 4 4 0 0 0 0 8z"
    let private providerIcon () = navIcon "M4 21v-7 M4 10V3 M12 21v-9 M12 8V3 M20 21v-5 M20 12V3 M1 14h6 M9 8h6 M17 16h6"
    let private collapseIcon (collapsed: bool) =
        if collapsed then navIcon "M9 18l6-6-6-6"
        else navIcon "M15 18l-6-6 6-6"

    let view (state: State) dispatch =
        let model = state.Projects
        let busy = model.Busy.IsSome
        let onboarding = state.Onboarding <> Some false
        let projectName =
            model.Snapshot.Projects
            |> List.tryFind (fun p -> Some p.Id = model.Snapshot.Active)
            |> Option.map (fun p -> p.Name)
        let opened = state.Library.Associations |> List.tryFind (fun item -> Some item.Document.Id = state.Library.Opened)
        let questionDocuments =
            [ yield! state.Library.Documents
              yield! state.Library.Associations |> List.map (fun association -> association.Document) ]
            |> List.distinctBy (fun document -> document.Id)
        let projectLabel = projectName |> Option.defaultValue ""
        let location =
            if state.ShowGoogleAccount then Some "Conta Google"
            elif state.ShowProviderSettings then Some Texts.summaryProviderTitle
            elif state.ShowEmailReadings then Some Texts.emailReadingTitle
            elif state.ShowQuestions then Some Texts.questionsTitle
            elif state.ShowNotebook then Some Texts.notebookTitle
            elif state.ShowRetrieval then Some Texts.retrievalTitle
            elif state.ShowLibrary then Some Texts.library
            elif state.GoogleDocs.Project.ViewerOpen then Some Texts.googleDocsManuscriptHeading
            else opened |> Option.map (fun item -> item.Document.FileName)
        let activeProjectLabel = projectName |> Option.defaultValue Texts.projects
        let breadcrumb = location |> Option.defaultValue ""
        let dispatch' = dispatch
        let dispatch = ProjectsMsg >> dispatch'
        div {
            attr.``class`` (if onboarding then "workspace onboarding-workspace" elif state.NavCollapsed then "workspace nav-collapsed" else "workspace")
            "data-ready" => string model.HasLoaded
            header {
                attr.``class`` "top-bar"
                h1 { text Texts.appName }
                cond (not onboarding) <| function
                    | true ->
                        concat {
                            div {
                                attr.``class`` "project-switcher"
                                button {
                                    attr.``type`` "button"
                                    attr.``class`` "project-switcher-toggle"
                                    "data-testid" => "project-switcher-toggle"
                                    "aria-expanded" => (if state.ProjectMenuOpen then "true" else "false")
                                    "aria-haspopup" => "true"
                                    on.click (fun _ -> dispatch' ToggleProjectMenu)
                                    span { attr.``class`` "project-switcher-name"; text activeProjectLabel }
                                    span { attr.``class`` "project-switcher-caret"; "aria-hidden" => "true"; text "▾" }
                                }
                                cond state.ProjectMenuOpen <| function
                                    | true ->
                                        div {
                                            attr.``class`` "project-switcher-menu"
                                            "data-testid" => "project-switcher-menu"
                                            "role" => "region"
                                            "aria-label" => Texts.projects
                                            div {
                                                attr.``class`` "project-switcher-header"
                                                h2 { text Texts.projects }
                                                button {
                                                    attr.``type`` "button"
                                                    attr.``class`` "ghost-button"
                                                    attr.disabled busy
                                                    on.click (fun _ -> dispatch Reload)
                                                    text Texts.refresh
                                                }
                                            }
                                            cond model.Busy <| function
                                                | Some Loading -> p { "role" => "status"; text Texts.loadingProjects }
                                                | Some Selecting -> p { "role" => "status"; text Texts.selectingProject }
                                                | _ -> empty ()
                                            cond (model.HasLoaded && model.Snapshot.Projects.IsEmpty && model.Busy <> Some Loading) <| function
                                                | true -> p { text Texts.noProjects }
                                                | false -> empty ()
                                            ul {
                                                attr.``class`` "projects"
                                                forEach model.Snapshot.Projects <| fun project ->
                                                    li {
                                                        attr.``class`` (if model.Snapshot.Active = Some project.Id then "selected" else "")
                                                        "aria-current" => (if model.Snapshot.Active = Some project.Id then "true" else "false")
                                                        button {
                                                            attr.``type`` "button"
                                                            attr.``class`` "project-name item-open"
                                                            attr.disabled busy
                                                            on.click (fun _ -> dispatch (Select project.Id))
                                                            text project.Name
                                                        }
                                                        div {
                                                            attr.``class`` "project-metadata"
                                                            summaryMarker (SummaryStatus.projectStatus state.Statuses.Entries project.Id)
                                                            cond (model.Snapshot.Active = Some project.Id) <| function
                                                                | true ->
                                                                    cond (state.Library.HasLoadedProject && state.Library.Project = Some project.Id) <| function
                                                                        | true -> small { attr.``class`` "project-count"; text (string state.Library.Associations.Length) }
                                                                        | false -> empty ()
                                                                | false -> empty ()
                                                        }
                                                    }
                                            }
                                            projectForm model dispatch
                                        }
                                    | false -> empty ()
                            }
                            cond (breadcrumb <> "") <| function
                                | true ->
                                    span {
                                        attr.``class`` "breadcrumb"
                                        text $"{Texts.breadcrumbSeparator}{breadcrumb}"
                                    }
                                | false -> empty ()
                        }
                    | false -> empty ()
            }
            cond onboarding <| function
             | true ->
                main {
                    "data-testid" => "main"
                    cond (model.HasLoaded && state.Onboarding.IsSome) <| function
                        | true -> onboardingView state dispatch'
                        | false ->
                            concat {
                                p { "role" => "status"; text Texts.loadingProjects }
                                cond model.Error <| function
                                    | Some failure ->
                                        concat {
                                            p { "role" => "alert"; text (FailureTexts.project failure) }
                                            button { on.click (fun _ -> dispatch Reload); text Texts.refresh }
                                        }
                                    | None -> empty ()
                            }
                }
             | false ->
                concat {
                    aside {
                        attr.``class`` "project-column"
                        div {
                            attr.``class`` "rail-top"
                            button {
                                attr.``type`` "button"
                                attr.``class`` "rail-collapse-btn"
                                "data-testid" => "nav-collapse-toggle"
                                "aria-expanded" => (if state.NavCollapsed then "false" else "true")
                                "aria-label" => (if state.NavCollapsed then "Expandir menu" else "Recolher menu")
                                "title" => (if state.NavCollapsed then "Expandir menu" else "Recolher menu")
                                on.click (fun _ -> dispatch' ToggleNavCollapsed)
                                collapseIcon state.NavCollapsed
                            }
                        }
                        nav {
                            attr.``class`` "rail-nav"
                            "aria-label" => "Navegação principal"
                            button {
                                attr.``type`` "button"
                                "aria-label" => Texts.library
                                "title" => Texts.library
                                attr.``class`` (if state.ShowLibrary then "library-navigation selected" else "library-navigation")
                                on.click (fun _ -> dispatch' ShowLibrary)
                                libraryIcon ()
                                span { attr.``class`` "nav-label"; text Texts.library }
                                cond state.Library.HasLoadedLibrary <| function
                                    | true -> small { attr.``class`` "library-count"; text (string state.Library.Documents.Length) }
                                    | false -> empty ()
                            }
                            button {
                                attr.``type`` "button"
                                "aria-label" => Texts.retrievalTitle
                                "title" => Texts.retrievalTitle
                                "data-testid" => "retrieval-navigation"
                                attr.``class`` (if state.ShowRetrieval then "library-navigation selected" else "library-navigation")
                                on.click (fun _ -> dispatch' ShowRetrieval)
                                searchIcon ()
                                span { attr.``class`` "nav-label"; text Texts.retrievalNavButton }
                            }
                            NotebookView.sidebar state.Notebook (NotebookMsg >> dispatch')
                            button {
                                attr.``type`` "button"
                                "aria-label" => Texts.questionsTitle
                                "title" => Texts.questionsTitle
                                "data-testid" => "questions-open"
                                attr.``class`` (if state.ShowQuestions then "library-navigation selected" else "library-navigation")
                                on.click (fun _ -> dispatch' ShowQuestions)
                                questionsIcon ()
                                span { attr.``class`` "nav-label"; text Texts.questionsTitle }
                            }
                            button {
                                attr.``type`` "button"
                                "aria-label" => Texts.emailReadingTitle
                                "title" => Texts.emailReadingTitle
                                "data-testid" => "email-readings-open"
                                attr.``class`` (if state.ShowEmailReadings then "library-navigation selected" else "library-navigation")
                                on.click (fun _ -> dispatch' ShowEmailReadings)
                                emailIcon ()
                                span { attr.``class`` "nav-label"; text Texts.emailReadingTitle }
                            }
                        }
                        div {
                            attr.``class`` "rail-nav-footer"
                            span { attr.``class`` "rail-section-label"; text "Configurações" }
                            button {
                                attr.``type`` "button"
                                "aria-label" => "Conta Google"
                                "title" => "Conta Google"
                                "data-testid" => "google-account-open"
                                attr.``class`` (if state.ShowGoogleAccount then "library-navigation selected" else "library-navigation")
                                on.click (fun _ -> dispatch' ShowGoogleAccount)
                                googleIcon ()
                                span { attr.``class`` "nav-label"; text "Conta Google" }
                            }
                            button {
                                attr.``type`` "button"
                                "aria-label" => Texts.summaryProviderTitle
                                "title" => Texts.summaryProviderTitle
                                "data-testid" => "provider-settings-open"
                                attr.``class`` (if state.ShowProviderSettings then "library-navigation selected" else "library-navigation")
                                on.click (fun _ -> dispatch' ShowProviderSettings)
                                providerIcon ()
                                span { attr.``class`` "nav-label"; text Texts.summaryProviderTitle }
                            }
                        }
                    }
                    aside {
                        attr.``class`` "document-column"
                        h2 { text (projectName |> Option.defaultValue Texts.projects) }
                        cond state.Library.HasLoadedProject <| function
                            | true -> p { attr.``class`` "document-count"; text (Texts.documentCount state.Library.Associations.Length) }
                            | false -> empty ()
                        button { attr.``type`` "button"; on.click (fun _ -> dispatch' ShowLibrary); text Texts.addDocuments }
                        projectManuscriptSidebar state.GoogleDocs state.ShowLibrary (GoogleDocsMsg >> dispatch')
                        projectDocuments state.Library state.ShowLibrary state.Statuses.Entries (LibraryMsg >> dispatch')
                    }
                    main {
                        "data-testid" => "main"
                        attr.``class`` "main-column"
                        googleDocsBanner state.GoogleDocs (GoogleDocsMsg >> dispatch')
                        cond (not state.ShowEmailReadings) <| function
                            | true -> EmailReadingsView.banner state.EmailReadings (EmailReadingsMsg >> dispatch')
                            | false -> empty ()
                        providerBanner state.Provider (ProviderMsg >> dispatch')
                        cond state.ShowLibrary <| function
                            | true -> libraryView state.Library (LibraryMsg >> dispatch')
                            | false -> empty ()
                        cond state.ShowRetrieval <| function
                            | true -> RetrievalView.view state.Retrieval (RetrievalMsg >> dispatch')
                            | false -> empty ()
                        cond state.ShowNotebook <| function
                            | true -> NotebookView.mainView state.Notebook (NotebookMsg >> dispatch')
                            | false -> empty ()
                        cond state.ShowQuestions <| function
                            | true -> QuestionsView.mainView state.Questions questionDocuments (QuestionsMsg >> dispatch') (fun () -> dispatch' (ProviderMsg SummaryProvider.OpenPanel))
                            | false -> empty ()
                        cond state.ShowEmailReadings <| function
                            | true -> EmailReadingsView.mainView state.EmailReadings (EmailReadingsMsg >> dispatch') (fun () -> dispatch' ShowGoogleAccount)
                            | false -> empty ()
                        cond state.ShowGoogleAccount <| function
                            | true -> googleAccountPage state dispatch'
                            | false -> empty ()
                        cond state.ShowProviderSettings <| function
                            | true -> providerSettingsPage state dispatch'
                            | false -> empty ()
                        cond (not state.ShowRetrieval && not state.ShowLibrary && not state.ShowNotebook && not state.ShowQuestions && not state.ShowEmailReadings && not state.ShowGoogleAccount && not state.ShowProviderSettings && state.GoogleDocs.Project.ViewerOpen) <| function
                            | true -> manuscriptView state.GoogleDocs (GoogleDocsMsg >> dispatch')
                            | false -> empty ()
                        cond (not state.ShowRetrieval && not state.ShowLibrary && not state.ShowNotebook && not state.ShowQuestions && not state.ShowEmailReadings && not state.ShowGoogleAccount && not state.ShowProviderSettings && not state.GoogleDocs.Project.ViewerOpen && opened.IsNone) <| function
                            | true -> p { attr.``class`` "empty-main"; text Texts.chooseDocument }
                            | false -> empty ()
                        cond state.Library.RoleError <| function
                            | Some failure ->
                                p {
                                    "role" => "alert"
                                    attr.``class`` "error"
                                    text (FailureTexts.library failure)
                                }
                            | None -> empty ()
                        cond (if state.ShowRetrieval || state.ShowLibrary || state.ShowNotebook || state.ShowQuestions || state.ShowEmailReadings || state.ShowGoogleAccount || state.ShowProviderSettings || state.GoogleDocs.Project.ViewerOpen then None else opened) <| function
                            | Some association ->
                                section {
                                    let document = association.Document
                                    let role = if association.Role = FocusedSource then Texts.focusedSource else Texts.referenceSource
                                    attr.``class`` "document-workspace"
                                    div {
                                        attr.``class`` "document-heading"
                                        div {
                                            h2 { text document.FileName }
                                            p { text (Texts.documentDetails document.PageCount role projectLabel) }
                                        }
                                        a {
                                            attr.``class`` "open-pdf"
                                            attr.href document.ContentUrl
                                            "target" => "_blank"
                                            "rel" => "noopener"
                                            text Texts.openPdf
                                            span { "aria-hidden" => "true"; text "↗" }
                                        }
                                    }
                                    summaryView document state.Summary state.Provider state.Retrieval (RetrievalMsg >> dispatch') (SummaryMsg >> dispatch') (ProviderMsg >> dispatch')
                                }
                            | None -> empty ()
                    }
                }
        }

type App() =
    inherit ProgramComponent<State, Msg>()
    [<Inject>]
    member val Navigation = Unchecked.defaultof<NavigationManager> with get, set
    [<Inject>]
    member val JavaScript = Unchecked.defaultof<IJSRuntime> with get, set
    override this.OnAfterRenderAsync(firstRender) =
        let rendered = base.OnAfterRenderAsync(firstRender)
        task {
            do! rendered
            do! this.JavaScript.InvokeVoidAsync("lexScholarSendDialog.sync").AsTask()
        }
    override this.Program =
        let http = new HttpClient(BaseAddress = Uri(this.Navigation.BaseUri))
        // One app origin owns both workspace and setup. Normalize localhost before
        // reading its state or loading data, matching the fixed OAuth callback origin.
        let entryUri = Uri(this.Navigation.Uri)
        let js = this.JavaScript :?> IJSInProcessRuntime
        let remembered =
            if Uri(this.Navigation.Uri).Host = "localhost" then None
            else
                try
                    match js.Invoke<string>("sessionStorage.getItem", [| box "lexscholar.onboarding" |]) with
                    | "active" -> Some true
                    | "finished" -> Some false
                    | _ -> None
                with _ -> None
        let tryParseOutcome (key: string) (uri: Uri) =
            let query = uri.Query.TrimStart('?')
            if String.IsNullOrWhiteSpace query then None
            else
                query.Split('&', StringSplitOptions.RemoveEmptyEntries)
                |> Array.tryPick (fun pair ->
                    let idx = pair.IndexOf('=')
                    if idx > 0 then
                        let parsedKey = Uri.UnescapeDataString(pair.Substring(0, idx))
                        if parsedKey = key then Some (Uri.UnescapeDataString(pair.Substring(idx + 1)))
                        else None
                    else None)
        let start _ =
            if entryUri.Host = "localhost" then
                let target = UriBuilder(entryUri)
                target.Host <- "127.0.0.1"
                target.Path <- "/index.html"
                { Projects = { initial with Busy = Some Loading }; Library = Library.initial; Summary = Summary.initial; Provider = SummaryProvider.initial; GoogleDocs = GoogleDocs.initial; Statuses = SummaryStatus.initialStatuses; Retrieval = Retrieval.initial; Notebook = Notebook.initial; Questions = Questions.initial; EmailReadings = EmailReadings.initial; ShowLibrary = false; ShowRetrieval = false; ShowNotebook = false; ShowQuestions = false; ShowEmailReadings = false; ShowGoogleAccount = false; ShowProviderSettings = false; PendingProjectOpen = false; ProjectMenuOpen = false; NavCollapsed = false; Onboarding = None },
                Cmd.ofEffect (fun _ -> this.Navigation.NavigateTo(target.Uri.ToString(), forceLoad = true, replace = true))
            else
                let library, libraryEffect = Library.update Library.LoadLibrary Library.initial
                let provider, providerEffect = SummaryProvider.update SummaryProvider.Load SummaryProvider.initial
                let googleOutcome = tryParseOutcome "google" entryUri
                let emailOutcome = tryParseOutcome "email" entryUri
                let googleBase =
                    match googleOutcome with
                    | Some outcome -> fst (GoogleDocs.update (GoogleDocs.ApplyReturnOutcome outcome) GoogleDocs.initial)
                    | None -> GoogleDocs.initial
                // Strip any OAuth return outcome (`/?google=` / `/?email=`) from
                // the address bar, mirroring the F007 callback handling.
                let stripQueryCmd =
                    if googleOutcome.IsSome || emailOutcome.IsSome then
                        Cmd.ofEffect (fun _ -> this.Navigation.NavigateTo("/index.html", forceLoad = false, replace = true))
                    else Cmd.none
                let emailBase =
                    match emailOutcome with
                    | Some outcome -> fst (EmailReadings.update (EmailReadings.Message.ApplyReturnOutcome outcome) EmailReadings.initial)
                    | None -> EmailReadings.initial
                let googleDocs, googleEffect = GoogleDocs.update GoogleDocs.LoadConnection googleBase
                let emailReadings, emailEffect = EmailReadings.update EmailReadings.Message.LoadConnection emailBase
                let statuses, statusEffect = SummaryStatus.updateStatuses SummaryStatus.Refresh SummaryStatus.initialStatuses
                { Projects = { initial with Busy = Some Loading }; Library = library; Summary = Summary.initial; Provider = provider; GoogleDocs = googleDocs; Statuses = statuses; Retrieval = Retrieval.initial; Notebook = Notebook.initial; Questions = Questions.initial; EmailReadings = emailReadings; ShowLibrary = false; ShowRetrieval = false; ShowNotebook = false; ShowQuestions = false; ShowEmailReadings = false; ShowGoogleAccount = false; ShowProviderSettings = false; PendingProjectOpen = false; ProjectMenuOpen = false; NavCollapsed = false; Onboarding = remembered },
                Cmd.batch [ stripQueryCmd
                            Ui.command http Fetch |> Cmd.map ProjectsMsg
                            Ui.providerCommand http providerEffect
                            Ui.googleDocsCommand http this.Navigation false googleEffect
                            Ui.emailReadingsCommand http this.Navigation emailEffect
                            Ui.statusCommand http statusEffect
                            libraryEffect |> Option.map (Ui.libraryCommand http this.JavaScript) |> Option.defaultValue Cmd.none ]
        let update msg state =
            let next, command = Ui.update http this.JavaScript this.Navigation msg state
            if next.Onboarding <> state.Onboarding then
                try
                    js.InvokeVoid("sessionStorage.setItem", [| box "lexscholar.onboarding"; box (if next.Onboarding = Some true then "active" else "finished") |])
                with _ -> ()
            next, command
        Program.mkProgram start update Ui.view
