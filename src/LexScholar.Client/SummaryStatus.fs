/// The state of a background summary and the status list behind the list markers (F004/F013).
module LexScholar.Client.SummaryStatus

open System.Text.Json

type Status = LexScholar.Domain.SummaryStatus

/// One entry of `GET /api/summaries`.
type StatusEntry = { ProjectId: System.Guid; DocumentId: System.Guid; Status: Status }

/// The list markers' state: the last statuses read, and the number of the polling loop that may continue.
type Statuses = { Entries: StatusEntry list; Watch: int; Failures: int }

type StatusMessage =
    | Refresh
    | StatusesLoaded of watch: int * Result<StatusEntry list, unit>

type StatusEffect = FetchStatuses of watch: int * delay: bool

let initialStatuses = { Entries = []; Watch = 0; Failures = 0 }

let private retries = 3

let private anyRunning (entries: StatusEntry list) = entries |> List.exists (fun entry -> entry.Status = Status.Running)

let updateStatuses (message: StatusMessage) (model: Statuses) : Statuses * StatusEffect option =
    match message with
    | Refresh ->
        let model = { model with Watch = model.Watch + 1; Failures = 0 }
        model, Some (FetchStatuses (model.Watch, false))
    | StatusesLoaded (watch, _) when watch <> model.Watch -> model, None
    | StatusesLoaded (watch, result) ->
        match result with
        | Ok entries ->
            let model = { model with Entries = entries; Failures = 0 }
            model, (if anyRunning entries then Some (FetchStatuses (watch, true)) else None)
        | Error () ->
            let model = { model with Failures = model.Failures + 1 }
            model, (if anyRunning model.Entries || model.Failures <= retries then Some (FetchStatuses (watch, true)) else None)

let followView (before: System.Guid option * System.Guid option) (after: System.Guid option * System.Guid option) (model: Statuses) : Statuses * StatusEffect option =
    if before = after then model, None else updateStatuses Refresh model

let parseStatuses (body: string) : StatusEntry list option =
    try
        use json = JsonDocument.Parse body
        let status (name: string) =
            match name with
            | "running" -> Status.Running
            | "finished" -> Status.Finished
            | _ -> Status.Failed
        [ for element in json.RootElement.EnumerateArray() ->
            { ProjectId = element.GetProperty("projectId").GetGuid()
              DocumentId = element.GetProperty("documentId").GetGuid()
              Status = status (element.GetProperty("status").GetString()) } ]
        |> Some
    with _ -> None

let documentStatus (entries: StatusEntry list) (project: System.Guid) (document: System.Guid) : Status option =
    entries |> List.tryFind (fun entry -> entry.ProjectId = project && entry.DocumentId = document) |> Option.map (fun entry -> entry.Status)

let projectStatus (entries: StatusEntry list) (project: System.Guid) : Status option =
    entries |> List.filter (fun entry -> entry.ProjectId = project) |> List.map (fun entry -> entry.Status) |> LexScholar.Domain.Summaries.rollUp

let private intList (element: JsonElement) =
    element.EnumerateArray() |> Seq.map (fun value -> value.GetInt32()) |> Seq.toList

let failureOfCode (code: string) : Summary.Failure =
    match code with
    | "document_unavailable" -> Summary.Unavailable
    | "no_text" -> Summary.NoText
    | "not_enough_text" -> Summary.NotEnoughText
    | "too_many_pages" -> Summary.TooManyPages
    | "summary_not_configured" -> Summary.NotConfigured
    | "rate_limited" -> Summary.RateLimited
    | "provider_changed" -> Summary.ProviderChanged
    | "service_failed" -> Summary.ServiceFailed None
    | "invalid_page_selection" -> Summary.InvalidPageSelection ""
    | _ -> Summary.RequestFailed

/// An error response's failure. A 409 `confirmation_required` carries the active provider label,
/// service host, and model; anything else maps by its `code`. An unreadable body is a plain failure.
let failureOfBody (body: string) : Summary.Failure =
    try
        use json = JsonDocument.Parse(body)
        let root = json.RootElement
        match root.GetProperty("code").GetString() with
        | "confirmation_required" ->
            let text name =
                match root.TryGetProperty (name: string) with
                | true, value when value.ValueKind = JsonValueKind.String -> value.GetString()
                | _ -> ""
            let selectedPageCount =
                match root.TryGetProperty "selectedPageCount" with
                | true, value when value.ValueKind = JsonValueKind.Number -> Some (value.GetInt32())
                | _ -> None
            Summary.ConfirmationRequired
                { ProviderLabel = text "providerLabel"
                  ServiceHost = text "serviceHost"
                  Model = text "model"
                  SelectedPageCount = selectedPageCount }
        | "invalid_page_selection" ->
            let reason =
                match root.TryGetProperty "reason" with
                | true, value when value.ValueKind = JsonValueKind.String -> value.GetString()
                | _ -> ""
            Summary.InvalidPageSelection reason
        | code -> failureOfCode code
    with _ -> Summary.RequestFailed

let generated (element: JsonElement) : Summary.Generated =
    { DocumentId = element.GetProperty("documentId").GetGuid()
      Points =
          element.GetProperty("points").EnumerateArray()
          |> Seq.map (fun point -> { Summary.Text = point.GetProperty("text").GetString(); Summary.Pages = intList (point.GetProperty "pages") })
          |> Seq.toList
      PagesCovered = intList (element.GetProperty "pagesCovered")
      UnreadablePages = intList (element.GetProperty "unreadablePages")
      OmittedPoints = element.GetProperty("omittedPoints").GetInt32()
      GeneratedAt = element.GetProperty("generatedAt").GetDateTimeOffset()
      ServiceHost = element.GetProperty("serviceHost").GetString()
      Model = element.GetProperty("model").GetString() }

let requestBodyWithInstruction (confirmSend: bool) (instruction: string option) : string =
    let fields =
        [ yield! instruction |> Option.bind LexScholar.Domain.SummaryInstruction.normalize |> Option.map (fun value -> "instruction", box value) |> Option.toList
          yield "confirmSend", box confirmSend ]
    JsonSerializer.Serialize(dict fields)

/// Request body carrying `selectedPages` only when a non-empty subset was supplied;
/// an empty selection preserves the exact whole-document JSON above.
let requestBodyWithInstructionAndPages (confirmSend: bool) (instruction: string option) (selectedPages: int list) : string =
    if selectedPages.IsEmpty then
        requestBodyWithInstruction confirmSend instruction
    else
        let fields =
            [ yield! instruction |> Option.bind LexScholar.Domain.SummaryInstruction.normalize |> Option.map (fun value -> "instruction", box value) |> Option.toList
              yield "confirmSend", box confirmSend
              yield "selectedPages", box selectedPages ]
        JsonSerializer.Serialize(dict fields)

let parseRemote (body: string) : Summary.Remote option =
    try
        use json = System.Text.Json.JsonDocument.Parse body
        let root = json.RootElement
        match root.GetProperty("status").GetString() with
        | "running" ->
            let number name =
                match root.TryGetProperty (name: string) with
                | true, value when value.ValueKind = System.Text.Json.JsonValueKind.Number -> Some (value.GetInt32())
                | _ -> None
            let flag name =
                match root.TryGetProperty (name: string) with
                | true, value -> value.ValueKind = System.Text.Json.JsonValueKind.True
                | _ -> false
            let queued = flag "queued"
            let combining = flag "combining"
            match number "pagesProcessed", number "totalPages" with
            | Some processed, Some total -> Some (Summary.RemoteRunning (Some (Summary.PagesProcessed (processed, total))))
            | _ when queued -> Some (Summary.RemoteRunning (Some Summary.Queued))
            | _ when combining -> Some (Summary.RemoteRunning (Some Summary.Combining))
            | _ -> Some (Summary.RemoteRunning None)
        | "finished" -> Some (Summary.RemoteFinished (generated (root.GetProperty "summary")))
        | "failed" ->
            match failureOfCode (root.GetProperty("code").GetString()) with
            | Summary.ServiceFailed _ ->
                let detail =
                    match root.TryGetProperty "detail" with
                    | true, value when value.ValueKind = System.Text.Json.JsonValueKind.String -> Some (value.GetString())
                    | _ -> None
                Some (Summary.RemoteFailed (Summary.ServiceFailed detail))
            | failure -> Some (Summary.RemoteFailed failure)
        | _ -> None
    with _ -> None
