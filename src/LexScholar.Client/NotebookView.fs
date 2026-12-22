/// Modular Bolero view for the project notebook (F010 T006/T007, US1): sidebar
/// entry, notes list, safe structured block rendering, draft form with the PDF
/// citation picker, clickable new-tab citations, and inline delete
/// confirmation. Every researcher text renders strictly through Bolero `text`
/// nodes — zero raw HTML — so markup such as `<script>` stays literal text.
module LexScholar.Client.NotebookView

open System
open Bolero
open Bolero.Html
open LexScholar.Domain

/// Renders one safe structured block. Headings, lists, quotes, and paragraphs
/// carry plain text only; the text is never interpreted as HTML.
let renderBlock (block: NoteBlock) : Node =
    match block with
    | NoteBlock.Heading (level, content) ->
        match level with
        | 1 ->
            h3 {
                attr.``class`` "notebook-block-heading"
                "data-testid" => "notebook-block"
                text content
            }
        | 2 ->
            h4 {
                attr.``class`` "notebook-block-heading"
                "data-testid" => "notebook-block"
                text content
            }
        | _ ->
            h5 {
                attr.``class`` "notebook-block-heading"
                "data-testid" => "notebook-block"
                text content
            }
    | NoteBlock.BulletList items ->
        ul {
            attr.``class`` "notebook-block-list"
            "data-testid" => "notebook-block"
            forEach items <| fun item -> li { text item }
        }
    | NoteBlock.Quote lines ->
        blockquote {
            attr.``class`` "notebook-block-quote"
            "data-testid" => "notebook-block"
            text (String.concat Texts.space lines)
        }
    | NoteBlock.Paragraph lines ->
        p {
            attr.``class`` "notebook-block-paragraph"
            "data-testid" => "notebook-block"
            text (String.concat Texts.space lines)
        }

/// One resolved citation as plain text: snapshotted file name, page formatted
/// with `Texts.pages`, and the optional researcher label.
let private citationText (citation: ResolvedNoteCitation) : string =
    let label = citation.Label |> Option.map (fun value -> $" — {value}") |> Option.defaultValue ""
    $"{citation.DocumentFileName} · {Texts.pages [ citation.PageNumber ]}{label}"

/// Distinct Portuguese status badge for historical citations (`Available`
/// citations carry no badge).
let private citationStatusBadge (citation: ResolvedNoteCitation) : Node =
    let statusText = Texts.notebookCitationStatusText citation.Status
    cond (String.IsNullOrEmpty statusText) <| function
        | true -> empty ()
        | false ->
            let statusClass =
                match citation.Status with
                | CitationStatus.Unassociated -> " notebook-citation-status-unassociated"
                | CitationStatus.DocumentDeleted -> " notebook-citation-status-deleted"
                | CitationStatus.Available -> ""
            span {
                attr.``class`` $"notebook-citation-status{statusClass}"
                "data-testid" => "notebook-citation-status"
                text statusText
            }

/// One citation in reading mode: a clickable new-tab PDF link whenever the
/// document still exists in the library (available or unassociated), and
/// preserved non-clickable text when the document was deleted.
let private readingCitation (citation: ResolvedNoteCitation) : Node =
    li {
        attr.``class`` "notebook-citation"
        "data-testid" => "notebook-citation"
        cond citation.ContentUrl <| function
            | Some url ->
                a {
                    attr.``class`` "notebook-citation-link"
                    "data-testid" => "notebook-citation-link"
                    attr.href url
                    attr.target "_blank"
                    attr.rel "noopener noreferrer"
                    text (citationText citation)
                }
            | None ->
                span {
                    attr.``class`` "notebook-citation-text notebook-citation-deleted"
                    "data-testid" => "notebook-citation-text"
                    text (citationText citation)
                }
        citationStatusBadge citation
    }

let private citationsList (testId: string) (cssClass: string) (citations: ResolvedNoteCitation list) : Node =
    cond citations.IsEmpty <| function
        | true -> empty ()
        | false ->
            ul {
                attr.``class`` cssClass
                "data-testid" => testId
                forEach citations readingCitation
            }

/// The reading detail of the selected note: title, safe blocks, timestamps,
/// citations, and edit/delete actions with inline delete confirmation.
let private readingDetail (model: Notebook.Model) (dispatch: Notebook.Message -> unit) : Node =
    cond (Notebook.selectedNote model) <| function
        | None -> empty ()
        | Some note ->
            article {
                attr.``class`` "notebook-reading"
                "data-testid" => "notebook-reading"
                h3 {
                    attr.``class`` "notebook-reading-title"
                    text note.Title
                }
                div {
                    attr.``class`` "notebook-blocks"
                    forEach (Notebook.parseBlocks note.Body) renderBlock
                }
                p {
                    attr.``class`` "notebook-meta notebook-created"
                    "data-testid" => "notebook-created"
                    text $"{Texts.notebookCreatedAt}: {Texts.dateTime note.CreatedUtc}"
                }
                p {
                    attr.``class`` "notebook-meta notebook-updated"
                    "data-testid" => "notebook-updated"
                    text $"{Texts.notebookUpdatedAt}: {Texts.dateTime note.UpdatedUtc}"
                }
                citationsList "notebook-citations" "notebook-citations" note.Citations
                div {
                    attr.``class`` "notebook-actions"
                    button {
                        attr.``type`` "button"
                        attr.``class`` "notebook-edit"
                        "data-testid" => "notebook-edit"
                        attr.disabled model.Busy
                        on.click (fun _ -> dispatch (Notebook.Message.StartEdit note.Id))
                        text Texts.notebookEdit
                    }
                    button {
                        attr.``type`` "button"
                        attr.``class`` "notebook-delete"
                        "data-testid" => "notebook-delete"
                        attr.disabled model.Busy
                        on.click (fun _ -> dispatch (Notebook.Message.RequestDelete note.Id))
                        text Texts.notebookDelete
                    }
                }
                cond (model.ConfirmingDelete = Some note.Id) <| function
                    | false -> empty ()
                    | true ->
                        div {
                            attr.``class`` "notebook-delete-confirm"
                            "data-testid" => "notebook-delete-confirm"
                            "role" => "alertdialog"
                            "aria-label" => Texts.notebookDeleteConfirm
                            p { text Texts.notebookDeleteConfirm }
                            div {
                                attr.``class`` "notebook-actions"
                                button {
                                    attr.``type`` "button"
                                    attr.``class`` "notebook-delete-confirm-action"
                                    "data-testid" => "notebook-delete-confirm-action"
                                    attr.disabled model.Busy
                                    on.click (fun _ -> dispatch Notebook.Message.ConfirmDelete)
                                    text Texts.notebookDeleteConfirmAction
                                }
                                button {
                                    attr.``type`` "button"
                                    attr.``class`` "notebook-delete-cancel"
                                    "data-testid" => "notebook-delete-cancel"
                                    attr.disabled model.Busy
                                    on.click (fun _ -> dispatch Notebook.Message.CancelDelete)
                                    text Texts.notebookDeleteCancel
                                }
                            }
                        }
            }

/// The PDF citation picker: project-PDF select with page counts, page-number
/// and optional label inputs, and the add button. Builder errors render
/// inline while the draft and builder inputs stay bound to `model.Draft`.
let private citationBuilder (model: Notebook.Model) (dispatch: Notebook.Message -> unit) : Node =
    let noDocuments = model.ProjectDocuments.IsEmpty
    let disabled = model.Busy || noDocuments
    let selectedValue =
        model.Draft.BuilderDocumentId
        |> Option.map (fun id -> $"{id:D}")
        |> Option.defaultValue ""
    div {
        attr.``class`` "notebook-citation-builder"
        "data-testid" => "notebook-citation-builder"
        cond noDocuments <| function
            | false -> empty ()
            | true ->
                p {
                    attr.``class`` "notebook-citation-empty"
                    "data-testid" => "notebook-citation-no-documents"
                    text Texts.notebookNoDocumentsToCite
                }
        div {
            attr.``class`` "notebook-citation-fields"
            div {
                attr.``class`` "notebook-field notebook-citation-field"
                label {
                    "for" => "notebook-citation-document"
                    text Texts.notebookCitationDocumentLabel
                }
                select {
                    attr.id "notebook-citation-document"
                    attr.``class`` "notebook-citation-document-input"
                    "data-testid" => "notebook-citation-document"
                    attr.disabled disabled
                    attr.value selectedValue
                    on.change (fun event ->
                        let raw = string event.Value
                        let documentId =
                            match Guid.TryParse(raw) with
                            | true, parsed -> Some parsed
                            | _ -> None
                        dispatch (Notebook.Message.EditBuilderDocument documentId))
                    option {
                        attr.value ""
                        attr.selected model.Draft.BuilderDocumentId.IsNone
                        text Texts.chooseDocument
                    }
                    forEach model.ProjectDocuments <| fun document ->
                        option {
                            attr.value $"{document.DocumentId:D}"
                            attr.selected (model.Draft.BuilderDocumentId = Some document.DocumentId)
                            text $"{document.FileName} ({Texts.pageCount document.PageCount})"
                        }
                }
            }
            div {
                attr.``class`` "notebook-field notebook-citation-field"
                label {
                    "for" => "notebook-citation-page"
                    text Texts.notebookCitationPageLabel
                }
                input {
                    attr.id "notebook-citation-page"
                    attr.``type`` "number"
                    attr.min "1"
                    attr.``class`` "notebook-citation-page-input"
                    "data-testid" => "notebook-citation-page"
                    attr.placeholder Texts.notebookCitationPagePlaceholder
                    attr.disabled disabled
                    attr.value model.Draft.BuilderPageText
                    on.input (fun event -> dispatch (Notebook.Message.EditBuilderPage (string event.Value)))
                }
            }
            div {
                attr.``class`` "notebook-field notebook-citation-field"
                label {
                    "for" => "notebook-citation-label"
                    text Texts.notebookCitationLabelLabel
                }
                input {
                    attr.id "notebook-citation-label"
                    attr.``type`` "text"
                    attr.``class`` "notebook-citation-label-input"
                    "data-testid" => "notebook-citation-label"
                    attr.placeholder Texts.notebookCitationLabelPlaceholder
                    attr.disabled disabled
                    attr.value (model.Draft.BuilderLabel |> Option.defaultValue "")
                    on.input (fun event -> dispatch (Notebook.Message.EditBuilderLabel (string event.Value)))
                }
            }
            button {
                attr.``type`` "button"
                attr.``class`` "notebook-add-citation"
                "data-testid" => "notebook-add-citation"
                attr.disabled disabled
                on.click (fun _ -> dispatch Notebook.Message.AddBuilderCitation)
                text Texts.notebookAddCitation
            }
        }
        cond model.BuilderError <| function
            | Some problem ->
                p {
                    attr.``class`` "error notebook-citation-error notebook-builder-error"
                    "role" => "alert"
                    "data-testid" => "notebook-builder-error"
                    text (FailureTexts.notebookProblem problem)
                }
            | None -> empty ()
    }

/// The create/edit draft form. Validation errors preserve the draft: the
/// fields stay bound to `model.Draft`, so a rejected save loses nothing.
let private draftForm (model: Notebook.Model) (dispatch: Notebook.Message -> unit) : Node =
    let heading =
        match model.Mode with
        | Notebook.Mode.Creating -> Texts.notebookNew
        | Notebook.Mode.Editing -> Texts.notebookEditing
        | Notebook.Mode.Reading -> Texts.notebookTitle
    form {
        attr.``class`` "notebook-form"
        "data-testid" => "notebook-form"
        "novalidate" => true
        on.submit (fun _ -> dispatch Notebook.Message.SaveDraft)
        "onsubmit:preventDefault" => true
        h3 { attr.``class`` "notebook-form-heading"; text heading }
        div {
            attr.``class`` "notebook-field"
            label {
                "for" => "notebook-title"
                text Texts.notebookTitleLabel
            }
            input {
                attr.id "notebook-title"
                attr.``type`` "text"
                attr.``class`` "notebook-title-input"
                "data-testid" => "notebook-title"
                attr.placeholder Texts.notebookTitlePlaceholder
                attr.disabled model.Busy
                attr.value model.Draft.Title
                on.input (fun event -> dispatch (Notebook.Message.EditTitle (string event.Value)))
            }
        }
        div {
            attr.``class`` "notebook-field"
            label {
                "for" => "notebook-body"
                text Texts.notebookBodyLabel
            }
            textarea {
                attr.id "notebook-body"
                attr.``class`` "notebook-body-input"
                "data-testid" => "notebook-body"
                attr.placeholder Texts.notebookBodyPlaceholder
                attr.rows "10"
                attr.disabled model.Busy
                attr.value model.Draft.Body
                on.input (fun event -> dispatch (Notebook.Message.EditBody (string event.Value)))
            }
        }
        div {
            attr.``class`` "notebook-citation-section"
            p { attr.``class`` "notebook-citations-heading"; text Texts.notebookCitations }
            cond model.Draft.Citations.IsEmpty <| function
                | true -> empty ()
                | false ->
                    ul {
                        attr.``class`` "notebook-draft-citations"
                        "data-testid" => "notebook-draft-citations"
                        forEach model.Draft.Citations <| fun citation ->
                            li {
                                attr.``class`` "notebook-citation"
                                "data-testid" => "notebook-citation"
                                span { attr.``class`` "notebook-citation-text"; text (citationText citation) }
                                citationStatusBadge citation
                                button {
                                    attr.``type`` "button"
                                    attr.``class`` "notebook-remove-citation"
                                    "data-testid" => "notebook-remove-citation"
                                    "aria-label" => Texts.notebookRemoveCitation
                                    attr.disabled model.Busy
                                    on.click (fun _ ->
                                        dispatch (Notebook.Message.RemoveDraftCitation (citation.DocumentId, citation.PageNumber)))
                                    text Texts.notebookRemoveCitation
                                }
                            }
                    }
            citationBuilder model dispatch
        }
        div {
            attr.``class`` "notebook-actions notebook-form-actions"
            button {
                attr.``type`` "submit"
                attr.``class`` "notebook-save summary-primary"
                "data-testid" => "notebook-save"
                attr.disabled model.Busy
                text (
                    if model.Busy then Texts.notebookSaving
                    elif model.Mode = Notebook.Mode.Creating then Texts.notebookCreate
                    else Texts.notebookSave
                )
            }
            button {
                attr.``type`` "button"
                attr.``class`` "notebook-cancel"
                "data-testid" => "notebook-cancel"
                attr.disabled model.Busy
                on.click (fun _ -> dispatch Notebook.Message.CancelDraft)
                text Texts.cancel
            }
        }
    }

/// The Caderno sidebar entry: flat nav row with icon and note count badge.
let sidebar (model: Notebook.Model) (dispatch: Notebook.Message -> unit) : Node =
    div {
        attr.``class`` (if model.ViewerOpen then "notebook-section selected" else "notebook-section")
        "data-testid" => "notebook-sidebar"
        "aria-label" => Texts.notebookTitle
        button {
            attr.``type`` "button"
            attr.``class`` (if model.ViewerOpen then "notebook-open library-navigation selected" else "notebook-open library-navigation")
            "data-testid" => "notebook-open"
            "aria-label" => Texts.notebookTitle
            "title" => Texts.notebookTitle
            "aria-pressed" => (if model.ViewerOpen then "true" else "false")
            attr.disabled model.ProjectId.IsNone
            on.click (fun _ -> dispatch (Notebook.Message.SetViewerOpen (not model.ViewerOpen)))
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
                elt "path" { "d" => "M12 20h9 M16.5 3.5a2.121 2.121 0 0 1 3 3L7 19l-4 1 1-4L16.5 3.5z" }
            }
            span { attr.``class`` "nav-label"; text Texts.notebookTitle }
            small {
                attr.``class`` "notebook-count library-count"
                "data-testid" => "notebook-count"
                text (string model.Notes.Length)
            }
        }
    }

/// The top-level notebook workspace: notes list plus reading detail or draft form.
let mainView (model: Notebook.Model) (dispatch: Notebook.Message -> unit) : Node =
    section {
        attr.``class`` "notebook-view"
        "data-testid" => "notebook-view"
        "aria-label" => Texts.notebookTitle
        div {
            attr.``class`` "notebook-header"
            h2 { text Texts.notebookTitle }
            cond (model.Mode = Notebook.Mode.Reading) <| function
                | false -> empty ()
                | true ->
                    button {
                        attr.``type`` "button"
                        attr.``class`` "notebook-new"
                        "data-testid" => "notebook-new"
                        attr.disabled (model.Busy || model.ProjectId.IsNone)
                        on.click (fun _ -> dispatch Notebook.Message.StartCreate)
                        text Texts.notebookNew
                    }
            button {
                attr.``type`` "button"
                attr.``class`` "notebook-close"
                "data-testid" => "notebook-close"
                on.click (fun _ -> dispatch (Notebook.Message.SetViewerOpen false))
                text Texts.notebookClose
            }
        }
        cond model.Loading <| function
            | true ->
                p {
                    attr.``class`` "notebook-loading"
                    "data-testid" => "notebook-loading"
                    "role" => "status"
                    text Texts.notebookLoading
                }
            | false -> empty ()
        cond model.Error <| function
            | Some problem ->
                p {
                    attr.``class`` "error notebook-error"
                    "role" => "alert"
                    "data-testid" => "notebook-error"
                    text (FailureTexts.notebookProblem problem)
                }
            | None -> empty ()
        cond (not model.Loading && model.Notes.IsEmpty && model.Mode = Notebook.Mode.Reading) <| function
            | true ->
                p {
                    attr.``class`` "notebook-empty"
                    "data-testid" => "notebook-empty"
                    text Texts.notebookEmpty
                }
            | false -> empty ()
        cond model.Notes.IsEmpty <| function
            | true -> empty ()
            | false ->
                ul {
                    attr.``class`` "notebook-list"
                    "data-testid" => "notebook-list"
                    forEach model.Notes <| fun note ->
                        li {
                            attr.``class`` (if model.SelectedNoteId = Some note.Id then "notebook-item selected" else "notebook-item")
                            "data-testid" => "notebook-item"
                            button {
                                attr.``type`` "button"
                                attr.``class`` "notebook-item-open item-open"
                                "data-testid" => "notebook-select"
                                "aria-current" => (if model.SelectedNoteId = Some note.Id then "true" else "false")
                                attr.disabled model.Busy
                                on.click (fun _ -> dispatch (Notebook.Message.SelectNote note.Id))
                                text note.Title
                            }
                            small {
                                attr.``class`` "notebook-item-updated"
                                text $"{Texts.notebookUpdatedAt}: {Texts.dateTime note.UpdatedUtc}"
                            }
                        }
                }
        match model.Mode with
        | Notebook.Mode.Reading -> readingDetail model dispatch
        | Notebook.Mode.Creating
        | Notebook.Mode.Editing -> draftForm model dispatch
    }
