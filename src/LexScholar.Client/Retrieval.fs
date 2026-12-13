/// Pure Elmish state machine for local full-text PDF retrieval and indexing status (F008 T006).
module LexScholar.Client.Retrieval

open System
open LexScholar.Domain

[<Literal>]
let defaultLimit = 20

[<Literal>]
let maximumOffset = 10_000

[<RequireQualifiedAccess>]
type Scope =
    | Library
    | Project of projectId: Guid
    | Document of documentId: Guid

type SnippetSegment =
    { Text: string
      IsMatch: bool }

type SearchHit =
    { DocumentId: Guid
      OriginalFileName: string
      PageCount: int
      PageNumber: int
      ContentUrl: string
      PageUrl: string
      Score: float
      Snippet: SnippetSegment list }

type Coverage =
    { TotalDocuments: int
      IndexedDocuments: int
      PendingDocuments: int
      FailedDocuments: int
      UnreadablePages: int
      DocumentsWithUnreadablePages: int
      FullyUnreadableDocuments: int }

type SearchResponse =
    { Query: string
      Scope: Scope
      TotalHits: int
      Limit: int
      Offset: int
      Hits: SearchHit list
      Coverage: Coverage }

[<RequireQualifiedAccess>]
type IndexStatus =
    | Pending
    | Indexed
    | Failed of errorCode: string

type DocumentIndex =
    { DocumentId: Guid
      Status: IndexStatus
      TotalPages: int
      IndexedPages: int
      ReadablePages: int
      UnreadablePages: int
      UnreadablePageNumbers: int list
      UpdatedUtc: DateTimeOffset option }

[<RequireQualifiedAccess>]
type RetrievalProblem =
    | InvalidQuery of reason: string
    | InvalidScope
    | InvalidPagination
    | ProjectNotFound
    | DocumentNotFound
    | Transport

type Model =
    { ActiveProjectId: Guid option
      Scope: Scope
      QueryDraft: string
      SubmittedQuery: string option
      Limit: int
      Offset: int
      Searching: bool
      SearchRequest: int
      Response: SearchResponse option
      SearchError: RetrievalProblem option
      Coverage: Coverage option
      CoverageLoading: bool
      CoverageRequest: int
      CoverageError: RetrievalProblem option
      Reindexing: bool
      ReindexNotice: int option
      ReindexError: RetrievalProblem option
      DocumentIndexTarget: Guid option
      DocumentIndex: DocumentIndex option
      DocumentIndexLoading: bool
      DocumentIndexRequest: int
      DocumentIndexError: RetrievalProblem option
      /// Pages selected for a subset summary of a large (>100-page) document.
      SelectedPages: Set<int>
      RangeExpression: string
      SelectionError: PageSelectionError option }

[<RequireQualifiedAccess>]
type Message =
    | EditQuery of string
    | SetScope of Scope
    | SubmitSearch
    | SubmitDocumentSearch of documentId: Guid
    | SearchCompleted of request: int * Result<SearchResponse, RetrievalProblem>
    | NextPage
    | PreviousPage
    | GoToOffset of offset: int
    | LoadCoverage
    | CoverageLoaded of request: int * Result<Coverage, RetrievalProblem>
    | CoveragePollTick of scope: Scope * request: int
    | Reindex of documentId: Guid option
    | Reindexed of Result<int, RetrievalProblem>
    | LoadDocumentIndex of documentId: Guid
    | DocumentIndexLoaded of documentId: Guid * request: int * Result<DocumentIndex, RetrievalProblem>
    | SetActiveProject of Guid option
    | ClearDocumentScope
    | TogglePage of int
    | SelectHitPages
    | EditRangeExpression of string
    | ApplyRangeExpression of totalPages: int
    | ClearSelectedPages

[<RequireQualifiedAccess>]
type Effect =
    | Search of request: int * scope: Scope * query: string * limit: int * offset: int
    | LoadCoverage of scope: Scope * request: int
    | ScheduleCoveragePoll of scope: Scope * request: int
    | Reindex of documentId: Guid option
    | LoadDocumentIndex of documentId: Guid * request: int

let initial : Model =
    { ActiveProjectId = None
      Scope = Scope.Library
      QueryDraft = ""
      SubmittedQuery = None
      Limit = defaultLimit
      Offset = 0
      Searching = false
      SearchRequest = 0
      Response = None
      SearchError = None
      Coverage = None
      CoverageLoading = false
      CoverageRequest = 0
      CoverageError = None
      Reindexing = false
      ReindexNotice = None
      ReindexError = None
      DocumentIndexTarget = None
      DocumentIndex = None
      DocumentIndexLoading = false
      DocumentIndexRequest = 0
      DocumentIndexError = None
      SelectedPages = Set.empty
      RangeExpression = ""
      SelectionError = None }

let problemOfCode (code: string option) (reason: string option) : RetrievalProblem =
    match code with
    | Some "invalid_query" -> RetrievalProblem.InvalidQuery (reason |> Option.defaultValue "no_searchable_terms")
    | Some "invalid_scope" -> RetrievalProblem.InvalidScope
    | Some "invalid_pagination" -> RetrievalProblem.InvalidPagination
    | Some "project_not_found" -> RetrievalProblem.ProjectNotFound
    | Some "document_not_found" -> RetrievalProblem.DocumentNotFound
    | _ -> RetrievalProblem.Transport

let private mapQueryError = function
    | QueryError.EmptyQuery -> RetrievalProblem.InvalidQuery "empty_query"
    | QueryError.QueryTooLong _ -> RetrievalProblem.InvalidQuery "query_too_long"
    | QueryError.NoSearchableTerms -> RetrievalProblem.InvalidQuery "no_searchable_terms"
    | QueryError.TooManyClauses _ -> RetrievalProblem.InvalidQuery "too_many_clauses"

let hasPreviousPage (model: Model) : bool =
    match model.Response with
    | Some response -> response.Offset > 0
    | None -> false

let hasNextPage (model: Model) : bool =
    match model.Response with
    | Some response ->
        let nextOffset = response.Offset + response.Limit
        nextOffset < response.TotalHits && nextOffset <= maximumOffset
    | None -> false

let currentPageNumber (response: SearchResponse) : int =
    (response.Offset / max 1 response.Limit) + 1

let totalPagesCount (response: SearchResponse) : int =
    if response.TotalHits <= 0 then 1
    else ((response.TotalHits - 1) / max 1 response.Limit) + 1

let hasUnreadableContent (coverage: Coverage) : bool =
    coverage.UnreadablePages > 0
    || coverage.DocumentsWithUnreadablePages > 0
    || coverage.FullyUnreadableDocuments > 0

let hasIndexingActivity (coverage: Coverage) : bool =
    coverage.PendingDocuments > 0 || coverage.FailedDocuments > 0

/// Selected pages as an ascending list, ready to carry on a summary effect.
let selectedPagesList (model: Model) : int list = model.SelectedPages |> Set.toList

/// Selected pages that have no readable text layer, ascending.
let selectedUnreadablePages (unreadablePageNumbers: int list) (selectedPages: Set<int>) : int list =
    unreadablePageNumbers
    |> List.filter (fun page -> Set.contains page selectedPages)
    |> List.distinct
    |> List.sort

/// Whether any selected page is unreadable (image-only / no OCR).
let hasSelectedUnreadablePages (unreadablePageNumbers: int list) (selectedPages: Set<int>) : bool =
    not (selectedUnreadablePages unreadablePageNumbers selectedPages).IsEmpty

/// Whether the loaded document index describes a large (>100-page) document.
let isLargeDocument (docIndex: DocumentIndex) : bool =
    docIndex.TotalPages > PageSelection.maximumPages

let effectiveCoverage (model: Model) : Coverage option =
    match model.Coverage, model.Response with
    | Some coverage, _ -> Some coverage
    | None, Some response -> Some response.Coverage
    | None, None -> None

let private fallbackScope (activeProjectId: Guid option) : Scope =
    match activeProjectId with
    | Some projectId -> Scope.Project projectId
    | None -> Scope.Library

let private clearSearchForScope (scope: Scope) (model: Model) : Model * Effect option =
    let searchReq = model.SearchRequest + 1
    let covReq = model.CoverageRequest + 1
    let keepDocIndex =
        match scope, model.DocumentIndexTarget with
        | Scope.Document docId, Some target when docId = target -> true
        | _ -> false
    let updated =
        { model with
            Scope = scope
            SubmittedQuery = None
            Offset = 0
            Searching = false
            SearchRequest = searchReq
            Response = None
            SearchError = None
            Coverage = None
            CoverageLoading = true
            CoverageRequest = covReq
            CoverageError = None
            ReindexNotice = None
            ReindexError = None
            DocumentIndexTarget = if keepDocIndex then model.DocumentIndexTarget else None
            DocumentIndex = if keepDocIndex then model.DocumentIndex else None
            DocumentIndexLoading = if keepDocIndex then model.DocumentIndexLoading else false
            DocumentIndexRequest = if keepDocIndex then model.DocumentIndexRequest else model.DocumentIndexRequest + 1
            DocumentIndexError = if keepDocIndex then model.DocumentIndexError else None
            SelectedPages = Set.empty
            RangeExpression = ""
            SelectionError = None }
    updated, Some (Effect.LoadCoverage (scope, covReq))

let update (message: Message) (model: Model) : Model * Effect option =
    match message with
    | Message.EditQuery value ->
        let safe = if isNull value then "" else value
        { model with QueryDraft = safe; SearchError = None }, None

    | Message.SetScope scope ->
        if scope = model.Scope then
            model, None
        else
            clearSearchForScope scope model

    | Message.SubmitSearch ->
        match RetrievalQuery.parse model.QueryDraft with
        | Error err ->
            { model with
                SearchRequest = model.SearchRequest + 1
                SubmittedQuery = None
                Offset = 0
                Searching = false
                Response = None
                SearchError = Some (mapQueryError err) },
            None
        | Ok parsed ->
            let req = model.SearchRequest + 1
            { model with
                SearchRequest = req
                SubmittedQuery = Some parsed.Raw
                Offset = 0
                Searching = true
                SearchError = None },
            Some (Effect.Search (req, model.Scope, parsed.Raw, model.Limit, 0))

    | Message.SubmitDocumentSearch documentId ->
        let targetScope = Scope.Document documentId
        let scopedModel =
            if model.Scope = targetScope then
                model
            else
                { model with
                    Scope = targetScope
                    Response = None
                    SubmittedQuery = None
                    Offset = 0
                    Coverage = None
                    CoverageError = None
                    CoverageLoading = false
                    CoverageRequest = model.CoverageRequest + 1
                    SelectedPages = Set.empty
                    RangeExpression = ""
                    SelectionError = None }
        let req = scopedModel.SearchRequest + 1
        match RetrievalQuery.parse scopedModel.QueryDraft with
        | Error err ->
            { scopedModel with
                SearchRequest = req
                SubmittedQuery = None
                Searching = false
                SearchError = Some (mapQueryError err) },
            None
        | Ok parsed ->
            { scopedModel with
                SubmittedQuery = Some parsed.Raw
                Offset = 0
                SearchRequest = req
                Searching = true
                SearchError = None },
            Some (Effect.Search (req, targetScope, parsed.Raw, scopedModel.Limit, 0))

    | Message.SearchCompleted (req, result) when req = model.SearchRequest ->
        match result with
        | Ok response when response.Scope = model.Scope ->
            let covReq = model.CoverageRequest + 1
            let updated =
                { model with
                    Searching = false
                    Response = Some response
                    SearchError = None
                    Limit = max 1 response.Limit
                    Offset = max 0 response.Offset
                    Coverage = Some response.Coverage
                    CoverageLoading = false
                    CoverageError = None
                    CoverageRequest = covReq }
            let effect =
                if response.Coverage.PendingDocuments > 0 then
                    Some (Effect.ScheduleCoveragePoll (model.Scope, covReq))
                else
                    None
            updated, effect
        | Ok _ ->
            model, None
        | Error problem ->
            { model with
                Searching = false
                SearchError = Some problem },
            None
    | Message.SearchCompleted _ ->
        model, None

    | Message.NextPage ->
        match model.SubmittedQuery, model.Response with
        | Some query, Some response when not model.Searching ->
            let nextOffset = response.Offset + response.Limit
            if nextOffset < response.TotalHits && nextOffset <= maximumOffset then
                let req = model.SearchRequest + 1
                { model with
                    SearchRequest = req
                    Offset = nextOffset
                    Searching = true
                    SearchError = None },
                Some (Effect.Search (req, model.Scope, query, response.Limit, nextOffset))
            else
                model, None
        | _ -> model, None

    | Message.PreviousPage ->
        match model.SubmittedQuery, model.Response with
        | Some query, Some response when not model.Searching && response.Offset > 0 ->
            let prevOffset = max 0 (response.Offset - response.Limit)
            let req = model.SearchRequest + 1
            { model with
                SearchRequest = req
                Offset = prevOffset
                Searching = true
                SearchError = None },
            Some (Effect.Search (req, model.Scope, query, response.Limit, prevOffset))
        | _ -> model, None

    | Message.GoToOffset offset ->
        match model.SubmittedQuery with
        | Some query when not model.Searching && offset >= 0 && offset <= maximumOffset ->
            let blockedByResponse =
                match model.Response with
                | Some response ->
                    offset = response.Offset
                    || (response.TotalHits > 0 && offset >= response.TotalHits)
                    || (response.TotalHits = 0 && offset > 0)
                | None -> false
            if blockedByResponse then
                model, None
            else
                let limit =
                    model.Response
                    |> Option.map (fun r -> max 1 r.Limit)
                    |> Option.defaultValue model.Limit
                let req = model.SearchRequest + 1
                { model with
                    SearchRequest = req
                    Offset = offset
                    Searching = true
                    SearchError = None },
                Some (Effect.Search (req, model.Scope, query, limit, offset))
        | _ -> model, None

    | Message.LoadCoverage ->
        let covReq = model.CoverageRequest + 1
        { model with
            CoverageRequest = covReq
            CoverageLoading = true
            CoverageError = None },
        Some (Effect.LoadCoverage (model.Scope, covReq))

    | Message.CoverageLoaded (req, result) when req = model.CoverageRequest ->
        match result with
        | Ok coverage ->
            let updatedResponse =
                model.Response |> Option.map (fun r -> { r with Coverage = coverage })
            let updated =
                { model with
                    Coverage = Some coverage
                    CoverageLoading = false
                    CoverageError = None
                    Response = updatedResponse }
            let effect =
                if coverage.PendingDocuments > 0 then
                    Some (Effect.ScheduleCoveragePoll (model.Scope, req))
                else
                    None
            updated, effect
        | Error problem ->
            { model with
                CoverageLoading = false
                CoverageError = Some problem },
            None
    | Message.CoverageLoaded _ ->
        model, None

    | Message.CoveragePollTick (scope, req) when scope = model.Scope && req = model.CoverageRequest ->
        match model.Coverage with
        | Some coverage when coverage.PendingDocuments > 0 ->
            let nextReq = model.CoverageRequest + 1
            { model with
                CoverageRequest = nextReq
                CoverageLoading = true
                CoverageError = None },
            Some (Effect.LoadCoverage (model.Scope, nextReq))
        | _ -> model, None
    | Message.CoveragePollTick _ ->
        model, None

    | Message.Reindex documentId when not model.Reindexing ->
        { model with
            Reindexing = true
            ReindexNotice = None
            ReindexError = None },
        Some (Effect.Reindex documentId)
    | Message.Reindex _ ->
        model, None

    | Message.Reindexed result when model.Reindexing ->
        match result with
        | Ok enqueued ->
            let covReq = model.CoverageRequest + 1
            { model with
                Reindexing = false
                ReindexNotice = Some enqueued
                ReindexError = None
                CoverageRequest = covReq
                CoverageLoading = true
                CoverageError = None },
            Some (Effect.LoadCoverage (model.Scope, covReq))
        | Error problem ->
            { model with
                Reindexing = false
                ReindexNotice = None
                ReindexError = Some problem },
            None
    | Message.Reindexed _ ->
        model, None

    | Message.LoadDocumentIndex documentId ->
        let req = model.DocumentIndexRequest + 1
        let sameDocument = model.DocumentIndexTarget = Some documentId
        let existing =
            if sameDocument then model.DocumentIndex else None
        { model with
            DocumentIndexTarget = Some documentId
            DocumentIndex = existing
            DocumentIndexLoading = true
            DocumentIndexRequest = req
            DocumentIndexError = None
            SelectedPages = if sameDocument then model.SelectedPages else Set.empty
            RangeExpression = if sameDocument then model.RangeExpression else ""
            SelectionError = if sameDocument then model.SelectionError else None },
        Some (Effect.LoadDocumentIndex (documentId, req))

    | Message.DocumentIndexLoaded (documentId, req, result)
        when req = model.DocumentIndexRequest && model.DocumentIndexTarget = Some documentId ->
        match result with
        | Ok info ->
            { model with
                DocumentIndexLoading = false
                DocumentIndex = Some info
                DocumentIndexError = None },
            None
        | Error problem ->
            { model with
                DocumentIndexLoading = false
                DocumentIndexError = Some problem },
            None
    | Message.DocumentIndexLoaded _ ->
        model, None

    | Message.SetActiveProject projectId ->
        if projectId = model.ActiveProjectId then
            model, None
        else
            let nextScope =
                match model.Scope, projectId with
                | Scope.Library, Some pid when model.ActiveProjectId.IsNone -> Scope.Project pid
                | Scope.Library, _ -> Scope.Library
                | Scope.Project _, _
                | Scope.Document _, _ -> fallbackScope projectId
            let updatedModel = { model with ActiveProjectId = projectId }
            clearSearchForScope nextScope updatedModel

    | Message.ClearDocumentScope ->
        match model.Scope with
        | Scope.Document _ ->
            clearSearchForScope (fallbackScope model.ActiveProjectId) model
        | _ ->
            { model with
                DocumentIndexTarget = None
                DocumentIndex = None
                DocumentIndexLoading = false
                DocumentIndexRequest = model.DocumentIndexRequest + 1
                DocumentIndexError = None
                SelectedPages = Set.empty
                RangeExpression = ""
                SelectionError = None },
            None

    | Message.TogglePage page ->
        if page < 1 then
            { model with SelectionError = Some PageSelectionError.InvalidSyntax }, None
        elif Set.contains page model.SelectedPages then
            { model with SelectedPages = Set.remove page model.SelectedPages; SelectionError = None }, None
        elif model.SelectedPages.Count >= PageSelection.maximumPages then
            { model with SelectionError = Some (PageSelectionError.TooManySelectedPages PageSelection.maximumPages) }, None
        else
            { model with SelectedPages = Set.add page model.SelectedPages; SelectionError = None }, None

    | Message.SelectHitPages ->
        let hitPages =
            match model.Scope, model.Response with
            | Scope.Document docId, Some response when response.Scope = Scope.Document docId ->
                response.Hits
                |> List.filter (fun hit -> hit.DocumentId = docId)
                |> List.map (fun hit -> hit.PageNumber)
            | _ -> []
        let uniqueHitPages = hitPages |> List.distinct
        let selected = uniqueHitPages |> List.truncate PageSelection.maximumPages |> Set.ofList
        let error =
            if uniqueHitPages.IsEmpty then Some PageSelectionError.EmptySelection
            elif uniqueHitPages.Length > PageSelection.maximumPages then Some (PageSelectionError.TooManySelectedPages PageSelection.maximumPages)
            else None
        { model with SelectedPages = selected; SelectionError = error }, None

    | Message.EditRangeExpression value ->
        let safe = if isNull value then "" else value
        { model with RangeExpression = safe; SelectionError = None }, None

    | Message.ApplyRangeExpression totalPages ->
        match PageSelection.parseRangeExpression totalPages model.RangeExpression with
        | Ok pages ->
            { model with SelectedPages = Set.ofList pages; SelectionError = None }, None
        | Error error ->
            { model with SelectionError = Some error }, None

    | Message.ClearSelectedPages ->
        { model with SelectedPages = Set.empty; SelectionError = None }, None
