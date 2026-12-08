/// Pure Elmish state machine for Read-Only Google Docs connection, project link,
/// and strictly in-memory multi-tab manuscript viewing (F007 T006).
module LexScholar.Client.GoogleDocs

open System
open LexScholar.Domain

type ConnectionStatus =
    { ClientConfigured: bool
      ClientId: string option
      Connected: bool }

type LoadStatus =
    | Unknown
    | Unavailable
    | Ready of ConnectionStatus

type LinkedDoc =
    { DocumentId: string
      Url: string
      LinkedUtc: DateTimeOffset }

type ClientDraft =
    { ClientId: string
      ClientSecret: string }

type ClientSaveRequest =
    { ClientId: string
      ClientSecret: string option }

[<RequireQualifiedAccess>]
type ClientProblem =
    | MissingClientId
    | InvalidClientId
    | MissingClientSecret
    | InvalidClientSecret
    | RequestTooLarge
    | RequestFailed

[<RequireQualifiedAccess>]
type LinkProblem =
    | EmptyUrl
    | UnsupportedUrl
    | InvalidDocumentId
    | ProjectNotFound
    | RequestTooLarge
    | RequestFailed

[<RequireQualifiedAccess>]
type ReadProblem =
    | NotLinked
    | NotConnected
    | AuthorizationExpired
    | AccessDenied
    | DocumentNotFound
    | UnsupportedDocument
    | RateLimited
    | Disconnected
    | Unreachable
    | RequestFailed

[<RequireQualifiedAccess>]
type ConnectionNotice =
    | ClientSaved
    | ReturnConnected
    | ReturnDenied
    | ReturnFailed
    | Disconnected of revoked: bool
    | ConnectFailed
    | DisconnectFailed
    | LoadFailed
    | ClientValidationFailed of ClientProblem

type ReadState =
    | Closed
    | Loading
    | Loaded of content: GoogleDocContent * selectedTabId: string
    | Failed of ReadProblem

type ProjectState =
    { ProjectId: Guid option
      LoadingLink: bool
      LinkLoadFailed: bool
      Link: LinkedDoc option
      LinkDraft: string
      SavingLink: bool
      LinkError: LinkProblem option
      ConfirmingUnlink: bool
      Unlinking: bool
      UnlinkError: bool
      ViewerOpen: bool
      Read: ReadState
      Refreshing: bool }

type Model =
    { Connection: LoadStatus
      PanelOpen: bool
      ClientDraft: ClientDraft
      ConnectionBusy: bool
      ConnectionNotice: ConnectionNotice option
      ConnectionRequest: int
      LinkRequest: int
      ReadRequest: int
      Project: ProjectState }

type Message =
    | LoadConnection
    | ConnectionLoaded of request: int * Result<ConnectionStatus, unit>
    | ApplyReturnOutcome of outcome: string
    | OpenPanel
    | ClosePanel
    | EditClientId of string
    | EditClientSecret of string
    | SubmitClient
    | ClientSavedResult of Result<ConnectionStatus, ClientProblem>
    | StartConnect
    | ConnectStarted of Result<string, unit>
    | Disconnect
    | DisconnectedResult of Result<bool, unit>
    | DismissConnectionNotice
    | ActiveProjectChanged of Guid option
    | ProjectLinkLoaded of projectId: Guid * request: int * Result<LinkedDoc option, unit>
    | EditLinkUrl of string
    | SubmitLink
    | LinkSavedResult of projectId: Guid * Result<LinkedDoc, LinkProblem>
    | OpenManuscript
    | CloseManuscript
    | RefreshManuscript
    | DocumentReadResult of projectId: Guid * request: int * Result<GoogleDocContent, ReadProblem>
    | SelectTab of tabId: string
    | RequestUnlink
    | CancelUnlink
    | ConfirmUnlink
    | UnlinkedResult of projectId: Guid * Result<unit, unit>

type Effect =
    | FetchConnection of request: int
    | SaveClient of ClientSaveRequest
    | RequestAuthorizationUrl
    | NavigateToAuthorization of url: string
    | DisconnectGoogle
    | FetchProjectLink of projectId: Guid * request: int
    | SaveProjectLink of projectId: Guid * url: string
    | DeleteProjectLink of projectId: Guid
    | ReadDocument of projectId: Guid * request: int

let private emptyDraft : ClientDraft =
    { ClientId = ""; ClientSecret = "" }

let private emptyProject (projectId: Guid option) : ProjectState =
    { ProjectId = projectId
      LoadingLink = projectId.IsSome
      LinkLoadFailed = false
      Link = None
      LinkDraft = ""
      SavingLink = false
      LinkError = None
      ConfirmingUnlink = false
      Unlinking = false
      UnlinkError = false
      ViewerOpen = false
      Read = Closed
      Refreshing = false }

let initial : Model =
    { Connection = Unknown
      PanelOpen = false
      ClientDraft = emptyDraft
      ConnectionBusy = false
      ConnectionNotice = None
      ConnectionRequest = 0
      LinkRequest = 0
      ReadRequest = 0
      Project = emptyProject None }

let statusOf (model: Model) : ConnectionStatus option =
    match model.Connection with
    | Ready status -> Some status
    | Unknown | Unavailable -> None

let isClientConfigured (model: Model) : bool =
    statusOf model |> Option.exists _.ClientConfigured

let isConnected (model: Model) : bool =
    statusOf model |> Option.exists _.Connected

let retainsExistingClientSecret (model: Model) : bool =
    match statusOf model with
    | Some { ClientConfigured = true; ClientId = Some savedId } ->
        String.Equals(model.ClientDraft.ClientId.Trim(), savedId, StringComparison.Ordinal)
    | _ -> false

let requiresClientSecret (model: Model) : bool =
    not (retainsExistingClientSecret model)

let rec flattenTabsDepth (depth: int) (tabs: GoogleDocTab list) : (int * GoogleDocTab) list =
    [ for tab in tabs do
        yield depth, tab
        yield! flattenTabsDepth (depth + 1) tab.ChildTabs ]

let flattenTabs (tabs: GoogleDocTab list) : (int * GoogleDocTab) list =
    flattenTabsDepth 0 tabs

let rec findTab (tabId: string) (tabs: GoogleDocTab list) : GoogleDocTab option =
    tabs
    |> List.tryPick (fun tab ->
        if tab.TabId = tabId then Some tab
        else findTab tabId tab.ChildTabs)

let firstTabId (tabs: GoogleDocTab list) : string =
    match tabs with
    | head :: _ -> head.TabId
    | [] -> ""

let clientProblemOfReason = function
    | Some "missing_client_id" -> ClientProblem.MissingClientId
    | Some "invalid_client_id" -> ClientProblem.InvalidClientId
    | Some "missing_client_secret" -> ClientProblem.MissingClientSecret
    | Some "invalid_client_secret" -> ClientProblem.InvalidClientSecret
    | Some "request_too_large" -> ClientProblem.RequestTooLarge
    | _ -> ClientProblem.RequestFailed

let linkProblemOfReason = function
    | Some "empty_url" -> LinkProblem.EmptyUrl
    | Some "unsupported_url" -> LinkProblem.UnsupportedUrl
    | Some "invalid_document_id" -> LinkProblem.InvalidDocumentId
    | Some "request_too_large" -> LinkProblem.RequestTooLarge
    | _ -> LinkProblem.RequestFailed

let readProblemOfCode = function
    | Some "google_doc_not_linked" -> ReadProblem.NotLinked
    | Some "google_not_connected" -> ReadProblem.NotConnected
    | Some "google_auth_expired" -> ReadProblem.AuthorizationExpired
    | Some "google_access_denied" -> ReadProblem.AccessDenied
    | Some "google_doc_not_found" -> ReadProblem.DocumentNotFound
    | Some "google_unsupported_doc" -> ReadProblem.UnsupportedDocument
    | Some "google_rate_limited" -> ReadProblem.RateLimited
    | Some "google_disconnected" -> ReadProblem.Disconnected
    | Some "google_unreachable" -> ReadProblem.Unreachable
    | _ -> ReadProblem.RequestFailed

let private mapClientDomainError = function
    | GoogleClientValidationError.MissingClientId -> ClientProblem.MissingClientId
    | GoogleClientValidationError.InvalidClientId -> ClientProblem.InvalidClientId
    | GoogleClientValidationError.MissingClientSecret -> ClientProblem.MissingClientSecret
    | GoogleClientValidationError.InvalidClientSecret -> ClientProblem.InvalidClientSecret

let private mapLinkDomainError = function
    | GoogleDocLinkError.EmptyUrl -> LinkProblem.EmptyUrl
    | GoogleDocLinkError.UnsupportedUrl -> LinkProblem.UnsupportedUrl
    | GoogleDocLinkError.InvalidDocumentId -> LinkProblem.InvalidDocumentId

let private draftFromStatus (status: ConnectionStatus option) : ClientDraft =
    { ClientId = status |> Option.bind _.ClientId |> Option.defaultValue ""
      ClientSecret = "" }

let private validateClientDraft (model: Model) : Result<ClientSaveRequest, ClientProblem> =
    let existing : GoogleOAuthClientConfig option =
        match statusOf model with
        | Some { ClientConfigured = true; ClientId = Some savedId } ->
            // Placeholder used solely for local secret-retention validation; never transmitted.
            Some { ClientId = savedId; ClientSecret = "retained-on-server" }
        | _ -> None
    let rawSecret =
        if String.IsNullOrWhiteSpace model.ClientDraft.ClientSecret
           && not (model.ClientDraft.ClientSecret |> String.exists Char.IsControl) then
            None
        else
            Some model.ClientDraft.ClientSecret
    let input : GoogleClientSaveInput =
        { ClientId = model.ClientDraft.ClientId
          ClientSecret = rawSecret }
    match GoogleOAuthClientRules.validate existing input with
    | Error err -> Error (mapClientDomainError err)
    | Ok (validated, _) ->
        Ok
            { ClientId = validated.ClientId
              ClientSecret = rawSecret |> Option.map (fun s -> s.Trim()) }

let private triggerOnDemandRead (model: Model) : Model * Effect option =
    match model.Project.ProjectId, model.Project.Link with
    | Some projectId, Some _ ->
        if isConnected model then
            let req = model.ReadRequest + 1
            { model with
                ReadRequest = req
                Project =
                    { model.Project with
                        ViewerOpen = true
                        Read = Loading
                        Refreshing = false } },
            Some (ReadDocument (projectId, req))
        else
            { model with
                Project =
                    { model.Project with
                        ViewerOpen = true
                        Read = Failed ReadProblem.NotConnected
                        Refreshing = false } },
            None
    | _ -> model, None

let update (message: Message) (model: Model) : Model * Effect option =
    match message with
    | LoadConnection ->
        let req = model.ConnectionRequest + 1
        { model with ConnectionRequest = req }, Some (FetchConnection req)

    | ConnectionLoaded (req, result) when req = model.ConnectionRequest ->
        match result with
        | Ok status ->
            let draft =
                if model.PanelOpen && not (String.IsNullOrWhiteSpace model.ClientDraft.ClientId) then
                    model.ClientDraft
                else
                    draftFromStatus (Some status)
            { model with
                Connection = Ready status
                ClientDraft = draft
                ConnectionNotice = if model.ConnectionNotice = Some ConnectionNotice.LoadFailed then None else model.ConnectionNotice },
            None
        | Error () ->
            { model with
                Connection = Unavailable
                ConnectionNotice = Some ConnectionNotice.LoadFailed },
            None
    | ConnectionLoaded _ -> model, None

    | ApplyReturnOutcome outcome ->
        let notice =
            match outcome with
            | "connected" -> Some ConnectionNotice.ReturnConnected
            | "denied" -> Some ConnectionNotice.ReturnDenied
            | "failed" -> Some ConnectionNotice.ReturnFailed
            | _ -> None
        match notice with
        | Some n -> { model with ConnectionNotice = Some n }, None
        | None -> model, None

    | OpenPanel when not model.ConnectionBusy ->
        { model with
            PanelOpen = true
            ClientDraft = draftFromStatus (statusOf model)
            ConnectionNotice = None },
        None
    | OpenPanel -> model, None

    | ClosePanel when not model.ConnectionBusy ->
        { model with
            PanelOpen = false
            ClientDraft = { model.ClientDraft with ClientSecret = "" } },
        None
    | ClosePanel -> model, None

    | EditClientId value when not model.ConnectionBusy ->
        let value = if isNull value then "" else value
        { model with
            ClientDraft = { model.ClientDraft with ClientId = value }
            ConnectionNotice = None },
        None
    | EditClientId _ -> model, None

    | EditClientSecret value when not model.ConnectionBusy ->
        let value = if isNull value then "" else value
        { model with
            ClientDraft = { model.ClientDraft with ClientSecret = value }
            ConnectionNotice = None },
        None
    | EditClientSecret _ -> model, None

    | SubmitClient when not model.ConnectionBusy ->
        match validateClientDraft model with
        | Error problem ->
            { model with ConnectionNotice = Some (ConnectionNotice.ClientValidationFailed problem) }, None
        | Ok request ->
            { model with ConnectionBusy = true; ConnectionNotice = None }, Some (SaveClient request)
    | SubmitClient -> model, None

    | ClientSavedResult result when model.ConnectionBusy ->
        match result with
        | Ok status ->
            let clearedProject =
                if not status.Connected then
                    { model.Project with ViewerOpen = false; Read = Closed; Refreshing = false }
                else
                    model.Project
            let readReq = if not status.Connected then model.ReadRequest + 1 else model.ReadRequest
            { model with
                Connection = Ready status
                ConnectionBusy = false
                ClientDraft = draftFromStatus (Some status)
                ConnectionNotice = Some ConnectionNotice.ClientSaved
                ReadRequest = readReq
                Project = clearedProject },
            None
        | Error problem ->
            { model with
                ConnectionBusy = false
                ConnectionNotice = Some (ConnectionNotice.ClientValidationFailed problem) },
            None
    | ClientSavedResult _ -> model, None

    | StartConnect when not model.ConnectionBusy && isClientConfigured model ->
        { model with ConnectionBusy = true; ConnectionNotice = None }, Some RequestAuthorizationUrl
    | StartConnect -> model, None

    | ConnectStarted result when model.ConnectionBusy ->
        match result with
        | Ok url ->
            { model with ConnectionBusy = false }, Some (NavigateToAuthorization url)
        | Error () ->
            { model with ConnectionBusy = false; ConnectionNotice = Some ConnectionNotice.ConnectFailed }, None
    | ConnectStarted _ -> model, None

    | Disconnect when not model.ConnectionBusy && (isConnected model || isClientConfigured model) ->
        { model with
            ConnectionBusy = true
            ConnectionNotice = None
            ReadRequest = model.ReadRequest + 1
            Project =
                { model.Project with
                    ViewerOpen = false
                    Read = Closed
                    Refreshing = false } },
        Some DisconnectGoogle
    | Disconnect -> model, None

    | DisconnectedResult result when model.ConnectionBusy ->
        match result with
        | Ok revoked ->
            { model with
                Connection = Ready { ClientConfigured = false; ClientId = None; Connected = false }
                ConnectionBusy = false
                PanelOpen = false
                ClientDraft = emptyDraft
                ConnectionNotice = Some (ConnectionNotice.Disconnected revoked)
                ReadRequest = model.ReadRequest + 1
                Project =
                    { model.Project with
                        ViewerOpen = false
                        Read = Closed
                        Refreshing = false } },
            None
        | Error () ->
            { model with
                ConnectionBusy = false
                ConnectionNotice = Some ConnectionNotice.DisconnectFailed },
            None
    | DisconnectedResult _ -> model, None

    | DismissConnectionNotice ->
        { model with ConnectionNotice = None }, None

    | ActiveProjectChanged projectId ->
        let linkReq = model.LinkRequest + 1
        let readReq = model.ReadRequest + 1
        let next =
            { model with
                LinkRequest = linkReq
                ReadRequest = readReq
                Project = emptyProject projectId }
        match projectId with
        | Some id -> next, Some (FetchProjectLink (id, linkReq))
        | None -> next, None

    | ProjectLinkLoaded (projectId, req, result) when model.Project.ProjectId = Some projectId && req = model.LinkRequest ->
        match result with
        | Ok linkOpt ->
            { model with
                Project =
                    { model.Project with
                        LoadingLink = false
                        LinkLoadFailed = false
                        Link = linkOpt
                        ConfirmingUnlink = false
                        UnlinkError = false } },
            None
        | Error () ->
            { model with
                Project =
                    { model.Project with
                        LoadingLink = false
                        LinkLoadFailed = true } },
            None
    | ProjectLinkLoaded _ -> model, None

    | EditLinkUrl value when not model.Project.SavingLink && not model.Project.Unlinking ->
        let value = if isNull value then "" else value
        { model with
            Project =
                { model.Project with
                    LinkDraft = value
                    LinkError = None } },
        None
    | EditLinkUrl _ -> model, None

    | SubmitLink when not model.Project.SavingLink && not model.Project.Unlinking ->
        match model.Project.ProjectId with
        | None -> model, None
        | Some projectId ->
            match GoogleDocUrl.extractId model.Project.LinkDraft with
            | Error err ->
                { model with Project = { model.Project with LinkError = Some (mapLinkDomainError err) } }, None
            | Ok _ ->
                { model with
                    Project =
                        { model.Project with
                            SavingLink = true
                            LinkError = None
                            ConfirmingUnlink = false
                            UnlinkError = false } },
                Some (SaveProjectLink (projectId, model.Project.LinkDraft.Trim()))
    | SubmitLink -> model, None

    | LinkSavedResult (projectId, result) when model.Project.ProjectId = Some projectId && model.Project.SavingLink ->
        match result with
        | Ok link ->
            let updated =
                { model with
                    Project =
                        { model.Project with
                            SavingLink = false
                            Link = Some link
                            LinkDraft = ""
                            LinkError = None
                            ConfirmingUnlink = false
                            UnlinkError = false } }
            triggerOnDemandRead updated
        | Error problem ->
            { model with
                Project =
                    { model.Project with
                        SavingLink = false
                        LinkError = Some problem } },
            None
    | LinkSavedResult _ -> model, None

    | OpenManuscript ->
        triggerOnDemandRead model

    | CloseManuscript ->
        { model with
            ReadRequest = model.ReadRequest + 1
            Project =
                { model.Project with
                    ViewerOpen = false
                    Read = Closed
                    Refreshing = false } },
        None

    | RefreshManuscript ->
        match model.Project.ProjectId, model.Project.Link, model.Project.Read with
        | Some _, Some _, Loading -> model, None
        | Some _, Some _, _ when model.Project.Refreshing -> model, None
        | Some projectId, Some _, Loaded _ ->
            if isConnected model then
                let req = model.ReadRequest + 1
                { model with
                    ReadRequest = req
                    Project = { model.Project with ViewerOpen = true; Refreshing = true } },
                Some (ReadDocument (projectId, req))
            else
                { model with
                    ReadRequest = model.ReadRequest + 1
                    Project = { model.Project with ViewerOpen = true; Read = Failed ReadProblem.NotConnected; Refreshing = false } },
                None
        | Some _, Some _, _ ->
            triggerOnDemandRead model
        | _ -> model, None

    | DocumentReadResult (projectId, req, result) when model.Project.ProjectId = Some projectId && req = model.ReadRequest && model.Project.ViewerOpen ->
        match result with
        | Ok content ->
            let selected =
                match model.Project.Read with
                | Loaded (_, currentTabId) when (findTab currentTabId content.Tabs).IsSome -> currentTabId
                | _ -> firstTabId content.Tabs
            { model with
                Project =
                    { model.Project with
                        Read = Loaded (content, selected)
                        Refreshing = false } },
            None
        | Error ReadProblem.AuthorizationExpired ->
            let updatedConnection =
                match model.Connection with
                | Ready status -> Ready { status with Connected = false }
                | other -> other
            { model with
                Connection = updatedConnection
                Project =
                    { model.Project with
                        Read = Failed ReadProblem.AuthorizationExpired
                        Refreshing = false } },
            None
        | Error problem ->
            { model with
                Project =
                    { model.Project with
                        Read = Failed problem
                        Refreshing = false } },
            None
    | DocumentReadResult _ -> model, None

    | SelectTab tabId ->
        match model.Project.Read with
        | Loaded (content, _) when (findTab tabId content.Tabs).IsSome ->
            { model with Project = { model.Project with Read = Loaded (content, tabId) } }, None
        | _ -> model, None

    | RequestUnlink when not model.Project.Unlinking && not model.Project.SavingLink && model.Project.Link.IsSome ->
        { model with Project = { model.Project with ConfirmingUnlink = true; UnlinkError = false } }, None
    | RequestUnlink -> model, None

    | CancelUnlink when not model.Project.Unlinking ->
        { model with Project = { model.Project with ConfirmingUnlink = false; UnlinkError = false } }, None
    | CancelUnlink -> model, None

    | ConfirmUnlink when not model.Project.Unlinking && model.Project.ConfirmingUnlink ->
        match model.Project.ProjectId, model.Project.Link with
        | Some projectId, Some _ ->
            { model with Project = { model.Project with Unlinking = true; UnlinkError = false } },
            Some (DeleteProjectLink projectId)
        | _ -> model, None
    | ConfirmUnlink -> model, None

    | UnlinkedResult (projectId, result) when model.Project.ProjectId = Some projectId && model.Project.Unlinking ->
        match result with
        | Ok () ->
            { model with
                ReadRequest = model.ReadRequest + 1
                Project =
                    { model.Project with
                        Link = None
                        LinkDraft = ""
                        LinkError = None
                        ConfirmingUnlink = false
                        Unlinking = false
                        UnlinkError = false
                        ViewerOpen = false
                        Read = Closed
                        Refreshing = false } },
            None
        | Error () ->
            { model with
                Project =
                    { model.Project with
                        Unlinking = false
                        UnlinkError = true } },
            None
    | UnlinkedResult _ -> model, None
