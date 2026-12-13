/// Modular Bolero view for local full-text PDF retrieval, coverage progress,
/// image-only/no-OCR disclosures, and jump-to-page search results (F008 T006).
module LexScholar.Client.RetrievalView

open Bolero
open Bolero.Html

/// Renders one structured snippet segment strictly through Bolero text nodes (zero raw HTML).
let renderSnippetSegment (segment: Retrieval.SnippetSegment) : Node =
    if segment.IsMatch then
        mark { text segment.Text }
    else
        text segment.Text

/// Indexing progress and failure banner shown whenever documents in scope are pending or failed.
let coverageBanner (model: Retrieval.Model) (coverage: Retrieval.Coverage) (dispatch: Retrieval.Message -> unit) : Node =
    cond (Retrieval.hasIndexingActivity coverage) <| function
        | false -> empty ()
        | true ->
            div {
                attr.``class`` "retrieval-coverage"
                "data-testid" => "retrieval-coverage"
                "role" => "status"
                div {
                    attr.``class`` "retrieval-coverage-text"
                    cond (coverage.PendingDocuments > 0) <| function
                        | true -> p { text (Texts.retrievalIndexingPending coverage.PendingDocuments coverage.TotalDocuments) }
                        | false -> empty ()
                    cond (coverage.FailedDocuments > 0) <| function
                        | true -> p { attr.``class`` "error"; text (Texts.retrievalIndexingFailed coverage.FailedDocuments) }
                        | false -> empty ()
                }
                button {
                    attr.``class`` "retrieval-reindex"
                    attr.``type`` "button"
                    "data-testid" => "retrieval-reindex"
                    attr.disabled model.Reindexing
                    on.click (fun _ -> dispatch (Retrieval.Message.Reindex None))
                    text (if model.Reindexing then Texts.retrievalReindexing else Texts.retrievalReindex)
                }
            }

/// Explicit Brazilian Portuguese disclosure whenever scanned/image-only pages exist in scope (shown on empty and non-empty results).
let noOcrNotice (coverage: Retrieval.Coverage) : Node =
    cond (Retrieval.hasUnreadableContent coverage) <| function
        | false -> empty ()
        | true ->
            div {
                attr.``class`` "retrieval-no-ocr-notice"
                "data-testid" => "retrieval-no-ocr-notice"
                "role" => "note"
                p {
                    text (Texts.retrievalNoOcrNotice coverage.UnreadablePages coverage.DocumentsWithUnreadablePages coverage.FullyUnreadableDocuments)
                }
            }

/// Optional per-document local index status and unreadable page list.
let documentIndexBanner (docIndex: Retrieval.DocumentIndex) (reindexing: bool) (dispatch: Retrieval.Message -> unit) : Node =
    div {
        attr.``class`` "retrieval-doc-index"
        "data-testid" => "retrieval-doc-index"
        match docIndex.Status with
        | Retrieval.IndexStatus.Pending ->
            p { "role" => "status"; text Texts.retrievalDocIndexPending }
        | Retrieval.IndexStatus.Failed errorCode ->
            concat {
                p { attr.``class`` "error"; "role" => "alert"; text (FailureTexts.retrievalIndexError errorCode) }
                button {
                    attr.``type`` "button"
                    attr.disabled reindexing
                    on.click (fun _ -> dispatch (Retrieval.Message.Reindex (Some docIndex.DocumentId)))
                    text (if reindexing then Texts.retrievalReindexing else Texts.retrievalReindex)
                }
            }
        | Retrieval.IndexStatus.Indexed ->
            concat {
                p { text (Texts.retrievalDocIndexReady docIndex.ReadablePages docIndex.TotalPages) }
                cond (not docIndex.UnreadablePageNumbers.IsEmpty) <| function
                    | true ->
                        p {
                            attr.``class`` "retrieval-no-ocr-notice"
                            "data-testid" => "retrieval-doc-no-ocr"
                            text (Texts.retrievalDocUnreadablePages docIndex.UnreadablePageNumbers)
                        }
                    | false -> empty ()
            }
    }

let private scopeToggle (model: Retrieval.Model) (dispatch: Retrieval.Message -> unit) : Node =
    div {
        attr.``class`` "retrieval-scope"
        "role" => "group"
        "aria-label" => Texts.retrievalScopeLabel
        cond model.ActiveProjectId <| function
            | Some projectId ->
                let isProject = model.Scope = Retrieval.Scope.Project projectId
                button {
                    attr.``type`` "button"
                    attr.``class`` (if isProject then "retrieval-scope-button active" else "retrieval-scope-button")
                    "data-testid" => "retrieval-scope-project"
                    "aria-pressed" => (if isProject then "true" else "false")
                    on.click (fun _ -> dispatch (Retrieval.Message.SetScope (Retrieval.Scope.Project projectId)))
                    text Texts.retrievalScopeProject
                }
            | None -> empty ()
        let isLibrary = model.Scope = Retrieval.Scope.Library
        button {
            attr.``type`` "button"
            attr.``class`` (if isLibrary then "retrieval-scope-button active" else "retrieval-scope-button")
            "data-testid" => "retrieval-scope-library"
            "aria-pressed" => (if isLibrary then "true" else "false")
            on.click (fun _ -> dispatch (Retrieval.Message.SetScope Retrieval.Scope.Library))
            text Texts.retrievalScopeLibrary
        }
        cond model.Scope <| function
            | Retrieval.Scope.Document _ ->
                button {
                    attr.``type`` "button"
                    attr.``class`` "retrieval-scope-clear"
                    "data-testid" => "retrieval-scope-clear-doc"
                    on.click (fun _ -> dispatch Retrieval.Message.ClearDocumentScope)
                    text Texts.retrievalClearDocumentScope
                }
            | Retrieval.Scope.Library
            | Retrieval.Scope.Project _ -> empty ()
    }

let private searchForm (model: Retrieval.Model) (dispatch: Retrieval.Message -> unit) : Node =
    form {
        attr.``class`` "retrieval-form"
        "novalidate" => true
        on.submit (fun _ -> dispatch Retrieval.Message.SubmitSearch)
        "onsubmit:preventDefault" => true
        div {
            attr.``class`` "retrieval-input-row"
            label {
                "for" => "retrieval-query"
                text Texts.retrievalQueryLabel
            }
            input {
                attr.id "retrieval-query"
                attr.``type`` "search"
                attr.``class`` "retrieval-query-input"
                "data-testid" => "retrieval-query"
                attr.placeholder Texts.retrievalQueryPlaceholder
                attr.value model.QueryDraft
                on.input (fun event -> dispatch (Retrieval.Message.EditQuery (string event.Value)))
            }
            button {
                attr.``type`` "submit"
                attr.``class`` "retrieval-submit"
                "data-testid" => "retrieval-submit"
                attr.disabled model.Searching
                text (if model.Searching then Texts.retrievalSearching else Texts.retrievalSubmit)
            }
        }
        p { attr.``class`` "muted retrieval-hint"; text Texts.retrievalQueryHint }
        scopeToggle model dispatch
    }

let private hitItem (hit: Retrieval.SearchHit) : Node =
    li {
        attr.``class`` "retrieval-hit"
        "data-testid" => "retrieval-hit"
        div {
            attr.``class`` "retrieval-hit-header"
            strong { attr.``class`` "retrieval-hit-file"; text hit.OriginalFileName }
            span {
                attr.``class`` "retrieval-page-badge"
                text (Texts.retrievalPageBadge hit.PageNumber hit.PageCount)
            }
            a {
                attr.``class`` "retrieval-hit-link"
                "data-testid" => "retrieval-hit-link"
                attr.href hit.PageUrl
                attr.target "_blank"
                attr.rel "noopener noreferrer"
                text (Texts.retrievalOpenPage hit.PageNumber)
            }
        }
        p {
            attr.``class`` "retrieval-snippet"
            forEach hit.Snippet renderSnippetSegment
        }
    }

let private paginationControls (model: Retrieval.Model) (response: Retrieval.SearchResponse) (dispatch: Retrieval.Message -> unit) : Node =
    cond (response.TotalHits > response.Limit) <| function
        | false -> empty ()
        | true ->
            nav {
                attr.``class`` "retrieval-pagination"
                "aria-label" => Texts.retrievalPaginationLabel
                button {
                    attr.``type`` "button"
                    "data-testid" => "retrieval-prev"
                    attr.disabled (model.Searching || not (Retrieval.hasPreviousPage model))
                    on.click (fun _ -> dispatch Retrieval.Message.PreviousPage)
                    text Texts.retrievalPreviousPage
                }
                span {
                    attr.``class`` "retrieval-page-indicator"
                    text (Texts.retrievalPageIndicator (Retrieval.currentPageNumber response) (Retrieval.totalPagesCount response))
                }
                button {
                    attr.``type`` "button"
                    "data-testid" => "retrieval-next"
                    attr.disabled (model.Searching || not (Retrieval.hasNextPage model))
                    on.click (fun _ -> dispatch Retrieval.Message.NextPage)
                    text Texts.retrievalNextPage
                }
            }

let private resultsSection (model: Retrieval.Model) (dispatch: Retrieval.Message -> unit) : Node =
    cond model.Response <| function
        | None -> empty ()
        | Some response ->
            cond response.Hits.IsEmpty <| function
                | true ->
                    div {
                        attr.``class`` "retrieval-empty"
                        "data-testid" => "retrieval-empty"
                        p { text (Texts.retrievalEmptyResults response.Query) }
                        p { attr.``class`` "muted"; text Texts.retrievalEmptyHint }
                    }
                | false ->
                    div {
                        attr.``class`` "retrieval-results-wrap"
                        p {
                            attr.``class`` "retrieval-results-count"
                            text (Texts.retrievalResultsCount response.TotalHits)
                        }
                        ol {
                            attr.``class`` "retrieval-results"
                            "data-testid" => "retrieval-results"
                            forEach response.Hits hitItem
                        }
                        paginationControls model response dispatch
                    }

/// Partial-coverage disclosure shown when a summary covered fewer pages than the document has.
let partialCoverageBanner (pagesCoveredCount: int) (totalPages: int) : Node =
    cond (pagesCoveredCount < totalPages) <| function
        | false -> empty ()
        | true ->
            div {
                attr.``class`` "retrieval-partial-coverage"
                "data-testid" => "partial-coverage-banner"
                "role" => "note"
                p { text (Texts.partialCoverageNotice pagesCoveredCount totalPages) }
            }

let private selectorHitItem (model: Retrieval.Model) (dispatch: Retrieval.Message -> unit) (hit: Retrieval.SearchHit) : Node =
    li {
        attr.``class`` "retrieval-selection-hit"
        "data-testid" => "retrieval-selection-hit"
        label {
            attr.``class`` "retrieval-selection-hit-label"
            input {
                attr.``type`` "checkbox"
                "data-testid" => "retrieval-page-checkbox"
                "checked" => Set.contains hit.PageNumber model.SelectedPages
                on.change (fun _ -> dispatch (Retrieval.Message.TogglePage hit.PageNumber))
            }
            text (Texts.selectPageLabel hit.PageNumber)
        }
        span {
            attr.``class`` "retrieval-page-badge"
            text (Texts.retrievalPageBadge hit.PageNumber hit.PageCount)
        }
        a {
            attr.``class`` "retrieval-hit-link"
            "data-testid" => "retrieval-hit-link"
            attr.href hit.PageUrl
            attr.target "_blank"
            attr.rel "noopener noreferrer"
            text (Texts.retrievalOpenPage hit.PageNumber)
        }
        cond (not hit.Snippet.IsEmpty) <| function
            | false -> empty ()
            | true ->
                p {
                    attr.``class`` "retrieval-snippet"
                    forEach hit.Snippet renderSnippetSegment
                }
    }

/// In-document search and bounded page selection for large (>100-page) documents (F008 US2).
/// All copy is Brazilian Portuguese and all hit text renders as plain text (zero raw HTML).
let largeDocumentSelector (documentId: System.Guid) (totalPages: int) (model: Retrieval.Model) (docIndex: Retrieval.DocumentIndex option) (dispatch: Retrieval.Message -> unit) : Node =
    let effectiveTotalPages =
        match docIndex with
        | Some info when info.DocumentId = documentId && info.TotalPages > 0 -> info.TotalPages
        | _ -> totalPages
    let unreadablePageNumbers =
        match docIndex with
        | Some info when info.DocumentId = documentId -> info.UnreadablePageNumbers
        | _ -> []
    let selectedUnreadable = Retrieval.selectedUnreadablePages unreadablePageNumbers model.SelectedPages
    let documentResponse =
        match model.Response with
        | Some response when response.Scope = Retrieval.Scope.Document documentId -> Some response
        | _ -> None
    section {
        attr.``class`` "retrieval-large-selector"
        "data-testid" => "large-document-selector"
        "aria-label" => Texts.largeDocumentSelectorTitle
        h3 { text Texts.largeDocumentSelectorTitle }
        form {
            attr.``class`` "retrieval-selector-search"
            "novalidate" => true
            on.submit (fun _ -> dispatch (Retrieval.Message.SubmitDocumentSearch documentId))
            "onsubmit:preventDefault" => true
            label {
                "for" => "retrieval-large-query"
                text Texts.largeDocumentSearchLabel
            }
            input {
                attr.id "retrieval-large-query"
                attr.``type`` "search"
                attr.``class`` "retrieval-query-input"
                "data-testid" => "retrieval-large-query"
                attr.placeholder Texts.largeDocumentSearchPlaceholder
                attr.value model.QueryDraft
                on.input (fun event -> dispatch (Retrieval.Message.EditQuery (string event.Value)))
            }
            button {
                attr.``type`` "submit"
                attr.``class`` "retrieval-submit"
                "data-testid" => "retrieval-large-submit"
                attr.disabled model.Searching
                text (if model.Searching then Texts.retrievalSearching else Texts.retrievalSubmit)
            }
        }
        cond model.SearchError <| function
            | Some problem ->
                p {
                    attr.``class`` "error"
                    "role" => "alert"
                    "data-testid" => "retrieval-large-search-error"
                    text (FailureTexts.retrievalProblem problem)
                }
            | None -> empty ()
        cond documentResponse <| function
            | None -> empty ()
            | Some response ->
                let docHits = response.Hits |> List.filter (fun hit -> hit.DocumentId = documentId)
                cond docHits.IsEmpty <| function
                    | true ->
                        div {
                            attr.``class`` "retrieval-empty"
                            "data-testid" => "retrieval-large-empty"
                            p { text (Texts.retrievalEmptyResults response.Query) }
                        }
                    | false ->
                        div {
                            attr.``class`` "retrieval-selection-hits"
                            button {
                                attr.``type`` "button"
                                attr.``class`` "retrieval-select-hits"
                                "data-testid" => "retrieval-select-hit-pages"
                                on.click (fun _ -> dispatch Retrieval.Message.SelectHitPages)
                                text Texts.selectHitPages
                            }
                            ul {
                                attr.``class`` "retrieval-selection-hits-list"
                                "data-testid" => "retrieval-selection-hits"
                                forEach docHits (selectorHitItem model dispatch)
                            }
                        }
        div {
            attr.``class`` "retrieval-range-selection"
            label {
                "for" => "retrieval-range-expression"
                text Texts.rangeExpressionLabel
            }
            input {
                attr.id "retrieval-range-expression"
                attr.``type`` "text"
                attr.``class`` "retrieval-range-input"
                "data-testid" => "retrieval-range-expression"
                attr.placeholder Texts.rangeExpressionPlaceholder
                attr.value model.RangeExpression
                on.input (fun event -> dispatch (Retrieval.Message.EditRangeExpression (string event.Value)))
            }
            p { attr.``class`` "muted retrieval-hint"; text Texts.rangeExpressionHint }
            button {
                attr.``type`` "button"
                attr.``class`` "retrieval-apply-range"
                "data-testid" => "retrieval-apply-range"
                on.click (fun _ -> dispatch (Retrieval.Message.ApplyRangeExpression effectiveTotalPages))
                text Texts.applyRangeExpression
            }
        }
        p {
            attr.``class`` "retrieval-selected-counter"
            "data-testid" => "retrieval-selected-counter"
            "role" => "status"
            text (Texts.selectedPagesCounter model.SelectedPages.Count)
        }
        cond model.SelectionError <| function
            | Some error ->
                p {
                    attr.``class`` "error"
                    "role" => "alert"
                    "data-testid" => "retrieval-selection-error"
                    text (FailureTexts.pageSelectionError error)
                }
            | None -> empty ()
        cond (not selectedUnreadable.IsEmpty) <| function
            | false -> empty ()
            | true ->
                p {
                    attr.``class`` "error retrieval-selected-unreadable"
                    "role" => "alert"
                    "data-testid" => "retrieval-selected-unreadable"
                    text (Texts.selectedUnreadableWarning selectedUnreadable)
                }
        button {
            attr.``type`` "button"
            attr.``class`` "retrieval-clear-selection"
            "data-testid" => "retrieval-clear-selection"
            attr.disabled model.SelectedPages.IsEmpty
            on.click (fun _ -> dispatch Retrieval.Message.ClearSelectedPages)
            text Texts.clearSelectedPages
        }
    }

/// Top-level local retrieval workspace view.
let view (model: Retrieval.Model) (dispatch: Retrieval.Message -> unit) : Node =
    section {
        attr.``class`` "retrieval-view"
        "data-testid" => "retrieval-view"
        "aria-label" => Texts.retrievalTitle
        h2 { text Texts.retrievalTitle }
        searchForm model dispatch
        cond model.SearchError <| function
            | Some problem ->
                p {
                    attr.``class`` "error"
                    "role" => "alert"
                    "data-testid" => "retrieval-error"
                    text (FailureTexts.retrievalProblem problem)
                }
            | None -> empty ()
        cond model.ReindexNotice <| function
            | Some count ->
                p {
                    attr.``class`` "retrieval-reindex-notice"
                    "role" => "status"
                    text (Texts.retrievalReindexEnqueued count)
                }
            | None -> empty ()
        cond model.ReindexError <| function
            | Some problem ->
                p {
                    attr.``class`` "error"
                    "role" => "alert"
                    text (FailureTexts.retrievalProblem problem)
                }
            | None -> empty ()
        cond model.CoverageError <| function
            | Some problem ->
                p {
                    attr.``class`` "error"
                    "role" => "alert"
                    text (FailureTexts.retrievalProblem problem)
                }
            | None -> empty ()
        cond (Retrieval.effectiveCoverage model) <| function
            | Some coverage ->
                concat {
                    coverageBanner model coverage dispatch
                    noOcrNotice coverage
                }
            | None -> empty ()
        resultsSection model dispatch
    }
