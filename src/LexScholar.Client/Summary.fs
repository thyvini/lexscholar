/// Requesting, showing and dismissing a generated summary of the open document:
/// pure state, no HTTP and no rendering (see App.fs).
module LexScholar.Client.Summary

open System

type Point = { Text: string; Pages: int list }

/// A summary as the endpoint reports it, with the context needed to reproduce it.
type Generated =
    { DocumentId: Guid
      Points: Point list
      PagesCovered: int list
      UnreadablePages: int list
      OmittedPoints: int
      GeneratedAt: DateTimeOffset
      ServiceHost: string
      Model: string }

/// What a running request has reported so far.
type Progress =
    | Queued
    | PagesProcessed of processed: int * total: int
    | Combining

/// Where document text and any optional instruction will be sent for an off-machine provider.
type ConfirmTarget =
    { ProviderLabel: string
      ServiceHost: string
      Model: string
      /// Readable selected pages about to leave this machine, when a subset was supplied (F008 US2).
      SelectedPageCount: int option }

type Failure =
    | Unavailable
    | NoText
    | NotEnoughText
    | TooManyPages
    | NotConfigured
    | RateLimited
    | ProviderChanged
    /// The server's own explanation, when it gave one.
    | ServiceFailed of detail: string option
    | RequestFailed
    /// The supplied page selection was rejected (`reason`: `empty_selection`, `too_many_selected_pages`, `page_out_of_range` or `invalid_selection_format`).
    | InvalidPageSelection of reason: string
    /// What is about to leave this machine and has not been confirmed.
    | ConfirmationRequired of ConfirmTarget

/// Whether a summary provider is configured and whether it runs locally on loopback.
type Available = { Configured: bool; IsLocal: bool }

/// What the server's job registry holds for the open document (`SummaryState` of the contract).
type Remote =
    | RemoteRunning of Progress option
    | RemoteFinished of Generated
    | RemoteFailed of Failure

type State =
    | Idle
    | Confirming of ConfirmTarget
    /// The POST is in flight.
    | Generating of request: int
    /// The server runs the summary in the background; the client polls for it.
    | Running
    | Shown of Generated
    | ConfirmingDelete of Generated
    | Failed of Failure
    /// The DELETE of a finished, failed, running or still-requested summary (the previous state) is in flight: nothing can be asked until it answers.
    | Dismissing of previous: State

type Replacement =
    | AwaitingConsent of ConfirmTarget
    | Submitting of request: int
    | Replacing
    | Cancelling
    | Reconciling
    | CancellationFailed
    | ReplacementFailed of Failure

type Model =
    { Project: Guid option
      Document: Guid option
      State: State
      Available: Available
      Progress: Progress option
      Request: int
      Watch: int
      Claim: int
      DismissFailed: bool
      Pending: (Guid * Guid) list
      Draining: (int * Guid * Guid) list
      Failures: (Guid * Guid) list
      Instruction: string
      Feedback: string
      Replacement: Replacement option
      CancelledReplacements: int list
      ReplacementCancels: Map<Guid * Guid, int>
      Submissions: (int * Guid * Guid) list
      UncertainReplacements: (Guid * Guid) list
      /// Physical pages selected for a subset summary; empty means the whole document (F008 US2).
      SelectedPages: int list
      /// Whether the open document exceeds 100 pages (so regeneration without a new selection defaults to saved PagesCovered).
      IsLargeDocument: bool }

type Message =
    | EditFeedback of string
    | Regenerate of target: ConfirmTarget option
    | ReplacementAnswered of request: int * project: Guid * document: Guid * Result<Remote, Failure>
    | ReplacementPolled of watch: int * Remote option
    | CancelReplacement
    | ReplacementCancelled of watch: int * project: Guid * document: Guid * succeeded: bool
    | EditInstruction of string
    | SetSelectedPages of int list
    | SetLargeDocument of bool
    | Summarize
    | Dismiss
    | Delete
    | ConfirmDelete
    | CancelDelete
    | Close
    | Stop
    | Dismissed of project: Guid * document: Guid * succeeded: bool
    | ConfirmSend
    | CancelSend
    | AvailabilityChanged of Available
    | Responded of request: int * Result<Generated, Failure>
    | Accepted of request: int * project: Guid * document: Guid * Remote
    | Refresh
    | Polled of watch: int * Remote option
    | ReaderChanged of project: Guid option * document: Guid option

type Effect =
    | RegenerateSummary of request: int * project: Guid * document: Guid * feedback: string * confirmSend: bool * selectedPages: int list
    | FetchReplacement of watch: int * project: Guid * document: Guid * delay: bool
    | CancelRegeneration of watch: int * project: Guid * document: Guid
    | Send of request: int * project: Guid * document: Guid * confirmSend: bool * selectedPages: int list
    | SendWithInstruction of request: int * project: Guid * document: Guid * confirmSend: bool * instruction: string * selectedPages: int list
    | Fetch of watch: int * project: Guid * document: Guid * delay: bool
    | DeleteSummary of project: Guid * document: Guid

let initial =
    { Project = None
      Document = None
      State = Idle
      Available = { Configured = false; IsLocal = false }
      Progress = None
      Request = 0
      Watch = 0
      Claim = 0
      DismissFailed = false
      Pending = []
      Draining = []
      Failures = []
      Instruction = ""
      Feedback = ""
      Replacement = None
      CancelledReplacements = []
      ReplacementCancels = Map.empty
      Submissions = []
      UncertainReplacements = []
      SelectedPages = []
      IsLargeDocument = false }

/// Pages a regeneration should send: the current explicit selection, or — for >100-page
/// documents when none was supplied — the pages the saved summary covered.
let regenerationPages (isLargeDocument: bool) (selectedPages: int list) (state: State) : int list =
    if not selectedPages.IsEmpty then selectedPages
    elif not isLargeDocument then []
    else
        match state with
        | Shown generated -> generated.PagesCovered
        | _ -> []

/// Pending admission/cancellation belongs to a pair, never to the currently displayed view.
let replacementBusy (model: Model) =
    match model.Project, model.Document with
    | Some project, Some document ->
        Map.containsKey (project, document) model.ReplacementCancels
        || model.Submissions |> List.exists (fun (_, p, d) -> (p, d) = (project, document))
    | _ -> false

/// Whether `SelectedPages` and `IsLargeDocument` can be modified: frozen during confirmation,
/// in-flight generation/replacement, or deletion confirmation so consent always matches what is sent.
let private selectionEditable (model: Model) =
    match model.State with
    | Idle | Failed _ -> true
    | Shown _ ->
        match model.Replacement with
        | None | Some (ReplacementFailed _) -> not (replacementBusy model)
        | _ -> false
    | Confirming _ | Generating _ | Running | ConfirmingDelete _ | Dismissing _ -> false

let private changeCancellation pair delta model =
    let count = (Map.tryFind pair model.ReplacementCancels |> Option.defaultValue 0) + delta
    { model with ReplacementCancels = if count > 0 then Map.add pair count model.ReplacementCancels else Map.remove pair model.ReplacementCancels }

let private updateCore (message: Message) (model: Model) : Model * Effect option =
    let reset model = { model with State = Idle; Progress = None; Watch = model.Watch + 1 }
    let abandon model = reset model, None
    let outstanding (model: Model) project document =
        List.contains (project, document) model.Pending
        || model.Draining |> List.exists (fun (_, p, d) -> (p, d) = (project, document))
    let drainingOf (model: Model) request =
        model.Draining |> List.tryPick (fun (r, p, d) -> if r = request then Some (p, d) else None)
    let removeOne pair pending =
        match List.tryFindIndex ((=) pair) pending with
        | Some index -> List.removeAt index pending
        | None -> pending
    let start project document confirmSend =
        let request = model.Request + 1
        let effect =
            match LexScholar.Domain.SummaryInstruction.normalize model.Instruction with
            | None -> Send (request, project, document, confirmSend, model.SelectedPages)
            | Some instruction -> SendWithInstruction (request, project, document, confirmSend, instruction, model.SelectedPages)
        { model with State = Generating request; Progress = None; Request = request; Claim = request }, Some effect
    match message with
    | SetSelectedPages pages when selectionEditable model ->
        let pages =
            if isNull (box pages) then []
            else
                pages
                |> List.filter (fun p -> p >= 1)
                |> List.distinct
                |> List.sort
                |> List.truncate LexScholar.Domain.PageSelection.maximumPages
        { model with SelectedPages = pages }, None
    | SetSelectedPages _ -> model, None
    | SetLargeDocument isLarge when selectionEditable model ->
        { model with IsLargeDocument = isLarge }, None
    | SetLargeDocument _ -> model, None
    | EditInstruction value when model.State = Idle ->
        let value = if isNull value then "" else value
        if value.Length <= LexScholar.Domain.SummaryInstruction.maximumCharacters then
            { model with Instruction = value }, None
        else model, None
    | Summarize ->
        match model.Project, model.Document, model.State with
        | Some project, Some document, (Idle | Shown _ | Failed _) when model.Available.Configured ->
            start project document false
        | _ -> model, None
    | Stop ->
        match model.Project, model.Document, model.State with
        | Some project, Some document, Running ->
            let abandoned, _ = abandon model
            { abandoned with State = Dismissing Running; Claim = 0; DismissFailed = false; Pending = (project, document) :: model.Pending }, Some (DeleteSummary (project, document))
        | _ -> model, None
    | Delete ->
        match model.State with
        | Shown generated -> { model with State = ConfirmingDelete generated }, None
        | _ -> model, None
    | CancelDelete ->
        match model.State with
        | ConfirmingDelete generated -> { model with State = Shown generated }, None
        | _ -> model, None
    | ConfirmDelete | Close ->
        match model.Project, model.Document, message, model.State with
        | Some project, Some document, ConfirmDelete, ConfirmingDelete generated ->
            let abandoned, _ = abandon model
            { abandoned with State = Dismissing (Shown generated); Claim = 0; DismissFailed = false; Pending = (project, document) :: model.Pending }, Some (DeleteSummary (project, document))
        | Some project, Some document, Close, Failed _ ->
            let abandoned, _ = abandon model
            { abandoned with State = Dismissing model.State; Claim = 0; DismissFailed = false; Pending = (project, document) :: model.Pending }, Some (DeleteSummary (project, document))
        | _ -> model, None
    | Dismiss when (match model.State with Dismissing _ | Shown _ | ConfirmingDelete _ -> true | _ -> false) -> model, None
    | Dismiss ->
        let abandoned, effect = abandon model
        match model.Project, model.Document, model.State with
        | Some project, Some document, Failed _ ->
            { abandoned with State = Dismissing model.State; Claim = 0; DismissFailed = false; Pending = (project, document) :: model.Pending }, Some (DeleteSummary (project, document))
        | Some project, Some document, Generating request ->
            { abandoned with State = Dismissing model.State; Claim = 0; DismissFailed = false; Pending = (project, document) :: model.Pending; Draining = (request, project, document) :: model.Draining }, Some (DeleteSummary (project, document))
        | _ -> { abandoned with Claim = 0 }, effect
    | Dismissed (project, document, succeeded) ->
        let model =
            { model with
                Pending = removeOne (project, document) model.Pending
                Failures = if succeeded || List.contains (project, document) model.Failures then model.Failures else (project, document) :: model.Failures }
        let failed = List.contains (project, document) model.Failures
        match model.State with
        | Dismissing _ when (model.Project, model.Document) = (Some project, Some document) && outstanding model project document -> model, None
        | Dismissing previous when (model.Project, model.Document) = (Some project, Some document) ->
            let model = { model with Failures = model.Failures |> List.filter (fun pair -> pair <> (project, document)) }
            if not failed then { model with State = Idle; DismissFailed = false; Instruction = "" }, None
            else
                match previous with
                | Idle | Running | Generating _ ->
                    let watch = model.Watch + 1
                    { model with State = Idle; DismissFailed = true; Watch = watch }, Some (Fetch (watch, project, document, false))
                | _ -> { model with State = previous; DismissFailed = true }, None
        | _ -> model, None
    | ConfirmSend ->
        match model.Project, model.Document, model.State with
        | Some project, Some document, Confirming _ -> start project document true
        | _ -> model, None
    | CancelSend ->
        match model.State with
        | Confirming _ -> reset model, None
        | _ -> model, None
    | AvailabilityChanged available ->
        { model with Available = available }, None
    | Accepted (request, _, _, _) | Responded (request, Error _) when drainingOf model request |> Option.isSome ->
        let project, document = drainingOf model request |> Option.get
        { model with Draining = model.Draining |> List.filter (fun (r, _, _) -> r <> request); Pending = (project, document) :: model.Pending }, Some (DeleteSummary (project, document))
    | Accepted (request, project, document, remote) when (model.Project, model.Document) = (Some project, Some document) && (model.State = Generating request || (model.State = Idle && model.Claim = request)) ->
        match remote with
        | RemoteFinished generated -> { model with State = Shown generated; Progress = None; Claim = 0; Instruction = "" }, None
        | RemoteFailed failure -> { model with State = Failed failure; Progress = None; Claim = 0; Instruction = "" }, None
        | RemoteRunning progress ->
            let watch = model.Watch + 1
            { model with State = Running; Progress = progress; Watch = watch; Claim = 0; Instruction = "" }, Some (Fetch (watch, project, document, true))
    | Refresh ->
        match model.Project, model.Document, model.State with
        | Some project, Some document, Idle when outstanding model project document ->
            { model with State = Dismissing Idle }, None
        | Some project, Some document, Idle when List.contains (project, document) model.Failures ->
            let watch = model.Watch + 1
            { model with Watch = watch; DismissFailed = true; Failures = model.Failures |> List.filter (fun pair -> pair <> (project, document)) }, Some (Fetch (watch, project, document, false))
        | Some project, Some document, Idle ->
            let watch = model.Watch + 1
            { model with Watch = watch }, Some (Fetch (watch, project, document, false))
        | _ -> model, None
    | Polled (watch, remote) when watch = model.Watch && (model.State = Idle || model.State = Running) ->
        match remote, model.Project, model.Document with
        | Some (RemoteRunning progress), Some project, Some document -> { model with State = Running; Progress = progress; Instruction = "" }, Some (Fetch (watch, project, document, true))
        | Some (RemoteFinished generated), _, _ -> { model with State = Shown generated; Progress = None; Instruction = "" }, None
        | Some (RemoteFailed failure), _, _ -> { model with State = Failed failure; Progress = None }, None
        | _ -> { model with State = Idle; Progress = None }, None
    | Polled _ -> model, None
    | Accepted _ -> model, None
    | Responded (request, result) when model.State = Generating request ->
        match result with
        | Ok generated -> { model with State = Shown generated; Progress = None }, None
        | Error (ConfirmationRequired target) -> { model with State = Confirming target; Progress = None }, None
        | Error failure -> { model with State = Failed failure; Progress = None }, None
    | ReaderChanged (project, document) when (project, document) <> (model.Project, model.Document) ->
        let abandoned, effect = abandon model
        { abandoned with Project = project; Document = document; DismissFailed = false; Instruction = ""; SelectedPages = []; IsLargeDocument = false }, effect
    | _ -> model, None

/// Replacement jobs never enter the legacy destructive dismissal lifecycle.
let update message model =
    let uncertain model =
        match model.Project, model.Document with
        | Some project, Some document -> List.contains (project, document) model.UncertainReplacements
        | _ -> false
    let submission model =
        model.Submissions |> List.tryPick (fun (request, project, document) ->
            if (model.Project, model.Document) = (Some project, Some document) then Some request else None)
    let editable model =
        match model.State, model.Replacement with
        | Shown _, (None | Some Reconciling | Some (ReplacementFailed _)) -> true
        | _ -> false
    let observe model remote =
        match remote, model.Project, model.Document with
        | Some (RemoteRunning progress), Some project, Some document ->
            { model with Replacement = Some (if uncertain model then CancellationFailed else Replacing); Progress = progress; Feedback = "" },
            Some (FetchReplacement (model.Watch, project, document, true))
        | Some (RemoteFinished generated), _, _ ->
            let feedback = if model.State = Shown generated then model.Feedback else ""
            { model with State = Shown generated; Replacement = (if uncertain model then Some CancellationFailed else None); Progress = None; Feedback = feedback }, None
        | Some (RemoteFailed failure), _, _ ->
            { model with Replacement = Some (if uncertain model then CancellationFailed else ReplacementFailed failure); Progress = None }, None
        | _ -> { model with Replacement = (if uncertain model then Some CancellationFailed else None); Progress = None }, None
    let startReplacement confirmSend model =
        match model.Project, model.Document with
        | Some project, Some document ->
            let request = model.Request + 1
            { model with Replacement = Some (Submitting request); Request = request; Watch = model.Watch + 1; Submissions = (request, project, document) :: model.Submissions },
            Some (RegenerateSummary (request, project, document, model.Feedback, confirmSend, regenerationPages model.IsLargeDocument model.SelectedPages model.State))
        | _ -> model, None
    match message with
    | EditFeedback value when editable model ->
        let value = if isNull value then "" else value
        if value.Length <= LexScholar.Domain.SummaryInstruction.maximumCharacters then { model with Feedback = value }, None
        else model, None
    | Regenerate target when model.Available.Configured && not (uncertain model) && not (replacementBusy model) && (match model.State, model.Replacement with Shown _, (None | Some (ReplacementFailed _)) -> true | _ -> false) ->
        match target with
        | Some info when not model.Available.IsLocal ->
            { model with Replacement = Some (AwaitingConsent info) }, None
        | _ ->
            startReplacement false model
    | ConfirmSend when (match model.Replacement with Some (AwaitingConsent _) -> true | _ -> false) ->
        startReplacement true model
    | CancelSend when (match model.Replacement with Some (AwaitingConsent _) -> true | _ -> false) ->
        { model with Replacement = None }, None
    | CancelReplacement ->
        match model.Project, model.Document, model.Replacement with
        | Some project, Some document, Some (Submitting _ | Replacing | CancellationFailed) ->
            let cancelled = match model.Replacement with Some (Submitting request) -> request :: model.CancelledReplacements | _ -> model.CancelledReplacements
            let watch = model.Watch + 1
            { changeCancellation (project, document) 1 model with Replacement = Some Cancelling; Watch = watch; CancelledReplacements = cancelled; UncertainReplacements = (project, document) :: model.UncertainReplacements },
            Some (CancelRegeneration (watch, project, document))
        | _ -> model, None
    | ReplacementAnswered (request, project, document, _) when List.contains request model.CancelledReplacements ->
        { changeCancellation (project, document) 1 model with CancelledReplacements = List.filter ((<>) request) model.CancelledReplacements; Submissions = model.Submissions |> List.filter (fun (r, _, _) -> r <> request) },
        Some (CancelRegeneration (model.Watch, project, document))
    | ReplacementAnswered (request, project, document, result) when List.contains (request, project, document) model.Submissions ->
        let updated = { model with Submissions = model.Submissions |> List.filter (fun (r, _, _) -> r <> request) }
        let active = (model.Project, model.Document) = (Some project, Some document)
        match result with
        | Error RequestFailed ->
            let watch = if active then model.Watch + 1 else model.Watch
            { changeCancellation (project, document) 1 updated with Watch = watch; Replacement = (if active then Some Cancelling else updated.Replacement); UncertainReplacements = (project, document) :: updated.UncertainReplacements },
            Some (CancelRegeneration (watch, project, document))
        | _ when not active -> updated, None
        | _ ->
            let updated = { updated with Watch = updated.Watch + 1 }
            match updated.State, result with
            | Shown _, Ok remote -> observe updated (Some remote)
            | Shown _, Error (ConfirmationRequired target) -> { updated with Replacement = Some (AwaitingConsent target) }, None
            | Shown _, Error failure -> { updated with Replacement = Some (ReplacementFailed failure) }, None
            | _ -> { updated with Replacement = None }, Some (Fetch (updated.Watch, project, document, false))
    | ReplacementPolled (watch, remote) when watch = model.Watch && (submission model).IsNone && (match model.State, model.Replacement with Shown _, (None | Some Replacing | Some Reconciling | Some CancellationFailed) -> true | _ -> false) -> observe model remote
    | ReplacementCancelled (watch, project, document, succeeded) ->
        let model =
            { changeCancellation (project, document) -1 model with
                UncertainReplacements = if succeeded then model.UncertainReplacements |> List.filter ((<>) (project, document)) else (project, document) :: model.UncertainReplacements }
        if (model.Project, model.Document) <> (Some project, Some document) then model, None
        elif watch <> model.Watch && model.Replacement <> Some CancellationFailed && model.Replacement <> Some Cancelling then model, None
        elif succeeded && replacementBusy model then model, None
        elif succeeded then
            let watch = model.Watch + 1
            let effect = match model.State with Shown _ -> FetchReplacement (watch, project, document, false) | _ -> Fetch (watch, project, document, false)
            { model with Replacement = Some Reconciling; Watch = watch }, Some effect
        else
            let effect = match model.State with Shown _ -> FetchReplacement (model.Watch, project, document, false) | _ -> Fetch (model.Watch, project, document, false)
            { model with Replacement = Some CancellationFailed }, Some effect
    | ReplacementAnswered _ | ReplacementPolled _ -> model, None
    | Delete when (match model.Replacement with Some (ReplacementFailed _) -> true | _ -> false) ->
        updateCore Delete { model with Replacement = None }
    | Delete | Summarize | Dismiss | Close | Stop when model.Replacement.IsSome -> model, None
    | ReaderChanged (project, document) when (project, document) <> (model.Project, model.Document) ->
        updateCore message { model with Replacement = None; Feedback = "" }
    | _ ->
        let changed, effect = updateCore message model
        match message, changed.State, effect, changed.Project, changed.Document with
        | (Polled _ | Accepted _), Shown _, None, Some project, Some document when changed <> model ->
            match submission changed with
            | Some request -> { changed with Replacement = Some (Submitting request) }, None
            | None ->
                let replacement = if uncertain changed then Some CancellationFailed else Some Reconciling
                { changed with Replacement = replacement }, Some (FetchReplacement (changed.Watch, project, document, false))
        | _ -> changed, effect

/// Follows the active project and opened document, fetching the summary job on change.
let followOpened (library: Library.Model) (model: Model) : Model * Effect list =
    let moved, cancel = update (ReaderChanged (library.Project, library.Opened)) model
    let refreshed, fetch = if moved = model then moved, None else update Refresh moved
    refreshed, List.choose id [ cancel; fetch ]

/// Whether a failure means the provider configuration changed or disappeared and should be reloaded.
let reloadsProvider (failure: Failure) : bool =
    match failure with
    | NotConfigured | ProviderChanged -> true
    | _ -> false

/// Whether the failure is answered by offering the summary provider setup control.
let offersSetup (failure: Failure) : bool =
    match failure with
    | NotConfigured | ProviderChanged -> true
    | _ -> false
