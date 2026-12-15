/// Pure Elmish state machine for the project notebook (F010 T005): note CRUD
/// drafts, a citation builder, inline delete confirmation, and stale-response
/// discarding across rapid project switches. Effects are data only — this
/// module performs no HTTP or JS interop, so `NotebookView.fs`/`App.fs` own
/// the impure seam (T006/T007).
module LexScholar.Client.Notebook

open System
open System.Globalization
open LexScholar.Domain

/// A document of the active project that a new citation may reference,
/// supplied by `App.fs` (the view seam) via `SetProjectDocuments`.
type CitationDocument =
    { DocumentId: Guid
      FileName: string
      PageCount: int }

[<RequireQualifiedAccess>]
type Mode =
    | Reading
    | Creating
    | Editing

/// The create/edit draft. `Citations` keeps the resolved snapshot (file name,
/// status, content URL) of historical citations so editing a note that cites
/// a removed or deleted PDF preserves them until the server re-resolves them;
/// the builder fields collect one new citation at a time.
type Draft =
    { Title: string
      Body: string
      Citations: ResolvedNoteCitation list
      BuilderDocumentId: Guid option
      BuilderPageText: string
      BuilderLabel: string option }

let emptyDraft : Draft =
    { Title = ""
      Body = ""
      Citations = []
      BuilderDocumentId = None
      BuilderPageText = ""
      BuilderLabel = None }

[<RequireQualifiedAccess>]
type Problem =
    | InvalidNote of NoteValidationError
    | ProjectNotFound
    | NoteNotFound
    | Transport

type Model =
    { ProjectId: Guid option
      ViewerOpen: bool
      Notes: ProjectNote list
      SelectedNoteId: Guid option
      EditingNoteId: Guid option
      Mode: Mode
      Draft: Draft
      /// Project documents a new citation may reference (from the App seam).
      ProjectDocuments: CitationDocument list
      /// Latest request number; completions carrying an older number are stale.
      Request: int
      /// A notes load is in flight. Draft editing and saving are not blocked
      /// by a load (a save bumps `Request`, invalidating the pending load);
      /// only mutations (`Busy`) guard draft actions.
      Loading: bool
      /// A create/update/delete mutation is in flight.
      Busy: bool
      Error: Problem option
      BuilderError: Problem option
      /// Note id awaiting inline delete confirmation, if any.
      ConfirmingDelete: Guid option }

[<RequireQualifiedAccess>]
type Message =
    | SetViewerOpen of bool
    | ActiveProjectChanged of Guid option
    | Refresh
    | NotesLoaded of request: int * projectId: Guid * Result<ProjectNote list, Problem>
    | SetProjectDocuments of CitationDocument list
    | SelectNote of Guid
    | StartCreate
    | StartEdit of Guid
    | CancelDraft
    | EditTitle of string
    | EditBody of string
    | EditBuilderDocument of Guid option
    | EditBuilderPage of string
    | EditBuilderLabel of string
    | AddBuilderCitation
    | RemoveDraftCitation of documentId: Guid * pageNumber: int
    | SaveDraft
    | NoteSaved of request: int * Result<ProjectNote, Problem>
    | RequestDelete of Guid
    | CancelDelete
    | ConfirmDelete
    | NoteDeleted of request: int * Result<Guid, Problem>
    | ClearError

[<RequireQualifiedAccess>]
type Effect =
    | LoadNotes of request: int * projectId: Guid
    | CreateNote of request: int * projectId: Guid * input: ValidatedNoteInput
    | UpdateNote of request: int * projectId: Guid * noteId: Guid * input: ValidatedNoteInput
    | DeleteNote of request: int * projectId: Guid * noteId: Guid

let initial : Model =
    { ProjectId = None
      ViewerOpen = false
      Notes = []
      SelectedNoteId = None
      EditingNoteId = None
      Mode = Mode.Reading
      Draft = emptyDraft
      ProjectDocuments = []
      Request = 0
      Loading = false
      Busy = false
      Error = None
      BuilderError = None
      ConfirmingDelete = None }

let problemOfCode (code: string option) (reason: string option) : Problem =
    match code with
    | Some "invalid_note" ->
        let invalid =
            match reason with
            | Some "missing_title" -> NoteValidationError.MissingTitle
            | Some "title_too_long" -> NoteValidationError.TitleTooLong
            | Some "body_too_long" -> NoteValidationError.BodyTooLong
            | Some "too_many_citations" -> NoteValidationError.TooManyCitations
            | Some "duplicate_citation" -> NoteValidationError.DuplicateCitation
            | Some "invalid_citation_document" -> NoteValidationError.InvalidCitationDocument
            | Some "invalid_citation_page" -> NoteValidationError.InvalidCitationPage
            | Some "citation_label_too_long" -> NoteValidationError.CitationLabelTooLong
            | Some "citation_document_not_in_project" -> NoteValidationError.CitationDocumentNotInProject
            | Some "citation_page_out_of_range" -> NoteValidationError.CitationPageOutOfRange
            | Some "request_too_large" -> NoteValidationError.RequestTooLarge
            | _ -> NoteValidationError.InvalidRequest
        Problem.InvalidNote invalid
    | Some "project_not_found" -> Problem.ProjectNotFound
    | Some "note_not_found" -> Problem.NoteNotFound
    | _ -> Problem.Transport

let selectedNote (model: Model) : ProjectNote option =
    model.SelectedNoteId
    |> Option.bind (fun id -> model.Notes |> List.tryFind (fun n -> n.Id = id))

let private clearDraftState (model: Model) : Model =
    { model with
        Mode = Mode.Reading
        EditingNoteId = None
        Draft = emptyDraft
        Error = None
        BuilderError = None }

let private toCitationInput (citation: ResolvedNoteCitation) : CitationInput =
    { DocumentId = citation.DocumentId
      PageNumber = citation.PageNumber
      Label = citation.Label }

/// Applies a freshly loaded note list: the selected note (and an edit in
/// progress on it) survives a refresh, with citation statuses taken from the
/// new list; a selection that disappeared is cleared cleanly.
let private applyLoadedNotes (notes: ProjectNote list) (model: Model) : Model =
    let exists id = notes |> List.exists (fun n -> n.Id = id)
    let selectedStillThere =
        model.SelectedNoteId |> Option.exists exists
    let editingStillThere =
        model.EditingNoteId |> Option.exists exists
    let refreshedDraft =
        match model.Mode, model.EditingNoteId with
        | Mode.Editing, Some editingId ->
            match notes |> List.tryFind (fun n -> n.Id = editingId) with
            | Some refreshed ->
                let byPair =
                    refreshed.Citations
                    |> List.map (fun c -> (c.DocumentId, c.PageNumber), c)
                    |> Map.ofList
                { model.Draft with
                    Citations =
                        model.Draft.Citations
                        |> List.map (fun c ->
                            match Map.tryFind (c.DocumentId, c.PageNumber) byPair with
                            | Some fresh -> fresh
                            | None -> c) }
            | None -> model.Draft
        | _ -> model.Draft
    let baseModel =
        { model with
            Notes = notes
            Loading = false
            Busy = false
            Error = None
            Draft = refreshedDraft
            SelectedNoteId = if selectedStillThere then model.SelectedNoteId else None
            EditingNoteId = if editingStillThere then model.EditingNoteId else None
            ConfirmingDelete =
                model.ConfirmingDelete |> Option.filter exists }
    if model.Mode = Mode.Editing && not editingStillThere && model.EditingNoteId.IsSome then
        clearDraftState baseModel
    else
        baseModel

let private tryParseBuilderPage (pageText: string) : int option =
    let trimmed = if isNull pageText then "" else pageText.Trim()
    match Int32.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture) with
    | true, page when page >= 1 -> Some page
    | _ -> None

let private builderProblem (problem: Problem) (model: Model) : Model * Effect option =
    { model with BuilderError = Some problem }, None

let private addBuilderCitation (model: Model) : Model * Effect option =
    if model.Busy then
        model, None
    else
        match model.Draft.BuilderDocumentId with
        | Some documentId when documentId <> Guid.Empty ->
            match tryParseBuilderPage model.Draft.BuilderPageText with
            | None ->
                builderProblem (Problem.InvalidNote NoteValidationError.InvalidCitationPage) model
            | Some page ->
                let knownDocument =
                    model.ProjectDocuments |> List.tryFind (fun d -> d.DocumentId = documentId)
                if model.ProjectDocuments.Length > 0 && knownDocument.IsNone then
                    builderProblem (Problem.InvalidNote NoteValidationError.CitationDocumentNotInProject) model
                elif knownDocument.IsSome && page > knownDocument.Value.PageCount then
                    builderProblem (Problem.InvalidNote NoteValidationError.CitationPageOutOfRange) model
                else
                    let candidate: CitationInput =
                        { DocumentId = documentId
                          PageNumber = page
                          Label = model.Draft.BuilderLabel }
                    match LexScholar.Domain.Notebook.validateCitations [ candidate ] with
                    | Error err -> builderProblem (Problem.InvalidNote err) model
                    | Ok [ normalized ] ->
                        if model.Draft.Citations |> List.exists (fun c -> c.DocumentId = documentId && c.PageNumber = page) then
                            builderProblem (Problem.InvalidNote NoteValidationError.DuplicateCitation) model
                        elif model.Draft.Citations.Length >= LexScholar.Domain.Notebook.maximumCitations then
                            builderProblem (Problem.InvalidNote NoteValidationError.TooManyCitations) model
                        else
                            let citation: ResolvedNoteCitation =
                                { DocumentId = documentId
                                  DocumentFileName = knownDocument |> Option.map _.FileName |> Option.defaultValue ""
                                  PageNumber = normalized.PageNumber
                                  Label = normalized.Label
                                  Status = CitationStatus.Available
                                  ContentUrl =
                                    LexScholar.Domain.Notebook.contentUrl CitationStatus.Available documentId normalized.PageNumber }
                            { model with
                                Draft =
                                    { model.Draft with
                                        Citations = model.Draft.Citations @ [ citation ]
                                        BuilderPageText = ""
                                        BuilderLabel = None }
                                BuilderError = None },
                            None
                    | Ok _ ->
                        builderProblem (Problem.InvalidNote NoteValidationError.InvalidRequest) model
        | _ ->
            builderProblem (Problem.InvalidNote NoteValidationError.InvalidCitationDocument) model

let private startLoad (model: Model) : Model * Effect option =
    match model.ProjectId with
    | None -> model, None
    | Some projectId ->
        let req = model.Request + 1
        { model with Request = req; Loading = true; Error = None },
        Some (Effect.LoadNotes (req, projectId))

let update (message: Message) (model: Model) : Model * Effect option =
    match message with
    | Message.SetViewerOpen openViewer ->
        { model with ViewerOpen = openViewer }, None

    | Message.ActiveProjectChanged projectId ->
        if projectId = model.ProjectId then
            model, None
        else
            let req = model.Request + 1
            let cleared =
                { initial with
                    ViewerOpen = model.ViewerOpen
                    ProjectId = projectId
                    ProjectDocuments = []
                    Request = req
                    Loading = projectId.IsSome }
            match projectId with
            | None -> cleared, None
            | Some pid -> cleared, Some (Effect.LoadNotes (req, pid))

    | Message.Refresh ->
        if model.Busy || model.Loading then
            model, None
        else
            startLoad model

    | Message.NotesLoaded (req, projectId, result) when req = model.Request && model.ProjectId = Some projectId ->
        match result with
        | Ok notes -> applyLoadedNotes notes model, None
        | Error problem -> { model with Loading = false; Busy = false; Error = Some problem }, None
    | Message.NotesLoaded _ ->
        model, None

    | Message.SetProjectDocuments documents ->
        { model with ProjectDocuments = documents }, None

    | Message.SelectNote noteId when not model.Busy && model.Mode = Mode.Reading ->
        if model.Notes |> List.exists (fun n -> n.Id = noteId) then
            { model with
                SelectedNoteId = Some noteId
                Draft = emptyDraft
                Error = None
                BuilderError = None
                ConfirmingDelete = None },
            None
        else
            model, None
    | Message.SelectNote _ ->
        model, None

    | Message.StartCreate when not model.Busy && model.ProjectId.IsSome ->
        { model with
            Mode = Mode.Creating
            EditingNoteId = None
            Draft = emptyDraft
            Error = None
            BuilderError = None
            ConfirmingDelete = None },
        None
    | Message.StartCreate ->
        model, None

    | Message.StartEdit noteId when not model.Busy ->
        match model.Notes |> List.tryFind (fun n -> n.Id = noteId) with
        | None -> model, None
        | Some note ->
            { model with
                Mode = Mode.Editing
                EditingNoteId = Some noteId
                SelectedNoteId = Some noteId
                Draft =
                    { emptyDraft with
                        Title = note.Title
                        Body = note.Body
                        Citations = note.Citations }
                Error = None
                BuilderError = None
                ConfirmingDelete = None },
            None
    | Message.StartEdit _ ->
        model, None

    | Message.CancelDraft when not model.Busy ->
        clearDraftState model, None
    | Message.CancelDraft ->
        model, None

    | Message.EditTitle value when not model.Busy ->
        { model with Draft = { model.Draft with Title = if isNull value then "" else value }; Error = None }, None
    | Message.EditTitle _ ->
        model, None

    | Message.EditBody value when not model.Busy ->
        { model with Draft = { model.Draft with Body = if isNull value then "" else value }; Error = None }, None
    | Message.EditBody _ ->
        model, None

    | Message.EditBuilderDocument documentId when not model.Busy ->
        { model with Draft = { model.Draft with BuilderDocumentId = documentId }; BuilderError = None }, None
    | Message.EditBuilderDocument _ ->
        model, None

    | Message.EditBuilderPage value when not model.Busy ->
        { model with Draft = { model.Draft with BuilderPageText = if isNull value then "" else value }; BuilderError = None }, None
    | Message.EditBuilderPage _ ->
        model, None

    | Message.EditBuilderLabel value when not model.Busy ->
        let label =
            if isNull value || value.Trim().Length = 0 then None else Some value
        { model with Draft = { model.Draft with BuilderLabel = label }; BuilderError = None }, None
    | Message.EditBuilderLabel _ ->
        model, None

    | Message.AddBuilderCitation ->
        addBuilderCitation model

    | Message.RemoveDraftCitation (documentId, pageNumber) when not model.Busy ->
        { model with
            Draft =
                { model.Draft with
                    Citations =
                        model.Draft.Citations
                        |> List.filter (fun c -> not (c.DocumentId = documentId && c.PageNumber = pageNumber)) }
            BuilderError = None
            Error = None },
        None
    | Message.RemoveDraftCitation _ ->
        model, None

    | Message.SaveDraft when not model.Busy && model.ProjectId.IsSome ->
        let citations = model.Draft.Citations |> List.map toCitationInput
        match LexScholar.Domain.Notebook.validateInput model.Draft.Title model.Draft.Body citations with
        | Error err ->
            // Client-side validation failure: the draft is preserved untouched.
            { model with Error = Some (Problem.InvalidNote err) }, None
        | Ok input ->
            let req = model.Request + 1
            let saving = { model with Request = req; Loading = false; Busy = true; Error = None }
            match model.Mode, model.EditingNoteId with
            | Mode.Editing, Some noteId ->
                saving, Some (Effect.UpdateNote (req, model.ProjectId.Value, noteId, input))
            | Mode.Creating, _ ->
                saving, Some (Effect.CreateNote (req, model.ProjectId.Value, input))
            | _ ->
                model, None
    | Message.SaveDraft ->
        model, None

    | Message.NoteSaved (req, result) when req = model.Request ->
        match result with
        | Ok saved when model.ProjectId = Some saved.ProjectId ->
            let notes = saved :: (model.Notes |> List.filter (fun n -> n.Id <> saved.Id))
            let updated = clearDraftState { model with Notes = notes }
            { updated with Busy = false; SelectedNoteId = Some saved.Id }, None
        | Ok _ ->
            { model with Busy = false; Error = Some Problem.Transport }, None
        | Error problem ->
            // Server-side rejection: mode and draft are preserved for correction.
            { model with Busy = false; Error = Some problem }, None
    | Message.NoteSaved _ ->
        model, None

    | Message.RequestDelete noteId when not model.Busy ->
        if model.Notes |> List.exists (fun n -> n.Id = noteId) then
            { model with ConfirmingDelete = Some noteId; Error = None }, None
        else
            model, None
    | Message.RequestDelete _ ->
        model, None

    | Message.CancelDelete ->
        { model with ConfirmingDelete = None }, None

    | Message.ConfirmDelete when not model.Busy && model.ConfirmingDelete.IsSome && model.ProjectId.IsSome ->
        let noteId = model.ConfirmingDelete.Value
        if model.Notes |> List.exists (fun n -> n.Id = noteId) then
            let req = model.Request + 1
            { model with Request = req; Loading = false; Busy = true; Error = None },
            Some (Effect.DeleteNote (req, model.ProjectId.Value, noteId))
        else
            model, None
    | Message.ConfirmDelete ->
        model, None

    | Message.NoteDeleted (req, result) when req = model.Request ->
        match result with
        | Ok noteId ->
            let notes = model.Notes |> List.filter (fun n -> n.Id <> noteId)
            let removedSelection = model.SelectedNoteId = Some noteId
            let removedEditing = model.EditingNoteId = Some noteId
            let baseModel =
                { model with
                    Notes = notes
                    Busy = false
                    Error = None
                    SelectedNoteId = if removedSelection then None else model.SelectedNoteId
                    ConfirmingDelete = if model.ConfirmingDelete = Some noteId then None else model.ConfirmingDelete }
            if removedEditing then
                clearDraftState baseModel, None
            else
                baseModel, None
        | Error problem ->
            { model with Busy = false; Error = Some problem; ConfirmingDelete = None }, None
    | Message.NoteDeleted _ ->
        model, None

    | Message.ClearError ->
        { model with Error = None; BuilderError = None }, None
