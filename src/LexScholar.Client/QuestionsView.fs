/// Modular Bolero view for grounded questions and answers (F011 T006, US1):
/// scope selector, question draft, cloud passage-preview confirmation,
/// no-evidence and unconfigured-provider notices, persisted history, and the
/// selected entry's AI-assistance/provenance card with verified new-tab
/// citations. Every researcher/model string renders strictly through Bolero
/// `text` nodes — zero raw HTML — so markup such as `<script>` stays literal.
module LexScholar.Client.QuestionsView

open System
open Bolero
open Bolero.Html

let private coverageText (coverage: Questions.QaCoverage) : string =
    Texts.questionsCoverageSummary
        coverage.IndexedDocuments
        coverage.TotalDocuments
        coverage.PendingDocuments
        coverage.FailedDocuments
        coverage.UnreadablePages

let private citationText (citation: Questions.QaCitation) : string =
    $"{citation.OriginalFileName} · {Texts.pages [ citation.PageNumber ]}"

/// Distinct Portuguese status badge for historical citations (`Available`
/// citations carry no badge).
let private citationStatusBadge (citation: Questions.QaCitation) : Node =
    let statusText = Questions.citationStatusText citation.Status
    cond (String.IsNullOrEmpty statusText) <| function
        | true -> empty ()
        | false ->
            let statusClass =
                match citation.Status with
                | Questions.QaCitationStatus.Unassociated -> " questions-citation-status-unassociated"
                | Questions.QaCitationStatus.DocumentDeleted -> " questions-citation-status-deleted"
                | Questions.QaCitationStatus.Available -> ""
            span {
                attr.``class`` $"questions-citation-status{statusClass}"
                "data-testid" => "questions-citation-status"
                text statusText
            }

/// One verified citation: a clickable new-tab PDF link whenever the document
/// still exists (available or unassociated), and preserved non-clickable text
/// when the document was deleted.
let private citationNode (citation: Questions.QaCitation) : Node =
    li {
        attr.``class`` "questions-citation"
        "data-testid" => "questions-citation"
        match citation.Status, citation.ContentUrl with
        | Questions.QaCitationStatus.DocumentDeleted, _
        | _, None ->
            span {
                attr.``class`` "questions-citation-text questions-citation-deleted"
                "data-testid" => "questions-citation-text"
                text (citationText citation)
            }
        | _, Some url ->
            a {
                attr.``class`` "questions-citation-link"
                "data-testid" => "questions-citation-link"
                attr.href url
                attr.target "_blank"
                attr.rel "noopener"
                text (citationText citation)
            }
        citationStatusBadge citation
    }

let private pointNode (point: Questions.QaPoint) : Node =
    li {
        attr.``class`` "questions-point"
        "data-testid" => "questions-point"
        p {
            attr.``class`` "questions-point-text"
            "data-testid" => "questions-point-text"
            text point.Text
        }
        cond point.Citations.IsEmpty <| function
            | true -> empty ()
            | false ->
                ul {
                    attr.``class`` "questions-citations"
                    "data-testid" => "questions-citations"
                    forEach point.Citations citationNode
                }
    }

let private scopeLabel (entry: Questions.QaEntry) : string =
    match entry.Scope with
    | Questions.ScopeChoice.Project _ -> Texts.questionsScopeProject
    | Questions.ScopeChoice.Library -> Texts.questionsScopeLibrary
    | Questions.ScopeChoice.Document _ ->
        match entry.ScopeDocumentFileName with
        | Some fileName -> $"{Texts.questionsScopeDocument}: {fileName}"
        | None -> Texts.questionsScopeDocument

/// The detail card of the selected entry: question, AI-assistance notice,
/// provenance, coverage, grounded points with verified citations, and inline
/// delete confirmation.
let private entryDetail (model: Questions.Model) (dispatch: Questions.Message -> unit) : Node =
    cond (Questions.selectedEntry model) <| function
        | None -> empty ()
        | Some entry ->
            article {
                attr.``class`` "questions-detail"
                "data-testid" => "questions-detail"
                h3 {
                    attr.``class`` "questions-detail-question"
                    text entry.Question
                }
                p {
                    attr.``class`` "questions-ai-notice"
                    "data-testid" => "questions-ai-notice"
                    text Texts.questionsAiNotice
                }
                cond entry.InsufficientEvidence <| function
                    | false -> empty ()
                    | true ->
                        p {
                            attr.``class`` "questions-insufficient"
                            "data-testid" => "questions-insufficient"
                            "role" => "note"
                            text Texts.questionsInsufficientEvidence
                        }
                cond (entry.DroppedCitationsCount > 0) <| function
                    | false -> empty ()
                    | true ->
                        p {
                            attr.``class`` "questions-dropped"
                            "data-testid" => "questions-dropped"
                            text (Texts.questionsDroppedCitations entry.DroppedCitationsCount)
                        }
                p {
                    attr.``class`` "questions-meta questions-provenance"
                    "data-testid" => "questions-provenance"
                    text (
                        Texts.questionsProvenance
                            entry.Provenance.ProviderLabel
                            entry.Provenance.ServiceHost
                            entry.Provenance.Model
                            entry.Provenance.InspectedPassageCount
                            entry.Provenance.InspectedDocumentCount)
                }
                p {
                    attr.``class`` "questions-meta questions-created"
                    "data-testid" => "questions-created"
                    text $"{Texts.questionsCreatedAt}: {Texts.dateTime entry.CreatedUtc}"
                }
                p {
                    attr.``class`` "questions-meta questions-entry-scope"
                    "data-testid" => "questions-entry-scope"
                    text (scopeLabel entry)
                }
                p {
                    attr.``class`` "questions-meta questions-coverage"
                    "data-testid" => "questions-coverage"
                    text (coverageText entry.Coverage)
                }
                cond entry.Points.IsEmpty <| function
                    | true -> empty ()
                    | false ->
                        ul {
                            attr.``class`` "questions-points"
                            "data-testid" => "questions-points"
                            forEach entry.Points pointNode
                        }
                div {
                    attr.``class`` "questions-actions"
                    button {
                        attr.``type`` "button"
                        attr.``class`` "questions-delete"
                        "data-testid" => "questions-delete"
                        attr.disabled (model.DeletingId = Some entry.Id)
                        on.click (fun _ -> dispatch (Questions.Message.RequestDelete entry.Id))
                        text (
                            if model.DeletingId = Some entry.Id then
                                Texts.questionsDeleting
                            else
                                Texts.questionsDelete)
                    }
                }
                cond (model.ConfirmingDeleteId = Some entry.Id) <| function
                    | false -> empty ()
                    | true ->
                        div {
                            attr.``class`` "questions-delete-confirm"
                            "data-testid" => "questions-delete-confirm"
                            "role" => "alertdialog"
                            "aria-label" => Texts.questionsDeleteConfirm
                            p { text Texts.questionsDeleteConfirm }
                            div {
                                attr.``class`` "questions-actions"
                                button {
                                    attr.``type`` "button"
                                    attr.``class`` "questions-delete-confirm-action"
                                    "data-testid" => "questions-delete-confirm-action"
                                    attr.disabled model.DeletingId.IsSome
                                    on.click (fun _ -> dispatch Questions.Message.ConfirmDelete)
                                    text Texts.questionsDeleteConfirmAction
                                }
                                button {
                                    attr.``type`` "button"
                                    attr.``class`` "questions-delete-cancel"
                                    "data-testid" => "questions-delete-cancel"
                                    attr.disabled model.DeletingId.IsSome
                                    on.click (fun _ -> dispatch Questions.Message.CancelDelete)
                                    text Texts.questionsDeleteCancel
                                }
                            }
                        }
            }

/// The cloud off-machine confirmation: provider identity, coverage, and the
/// exact preview list of filename + physical page for every passage about to
/// leave the machine. Cancelling preserves the question draft.
let private confirmationDialog (model: Questions.Model) (dispatch: Questions.Message -> unit) : Node =
    cond model.PendingConfirmation <| function
        | None -> empty ()
        | Some preview ->
            div {
                attr.``class`` "questions-confirmation"
                "data-testid" => "questions-confirmation"
                "role" => "alertdialog"
                "aria-label" => Texts.questionsConfirmTitle
                h3 { text Texts.questionsConfirmTitle }
                p { text (Texts.questionsConfirmBody preview.ProviderLabel preview.ServiceHost preview.Model) }
                p {
                    attr.``class`` "questions-confirmation-coverage"
                    "data-testid" => "questions-confirmation-coverage"
                    text (coverageText preview.Coverage)
                }
                p {
                    attr.``class`` "questions-confirmation-passages-heading"
                    text Texts.questionsConfirmPassages
                }
                ul {
                    attr.``class`` "questions-confirmation-passages"
                    "data-testid" => "questions-confirmation-passages"
                    forEach preview.Passages <| fun passage ->
                        li {
                            attr.``class`` "questions-confirmation-passage"
                            "data-testid" => "questions-confirmation-passage"
                            text $"{passage.FileName} · {Texts.pages [ passage.PageNumber ]}"
                        }
                }
                p {
                    attr.``class`` "questions-confirmation-privacy"
                    text Texts.questionsConfirmPrivacyNote
                }
                div {
                    attr.``class`` "questions-actions"
                    button {
                        attr.``type`` "button"
                        attr.``class`` "questions-confirm-send summary-primary"
                        "data-testid" => "questions-confirm-send"
                        attr.disabled model.Asking
                        on.click (fun _ -> dispatch Questions.Message.ConfirmSend)
                        text Texts.questionsConfirmSend
                    }
                    button {
                        attr.``type`` "button"
                        attr.``class`` "questions-confirm-cancel"
                        "data-testid" => "questions-confirm-cancel"
                        attr.disabled model.Asking
                        on.click (fun _ -> dispatch Questions.Message.CancelConfirmation)
                        text Texts.questionsConfirmCancel
                    }
                }
            }

/// Scope selector: the active project (when present), a single document from
/// the supplied library/project documents, or the shared library.
let private scopeSelector
    (model: Questions.Model)
    (documents: Library.Document list)
    (dispatch: Questions.Message -> unit)
    : Node =
    let selectedDocumentValue =
        match model.Scope with
        | Questions.ScopeChoice.Document documentId -> $"{documentId:D}"
        | _ -> ""
    div {
        attr.``class`` "questions-scope"
        "data-testid" => "questions-scope"
        "role" => "group"
        "aria-label" => Texts.questionsScopeLabel
        cond model.ActiveProjectId <| function
            | None -> empty ()
            | Some projectId ->
                let isProject = model.Scope = Questions.ScopeChoice.Project projectId
                button {
                    attr.``type`` "button"
                    attr.``class`` (if isProject then "questions-scope-button active" else "questions-scope-button")
                    "data-testid" => "questions-scope-project"
                    "aria-pressed" => (if isProject then "true" else "false")
                    attr.disabled model.Asking
                    on.click (fun _ -> dispatch (Questions.Message.SetScope (Questions.ScopeChoice.Project projectId)))
                    text Texts.questionsScopeProject
                }
        div {
            attr.``class`` "questions-field questions-document-field"
            label {
                "for" => "questions-document"
                text Texts.questionsScopeDocument
            }
            select {
                attr.id "questions-document"
                attr.``class`` "questions-document-input"
                "data-testid" => "questions-document-picker"
                attr.disabled model.Asking
                attr.value selectedDocumentValue
                on.change (fun event ->
                    match Guid.TryParse(string event.Value) with
                    | true, documentId ->
                        dispatch (Questions.Message.SetScope (Questions.ScopeChoice.Document documentId))
                    | false, _ -> ())
                option {
                    attr.value ""
                    attr.selected (selectedDocumentValue = "")
                    text Texts.chooseDocument
                }
                forEach documents <| fun document ->
                    option {
                        attr.value $"{document.Id:D}"
                        attr.selected (selectedDocumentValue = $"{document.Id:D}")
                        text $"{document.FileName} ({Texts.pageCount document.PageCount})"
                    }
            }
        }
        let isLibrary = model.Scope = Questions.ScopeChoice.Library
        button {
            attr.``type`` "button"
            attr.``class`` (if isLibrary then "questions-scope-button active" else "questions-scope-button")
            "data-testid" => "questions-scope-library"
            "aria-pressed" => (if isLibrary then "true" else "false")
            attr.disabled model.Asking
            on.click (fun _ -> dispatch (Questions.Message.SetScope Questions.ScopeChoice.Library))
            text Texts.questionsScopeLibrary
        }
    }

/// The Perguntas main workspace: scope + question form, notices, cloud
/// confirmation, history list, and the selected entry detail. The provider
/// CTA callback opens the existing summary-provider panel in `App.fs` without
/// touching the question draft held in this model.
let mainView
    (model: Questions.Model)
    (documents: Library.Document list)
    (dispatch: Questions.Message -> unit)
    (openProvider: unit -> unit)
    : Node =
    section {
        attr.``class`` "questions-view"
        "data-testid" => "questions-view"
        "aria-label" => Texts.questionsTitle
        div {
            attr.``class`` "questions-header"
            h2 { text Texts.questionsTitle }
            button {
                attr.``type`` "button"
                attr.``class`` "questions-refresh"
                "data-testid" => "questions-refresh"
                attr.disabled model.Loading
                on.click (fun _ -> dispatch Questions.Message.Refresh)
                text Texts.questionsRefresh
            }
        }
        form {
            attr.``class`` "questions-form"
            "data-testid" => "questions-form"
            "novalidate" => true
            on.submit (fun _ -> dispatch Questions.Message.Submit)
            "onsubmit:preventDefault" => true
            scopeSelector model documents dispatch
            div {
                attr.``class`` "questions-field"
                label {
                    "for" => "questions-question"
                    text Texts.questionsQuestionLabel
                }
                textarea {
                    attr.id "questions-question"
                    attr.``class`` "questions-question-input"
                    "data-testid" => "questions-question"
                    attr.placeholder Texts.questionsQuestionPlaceholder
                    attr.rows "4"
                    attr.disabled model.Asking
                    attr.value model.QuestionDraft
                    on.input (fun event -> dispatch (Questions.Message.UpdateQuestionDraft (string event.Value)))
                }
                p {
                    attr.``class`` "questions-hint"
                    text Texts.questionsQuestionHint
                }
            }
            cond model.Error <| function
                | None -> empty ()
                | Some problem ->
                    p {
                        attr.``class`` "error questions-error"
                        "role" => "alert"
                        "data-testid" => "questions-error"
                        text problem
                    }
            div {
                attr.``class`` "questions-actions questions-form-actions"
                button {
                    attr.``type`` "submit"
                    attr.``class`` "questions-ask summary-primary"
                    "data-testid" => "questions-ask"
                    attr.disabled model.Asking
                    text (if model.Asking then Texts.questionsAsking else Texts.questionsAsk)
                }
                cond model.Asking <| function
                    | false -> empty ()
                    | true ->
                        button {
                            attr.``type`` "button"
                            attr.``class`` "questions-cancel-ask"
                            "data-testid" => "questions-cancel-ask"
                            on.click (fun _ -> dispatch Questions.Message.CancelInFlight)
                            text Texts.questionsCancelAsk
                        }
            }
        }
        cond model.ProviderNotConfiguredNotice <| function
            | false -> empty ()
            | true ->
                div {
                    attr.``class`` "questions-provider-not-configured"
                    "data-testid" => "questions-provider-not-configured"
                    "role" => "alert"
                    p { text Texts.questionsErrorProviderNotConfigured }
                    button {
                        attr.``type`` "button"
                        attr.``class`` "questions-open-provider summary-primary"
                        "data-testid" => "questions-open-provider"
                        on.click (fun _ -> openProvider ())
                        text Texts.configureSummaryProvider
                    }
                }
        cond model.NoEvidenceCoverage <| function
            | None -> empty ()
            | Some coverage ->
                div {
                    attr.``class`` "questions-no-evidence"
                    "data-testid" => "questions-no-evidence"
                    "role" => "status"
                    p { text Texts.questionsNoEvidence }
                    p {
                        attr.``class`` "questions-no-evidence-coverage"
                        "data-testid" => "questions-no-evidence-coverage"
                        text (coverageText coverage)
                    }
                }
        confirmationDialog model dispatch
        cond model.Loading <| function
            | false -> empty ()
            | true ->
                p {
                    attr.``class`` "questions-loading"
                    "data-testid" => "questions-loading"
                    "role" => "status"
                    text Texts.questionsLoading
                }
        cond (not model.Loading && model.Entries.IsEmpty) <| function
            | false -> empty ()
            | true ->
                p {
                    attr.``class`` "questions-empty"
                    "data-testid" => "questions-empty"
                    text Texts.questionsEmpty
                }
        cond model.Entries.IsEmpty <| function
            | true -> empty ()
            | false ->
                ul {
                    attr.``class`` "questions-history"
                    "data-testid" => "questions-history"
                    forEach model.Entries <| fun entry ->
                        li {
                            attr.``class`` (if model.SelectedEntryId = Some entry.Id then "questions-entry selected" else "questions-entry")
                            "data-testid" => "questions-entry"
                            button {
                                attr.``type`` "button"
                                attr.``class`` "questions-entry-open"
                                "data-testid" => "questions-select"
                                "aria-current" => (if model.SelectedEntryId = Some entry.Id then "true" else "false")
                                attr.disabled model.Asking
                                on.click (fun _ -> dispatch (Questions.Message.SelectEntry entry.Id))
                                text entry.Question
                            }
                            small {
                                attr.``class`` "questions-entry-created"
                                text $"{Texts.questionsCreatedAt}: {Texts.dateTime entry.CreatedUtc}"
                            }
                        }
                }
        entryDetail model dispatch
    }
