/// Fast Elmish state tests for F011 grounded Q&A client state and Brazilian Portuguese texts (T005).
module LexScholar.Client.Tests.QuestionsStateTests

open System
open Xunit
open LexScholar.Client
open LexScholar.Client.Questions
open LexScholar.Domain

let private created = DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero)

let private coverage : QaCoverage =
    { TotalDocuments = 3
      IndexedDocuments = 2
      PendingDocuments = 1
      FailedDocuments = 0
      UnreadablePages = 4 }

let private provenance : LexScholar.Client.Questions.QaProvenance =
    { ProviderLabel = "OpenAI (GPT)"
      ServiceHost = "api.openai.com"
      Model = "gpt-test"
      InspectedPassageCount = 2
      InspectedDocumentCount = 1 }

let private citation (docId: Guid) (page: int) (status: QaCitationStatus) : QaCitation =
    { DocumentId = docId
      OriginalFileName = "artigo.pdf"
      PageNumber = page
      Status = status
      ContentUrl =
        match status with
        | QaCitationStatus.DocumentDeleted -> None
        | _ -> Some $"/api/documents/{docId:D}/content#page={page}" }

let private entry (id: Guid) (question: string) : QaEntry =
    { Id = id
      Scope = ScopeChoice.Library
      ScopeDocumentFileName = None
      Question = question
      InsufficientEvidence = false
      Points =
        [ { Text = "Resposta fundamentada."
            Citations = [ citation (Guid.NewGuid()) 7 QaCitationStatus.Available ] } ]
      DroppedCitationsCount = 0
      Coverage = coverage
      Provenance = provenance
      CreatedUtc = created }

let private preview (question: string) : ConfirmationPreview =
    let docId = Guid.NewGuid()
    { ProviderLabel = "OpenAI (GPT)"
      ServiceHost = "api.openai.com"
      Model = "gpt-test"
      Coverage = coverage
      Passages =
        [ { DocumentId = docId; FileName = "artigo.pdf"; PageNumber = 7 }
          { DocumentId = docId; FileName = "artigo.pdf"; PageNumber = 9 } ]
      Question = question
      Scope = ScopeChoice.Library }

let private withEntry (model: Model) (e: QaEntry) : Model =
    { model with Entries = e :: model.Entries; SelectedEntryId = Some e.Id }

/// Model after submitting a valid question; returns model, ask request and effect.
let private askingModel (draft: string) : Model * int * Effect option =
    let model, _ = update (Message.UpdateQuestionDraft draft) initial
    let asking, eff = update Message.Submit model
    asking, asking.AskRequest, eff

[<Fact; Trait("Task", "T005")>]
let ``initial defaults to library and SetActiveProject adopts project scope and loads history`` () =
    Assert.Equal(ScopeChoice.Library, initial.Scope)
    Assert.Equal(None, initial.ActiveProjectId)
    Assert.Equal(0, initial.AskRequest)
    Assert.Equal(0, initial.LoadRequest)
    Assert.False(initial.Asking)
    Assert.False(initial.Loading)

    let projectId = Guid.NewGuid()
    let model, eff = update (Message.SetActiveProject (Some projectId)) initial
    Assert.Equal(Some projectId, model.ActiveProjectId)
    Assert.Equal(ScopeChoice.Project projectId, model.Scope)
    Assert.True(model.Loading)
    match eff with
    | Some (Effect.LoadHistory (req, scope)) ->
        Assert.Equal(model.LoadRequest, req)
        Assert.Equal(Some (ScopeChoice.Project projectId), scope)
    | other -> failwith $"expected LoadHistory, got {other}"

    // Re-selecting the same project is a no-op.
    let eqModel, eqEff = update (Message.SetActiveProject (Some projectId)) model
    Assert.Equal(None, eqEff)
    Assert.Equal(model.LoadRequest, eqModel.LoadRequest)
    Assert.Equal(model.AskRequest, eqModel.AskRequest)

[<Fact; Trait("Task", "T005")>]
let ``submit validates blank, too-long and NUL questions locally preserving the draft`` () =
    for draft, fragment in
        [ "", "pergunta"
          "   ", "pergunta"
          String('a', 1_001), "1.000"
          "pergunta\u0000inválida", "inválid" ] do
        let model, _ = update (Message.UpdateQuestionDraft draft) initial
        let rejected, eff = update Message.Submit model
        Assert.Equal(None, eff)
        Assert.False(rejected.Asking)
        Assert.Equal(draft, rejected.QuestionDraft)
        Assert.Contains(fragment, rejected.Error.Value)

    // Editing the draft clears the validation error and any no-evidence notice.
    let model, _ = update (Message.UpdateQuestionDraft "") initial
    let rejected, _ = update Message.Submit model
    Assert.True(rejected.Error.IsSome)
    let withCoverage = { rejected with NoEvidenceCoverage = Some coverage }
    let edited, effEdited = update (Message.UpdateQuestionDraft "Pergunta válida?") withCoverage
    Assert.Equal(None, effEdited)
    Assert.Equal(None, edited.Error)
    Assert.Equal(None, edited.NoEvidenceCoverage)
    Assert.Equal("Pergunta válida?", edited.QuestionDraft)

[<Fact; Trait("Task", "T005")>]
let ``submit increments request, sets Asking and emits SubmitQuestion with trimmed question`` () =
    let projectId = Guid.NewGuid()
    let model, _ = update (Message.SetActiveProject (Some projectId)) initial
    let drafted, _ = update (Message.UpdateQuestionDraft "  O que diz o artigo?  ") model
    let asking, eff = update Message.Submit drafted
    Assert.True(asking.Asking)
    Assert.Equal(model.AskRequest + 1, asking.AskRequest)
    Assert.Equal(None, asking.Error)
    match eff with
    | Some (Effect.SubmitQuestion (req, scope, question, confirmSend, approved)) ->
        Assert.Equal(asking.AskRequest, req)
        Assert.Equal(ScopeChoice.Project projectId, scope)
        Assert.Equal("O que diz o artigo?", question)
        Assert.False(confirmSend)
        Assert.Equal(None, approved)
    | other -> failwith $"expected SubmitQuestion, got {other}"

    // A second submit while asking emits no further effect.
    let again, eff2 = update Message.Submit asking
    Assert.Equal(None, eff2)
    Assert.Equal(asking.AskRequest, again.AskRequest)

[<Fact; Trait("Task", "T005")>]
let ``Answered prepends and selects the entry, clears draft and asking state`` () =
    let asking, req, _ = askingModel "Pergunta?"
    let e = entry (Guid.NewGuid()) "Pergunta?"
    let old = entry (Guid.NewGuid()) "Antiga?"
    let asking = withEntry asking old
    let doneModel, eff = update (Message.AskCompleted (req, AskOutcome.Answered e)) asking
    Assert.Equal(None, eff)
    Assert.False(doneModel.Asking)
    Assert.Equal("", doneModel.QuestionDraft)
    Assert.Equal(None, doneModel.Error)
    Assert.Equal(None, doneModel.PendingConfirmation)
    Assert.Equal(None, doneModel.NoEvidenceCoverage)
    Assert.Equal(Some e.Id, doneModel.SelectedEntryId)
    Assert.Equal<Guid list>([ e.Id; old.Id ], doneModel.Entries |> List.map _.Id)

    // Stale ask responses are dropped: same entry again with an older request changes nothing.
    let stale, staleEff = update (Message.AskCompleted (req - 1, AskOutcome.Answered old)) doneModel
    Assert.Equal(None, staleEff)
    Assert.Equal<QaEntry list>(doneModel.Entries, stale.Entries)
    Assert.Equal(Some e.Id, stale.SelectedEntryId)

[<Fact; Trait("Task", "T005")>]
let ``NoEvidence sets coverage and preserves draft without saving an entry`` () =
    let asking, req, _ = askingModel "Pergunta sem evidência?"
    let doneModel, eff = update (Message.AskCompleted (req, AskOutcome.NoEvidence coverage)) asking
    Assert.Equal(None, eff)
    Assert.False(doneModel.Asking)
    Assert.Equal(Some coverage, doneModel.NoEvidenceCoverage)
    Assert.Equal("Pergunta sem evidência?", doneModel.QuestionDraft)
    Assert.True(doneModel.Entries.IsEmpty)
    Assert.Equal(None, doneModel.Error)

[<Fact; Trait("Task", "T005")>]
let ``NeedsConfirmation sets preview; ConfirmSend sends approved passages; CancelConfirmation preserves draft`` () =
    let p = preview "Pergunta?"
    let asking, req, _ = askingModel "Pergunta?"
    let pending, eff = update (Message.AskCompleted (req, AskOutcome.NeedsConfirmation p)) asking
    Assert.Equal(None, eff)
    Assert.False(pending.Asking)
    Assert.Equal(Some p, pending.PendingConfirmation)
    Assert.Equal("Pergunta?", pending.QuestionDraft)

    // Cancelling discards the preview, preserves the draft, emits nothing.
    let cancelled, cancelEff = update Message.CancelConfirmation pending
    Assert.Equal(None, cancelEff)
    Assert.Equal(None, cancelled.PendingConfirmation)
    Assert.Equal("Pergunta?", cancelled.QuestionDraft)

    // Confirming without a preview is a no-op; with a preview it emits the exact passages.
    let idleConfirm, idleEff = update Message.ConfirmSend cancelled
    Assert.Equal(None, idleEff)
    Assert.Equal(cancelled.AskRequest, idleConfirm.AskRequest)

    let confirming, confirmEff = update Message.ConfirmSend pending
    Assert.True(confirming.Asking)
    Assert.Equal(req + 1, confirming.AskRequest)
    match confirmEff with
    | Some (Effect.SubmitQuestion (r, scope, question, confirmSend, approved)) ->
        Assert.Equal(req + 1, r)
        Assert.Equal(p.Scope, scope)
        Assert.Equal("Pergunta?", question)
        Assert.True(confirmSend)
        Assert.Equal(
            Some [ for passage in p.Passages -> passage.DocumentId, passage.PageNumber ],
            approved)
    | other -> failwith $"expected SubmitQuestion confirm, got {other}"

    // ConfirmSend while asking is ignored.
    let again, againEff = update Message.ConfirmSend confirming
    Assert.Equal(None, againEff)
    Assert.Equal(confirming.AskRequest, again.AskRequest)

[<Fact; Trait("Task", "T005")>]
let ``ProviderNotConfigured, ProviderChanged, Failed and Cancelled preserve the draft`` () =
    let asking, req, _ = askingModel "Rascunho preservado?"
    let notConfigured, eff1 = update (Message.AskCompleted (req, AskOutcome.ProviderNotConfigured)) asking
    Assert.Equal(None, eff1)
    Assert.False(notConfigured.Asking)
    Assert.True(notConfigured.ProviderNotConfiguredNotice)
    Assert.Equal("Rascunho preservado?", notConfigured.QuestionDraft)

    let asking2, req2, _ = askingModel "Outro rascunho?"
    let changed, _ = update (Message.AskCompleted (req2, AskOutcome.ProviderChanged)) asking2
    Assert.False(changed.Asking)
    Assert.Equal(None, changed.PendingConfirmation)
    Assert.Contains("serviço", changed.Error.Value)
    Assert.Equal("Outro rascunho?", changed.QuestionDraft)

    let asking3, req3, _ = askingModel "Mais um rascunho?"
    let failed, _ = update (Message.AskCompleted (req3, AskOutcome.Failed "Não foi possível concluir a pergunta. Tente novamente.")) asking3
    Assert.False(failed.Asking)
    Assert.Equal("Não foi possível concluir a pergunta. Tente novamente.", failed.Error.Value)
    Assert.Equal("Mais um rascunho?", failed.QuestionDraft)

    let asking4, req4, _ = askingModel "Cancelável?"
    let cancelled, eff4 = update (Message.AskCompleted (req4, AskOutcome.Cancelled)) asking4
    Assert.Equal(None, eff4)
    Assert.False(cancelled.Asking)
    Assert.Equal("Cancelável?", cancelled.QuestionDraft)
    Assert.Equal(None, cancelled.Error)

[<Fact; Trait("Task", "T005")>]
let ``CancelInFlight bumps the request counter, emits CancelAsk and discards the late response`` () =
    let asking, req, _ = askingModel "Pergunta lenta?"
    let cancelled, eff = update Message.CancelInFlight asking
    Assert.False(cancelled.Asking)
    Assert.Equal(req + 1, cancelled.AskRequest)
    Assert.Equal(Some (Effect.CancelAsk req), eff)

    // The late response for the cancelled request is stale and dropped.
    let late, lateEff =
        update (Message.AskCompleted (req, AskOutcome.Answered (entry (Guid.NewGuid()) "Pergunta lenta?"))) cancelled
    Assert.Equal(None, lateEff)
    Assert.True(late.Entries.IsEmpty)
    Assert.Equal("Pergunta lenta?", late.QuestionDraft)

    // CancelInFlight while idle is a no-op.
    let idle, idleEff = update Message.CancelInFlight cancelled
    Assert.Equal(None, idleEff)
    Assert.Equal(cancelled.AskRequest, idle.AskRequest)

[<Fact; Trait("Task", "T005")>]
let ``ProviderConfigChanged cancels an in-flight ask and clears a pending preview, idle is a no-op`` () =
    let asking, req, _ = askingModel "Pergunta?"
    let cancelled, eff = update Message.ProviderConfigChanged asking
    Assert.False(cancelled.Asking)
    Assert.Equal(req + 1, cancelled.AskRequest)
    Assert.Equal(Some (Effect.CancelAsk req), eff)
    Assert.Equal("Pergunta?", cancelled.QuestionDraft)

    let p = preview "Pergunta?"
    let pending = { asking with Asking = false; PendingConfirmation = Some p }
    let cleared, clearedEff = update Message.ProviderConfigChanged pending
    Assert.Equal(None, clearedEff)
    Assert.Equal(None, cleared.PendingConfirmation)
    Assert.Equal(asking.AskRequest + 1, cleared.AskRequest)

    let idle, idleEff = update Message.ProviderConfigChanged cleared
    Assert.Equal(None, idleEff)
    Assert.Equal(cleared.AskRequest, idle.AskRequest)

[<Fact; Trait("Task", "T005")>]
let ``SetScope is ignored while asking; otherwise clears pending state, syncs document and reloads`` () =
    let asking, _, _ = askingModel "Pergunta?"
    let ignored, ignoredEff = update (Message.SetScope ScopeChoice.Library) asking
    Assert.Equal(None, ignoredEff)
    Assert.Equal(asking, ignored)

    let docId = Guid.NewGuid()
    let baseModel =
        { initial with
            PendingConfirmation = Some (preview "Pergunta?")
            NoEvidenceCoverage = Some coverage
            Error = Some "erro anterior"
            ConfirmingDeleteId = Some (Guid.NewGuid()) }
    let scoped, eff = update (Message.SetScope (ScopeChoice.Document docId)) baseModel
    Assert.Equal(Some docId, scoped.SelectedDocumentId)
    Assert.Equal(ScopeChoice.Document docId, scoped.Scope)
    Assert.Equal(None, scoped.PendingConfirmation)
    Assert.Equal(None, scoped.NoEvidenceCoverage)
    Assert.Equal(None, scoped.Error)
    Assert.Equal(None, scoped.ConfirmingDeleteId)
    Assert.True(scoped.Loading)
    Assert.True(scoped.Entries.IsEmpty)
    match eff with
    | Some (Effect.LoadHistory (req, scope)) ->
        Assert.Equal(scoped.LoadRequest, req)
        Assert.Equal(Some (ScopeChoice.Document docId), scope)
    | other -> failwith $"expected LoadHistory, got {other}"

    // Switching away from a document scope clears the selected document.
    let back, _ = update (Message.SetScope ScopeChoice.Library) scoped
    Assert.Equal(None, back.SelectedDocumentId)

[<Fact; Trait("Task", "T005")>]
let ``SetActiveProject cancels an in-flight ask and resets project scope, confirmation and delete state`` () =
    let projectA = Guid.NewGuid()
    let projectB = Guid.NewGuid()
    let modelA, _ = update (Message.SetActiveProject (Some projectA)) initial
    let drafted, _ = update (Message.UpdateQuestionDraft "Rascunho do projeto A") modelA
    let asking, _ = update Message.Submit drafted
    let dirty =
        { asking with
            PendingConfirmation = Some (preview "Pergunta?")
            NoEvidenceCoverage = Some coverage
            ConfirmingDeleteId = Some (Guid.NewGuid())
            Error = Some "erro" }

    let modelB, effB = update (Message.SetActiveProject (Some projectB)) dirty
    Assert.Equal(Some projectB, modelB.ActiveProjectId)
    Assert.Equal(ScopeChoice.Project projectB, modelB.Scope)
    Assert.False(modelB.Asking)
    Assert.True(modelB.AskRequest > asking.AskRequest)
    Assert.Equal(None, modelB.PendingConfirmation)
    Assert.Equal(None, modelB.NoEvidenceCoverage)
    Assert.Equal(None, modelB.ConfirmingDeleteId)
    Assert.Equal(None, modelB.DeletingId)
    Assert.Equal(None, modelB.Error)
    Assert.Equal("Rascunho do projeto A", modelB.QuestionDraft)
    Assert.True(modelB.Entries.IsEmpty)
    match effB with
    | Some (Effect.LoadHistory (_, scope)) -> Assert.Equal(Some (ScopeChoice.Project projectB), scope)
    | other -> failwith $"expected LoadHistory(B), got {other}"

    // Clearing the project falls back to the library scope.
    let clearedProject, effCleared = update (Message.SetActiveProject None) modelB
    Assert.Equal(ScopeChoice.Library, clearedProject.Scope)
    Assert.Equal(None, clearedProject.ActiveProjectId)
    match effCleared with
    | Some (Effect.LoadHistory (_, scope)) -> Assert.Equal(Some ScopeChoice.Library, scope)
    | other -> failwith $"expected LoadHistory(library), got {other}"

[<Fact; Trait("Task", "T005")>]
let ``HistoryLoaded discards stale responses, preserves selection if present else picks first, and surfaces errors`` () =
    let first = entry (Guid.NewGuid()) "Primeira?"
    let second = entry (Guid.NewGuid()) "Segunda?"
    let refreshing, refreshEff = update Message.Refresh initial
    Assert.True(refreshing.Loading)
    let req =
        match refreshEff with
        | Some (Effect.LoadHistory (r, scope)) ->
            Assert.Equal(Some ScopeChoice.Library, scope)
            r
        | other -> failwith $"expected LoadHistory on Refresh, got {other}"
    Assert.Equal(refreshing.LoadRequest, req)

    // Stale load responses are dropped.
    let stale, staleEff = update (Message.HistoryLoaded (req - 1, Ok [ first ])) refreshing
    Assert.Equal(None, staleEff)
    Assert.True(stale.Entries.IsEmpty)
    Assert.True(stale.Loading)

    let loaded, _ = update (Message.HistoryLoaded (req, Ok [ first; second ])) refreshing
    Assert.False(loaded.Loading)
    Assert.Equal<Guid list>([ first.Id; second.Id ], loaded.Entries |> List.map _.Id)
    Assert.Equal(Some first.Id, loaded.SelectedEntryId)

    // Refresh preserves the selection while it still exists.
    let selected, _ = update (Message.SelectEntry second.Id) loaded
    Assert.Equal(Some second.Id, selected.SelectedEntryId)
    Assert.Equal(None, selected.ConfirmingDeleteId)
    let refreshing2, eff2 = update Message.Refresh selected
    let refreshed, _ =
        match eff2 with
        | Some (Effect.LoadHistory (r2, _)) -> update (Message.HistoryLoaded (r2, Ok [ first; second ])) refreshing2
        | other -> failwith $"expected LoadHistory, got {other}"
    Assert.Equal(Some second.Id, refreshed.SelectedEntryId)

    // When the selected entry disappears, the first remaining entry is selected.
    let refreshing3, eff3 = update Message.Refresh refreshed
    let afterGone, _ =
        match eff3 with
        | Some (Effect.LoadHistory (r3, _)) -> update (Message.HistoryLoaded (r3, Ok [ first ])) refreshing3
        | other -> failwith $"expected LoadHistory, got {other}"
    Assert.Equal(Some first.Id, afterGone.SelectedEntryId)

    // Empty history clears the selection; load errors surface and keep prior entries.
    let refreshing4, eff4 = update Message.Refresh afterGone
    let emptied, _ =
        match eff4 with
        | Some (Effect.LoadHistory (r4, _)) -> update (Message.HistoryLoaded (r4, Ok [])) refreshing4
        | other -> failwith $"expected LoadHistory, got {other}"
    Assert.Equal(None, emptied.SelectedEntryId)

    let refreshing5, eff5 = update Message.Refresh loaded
    let failed, _ =
        match eff5 with
        | Some (Effect.LoadHistory (r5, _)) ->
            update (Message.HistoryLoaded (r5, Error "Não foi possível carregar as perguntas.")) refreshing5
        | other -> failwith $"expected LoadHistory, got {other}"
    Assert.False(failed.Loading)
    Assert.Equal("Não foi possível carregar as perguntas.", failed.Error.Value)
    Assert.Equal<QaEntry list>(loaded.Entries, failed.Entries)

    // Selecting an unknown entry is a no-op.
    let unknown, unknownEff = update (Message.SelectEntry (Guid.NewGuid())) loaded
    Assert.Equal(None, unknownEff)
    Assert.Equal(loaded.SelectedEntryId, unknown.SelectedEntryId)

[<Fact; Trait("Task", "T005")>]
let ``inline delete confirmation requests, cancels, confirms once, then removes and selects next`` () =
    let first = entry (Guid.NewGuid()) "Apagar?"
    let second = entry (Guid.NewGuid()) "Fica?"
    let third = entry (Guid.NewGuid()) "Também fica?"
    let loaded = { initial with Entries = [ first; second; third ]; SelectedEntryId = Some first.Id }

    let confirming, reqEff = update (Message.RequestDelete first.Id) loaded
    Assert.Equal(None, reqEff)
    Assert.Equal(Some first.Id, confirming.ConfirmingDeleteId)
    Assert.Equal(3, confirming.Entries.Length)

    // Selecting another entry clears the inline confirmation.
    let reselected, _ = update (Message.SelectEntry second.Id) confirming
    Assert.Equal(None, reselected.ConfirmingDeleteId)

    let reconfirming, _ = update (Message.RequestDelete first.Id) reselected
    let cancelled, cancelEff = update Message.CancelDelete reconfirming
    Assert.Equal(None, cancelEff)
    Assert.Equal(None, cancelled.ConfirmingDeleteId)
    Assert.Equal(3, cancelled.Entries.Length)

    let again, _ = update (Message.RequestDelete first.Id) cancelled
    let deleting, delEff = update Message.ConfirmDelete again
    Assert.Equal(Some first.Id, deleting.DeletingId)
    Assert.Equal(None, deleting.ConfirmingDeleteId)
    Assert.Equal(Some (Effect.DeleteEntry first.Id), delEff)

    // A second confirm while deleting emits nothing.
    let stillDeleting, secondEff = update Message.ConfirmDelete deleting
    Assert.Equal(None, secondEff)
    Assert.Equal(Some first.Id, stillDeleting.DeletingId)

    // A failed deletion keeps the entry and surfaces the error.
    let failed, _ = update (Message.EntryDeleted (first.Id, Error "Não foi possível excluir a pergunta.")) stillDeleting
    Assert.Equal(None, failed.DeletingId)
    Assert.Equal(3, failed.Entries.Length)
    Assert.Equal("Não foi possível excluir a pergunta.", failed.Error.Value)

    // Confirming again deletes only the targeted entry and selects the next one.
    let retry, _ = update (Message.RequestDelete first.Id) failed
    let deleting2, delEff2 = update Message.ConfirmDelete retry
    Assert.Equal(Some (Effect.DeleteEntry first.Id), delEff2)
    let selectFirst = { deleting2 with SelectedEntryId = Some first.Id }
    let after, afterEff = update (Message.EntryDeleted (first.Id, Ok ())) selectFirst
    Assert.Equal(None, afterEff)
    Assert.Equal<Guid list>([ second.Id; third.Id ], after.Entries |> List.map _.Id)
    Assert.Equal(Some second.Id, after.SelectedEntryId)
    Assert.Equal(None, after.DeletingId)
    Assert.Equal(None, after.Error)

[<Fact; Trait("Task", "T005")>]
let ``deleting a non-selected entry preserves the current selection`` () =
    let first = entry (Guid.NewGuid()) "Selecionada?"
    let second = entry (Guid.NewGuid()) "Apagar?"
    let loaded = { initial with Entries = [ first; second ]; SelectedEntryId = Some first.Id }
    let confirming, _ = update (Message.RequestDelete second.Id) loaded
    let deleting, _ = update Message.ConfirmDelete confirming
    let after, _ = update (Message.EntryDeleted (second.Id, Ok ())) deleting
    Assert.Equal(Some first.Id, after.SelectedEntryId)
    Assert.Equal<Guid list>([ first.Id ], after.Entries |> List.map _.Id)

[<Fact; Trait("Task", "T005")>]
let ``Portuguese texts and failure mappings cover validation, statuses and provider failures`` () =
    Assert.Equal(
        Some "Digite uma pergunta.",
        match QuestionText.create "" with
        | Error QuestionValidationError.BlankQuestion -> Some (FailureTexts.questionsValidationError QuestionValidationError.BlankQuestion)
        | _ -> None)
    Assert.Contains("1.000", FailureTexts.questionsValidationError QuestionValidationError.QuestionTooLong)
    Assert.Contains("inválid", FailureTexts.questionsValidationError QuestionValidationError.InvalidQuestionCharacter)

    Assert.Equal("Perguntas", Texts.questionsTitle)
    Assert.Equal("Projeto ativo", Texts.questionsScopeProject)
    Assert.Equal("Biblioteca", Texts.questionsScopeLibrary)
    Assert.Equal("Documento", Texts.questionsScopeDocument)
    Assert.Contains("Perguntar", Texts.questionsAsk)
    Assert.Contains("evidência", Texts.questionsNoEvidence)
    Assert.Contains("IA", Texts.questionsAiNotice)
    Assert.Contains("Excluir", Texts.questionsDeleteConfirm)

    Assert.Equal("", citationStatusText QaCitationStatus.Available)
    Assert.Equal("Removido deste projeto (disponível na biblioteca)", citationStatusText QaCitationStatus.Unassociated)
    Assert.Equal("Documento excluído da biblioteca", citationStatusText QaCitationStatus.DocumentDeleted)
    Assert.Equal("", FailureTexts.questionsCitationStatusText QaCitationStatus.Available)

    Assert.Equal(Texts.questionsErrorProviderNotConfigured, FailureTexts.questionsCode "summary_not_configured" None)
    Assert.Equal(Texts.questionsErrorRateLimited, FailureTexts.questionsCode "rate_limited" None)
    Assert.Equal(Texts.questionsErrorProviderChanged, FailureTexts.questionsCode "provider_changed" None)
    Assert.Equal(Texts.questionsErrorBlank, FailureTexts.questionsCode "invalid_question" (Some "blank_question"))
    Assert.Equal(Texts.questionsErrorTooLong, FailureTexts.questionsCode "invalid_question" (Some "question_too_long"))
    Assert.Equal(Texts.questionsErrorInvalidCharacter, FailureTexts.questionsCode "invalid_question" (Some "invalid_question_character"))
    Assert.Equal(Texts.missingProject, FailureTexts.questionsCode "project_not_found" None)
    Assert.Equal(Texts.missingDocument, FailureTexts.questionsCode "document_not_found" None)
    Assert.Equal(Texts.questionsErrorNotFound, FailureTexts.questionsCode "qa_entry_not_found" None)
    Assert.Equal(Texts.questionsErrorTransport, FailureTexts.questionsCode "qa_service_error" None)
    Assert.Equal(Texts.questionsErrorTransport, FailureTexts.questionsCode "qa_unusable_response" None)
    Assert.Equal(Texts.questionsErrorTransport, FailureTexts.questionsCode "something_else" None)
    Assert.Equal("1 documento", Texts.documentCount 1)
    Assert.Contains("insuficiente", Texts.questionsInsufficientEvidence)
    Assert.Equal(
        "Cobertura do escopo: 2 de 3 documento(s) indexado(s) localmente · 1 pendente(s) de indexação · 2 página(s) sem camada de texto (sem OCR).",
        Texts.questionsCoverageSummary 2 3 1 0 2)

[<Fact; Trait("Task", "T005")>]
let ``ProviderConfigChanged and UpdateQuestionDraft clear stale notices and guard asking`` () =
    let withNotice = { initial with QuestionDraft = "Qual prazo?"; ProviderNotConfiguredNotice = true }
    let afterConfig, eff = update Message.ProviderConfigChanged withNotice
    Assert.Equal(None, eff)
    Assert.False(afterConfig.ProviderNotConfiguredNotice)
    Assert.Equal("Qual prazo?", afterConfig.QuestionDraft)

    let afterEdit, _ = update (Message.UpdateQuestionDraft "Nova pergunta?") withNotice
    Assert.False(afterEdit.ProviderNotConfiguredNotice)
    Assert.Equal("Nova pergunta?", afterEdit.QuestionDraft)

    let asking, _ = update Message.Submit afterEdit
    Assert.True(asking.Asking)
    let ignoredEdit, _ = update (Message.UpdateQuestionDraft "Ignorada") asking
    Assert.Equal("Nova pergunta?", ignoredEdit.QuestionDraft)

    let previewed =
        { afterEdit with
            PendingConfirmation =
                Some
                    { ProviderLabel = "OpenAI"
                      ServiceHost = "api.openai.com"
                      Model = "gpt-5"
                      Coverage = { TotalDocuments = 1; IndexedDocuments = 1; PendingDocuments = 0; FailedDocuments = 0; UnreadablePages = 0 }
                      Passages = [ { DocumentId = Guid.NewGuid(); FileName = "a.pdf"; PageNumber = 1 } ]
                      Question = "Nova pergunta?"
                      Scope = ScopeChoice.Library } }
    let editedAfterPreview, _ = update (Message.UpdateQuestionDraft "Pergunta revisada?") previewed
    Assert.Equal(None, editedAfterPreview.PendingConfirmation)
    Assert.Equal("Pergunta revisada?", editedAfterPreview.QuestionDraft)
