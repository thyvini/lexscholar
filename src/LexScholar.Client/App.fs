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

    let summarize replacement (http: HttpClient) (projectId: Guid) (documentId: Guid) (confirmSend: bool) (instruction: string option) (cancellation: Threading.CancellationToken) : Async<Result<Summary.Remote, Summary.Failure>> = async {
        try
            use! tokenResponse = http.GetAsync("api/antiforgery", cancellation) |> Async.AwaitTask
            if not tokenResponse.IsSuccessStatusCode then return Error Summary.RequestFailed
            else
                let! tokenBody = tokenResponse.Content.ReadAsStringAsync() |> Async.AwaitTask
                use tokenJson = JsonDocument.Parse(tokenBody)
                let suffix = if replacement then "/regenerate" else ""
                use request = new HttpRequestMessage(HttpMethod.Post, $"api/projects/{projectId:D}/documents/{documentId:D}/summary{suffix}")
                request.Headers.Add("X-CSRF-TOKEN", tokenJson.RootElement.GetProperty("requestToken").GetString())
                request.Content <- new StringContent(SummaryStatus.requestBodyWithInstruction confirmSend instruction, Encoding.UTF8, "application/json")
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

/// The whole page: projects, shared library, summary provider setup, and the opened document's summary.
type State = { Projects: Model; Library: Library.Model; Summary: Summary.Model; Provider: SummaryProvider.Model; Statuses: SummaryStatus.Statuses; ShowLibrary: bool; PendingProjectOpen: bool; Onboarding: bool option }

type Msg =
    | FinishOnboarding
    | ShowLibrary
    | ProjectsMsg of Message
    | LibraryMsg of Library.Message
    | SummaryMsg of Summary.Message
    | ProviderMsg of SummaryProvider.Message
    | StatusMsg of SummaryStatus.StatusMessage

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
        let pendingProjectOpen = match message with Library.OpenDocument _ when library.Opened.IsSome -> false | _ -> state.PendingProjectOpen
        { state with Library = library; ShowLibrary = showLibrary; PendingProjectOpen = pendingProjectOpen },
        Cmd.batch [
            effect |> Option.map (libraryCommand http javascript) |> Option.defaultValue Cmd.none
            refresh |> Option.map (libraryCommand http javascript) |> Option.defaultValue Cmd.none ]

    /// How often the open document's running summary is asked for (research §4).
    let private summaryPollMilliseconds = 2000

    let private summaryCommand http (effect: Summary.Effect option) : Cmd<Msg> =
        let send request projectId documentId confirmSend instruction =
            Cmd.ofEffect (fun dispatch ->
                Async.StartImmediate(async {
                    match! Api.summarize false http projectId documentId confirmSend instruction Threading.CancellationToken.None with
                    | Ok remote -> dispatch (SummaryMsg (Summary.Accepted (request, projectId, documentId, remote)))
                    | Error failure -> dispatch (SummaryMsg (Summary.Responded (request, Error failure))) }))
        match effect with
        | Some (Summary.RegenerateSummary (request, project, document, feedback, confirmSend)) ->
            Cmd.ofEffect (fun dispatch ->
                Async.StartImmediate(async {
                    let! result = Api.summarize true http project document confirmSend (LexScholar.Domain.SummaryInstruction.normalize feedback) Threading.CancellationToken.None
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
        | Some (Summary.Send (request, project, document, confirmSend)) ->
            send request project document confirmSend None
        | Some (Summary.SendWithInstruction (request, project, document, confirmSend, instruction)) ->
            send request project document confirmSend (Some instruction)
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

    let private updateCore http javascript msg state =
        match msg with
        | FinishOnboarding when state.Projects.HasLoaded && state.Projects.Busy.IsNone && state.Library.Busy.IsNone && not state.Provider.Busy ->
            { state with Onboarding = Some false }, Cmd.none
        | FinishOnboarding -> state, Cmd.none
        | ShowLibrary ->
            let library, _ = Library.update Library.HideOptions state.Library
            updateLibrary http javascript (Library.DeletionMsg Library.Deletion.Load)
                { state with ShowLibrary = true; Library = library; PendingProjectOpen = false }
        | ProviderMsg message ->
            let provider, effect = SummaryProvider.update message state.Provider
            { state with Provider = provider }, providerCommand http effect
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
            let state = { state with Projects = projects; Onboarding = onboarding; ShowLibrary = showLibrary; PendingProjectOpen = pendingProjectOpen }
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
        | LibraryMsg message -> updateLibrary http javascript message state

    /// The summary follows the library's project and open document after every message.
    let update http javascript msg state =
        let viewOf (state: State) = state.Library.Project, state.Library.Opened
        let before = viewOf state
        let state, command = updateCore http javascript msg state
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
        let active = SummaryProvider.activeOf state.Provider
        let available : Summary.Available =
            { Configured = active.IsSome
              IsLocal = active |> Option.map (fun a -> a.IsLocal) |> Option.defaultValue false }
        let summary, _ = Summary.update (Summary.AvailabilityChanged available) state.Summary
        let state = { state with Summary = summary }
        let summary, effects = Summary.followOpened state.Library state.Summary
        { state with Summary = summary }, Cmd.batch [ command; yield! effects |> List.map (Some >> summaryCommand http) ]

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
            button {
                attr.``type`` "button"
                attr.disabled (not model.Restored || model.Busy || model.Pending.IsSome || model.Selected.IsEmpty || model.Preview.IsSome)
                on.click (fun _ -> send Library.Deletion.Preview)
                text Texts.deleteSelection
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
            h3 { text Texts.deletionResults }
            button {
                attr.``type`` "button"
                on.click (fun _ -> send Library.Deletion.Load); text Texts.deletionRefresh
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

    let libraryView (library: Library.Model) dispatch =
        let busy = library.Busy.IsSome
        let associated = library.Associations |> List.map (fun item -> item.Document.Id) |> Set.ofList
        concat {
            section {
                attr.``class`` "card"
                h2 { text Texts.library }
                p { text Texts.exportContents }
                p { text Texts.exportExplanation }
                button {
                    attr.``type`` "button"
                    attr.disabled (library.ExportState = Library.Exporting)
                    on.click (fun _ -> dispatch Library.Export)
                    text Texts.exportLibrary
                }
                cond library.ExportState <| function
                    | Library.ExportIdle -> empty ()
                    | Library.Exporting -> p { "role" => "status"; text Texts.exporting }
                    | Library.ExportReceived -> p { "role" => "status"; text Texts.exportReceived }
                    | Library.ExportError failure -> p { "role" => "alert"; text (FailureTexts.export failure) }
                label { "for" => "library-file"; text Texts.importPdf }
                comp<InputFile> {
                    "id" => "library-file"
                    "accept" => ".pdf,application/pdf"
                    "disabled" => busy
                    attr.callback "OnChange" (fun (event: InputFileChangeEventArgs) -> dispatch (Library.Upload event.File))
                }
                cond library.Busy <| function
                    | Some Library.Uploading -> p { "role" => "status"; text Texts.importing }
                    | _ -> empty ()
                cond library.Notice <| function
                    | Some (Library.Imported document) -> p { "role" => "status"; text (Texts.imported document.FileName) }
                    | Some (Library.Reused document) ->
                        p { "role" => "status"; text (Texts.reused document.FileName) }
                    | None -> empty ()
                cond library.Error <| function
                    | Some error -> p { attr.``class`` "error"; "role" => "alert"; text (FailureTexts.library error) }
                    | None -> empty ()
                cond (library.HasLoadedLibrary && library.Documents.IsEmpty) <| function
                    | true -> p { text Texts.emptyLibrary }
                    | false -> empty ()
                ul {
                    attr.``class`` "documents"
                    forEach library.Documents <| fun document ->
                        li {
                            label {
                                input {
                                    attr.``type`` "checkbox"
                                    attr.``checked`` (library.Deletion.Selected.Contains document.Id)
                                    attr.disabled (not library.Deletion.Restored || library.Deletion.Busy || library.Deletion.Preview.IsSome || library.Deletion.Pending.IsSome)
                                    on.change (fun _ -> dispatch (Library.DeletionMsg (Library.Deletion.Select document.Id)))
                                }
                                text $"{Texts.deletionSelection}: {document.FileName}"
                            }
                            span { text document.FileName; text Texts.space; small { text (Texts.parenthesizedPageCount document.PageCount) } }
                            // Bolero's cond needs a union or bool, so the checks are nested.
                            cond library.Project <| function
                                | None -> empty ()
                                | Some _ ->
                                    cond (associated.Contains document.Id) <| function
                                        | true -> small { text Texts.inThisProject }
                                        | false ->
                                            span {
                                                attr.``class`` "actions"
                                                forEach [ FocusedSource; ReferenceSource ] <| fun role ->
                                                    button {
                                                        attr.``type`` "button"
                                                        attr.disabled busy
                                                        on.click (fun _ -> dispatch (Library.Associate (document.Id, role)))
                                                        text (if role = FocusedSource then Texts.addFocused else Texts.addReference)
                                                    }
                                            }
                        }
                }
                deletionView library.Deletion dispatch
            }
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

    let summaryView (document: Library.Document) (summary: Summary.Model) (provider: SummaryProvider.Model) dispatch dispatchProvider =
        let activeProvider = SummaryProvider.activeOf provider
        concat {
            cond summary.State <| function
                | Summary.Generating _ ->
                    span {
                        "role" => "status"
                        text Texts.summarizing
                        progressText summary.Progress
                        plainButton Texts.close None (fun _ -> dispatch Summary.Dismiss)
                    }
                | Summary.Running ->
                    span {
                        "role" => "status"
                        text Texts.summarizing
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
                                        text Texts.summarize
                                    }
                                }
                            | false ->
                                div {
                                    attr.``class`` "summary-unconfigured"
                                    p { attr.``class`` "muted"; text Texts.summaryProviderNotConfigured }
                                    plainButton Texts.configureSummaryProvider (Some "summary-primary") (fun _ -> dispatchProvider SummaryProvider.OpenPanel)
                                }
                    }
                | Summary.Failed failure ->
                    span {
                        cond (Summary.offersSetup failure) <| function
                            | true -> plainButton Texts.configureSummaryProvider None (fun _ -> dispatchProvider SummaryProvider.OpenPanel)
                            | false -> empty ()
                        text Texts.space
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
                | Summary.Shown generated -> summaryPanel document generated (match summary.Replacement with None | Some (Summary.ReplacementFailed _) -> false | _ -> true) dispatch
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
                                        dispatch (Summary.Regenerate (Some { ProviderLabel = active.Label; ServiceHost = active.Host; Model = active.Model }))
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

    let view (state: State) dispatch =
        let model = state.Projects
        let busy = model.Busy.IsSome
        let onboarding = state.Onboarding <> Some false
        let projectName =
            model.Snapshot.Projects
            |> List.tryFind (fun p -> Some p.Id = model.Snapshot.Active)
            |> Option.map (fun p -> p.Name)
        let opened = state.Library.Associations |> List.tryFind (fun item -> Some item.Document.Id = state.Library.Opened)
        let projectLabel = projectName |> Option.defaultValue ""
        let location =
            if state.ShowLibrary then Some Texts.library
            else opened |> Option.map (fun item -> item.Document.FileName)
        let breadcrumb = [ projectName; location ] |> List.choose id |> String.concat Texts.breadcrumbSeparator
        let dispatch' = dispatch
        let dispatch = ProjectsMsg >> dispatch'
        div {
            attr.``class`` (if onboarding then "workspace onboarding-workspace" else "workspace")
            "data-ready" => string model.HasLoaded
            header {
                attr.``class`` "top-bar"
                h1 { text Texts.appName }
                span {
                    attr.``class`` "breadcrumb"
                    text (if onboarding then "" else breadcrumb)
                }
                cond (not onboarding) <| function
                    | true ->
                        div {
                            attr.``class`` "provider-controls"
                            cond (SummaryProvider.activeOf state.Provider) <| function
                                | Some active ->
                                    span { attr.``class`` "provider-status"; text (Texts.summaryProviderConfigured active.Label active.Model) }
                                | None -> empty ()
                            button {
                                attr.``type`` "button"
                                attr.``class`` "provider-toggle"
                                "aria-expanded" => (if state.Provider.Open then "true" else "false")
                                on.click (fun _ ->
                                    dispatch' (ProviderMsg (if state.Provider.Open then SummaryProvider.ClosePanel else SummaryProvider.OpenPanel)))
                                text Texts.summaryProviderTitle
                            }
                            cond state.Provider.Open <| function
                                | true ->
                                    section {
                                        attr.``class`` "provider-panel"
                                        "role" => "region"
                                        "aria-label" => Texts.summaryProviderTitle
                                        providerSetupForm state.Provider false (ProviderMsg >> dispatch')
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
                        button {
                            attr.``type`` "button"
                            "aria-label" => Texts.library
                            attr.``class`` (if state.ShowLibrary then "library-navigation selected" else "library-navigation")
                            on.click (fun _ -> dispatch' ShowLibrary)
                            text Texts.library
                            cond state.Library.HasLoadedLibrary <| function
                                | true -> small { attr.``class`` "library-count"; text (string state.Library.Documents.Length) }
                                | false -> empty ()
                        }
                        projectForm model dispatch
                        section {
                            h2 { text Texts.projects }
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
                                            "aria-expanded" => (if model.Options = Some project.Id then "true" else "false")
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
                                        cond (model.Options = Some project.Id) <| function
                                            | true ->
                                                div {
                                                    attr.``class`` "item-options"
                                                    button { attr.``type`` "button"; attr.disabled busy; on.click (fun _ -> dispatch Reload); text Texts.refresh }
                                                }
                                            | false -> empty ()
                                    }
                            }
                            button { attr.``type`` "button"; attr.disabled busy; on.click (fun _ -> dispatch Reload); text Texts.refresh }
                        }
                    }
                    aside {
                        attr.``class`` "document-column"
                        h2 { text (projectName |> Option.defaultValue Texts.projects) }
                        cond state.Library.HasLoadedProject <| function
                            | true -> p { attr.``class`` "document-count"; text (Texts.documentCount state.Library.Associations.Length) }
                            | false -> empty ()
                        button { attr.``type`` "button"; on.click (fun _ -> dispatch' ShowLibrary); text Texts.addDocuments }
                        projectDocuments state.Library state.ShowLibrary state.Statuses.Entries (LibraryMsg >> dispatch')
                    }
                    main {
                        "data-testid" => "main"
                        attr.``class`` "main-column"
                        providerBanner state.Provider (ProviderMsg >> dispatch')
                        cond state.ShowLibrary <| function
                            | true -> libraryView state.Library (LibraryMsg >> dispatch')
                            | false -> empty ()
                        cond (not state.ShowLibrary && opened.IsNone) <| function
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
                        cond (if state.ShowLibrary then None else opened) <| function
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
                                    summaryView document state.Summary state.Provider (SummaryMsg >> dispatch') (ProviderMsg >> dispatch')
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
        let start _ =
            if entryUri.Host = "localhost" then
                let target = UriBuilder(entryUri)
                target.Host <- "127.0.0.1"
                target.Path <- "/index.html"
                { Projects = { initial with Busy = Some Loading }; Library = Library.initial; Summary = Summary.initial; Provider = SummaryProvider.initial; Statuses = SummaryStatus.initialStatuses; ShowLibrary = false; PendingProjectOpen = false; Onboarding = None },
                Cmd.ofEffect (fun _ -> this.Navigation.NavigateTo(target.Uri.ToString(), forceLoad = true, replace = true))
            else
                let library, libraryEffect = Library.update Library.LoadLibrary Library.initial
                let provider, providerEffect = SummaryProvider.update SummaryProvider.Load SummaryProvider.initial
                let statuses, statusEffect = SummaryStatus.updateStatuses SummaryStatus.Refresh SummaryStatus.initialStatuses
                { Projects = { initial with Busy = Some Loading }; Library = library; Summary = Summary.initial; Provider = provider; Statuses = statuses; ShowLibrary = false; PendingProjectOpen = false; Onboarding = remembered },
                Cmd.batch [ Ui.command http Fetch |> Cmd.map ProjectsMsg
                            Ui.providerCommand http providerEffect
                            Ui.statusCommand http statusEffect
                            libraryEffect |> Option.map (Ui.libraryCommand http this.JavaScript) |> Option.defaultValue Cmd.none ]
        let update msg state =
            let next, command = Ui.update http this.JavaScript msg state
            if next.Onboarding <> state.Onboarding then
                try
                    js.InvokeVoid("sessionStorage.setItem", [| box "lexscholar.onboarding"; box (if next.Onboarding = Some true then "active" else "finished") |])
                with _ -> ()
            next, command
        Program.mkProgram start update Ui.view
