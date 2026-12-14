/// Fast Elmish state tests for F010 project notebook client state and Brazilian Portuguese texts (T005).
module LexScholar.Browser.Tests.NotebookStateTests

open System
open Xunit
open LexScholar.Client
open LexScholar.Client.Notebook
open LexScholar.Domain

let private created = DateTimeOffset(2026, 12, 9, 18, 0, 0, TimeSpan.Zero)
let private updated = DateTimeOffset(2026, 12, 9, 19, 0, 0, TimeSpan.Zero)

let private citation (docId: Guid) (page: int) (status: CitationStatus) : ResolvedNoteCitation =
    { DocumentId = docId
      DocumentFileName = "artigo.pdf"
      PageNumber = page
      Label = None
      Status = status
      ContentUrl = LexScholar.Domain.Notebook.contentUrl status docId page }

let private note (projectId: Guid) (id: Guid) (title: string) (citations: ResolvedNoteCitation list) : ProjectNote =
    { Id = id
      ProjectId = projectId
      Title = title
      Body = "Texto da nota."
      Citations = citations
      CreatedUtc = created
      UpdatedUtc = updated }

let private loadProject (projectId: Guid) (notes: ProjectNote list) : Model * Effect option * int =
    let model, eff = update (Message.ActiveProjectChanged (Some projectId)) initial
    let req =
        match eff with
        | Some (Effect.LoadNotes (r, pid)) when pid = projectId -> r
        | other -> failwith $"expected LoadNotes for project, got {other}"
    let loaded, _ = update (Message.NotesLoaded (req, projectId, Ok notes)) model
    loaded, (update (Message.ActiveProjectChanged (Some projectId)) initial |> snd), req

let private withDocs (docs: CitationDocument list) (model: Model) : Model =
    update (Message.SetProjectDocuments docs) model |> fst

[<Fact; Trait("Task", "T005")>]
let ``create lifecycle validates, emits one CreateNote effect, and selects the saved note`` () =
    let projectId = Guid.NewGuid()
    let docId = Guid.NewGuid()
    let model, _ = update (Message.ActiveProjectChanged (Some projectId)) initial
    let model = withDocs [ { DocumentId = docId; FileName = "artigo.pdf"; PageCount = 12 } ] model

    let creating, effCreate = update Message.StartCreate model
    Assert.Equal(None, effCreate)
    Assert.Equal(Mode.Creating, creating.Mode)

    let draft1, _ = update (Message.EditTitle "  Revisão metodológica  ") creating
    let draft2, _ = update (Message.EditBody "## Hipótese\nTexto.") draft1
    let draft3, _ = update (Message.EditBuilderDocument (Some docId)) draft2
    let draft4, _ = update (Message.EditBuilderPage "4") draft3
    let draft5, _ = update (Message.EditBuilderLabel "Definição principal") draft4
    let withCitation, addEff = update Message.AddBuilderCitation draft5
    Assert.Equal(None, addEff)
    Assert.Equal(None, withCitation.BuilderError)
    Assert.Equal("", withCitation.Draft.BuilderPageText)
    Assert.Equal(None, withCitation.Draft.BuilderLabel)
    Assert.Equal(Some docId, withCitation.Draft.BuilderDocumentId)
    Assert.Equal(1, withCitation.Draft.Citations.Length)
    Assert.Equal(CitationStatus.Available, withCitation.Draft.Citations.Head.Status)

    let saving, saveEff = update Message.SaveDraft withCitation
    Assert.True(saving.Busy)
    Assert.Equal(None, saving.Error)
    match saveEff with
    | Some (Effect.CreateNote (req, pid, input)) ->
        Assert.Equal(projectId, pid)
        Assert.Equal(req, saving.Request)
        Assert.Equal("Revisão metodológica", input.Title)
        Assert.Equal<CitationInput list>([ { DocumentId = docId; PageNumber = 4; Label = Some "Definição principal" } ], input.Citations)
    | other -> failwith $"expected CreateNote, got {other}"

    // Busy guard: a second submit while saving emits no further effect.
    let stillSaving, secondEff = update Message.SaveDraft saving
    Assert.Equal(None, secondEff)
    Assert.True(stillSaving.Busy)

    let savedId = Guid.NewGuid()
    let saved = note projectId savedId "Revisão metodológica" withCitation.Draft.Citations
    let afterSave, effAfter =
        update (Message.NoteSaved (saving.Request, Ok saved)) stillSaving
    Assert.Equal(None, effAfter)
    Assert.False(afterSave.Busy)
    Assert.Equal(Mode.Reading, afterSave.Mode)
    Assert.Equal(Some savedId, afterSave.SelectedNoteId)
    Assert.Equal<Guid list>([ savedId ], afterSave.Notes |> List.map _.Id)
    Assert.Equal("", afterSave.Draft.Title)
    Assert.True(afterSave.Draft.Citations.IsEmpty)

[<Fact; Trait("Task", "T005")>]
let ``edit lifecycle cancels without touching the note and saves with an UpdateNote effect`` () =
    let projectId = Guid.NewGuid()
    let docId = Guid.NewGuid()
    let noteId = Guid.NewGuid()
    let original = note projectId noteId "Nota original" [ citation docId 2 CitationStatus.Available ]
    let loaded, _, _ = loadProject projectId [ original ]

    let editing, _ = update (Message.StartEdit noteId) loaded
    Assert.Equal(Mode.Editing, editing.Mode)
    Assert.Equal(Some noteId, editing.EditingNoteId)
    Assert.Equal("Nota original", editing.Draft.Title)
    Assert.Equal(1, editing.Draft.Citations.Length)

    let changed, _ = update (Message.EditBody "Texto alterado, mas cancelado.") editing
    let cancelled, cancelEff = update Message.CancelDraft changed
    Assert.Equal(None, cancelEff)
    Assert.Equal(Mode.Reading, cancelled.Mode)
    Assert.Equal("", cancelled.Draft.Body)
    Assert.Equal("Texto da nota.", cancelled.Notes.Head.Body)

    let reediting, _ = update (Message.StartEdit noteId) cancelled
    let retitled, _ = update (Message.EditTitle "Nota revisada") reediting
    let removing, _ = update (Message.RemoveDraftCitation (docId, 2)) retitled
    Assert.True(removing.Draft.Citations.IsEmpty)
    let saving, saveEff = update Message.SaveDraft removing
    match saveEff with
    | Some (Effect.UpdateNote (_, pid, nid, input)) ->
        Assert.Equal(projectId, pid)
        Assert.Equal(noteId, nid)
        Assert.Equal("Nota revisada", input.Title)
        Assert.True(input.Citations.IsEmpty)
    | other -> failwith $"expected UpdateNote, got {other}"

    let serverVersion = { original with Title = "Nota revisada"; Citations = []; UpdatedUtc = updated.AddHours(1.0) }
    let afterSave, _ = update (Message.NoteSaved (saving.Request, Ok serverVersion)) saving
    Assert.Equal(Mode.Reading, afterSave.Mode)
    Assert.Equal(created, afterSave.Notes.Head.CreatedUtc)
    Assert.Equal(updated.AddHours(1.0), afterSave.Notes.Head.UpdatedUtc)
    Assert.Equal(Some noteId, afterSave.SelectedNoteId)

[<Fact; Trait("Task", "T005")>]
let ``save validation and server errors preserve the draft`` () =
    let projectId = Guid.NewGuid()
    let model, _ = update (Message.ActiveProjectChanged (Some projectId)) initial
    let creating, _ = update Message.StartCreate model
    let blank, _ = update (Message.EditBody "Rascunho importante") creating

    let rejected, eff = update Message.SaveDraft blank
    Assert.Equal(None, eff)
    Assert.Equal(Mode.Creating, rejected.Mode)
    Assert.Equal("Rascunho importante", rejected.Draft.Body)
    Assert.Equal(Some (Problem.InvalidNote NoteValidationError.MissingTitle), rejected.Error)
    Assert.False(rejected.Busy)

    let longTitle, _ = update (Message.EditTitle (String('a', 201))) rejected
    // Editing the title clears the previous save error.
    Assert.Equal(None, longTitle.Error)
    let tooLong, eff2 = update Message.SaveDraft longTitle
    Assert.Equal(None, eff2)
    Assert.Equal(Some (Problem.InvalidNote NoteValidationError.TitleTooLong), tooLong.Error)
    Assert.Equal(201, tooLong.Draft.Title.Length)

    // A valid save rejected by the server keeps mode and draft intact.
    let titled, _ = update (Message.EditTitle "Título válido") tooLong
    let saving, saveEff = update Message.SaveDraft titled
    Assert.True(saveEff.IsSome)
    let failed, failEff =
        update
            (Message.NoteSaved (saving.Request, Error (Problem.InvalidNote NoteValidationError.CitationPageOutOfRange)))
            saving
    Assert.Equal(None, failEff)
    Assert.False(failed.Busy)
    Assert.Equal(Mode.Creating, failed.Mode)
    Assert.Equal("Título válido", failed.Draft.Title)
    Assert.Equal("Rascunho importante", failed.Draft.Body)
    Assert.Equal(Some (Problem.InvalidNote NoteValidationError.CitationPageOutOfRange), failed.Error)

[<Fact; Trait("Task", "T005")>]
let ``citation builder rejects invalid page, out-of-range, foreign document, duplicate, long label and overflow`` () =
    let projectId = Guid.NewGuid()
    let docId = Guid.NewGuid()
    let foreignDocId = Guid.NewGuid()
    let model, _ = update (Message.ActiveProjectChanged (Some projectId)) initial
    let model = withDocs [ { DocumentId = docId; FileName = "artigo.pdf"; PageCount = 12 } ] model
    let creating, _ = update Message.StartCreate model
    let titled, _ = update (Message.EditTitle "Nota com citações") creating

    let tryAdd (doc: Guid option) (page: string) (label: string) (m: Model) =
        m
        |> update (Message.EditBuilderDocument doc) |> fst
        |> update (Message.EditBuilderPage page) |> fst
        |> update (Message.EditBuilderLabel label) |> fst
        |> update Message.AddBuilderCitation

    // No document selected.
    let noDoc, eff = tryAdd None "1" "" titled
    Assert.Equal(None, eff)
    Assert.Equal(Some (Problem.InvalidNote NoteValidationError.InvalidCitationDocument), noDoc.BuilderError)
    Assert.Equal("1", noDoc.Draft.BuilderPageText)

    // Non-numeric and non-positive pages.
    for badPage in [ "abc"; "0"; "-2"; "2.5"; "" ] do
        let result, _ = tryAdd (Some docId) badPage "" titled
        Assert.Equal(Some (Problem.InvalidNote NoteValidationError.InvalidCitationPage), result.BuilderError)
        Assert.Equal(badPage, result.Draft.BuilderPageText)
        Assert.True(result.Draft.Citations.IsEmpty)

    // Page beyond the document's verified page count.
    let outOfRange, _ = tryAdd (Some docId) "13" "" titled
    Assert.Equal(Some (Problem.InvalidNote NoteValidationError.CitationPageOutOfRange), outOfRange.BuilderError)
    Assert.Equal("13", outOfRange.Draft.BuilderPageText)

    // Document not associated with the project.
    let foreign, _ = tryAdd (Some foreignDocId) "1" "" titled
    Assert.Equal(Some (Problem.InvalidNote NoteValidationError.CitationDocumentNotInProject), foreign.BuilderError)

    // Overlong label (valid page, so the label check is reached).
    let longLabel, _ = tryAdd (Some docId) "3" (String('x', 201)) titled
    Assert.Equal(Some (Problem.InvalidNote NoteValidationError.CitationLabelTooLong), longLabel.BuilderError)
    Assert.True(longLabel.Draft.Citations.IsEmpty)

    // One good citation, then the same document/page is a duplicate.
    let added, _ = tryAdd (Some docId) "4" "Definição" titled
    Assert.Equal(None, added.BuilderError)
    Assert.Equal(1, added.Draft.Citations.Length)
    let duplicate, _ = tryAdd (Some docId) "4" "" added
    Assert.Equal(Some (Problem.InvalidNote NoteValidationError.DuplicateCitation), duplicate.BuilderError)
    Assert.Equal(1, duplicate.Draft.Citations.Length)
    Assert.Equal("4", duplicate.Draft.BuilderPageText)

    // 50 citations already in the draft: adding a 51st unique one is rejected.
    let fifty =
        [ for page in 1..50 ->
              { DocumentId = docId
                DocumentFileName = "artigo.pdf"
                PageNumber = page
                Label = None
                Status = CitationStatus.Available
                ContentUrl = LexScholar.Domain.Notebook.contentUrl CitationStatus.Available docId page } ]
    let full = { titled with Draft = { titled.Draft with Citations = fifty } }
    let overflow, _ = tryAdd (Some docId) "51" "" full
    // Page 51 is also out of range for a 12-page document; use a 60-page fixture to isolate the count rule.
    let fullBig = withDocs [ { DocumentId = docId; FileName = "artigo.pdf"; PageCount = 60 } ] full
    let overflow2, _ = tryAdd (Some docId) "51" "" fullBig
    Assert.Equal(Some (Problem.InvalidNote NoteValidationError.TooManyCitations), overflow2.BuilderError)
    Assert.Equal(50, overflow2.Draft.Citations.Length)
    Assert.Equal(50, overflow.Draft.Citations.Length)

[<Fact; Trait("Task", "T005")>]
let ``rapid project switches clear drafts and discard stale async responses`` () =
    let projectA = Guid.NewGuid()
    let projectB = Guid.NewGuid()
    let noteA = Guid.NewGuid()

    let modelA, effA = update (Message.ActiveProjectChanged (Some projectA)) initial
    let reqA =
        match effA with
        | Some (Effect.LoadNotes (r, pid)) when pid = projectA -> r
        | other -> failwith $"expected LoadNotes(A), got {other}"
    let loadedA, _ =
        update (Message.NotesLoaded (reqA, projectA, Ok [ note projectA noteA "Nota A" [] ])) modelA
    let editingA, _ = update (Message.StartEdit noteA) loadedA
    let dirtyA, _ = update (Message.EditBody "Rascunho do projeto A") editingA

    // Switching projects clears notes, selection, draft and busy state, and loads B.
    let modelB, effB = update (Message.ActiveProjectChanged (Some projectB)) dirtyA
    Assert.Equal(Some projectB, modelB.ProjectId)
    Assert.True(modelB.Notes.IsEmpty)
    Assert.Equal(None, modelB.SelectedNoteId)
    Assert.Equal(None, modelB.EditingNoteId)
    Assert.Equal(Mode.Reading, modelB.Mode)
    Assert.Equal("", modelB.Draft.Body)
    Assert.Equal(None, modelB.ConfirmingDelete)
    Assert.False(modelB.Busy)
    let reqB =
        match effB with
        | Some (Effect.LoadNotes (r, pid)) when pid = projectB -> r
        | other -> failwith $"expected LoadNotes(B), got {other}"
    Assert.True(reqB > reqA)

    // Late responses for project A (load and save) are discarded.
    let staleLoad, effStale =
        update (Message.NotesLoaded (reqA, projectA, Ok [ note projectA noteA "Nota A" [] ])) modelB
    Assert.Equal(None, effStale)
    Assert.Equal(Some projectB, staleLoad.ProjectId)
    Assert.True(staleLoad.Notes.IsEmpty)

    let staleSave, _ =
        update (Message.NoteSaved (reqA, Ok (note projectA noteA "Fantasma" []))) modelB
    Assert.True(staleSave.Notes.IsEmpty)
    Assert.Equal(Mode.Reading, staleSave.Mode)

    // The fresh project B response applies.
    let noteB = note projectB (Guid.NewGuid()) "Nota B" []
    let loadedB, _ = update (Message.NotesLoaded (reqB, projectB, Ok [ noteB ])) modelB
    Assert.Equal<Guid list>([ noteB.Id ], loadedB.Notes |> List.map _.Id)

    // Re-selecting the same project is a no-op; clearing the project emits no load.
    let same, sameEff = update (Message.ActiveProjectChanged (Some projectB)) loadedB
    Assert.Equal(None, sameEff)
    Assert.Equal(loadedB.Request, same.Request)
    let cleared, clearedEff = update (Message.ActiveProjectChanged None) loadedB
    Assert.Equal(None, clearedEff)
    Assert.Equal(None, cleared.ProjectId)
    Assert.True(cleared.Notes.IsEmpty)

[<Fact; Trait("Task", "T005")>]
let ``refresh preserves the selected note while citation statuses follow removal and deletion`` () =
    let projectId = Guid.NewGuid()
    let docId = Guid.NewGuid()
    let noteId = Guid.NewGuid()
    let available = note projectId noteId "Nota citada" [ citation docId 7 CitationStatus.Available ]
    let loaded, _, _ = loadProject projectId [ available ]

    let selected, _ = update (Message.SelectNote noteId) loaded
    Assert.Equal(Some noteId, selected.SelectedNoteId)

    // Document removed from the project: citation becomes unassociated but stays linked.
    let unassociated = note projectId noteId "Nota citada" [ citation docId 7 CitationStatus.Unassociated ]
    let refreshing, refreshEff = update Message.Refresh selected
    Assert.True(refreshing.Loading)
    Assert.False(refreshing.Busy)
    match refreshEff with
    | Some (Effect.LoadNotes (req, pid)) when pid = projectId ->
        let after, _ = update (Message.NotesLoaded (req, projectId, Ok [ unassociated ])) refreshing
        Assert.False(after.Busy)
        Assert.Equal(Some noteId, after.SelectedNoteId)
        Assert.Equal(CitationStatus.Unassociated, (selectedNote after).Value.Citations.Head.Status)
        Assert.True((selectedNote after).Value.Citations.Head.ContentUrl.IsSome)
    | other -> failwith $"expected LoadNotes on Refresh, got {other}"

    // While editing, a refresh updates draft citation statuses but keeps draft text.
    let editing, _ = update (Message.StartEdit noteId) selected
    let dirty, _ = update (Message.EditBody "Texto editado em andamento") editing
    let deleted = note projectId noteId "Nota citada" [ citation docId 7 CitationStatus.DocumentDeleted ]
    let refreshing2, eff2 = update Message.Refresh dirty
    let afterDelete, _ =
        match eff2 with
        | Some (Effect.LoadNotes (req, pid)) ->
            update (Message.NotesLoaded (req, pid, Ok [ deleted ])) refreshing2
        | other -> failwith $"expected LoadNotes, got {other}"
    Assert.Equal(Mode.Editing, afterDelete.Mode)
    Assert.Equal("Texto editado em andamento", afterDelete.Draft.Body)
    Assert.Equal(CitationStatus.DocumentDeleted, afterDelete.Draft.Citations.Head.Status)
    Assert.Equal(None, afterDelete.Draft.Citations.Head.ContentUrl)
    Assert.Equal(Some noteId, afterDelete.SelectedNoteId)

    // A refresh in which the selected note no longer exists clears selection and editing.
    let refreshing3, eff3 = update Message.Refresh afterDelete
    match eff3 with
    | Some (Effect.LoadNotes (req, pid)) ->
        let afterGone, _ = update (Message.NotesLoaded (req, pid, Ok [])) refreshing3
        Assert.Equal(None, afterGone.SelectedNoteId)
        Assert.Equal(Mode.Reading, afterGone.Mode)
        Assert.Equal("", afterGone.Draft.Title)
    | other -> failwith $"expected LoadNotes, got {other}"

[<Fact; Trait("Task", "T005")>]
let ``inline delete confirmation requests, cancels, and confirms exactly once`` () =
    let projectId = Guid.NewGuid()
    let noteId = Guid.NewGuid()
    let otherId = Guid.NewGuid()
    let loaded, _, _ = loadProject projectId [ note projectId noteId "Apagar" []; note projectId otherId "Fica" [] ]

    let confirming, reqEff = update (Message.RequestDelete noteId) loaded
    Assert.Equal(None, reqEff)
    Assert.Equal(Some noteId, confirming.ConfirmingDelete)
    Assert.Equal(2, confirming.Notes.Length)

    let cancelled, _ = update Message.CancelDelete confirming
    Assert.Equal(None, cancelled.ConfirmingDelete)
    Assert.Equal(2, cancelled.Notes.Length)

    let reconfirming, _ = update (Message.RequestDelete noteId) cancelled
    let deleting, delEff = update Message.ConfirmDelete reconfirming
    Assert.True(deleting.Busy)
    match delEff with
    | Some (Effect.DeleteNote (req, pid, nid)) ->
        Assert.Equal(projectId, pid)
        Assert.Equal(noteId, nid)
        Assert.Equal(req, deleting.Request)
    | other -> failwith $"expected DeleteNote, got {other}"

    // A second confirm while busy emits nothing.
    let stillDeleting, secondEff = update Message.ConfirmDelete deleting
    Assert.Equal(None, secondEff)
    Assert.True(stillDeleting.Busy)

    // A failed deletion keeps the note and surfaces the error.
    let failed, _ =
        update (Message.NoteDeleted (deleting.Request, Error Problem.Transport)) stillDeleting
    Assert.False(failed.Busy)
    Assert.Equal(2, failed.Notes.Length)
    Assert.Equal(None, failed.ConfirmingDelete)
    Assert.Equal(Some Problem.Transport, failed.Error)

    // Confirming again after re-requesting deletes only the targeted note.
    let again, _ = update (Message.RequestDelete noteId) failed
    let deleting2, delEff2 = update Message.ConfirmDelete again
    match delEff2 with
    | Some (Effect.DeleteNote (req, _, nid)) when nid = noteId ->
        let after, _ = update (Message.NoteDeleted (req, Ok noteId)) deleting2
        Assert.Equal<Guid list>([ otherId ], after.Notes |> List.map _.Id)
        Assert.Equal(None, after.ConfirmingDelete)
        Assert.Equal(None, after.SelectedNoteId)
        Assert.False(after.Busy)
    | other -> failwith $"expected DeleteNote retry, got {other}"

[<Fact; Trait("Task", "T005")>]
let ``problem codes and every Portuguese notebook text map correctly`` () =
    Assert.Equal(Problem.InvalidNote NoteValidationError.MissingTitle, problemOfCode (Some "invalid_note") (Some "missing_title"))
    Assert.Equal(Problem.InvalidNote NoteValidationError.TitleTooLong, problemOfCode (Some "invalid_note") (Some "title_too_long"))
    Assert.Equal(Problem.InvalidNote NoteValidationError.BodyTooLong, problemOfCode (Some "invalid_note") (Some "body_too_long"))
    Assert.Equal(Problem.InvalidNote NoteValidationError.TooManyCitations, problemOfCode (Some "invalid_note") (Some "too_many_citations"))
    Assert.Equal(Problem.InvalidNote NoteValidationError.DuplicateCitation, problemOfCode (Some "invalid_note") (Some "duplicate_citation"))
    Assert.Equal(Problem.InvalidNote NoteValidationError.InvalidCitationDocument, problemOfCode (Some "invalid_note") (Some "invalid_citation_document"))
    Assert.Equal(Problem.InvalidNote NoteValidationError.InvalidCitationPage, problemOfCode (Some "invalid_note") (Some "invalid_citation_page"))
    Assert.Equal(Problem.InvalidNote NoteValidationError.CitationLabelTooLong, problemOfCode (Some "invalid_note") (Some "citation_label_too_long"))
    Assert.Equal(Problem.InvalidNote NoteValidationError.CitationDocumentNotInProject, problemOfCode (Some "invalid_note") (Some "citation_document_not_in_project"))
    Assert.Equal(Problem.InvalidNote NoteValidationError.CitationPageOutOfRange, problemOfCode (Some "invalid_note") (Some "citation_page_out_of_range"))
    Assert.Equal(Problem.InvalidNote NoteValidationError.InvalidRequest, problemOfCode (Some "invalid_note") (Some "invalid_request"))
    Assert.Equal(Problem.InvalidNote NoteValidationError.RequestTooLarge, problemOfCode (Some "invalid_note") (Some "request_too_large"))
    Assert.Equal(Problem.ProjectNotFound, problemOfCode (Some "project_not_found") None)
    Assert.Equal(Problem.NoteNotFound, problemOfCode (Some "note_not_found") None)
    Assert.Equal(Problem.Transport, problemOfCode None None)
    Assert.Equal(Problem.Transport, problemOfCode (Some "something_else") (Some "missing_title"))

    Assert.Contains("título", FailureTexts.notebookProblem (Problem.InvalidNote NoteValidationError.MissingTitle))
    Assert.Contains("200", FailureTexts.notebookProblem (Problem.InvalidNote NoteValidationError.TitleTooLong))
    Assert.Contains("100.000", FailureTexts.notebookProblem (Problem.InvalidNote NoteValidationError.BodyTooLong))
    Assert.Contains("50 citações", FailureTexts.notebookProblem (Problem.InvalidNote NoteValidationError.TooManyCitations))
    Assert.Contains("já cita", FailureTexts.notebookProblem (Problem.InvalidNote NoteValidationError.DuplicateCitation))
    Assert.Contains("documento", FailureTexts.notebookProblem (Problem.InvalidNote NoteValidationError.InvalidCitationDocument))
    Assert.Contains("página", FailureTexts.notebookProblem (Problem.InvalidNote NoteValidationError.InvalidCitationPage))
    Assert.Contains("rótulo", FailureTexts.notebookProblem (Problem.InvalidNote NoteValidationError.CitationLabelTooLong))
    Assert.Contains("não está neste projeto", FailureTexts.notebookProblem (Problem.InvalidNote NoteValidationError.CitationDocumentNotInProject))
    Assert.Contains("fora do intervalo", FailureTexts.notebookProblem (Problem.InvalidNote NoteValidationError.CitationPageOutOfRange))
    Assert.Contains("inválidos", FailureTexts.notebookProblem (Problem.InvalidNote NoteValidationError.InvalidRequest))
    Assert.Contains("limite de tamanho", FailureTexts.notebookProblem (Problem.InvalidNote NoteValidationError.RequestTooLarge))
    Assert.Equal(Texts.missingProject, FailureTexts.notebookProblem Problem.ProjectNotFound)
    Assert.Contains("nota não está mais disponível", FailureTexts.notebookProblem Problem.NoteNotFound)
    Assert.Contains("Tente novamente", FailureTexts.notebookProblem Problem.Transport)

    // Exact citation-status badges required by the contract/spec.
    Assert.Equal("Removido deste projeto (disponível na biblioteca)", Texts.notebookCitationStatusText CitationStatus.Unassociated)
    Assert.Equal("Documento excluído da biblioteca", Texts.notebookCitationStatusText CitationStatus.DocumentDeleted)
    Assert.Equal("", Texts.notebookCitationStatusText CitationStatus.Available)

    Assert.Equal("Caderno", Texts.notebookTitle)
    Assert.Contains("Nova nota", Texts.notebookNew)
    Assert.Contains("Salvar nota", Texts.notebookSave)
    Assert.Contains("Excluir", Texts.notebookDeleteConfirm)
    Assert.Contains("Nenhuma nota", Texts.notebookEmpty)
    Assert.Contains("Adicionar citação", Texts.notebookAddCitation)
