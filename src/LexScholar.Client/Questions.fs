/// Pure Elmish state machine for grounded questions and answers (F011 T005):
/// scope selection, question draft, cloud-send confirmation preview,
/// no-evidence and provider notices, persisted history, inline delete
/// confirmation, and stale-response discarding across project/provider
/// switches. Effects are data only — this module performs no HTTP or JS
/// interop, so `QuestionsView.fs`/`App.fs` own the impure seam (T006).
module LexScholar.Client.Questions

open System
open LexScholar.Domain

/// Scope a question is asked over (mirrors `contract` scope values).
[<RequireQualifiedAccess>]
type ScopeChoice =
    | Library
    | Project of Guid
    | Document of Guid

/// Exact passage (file + physical page) shown before a cloud send. No text.
type PreviewPassage =
    { DocumentId: Guid
      FileName: string
      PageNumber: int }

/// Index coverage of the scope captured when a question was answered.
type QaCoverage =
    { TotalDocuments: int
      IndexedDocuments: int
      PendingDocuments: int
      FailedDocuments: int
      UnreadablePages: int }

/// Reproducible provenance of the service that produced an answer.
type QaProvenance =
    { ProviderLabel: string
      ServiceHost: string
      Model: string
      InspectedPassageCount: int
      InspectedDocumentCount: int }

/// Current availability of a cited document, resolved by the server.
[<RequireQualifiedAccess>]
type QaCitationStatus =
    | Available
    | Unassociated
    | DocumentDeleted

type QaCitation =
    { DocumentId: Guid
      OriginalFileName: string
      PageNumber: int
      Status: QaCitationStatus
      ContentUrl: string option }

type QaPoint =
    { Text: string
      Citations: QaCitation list }

/// A persisted grounded Q&A entry as returned by the server.
type QaEntry =
    { Id: Guid
      Scope: ScopeChoice
      ScopeDocumentFileName: string option
      Question: string
      InsufficientEvidence: bool
      Points: QaPoint list
      DroppedCitationsCount: int
      Coverage: QaCoverage
      Provenance: QaProvenance
      CreatedUtc: DateTimeOffset }

/// Cloud confirmation preview: provider identity, coverage and the exact
/// passages about to leave the machine. No passage text.
type ConfirmationPreview =
    { ProviderLabel: string
      ServiceHost: string
      Model: string
      Coverage: QaCoverage
      Passages: PreviewPassage list
      Question: string
      Scope: ScopeChoice }

/// Outcome of an ask request, already translated by the App seam into
/// Portuguese-ready cases; `Failed` carries a user-facing message.
[<RequireQualifiedAccess>]
type AskOutcome =
    | Answered of QaEntry
    | NoEvidence of QaCoverage
    | NeedsConfirmation of ConfirmationPreview
    | ProviderNotConfigured
    | ProviderChanged
    | Cancelled
    | Failed of string

type Model =
    { ActiveProjectId: Guid option
      /// Defaults to the active project when there is one, else the library.
      Scope: ScopeChoice
      SelectedDocumentId: Guid option
      QuestionDraft: string
      Entries: QaEntry list
      SelectedEntryId: Guid option
      Loading: bool
      Asking: bool
      /// Latest ask request number; completions carrying an older number are stale.
      AskRequest: int
      /// Latest history-load request number; stale loads are discarded.
      LoadRequest: int
      PendingConfirmation: ConfirmationPreview option
      NoEvidenceCoverage: QaCoverage option
      ProviderNotConfiguredNotice: bool
      /// Entry id awaiting inline delete confirmation, if any.
      ConfirmingDeleteId: Guid option
      /// Entry id whose delete effect is in flight, if any.
      DeletingId: Guid option
      Error: string option }

[<RequireQualifiedAccess>]
type Message =
    | SetActiveProject of Guid option
    | Refresh
    | SetScope of ScopeChoice
    | UpdateQuestionDraft of string
    | Submit
    | ConfirmSend
    | CancelConfirmation
    | CancelInFlight
    | AskCompleted of request: int * AskOutcome
    | ProviderConfigChanged
    | HistoryLoaded of request: int * Result<QaEntry list, string>
    | SelectEntry of Guid
    | RequestDelete of Guid
    | CancelDelete
    | ConfirmDelete
    | EntryDeleted of Guid * Result<unit, string>

[<RequireQualifiedAccess>]
type Effect =
    | LoadHistory of request: int * scope: ScopeChoice option
    | SubmitQuestion of
        request: int *
        scope: ScopeChoice *
        question: string *
        confirmSend: bool *
        approvedPassages: (Guid * int) list option
    | CancelAsk of request: int
    | DeleteEntry of entryId: Guid

let initial : Model =
    { ActiveProjectId = None
      Scope = ScopeChoice.Library
      SelectedDocumentId = None
      QuestionDraft = ""
      Entries = []
      SelectedEntryId = None
      Loading = false
      Asking = false
      AskRequest = 0
      LoadRequest = 0
      PendingConfirmation = None
      NoEvidenceCoverage = None
      ProviderNotConfiguredNotice = false
      ConfirmingDeleteId = None
      DeletingId = None
      Error = None }

let selectedEntry (model: Model) : QaEntry option =
    model.SelectedEntryId
    |> Option.bind (fun id -> model.Entries |> List.tryFind (fun e -> e.Id = id))

/// Portuguese badge for a resolved citation status (empty when available).
/// Lives here, not in `Texts.fs`, because `Texts` compiles before this module.
let citationStatusText (status: QaCitationStatus) : string =
    match status with
    | QaCitationStatus.Available -> ""
    | QaCitationStatus.Unassociated -> Texts.questionsCitationUnassociated
    | QaCitationStatus.DocumentDeleted -> Texts.questionsCitationDeleted

let private fallbackScope (activeProjectId: Guid option) : ScopeChoice =
    match activeProjectId with
    | Some projectId -> ScopeChoice.Project projectId
    | None -> ScopeChoice.Library

let private documentOfScope (scope: ScopeChoice) : Guid option =
    match scope with
    | ScopeChoice.Document documentId -> Some documentId
    | _ -> None

let private errorOrGeneric (message: string) : string =
    if String.IsNullOrWhiteSpace message then Texts.genericFailure else message

let private startLoad (model: Model) : Model * Effect option =
    let req = model.LoadRequest + 1
    { model with LoadRequest = req; Loading = true; Error = None },
    Some (Effect.LoadHistory (req, Some model.Scope))

let private clearForScopeChange (scope: ScopeChoice) (model: Model) : Model * Effect option =
    let loadReq = model.LoadRequest + 1
    { model with
        Scope = scope
        SelectedDocumentId = documentOfScope scope
        Entries = []
        SelectedEntryId = None
        LoadRequest = loadReq
        Loading = true
        PendingConfirmation = None
        NoEvidenceCoverage = None
        ProviderNotConfiguredNotice = false
        ConfirmingDeleteId = None
        DeletingId = None
        Error = None },
    Some (Effect.LoadHistory (loadReq, Some scope))

let update (message: Message) (model: Model) : Model * Effect option =
    match message with
    | Message.SetActiveProject activeProjectId ->
        if activeProjectId = model.ActiveProjectId then
            model, None
        else
            // A project switch fences any in-flight ask (its late response
            // becomes stale) and clears preview/no-evidence/delete state.
            let nextScope =
                match model.Scope with
                | ScopeChoice.Project _ -> fallbackScope activeProjectId
                | ScopeChoice.Document _ -> model.Scope
                | ScopeChoice.Library ->
                    if model.ActiveProjectId.IsNone then
                        fallbackScope activeProjectId
                    else
                        ScopeChoice.Library
            let switched =
                { model with
                    ActiveProjectId = activeProjectId
                    AskRequest = model.AskRequest + 1
                    Asking = false }
            clearForScopeChange nextScope switched

    | Message.Refresh ->
        if model.Loading then
            model, None
        else
            startLoad model

    | Message.SetScope scope when not model.Asking ->
        if scope = model.Scope then
            model, None
        else
            clearForScopeChange scope model
    | Message.SetScope _ ->
        model, None

    | Message.UpdateQuestionDraft value ->
        if model.Asking then
            model, None
        else
            { model with
                QuestionDraft = if isNull value then "" else value
                PendingConfirmation = None
                ProviderNotConfiguredNotice = false
                Error = None
                NoEvidenceCoverage = None },
            None

    | Message.Submit ->
        if model.Asking then
            model, None
        else
            match QuestionText.create model.QuestionDraft with
            | Error err ->
                // Local validation failure: the draft is preserved untouched.
                { model with Error = Some (Texts.questionsValidationError err) }, None
            | Ok question ->
                let req = model.AskRequest + 1
                { model with
                    AskRequest = req
                    Asking = true
                    PendingConfirmation = None
                    NoEvidenceCoverage = None
                    ProviderNotConfiguredNotice = false
                    Error = None },
                Some
                    (Effect.SubmitQuestion
                        (req, model.Scope, question.Value, false, None))
    | Message.ConfirmSend ->
        match model.PendingConfirmation with
        | Some preview when not model.Asking ->
            let req = model.AskRequest + 1
            let approvedPassages =
                preview.Passages
                |> List.map (fun passage -> passage.DocumentId, passage.PageNumber)
            { model with
                AskRequest = req
                Asking = true
                PendingConfirmation = None
                NoEvidenceCoverage = None
                ProviderNotConfiguredNotice = false
                Error = None },
            Some
                (Effect.SubmitQuestion
                    (req, preview.Scope, preview.Question, true, Some approvedPassages))
        | _ ->
            model, None

    | Message.CancelConfirmation ->
        { model with PendingConfirmation = None }, None

    | Message.CancelInFlight ->
        if model.Asking then
            let inFlight = model.AskRequest
            { model with
                AskRequest = inFlight + 1
                Asking = false },
            Some (Effect.CancelAsk inFlight)
        else
            model, None

    | Message.AskCompleted (request, outcome) when request <> model.AskRequest ->
        model, None
    | Message.AskCompleted (_, outcome) ->
        match outcome with
        | AskOutcome.Answered entry ->
            let entries = entry :: (model.Entries |> List.filter (fun e -> e.Id <> entry.Id))
            { model with
                Asking = false
                PendingConfirmation = None
                NoEvidenceCoverage = None
                ProviderNotConfiguredNotice = false
                Error = None
                QuestionDraft = ""
                Entries = entries
                SelectedEntryId = Some entry.Id },
            None
        | AskOutcome.NoEvidence coverage ->
            { model with
                Asking = false
                PendingConfirmation = None
                NoEvidenceCoverage = Some coverage
                Error = None },
            None
        | AskOutcome.NeedsConfirmation preview ->
            { model with
                Asking = false
                PendingConfirmation = Some preview
                NoEvidenceCoverage = None
                Error = None },
            None
        | AskOutcome.ProviderNotConfigured ->
            { model with
                Asking = false
                PendingConfirmation = None
                ProviderNotConfiguredNotice = true
                Error = None },
            None
        | AskOutcome.ProviderChanged ->
            { model with
                Asking = false
                PendingConfirmation = None
                Error = Some Texts.questionsErrorProviderChanged },
            None
        | AskOutcome.Failed message ->
            { model with
                Asking = false
                PendingConfirmation = None
                Error = Some (errorOrGeneric message) },
            None
        | AskOutcome.Cancelled ->
            { model with Asking = false }, None

    | Message.ProviderConfigChanged ->
        if model.Asking || model.PendingConfirmation.IsSome then
            let inFlight = model.AskRequest
            let effect =
                if model.Asking then Some (Effect.CancelAsk inFlight) else None
            { model with
                AskRequest = inFlight + 1
                Asking = false
                PendingConfirmation = None
                ProviderNotConfiguredNotice = false },
            effect
        elif model.ProviderNotConfiguredNotice then
            { model with ProviderNotConfiguredNotice = false }, None
        else
            model, None

    | Message.HistoryLoaded (request, result) when request <> model.LoadRequest ->
        model, None
    | Message.HistoryLoaded (_, result) ->
        match result with
        | Ok entries ->
            let exists id = entries |> List.exists (fun e -> e.Id = id)
            let selected =
                match model.SelectedEntryId with
                | Some id when exists id -> Some id
                | _ -> entries |> List.tryHead |> Option.map _.Id
            { model with
                Loading = false
                Error = None
                Entries = entries
                SelectedEntryId = selected
                ConfirmingDeleteId = model.ConfirmingDeleteId |> Option.filter exists
                DeletingId = model.DeletingId |> Option.filter exists },
            None
        | Error message ->
            { model with
                Loading = false
                Error = Some (errorOrGeneric message) },
            None

    | Message.SelectEntry entryId ->
        if model.Entries |> List.exists (fun e -> e.Id = entryId) then
            { model with
                SelectedEntryId = Some entryId
                ConfirmingDeleteId = None },
            None
        else
            model, None

    | Message.RequestDelete entryId ->
        if model.DeletingId.IsNone && model.Entries |> List.exists (fun e -> e.Id = entryId) then
            { model with ConfirmingDeleteId = Some entryId; Error = None }, None
        else
            model, None

    | Message.CancelDelete ->
        { model with ConfirmingDeleteId = None }, None

    | Message.ConfirmDelete ->
        match model.ConfirmingDeleteId, model.DeletingId with
        | Some entryId, None when model.Entries |> List.exists (fun e -> e.Id = entryId) ->
            { model with
                DeletingId = Some entryId
                ConfirmingDeleteId = None
                Error = None },
            Some (Effect.DeleteEntry entryId)
        | _ ->
            model, None

    | Message.EntryDeleted (entryId, result) ->
        match result with
        | Ok () ->
            let index =
                model.Entries
                |> List.tryFindIndex (fun e -> e.Id = entryId)
                |> Option.defaultValue model.Entries.Length
            let wasSelected = model.SelectedEntryId = Some entryId
            let entries = model.Entries |> List.filter (fun e -> e.Id <> entryId)
            let selected =
                if not wasSelected then
                    model.SelectedEntryId
                else
                    match entries |> List.tryItem index with
                    | Some next -> Some next.Id
                    | None -> entries |> List.tryLast |> Option.map _.Id
            let selected =
                selected |> Option.filter (fun id -> entries |> List.exists (fun e -> e.Id = id))
            { model with
                Entries = entries
                SelectedEntryId = selected
                DeletingId = if model.DeletingId = Some entryId then None else model.DeletingId
                ConfirmingDeleteId =
                    if model.ConfirmingDeleteId = Some entryId then None else model.ConfirmingDeleteId
                Error = None },
            None
        | Error message ->
            { model with
                DeletingId = if model.DeletingId = Some entryId then None else model.DeletingId
                ConfirmingDeleteId = None
                Error = Some (errorOrGeneric message) },
            None
