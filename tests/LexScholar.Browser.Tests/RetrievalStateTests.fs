/// Fast Elmish state tests for F008 local PDF retrieval client state and Brazilian Portuguese texts (T006).
module LexScholar.Browser.Tests.RetrievalStateTests

open System
open Xunit
open LexScholar.Client
open LexScholar.Client.Retrieval

let private sampleCoverage pending failed unreadablePages docsWithUnreadable fullyUnreadable : Coverage =
    { TotalDocuments = 4
      IndexedDocuments = 4 - pending - failed
      PendingDocuments = pending
      FailedDocuments = failed
      UnreadablePages = unreadablePages
      DocumentsWithUnreadablePages = docsWithUnreadable
      FullyUnreadableDocuments = fullyUnreadable }

let private sampleHit (docId: Guid) (page: int) : SearchHit =
    { DocumentId = docId
      OriginalFileName = "recurso-stf-450p.pdf"
      PageCount = 450
      PageNumber = page
      ContentUrl = $"/api/documents/{docId}/content"
      PageUrl = $"/api/documents/{docId}/content#page={page}"
      Score = -4.25
      Snippet =
        [ { Text = "…nos termos da "; IsMatch = false }
          { Text = "Constituição"; IsMatch = true }
          { Text = " Federal…"; IsMatch = false } ] }

let private sampleResponse (scope: Scope) (query: string) (totalHits: int) (offset: int) (coverage: Coverage) (hits: SearchHit list) : SearchResponse =
    { Query = query
      Scope = scope
      TotalHits = totalHits
      Limit = defaultLimit
      Offset = offset
      Hits = hits
      Coverage = coverage }

[<Fact; Trait("Task", "T006")>]
let ``submitting search validates locally via Domain RetrievalQuery and accepts legal queries`` () =
    // Empty query rejected locally without emitting Search effect
    let emptyModel, emptyEff = update Message.SubmitSearch initial
    Assert.Equal(None, emptyEff)
    Assert.False(emptyModel.Searching)
    Assert.Equal(Some (RetrievalProblem.InvalidQuery "empty_query"), emptyModel.SearchError)

    // Punctuation-only query rejected as no_searchable_terms
    let punctModel, punctEff =
        emptyModel
        |> update (Message.EditQuery "   ... --- !!!   ")
        |> fst
        |> update Message.SubmitSearch
    Assert.Equal(None, punctEff)
    Assert.Equal(Some (RetrievalProblem.InvalidQuery "no_searchable_terms"), punctModel.SearchError)

    // Overlong query (>500 chars) rejected as query_too_long
    let longQuery = String('a', 501)
    let longModel, longEff =
        punctModel
        |> update (Message.EditQuery longQuery)
        |> fst
        |> update Message.SubmitSearch
    Assert.Equal(None, longEff)
    Assert.Equal(Some (RetrievalProblem.InvalidQuery "query_too_long"), longModel.SearchError)

    // >20 clauses rejected as too_many_clauses
    let manyTerms = [ 1..21 ] |> List.map (fun i -> $"termo{i}") |> String.concat " "
    let manyModel, manyEff =
        longModel
        |> update (Message.EditQuery manyTerms)
        |> fst
        |> update Message.SubmitSearch
    Assert.Equal(None, manyEff)
    Assert.Equal(Some (RetrievalProblem.InvalidQuery "too_many_clauses"), manyModel.SearchError)

    // Editing query clears SearchError; valid Portuguese legal query submits trimmed text
    let edited, _ = update (Message.EditQuery "  art. 5º \"danos morais\" trabalhador*  ") manyModel
    Assert.Equal(None, edited.SearchError)
    let searching, eff = update Message.SubmitSearch edited
    Assert.True(searching.Searching)
    Assert.Equal(Some "art. 5º \"danos morais\" trabalhador*", searching.SubmittedQuery)
    Assert.Equal(0, searching.Offset)
    match eff with
    | Some (Effect.Search (req, scope, query, limit, offset)) ->
        Assert.Equal(searching.SearchRequest, req)
        Assert.Equal(Scope.Library, scope)
        Assert.Equal("art. 5º \"danos morais\" trabalhador*", query)
        Assert.Equal(defaultLimit, limit)
        Assert.Equal(0, offset)
    | other -> failwith $"expected Effect.Search, got {other}"

[<Fact; Trait("Task", "T006")>]
let ``stale search responses with older request numbers or mismatched scopes are discarded`` () =
    let docA = Guid.NewGuid()
    let docB = Guid.NewGuid()
    let cov = sampleCoverage 0 0 0 0 0

    let m1, e1 = initial |> update (Message.EditQuery "constituicao") |> fst |> update Message.SubmitSearch
    let req1 = match e1 with Some (Effect.Search (r, _, _, _, _)) -> r | other -> failwith $"expected Search, got {other}"

    let m2, e2 = m1 |> update (Message.EditQuery "indenizacao") |> fst |> update Message.SubmitSearch
    let req2 = match e2 with Some (Effect.Search (r, _, _, _, _)) -> r | other -> failwith $"expected Search, got {other}"
    Assert.True(req2 > req1)

    // Late response for req1 is discarded while still waiting on req2
    let staleResp = sampleResponse Scope.Library "constituicao" 1 0 cov [ sampleHit docA 3 ]
    let afterStale, effStale = update (Message.SearchCompleted (req1, Ok staleResp)) m2
    Assert.Equal(None, effStale)
    Assert.True(afterStale.Searching)
    Assert.Equal(None, afterStale.Response)

    // Scope-mismatched response for req2 is also ignored
    let wrongScopeResp = sampleResponse (Scope.Project (Guid.NewGuid())) "indenizacao" 1 0 cov [ sampleHit docA 4 ]
    let afterWrongScope, _ = update (Message.SearchCompleted (req2, Ok wrongScopeResp)) afterStale
    Assert.Equal(None, afterWrongScope.Response)

    // Matching req2 response updates model cleanly
    let freshResp = sampleResponse Scope.Library "indenizacao" 1 0 cov [ sampleHit docB 12 ]
    let afterFresh, effFresh = update (Message.SearchCompleted (req2, Ok freshResp)) afterWrongScope
    Assert.Equal(None, effFresh)
    Assert.False(afterFresh.Searching)
    Assert.Equal(Some freshResp, afterFresh.Response)
    Assert.Equal(Some cov, afterFresh.Coverage)

[<Fact; Trait("Task", "T006")>]
let ``scope switching clears stale hits and errors, guards in-flight searches, and refreshes coverage`` () =
    let projectId = Guid.NewGuid()
    let docId = Guid.NewGuid()
    let cov = sampleCoverage 0 0 0 0 0

    let m0, _ = update (Message.SetActiveProject (Some projectId)) initial
    Assert.Equal(Scope.Project projectId, m0.Scope)

    // Run a search in Project scope
    let m1, e1 = m0 |> update (Message.EditQuery "constituicao") |> fst |> update Message.SubmitSearch
    let req1 = match e1 with Some (Effect.Search (r, _, _, _, _)) -> r | _ -> failwith "expected Search"
    let resp1 = sampleResponse (Scope.Project projectId) "constituicao" 1 0 cov [ sampleHit docId 7 ]
    let m2, _ = update (Message.SearchCompleted (req1, Ok resp1)) m1
    Assert.True(m2.Response.IsSome)

    // Switching to same scope is a no-op and preserves current results
    let sameScope, sameEff = update (Message.SetScope (Scope.Project projectId)) m2
    Assert.Equal(None, sameEff)
    Assert.Equal(m2.Response, sameScope.Response)

    // Switching to Library clears hits and triggers LoadCoverage for Library
    let libModel, libEff = update (Message.SetScope Scope.Library) m2
    Assert.Equal(Scope.Library, libModel.Scope)
    Assert.Equal(None, libModel.Response)
    Assert.Equal(None, libModel.SubmittedQuery)
    Assert.Equal(0, libModel.Offset)
    Assert.True(libModel.CoverageLoading)
    match libEff with
    | Some (Effect.LoadCoverage (Scope.Library, covReq)) -> Assert.Equal(libModel.CoverageRequest, covReq)
    | other -> failwith $"expected LoadCoverage(Library), got {other}"

    // Switching to Document scope mid-search discards late Library search response
    let libSearching, eLib = libModel |> update (Message.EditQuery "contrato") |> fst |> update Message.SubmitSearch
    let reqLib = match eLib with Some (Effect.Search (r, _, _, _, _)) -> r | _ -> failwith "expected Search"
    let docModel, docEff = update (Message.SetScope (Scope.Document docId)) libSearching
    Assert.Equal(Scope.Document docId, docModel.Scope)
    Assert.False(docModel.Searching)
    match docEff with
    | Some (Effect.LoadCoverage (Scope.Document d, _)) -> Assert.Equal(docId, d)
    | other -> failwith $"expected LoadCoverage(Document), got {other}"

    let lateLibResp = sampleResponse Scope.Library "contrato" 1 0 cov [ sampleHit docId 2 ]
    let afterLate, _ = update (Message.SearchCompleted (reqLib, Ok lateLibResp)) docModel
    Assert.Equal(None, afterLate.Response)

[<Fact; Trait("Task", "T006")>]
let ``deterministic pagination advances and retreats by limit and enforces bounds`` () =
    let docId = Guid.NewGuid()
    let cov = sampleCoverage 0 0 0 0 0

    let m1, e1 = initial |> update (Message.EditQuery "jurisprudencia") |> fst |> update Message.SubmitSearch
    let r1 = match e1 with Some (Effect.Search (r, _, _, _, _)) -> r | _ -> failwith "expected Search"
    let page1 = sampleResponse Scope.Library "jurisprudencia" 45 0 cov [ sampleHit docId 1 ]
    let m2, _ = update (Message.SearchCompleted (r1, Ok page1)) m1

    Assert.False(hasPreviousPage m2)
    Assert.True(hasNextPage m2)
    Assert.Equal(1, currentPageNumber page1)
    Assert.Equal(3, totalPagesCount page1)

    // PreviousPage at offset 0 is a no-op
    Assert.Equal(None, snd (update Message.PreviousPage m2))

    // NextPage moves to offset 20 and blocks duplicate NextPage while Searching
    let m3, eNext1 = update Message.NextPage m2
    Assert.True(m3.Searching)
    Assert.Equal(20, m3.Offset)
    let r2 =
        match eNext1 with
        | Some (Effect.Search (r, Scope.Library, "jurisprudencia", 20, 20)) -> r
        | other -> failwith $"expected Search at offset 20, got {other}"
    Assert.Equal(None, snd (update Message.NextPage m3))

    let page2 = sampleResponse Scope.Library "jurisprudencia" 45 20 cov [ sampleHit docId 21 ]
    let m4, _ = update (Message.SearchCompleted (r2, Ok page2)) m3
    Assert.True(hasPreviousPage m4)
    Assert.True(hasNextPage m4)
    Assert.Equal(2, currentPageNumber page2)

    // GoToOffset jumps to offset 40 (last page); invalid offsets are ignored
    Assert.Equal(None, snd (update (Message.GoToOffset -20) m4))
    Assert.Equal(None, snd (update (Message.GoToOffset 45) m4))
    Assert.Equal(None, snd (update (Message.GoToOffset 20) m4))
    Assert.Equal(None, snd (update (Message.GoToOffset (maximumOffset + 1)) m4))

    let m5, eJump = update (Message.GoToOffset 40) m4
    let r3 =
        match eJump with
        | Some (Effect.Search (r, Scope.Library, "jurisprudencia", 20, 40)) -> r
        | other -> failwith $"expected Search at offset 40, got {other}"
    let page3 = sampleResponse Scope.Library "jurisprudencia" 45 40 cov [ sampleHit docId 41 ]
    let m6, _ = update (Message.SearchCompleted (r3, Ok page3)) m5
    Assert.True(hasPreviousPage m6)
    Assert.False(hasNextPage m6)
    Assert.Equal(None, snd (update Message.NextPage m6))

    // PreviousPage steps back from 40 to 20
    let m7, ePrev = update Message.PreviousPage m6
    Assert.Equal(20, m7.Offset)
    match ePrev with
    | Some (Effect.Search (_, Scope.Library, "jurisprudencia", 20, 20)) -> ()
    | other -> failwith $"expected PreviousPage Search at offset 20, got {other}"

[<Fact; Trait("Task", "T006")>]
let ``coverage polls while PendingDocuments is positive, drops stale ticks, and stops once indexed`` () =
    let docId = Guid.NewGuid()
    let pendingCov = sampleCoverage 2 0 5 1 1
    let doneCov = sampleCoverage 0 0 5 1 1

    // LoadCoverage -> CoverageLoaded(pending=2) schedules poll
    let m1, e1 = update Message.LoadCoverage initial
    let covReq1 = match e1 with Some (Effect.LoadCoverage (Scope.Library, r)) -> r | other -> failwith $"expected LoadCoverage, got {other}"
    let m2, ePoll1 = update (Message.CoverageLoaded (covReq1, Ok pendingCov)) m1
    Assert.False(m2.CoverageLoading)
    Assert.Equal(Some pendingCov, m2.Coverage)
    Assert.Equal(Some (Effect.ScheduleCoveragePoll (Scope.Library, covReq1)), ePoll1)

    // Stale poll tick (wrong req or wrong scope) is ignored
    Assert.Equal(None, snd (update (Message.CoveragePollTick (Scope.Library, covReq1 - 1)) m2))
    Assert.Equal(None, snd (update (Message.CoveragePollTick (Scope.Project (Guid.NewGuid()), covReq1)) m2))

    // Matching poll tick triggers fresh LoadCoverage
    let m3, e2 = update (Message.CoveragePollTick (Scope.Library, covReq1)) m2
    let covReq2 = match e2 with Some (Effect.LoadCoverage (Scope.Library, r)) -> r | other -> failwith $"expected LoadCoverage, got {other}"
    Assert.True(covReq2 > covReq1)

    // Search response with pending documents also schedules poll and attaches coverage
    let mSearch, eSearch = m3 |> update (Message.EditQuery "lei") |> fst |> update Message.SubmitSearch
    let searchReq = match eSearch with Some (Effect.Search (r, _, _, _, _)) -> r | _ -> failwith "expected Search"
    let respPending = sampleResponse Scope.Library "lei" 1 0 pendingCov [ sampleHit docId 2 ]
    let m4, ePollFromSearch = update (Message.SearchCompleted (searchReq, Ok respPending)) mSearch
    let pollReq =
        match ePollFromSearch with
        | Some (Effect.ScheduleCoveragePoll (Scope.Library, r)) -> r
        | other -> failwith $"expected ScheduleCoveragePoll from search, got {other}"

    // Old covReq2 response is now stale and dropped
    let afterStaleCov, _ = update (Message.CoverageLoaded (covReq2, Ok doneCov)) m4
    Assert.Equal(Some pendingCov, afterStaleCov.Coverage)

    // Poll tick fires -> LoadCoverage -> CoverageLoaded(pending=0) stops polling and updates Response.Coverage
    let m5, e3 = update (Message.CoveragePollTick (Scope.Library, pollReq)) m4
    let covReq3 = match e3 with Some (Effect.LoadCoverage (Scope.Library, r)) -> r | _ -> failwith "expected LoadCoverage"
    let m6, eDone = update (Message.CoverageLoaded (covReq3, Ok doneCov)) m5
    Assert.Equal(None, eDone)
    Assert.Equal(Some doneCov, m6.Coverage)
    Assert.Equal(Some doneCov, m6.Response |> Option.map _.Coverage)
    Assert.True(hasUnreadableContent doneCov)
    Assert.False(hasIndexingActivity doneCov)

[<Fact; Trait("Task", "T006")>]
let ``reindex guards concurrent clicks, refreshes coverage on completion, and surfaces errors`` () =
    let docId = Guid.NewGuid()

    // Trigger reindex for all failed/pending documents
    let m1, e1 = update (Message.Reindex None) initial
    Assert.True(m1.Reindexing)
    Assert.Equal(Some (Effect.Reindex None), e1)

    // Duplicate click while Reindexing is ignored
    Assert.Equal(None, snd (update (Message.Reindex (Some docId)) m1))

    // Completion records enqueued count and requests fresh coverage
    let m2, e2 = update (Message.Reindexed (Ok 2)) m1
    Assert.False(m2.Reindexing)
    Assert.Equal(Some 2, m2.ReindexNotice)
    Assert.Equal(None, m2.ReindexError)
    Assert.True(m2.CoverageLoading)
    match e2 with
    | Some (Effect.LoadCoverage (Scope.Library, req)) -> Assert.Equal(m2.CoverageRequest, req)
    | other -> failwith $"expected LoadCoverage after Reindexed, got {other}"

    // Single-document reindex failure clears Reindexing and records error
    let m3, e3 = update (Message.Reindex (Some docId)) m2
    Assert.Equal(Some (Effect.Reindex (Some docId)), e3)
    let m4, e4 = update (Message.Reindexed (Error RetrievalProblem.DocumentNotFound)) m3
    Assert.Equal(None, e4)
    Assert.False(m4.Reindexing)
    Assert.Equal(None, m4.ReindexNotice)
    Assert.Equal(Some RetrievalProblem.DocumentNotFound, m4.ReindexError)

[<Fact; Trait("Task", "T006")>]
let ``per-document index loading tracks UnreadablePageNumbers and discards stale document responses`` () =
    let docA = Guid.NewGuid()
    let docB = Guid.NewGuid()
    let updatedUtc = DateTimeOffset(2026, 12, 9, 18, 0, 0, TimeSpan.Zero)

    let m1, e1 = update (Message.LoadDocumentIndex docA) initial
    let reqA = match e1 with Some (Effect.LoadDocumentIndex (d, r)) when d = docA -> r | other -> failwith $"expected LoadDocumentIndex(docA), got {other}"

    // Switch immediately to docB before docA responds
    let m2, e2 = update (Message.LoadDocumentIndex docB) m1
    let reqB = match e2 with Some (Effect.LoadDocumentIndex (d, r)) when d = docB -> r | other -> failwith $"expected LoadDocumentIndex(docB), got {other}"

    let indexA : DocumentIndex =
        { DocumentId = docA
          Status = IndexStatus.Failed "document_unavailable"
          TotalPages = 10
          IndexedPages = 0
          ReadablePages = 0
          UnreadablePages = 0
          UnreadablePageNumbers = []
          UpdatedUtc = Some updatedUtc }
    let afterStaleA, _ = update (Message.DocumentIndexLoaded (docA, reqA, Ok indexA)) m2
    Assert.Equal(None, afterStaleA.DocumentIndex)
    Assert.True(afterStaleA.DocumentIndexLoading)

    let indexB : DocumentIndex =
        { DocumentId = docB
          Status = IndexStatus.Indexed
          TotalPages = 120
          IndexedPages = 120
          ReadablePages = 117
          UnreadablePages = 3
          UnreadablePageNumbers = [ 14; 88; 120 ]
          UpdatedUtc = Some updatedUtc }
    let afterB, _ = update (Message.DocumentIndexLoaded (docB, reqB, Ok indexB)) afterStaleA
    Assert.False(afterB.DocumentIndexLoading)
    Assert.Equal(Some indexB, afterB.DocumentIndex)
    Assert.Equal<int list>([ 14; 88; 120 ], afterB.DocumentIndex.Value.UnreadablePageNumbers)

[<Fact; Trait("Task", "T006")>]
let ``active project change and ClearDocumentScope clear stale hits and document index`` () =
    let projectA = Guid.NewGuid()
    let projectB = Guid.NewGuid()
    let docA = Guid.NewGuid()
    let cov = sampleCoverage 0 0 0 0 0

    // Setting first active project defaults scope from Library to Project A
    let m1, e1 = update (Message.SetActiveProject (Some projectA)) initial
    Assert.Equal(Some projectA, m1.ActiveProjectId)
    Assert.Equal(Scope.Project projectA, m1.Scope)
    match e1 with
    | Some (Effect.LoadCoverage (Scope.Project pid, _)) -> Assert.Equal(projectA, pid)
    | other -> failwith $"expected LoadCoverage(Project A), got {other}"

    // Search in Project A and load docA index
    let m2, eSearch = m1 |> update (Message.EditQuery "dano") |> fst |> update Message.SubmitSearch
    let reqA = match eSearch with Some (Effect.Search (r, _, _, _, _)) -> r | _ -> failwith "expected Search"
    let respA = sampleResponse (Scope.Project projectA) "dano" 1 0 cov [ sampleHit docA 5 ]
    let m3, _ = update (Message.SearchCompleted (reqA, Ok respA)) m2
    let m4, eDoc = update (Message.LoadDocumentIndex docA) m3
    let docReq = match eDoc with Some (Effect.LoadDocumentIndex (_, r)) -> r | _ -> failwith "expected LoadDocumentIndex"
    let m5, _ =
        update
            (Message.DocumentIndexLoaded (
                docA,
                docReq,
                Ok
                    { DocumentId = docA
                      Status = IndexStatus.Indexed
                      TotalPages = 20
                      IndexedPages = 20
                      ReadablePages = 20
                      UnreadablePages = 0
                      UnreadablePageNumbers = []
                      UpdatedUtc = None }))
            m4
    Assert.True(m5.Response.IsSome)
    Assert.True(m5.DocumentIndex.IsSome)

    // Switch to Project B -> clears stale hits & doc index, updates scope, refreshes coverage
    let m6, eB = update (Message.SetActiveProject (Some projectB)) m5
    Assert.Equal(Some projectB, m6.ActiveProjectId)
    Assert.Equal(Scope.Project projectB, m6.Scope)
    Assert.Equal(None, m6.Response)
    Assert.Equal(None, m6.DocumentIndex)
    match eB with
    | Some (Effect.LoadCoverage (Scope.Project pid, _)) -> Assert.Equal(projectB, pid)
    | other -> failwith $"expected LoadCoverage(Project B), got {other}"

    // Late SearchCompleted for Project A is discarded
    let afterLateA, _ = update (Message.SearchCompleted (reqA, Ok respA)) m6
    Assert.Equal(None, afterLateA.Response)

    // Enter Document scope then ClearDocumentScope -> returns to Project B and clears stale hits
    let mDoc, _ = update (Message.SetScope (Scope.Document docA)) m6
    Assert.Equal(Scope.Document docA, mDoc.Scope)
    let mCleared, eCleared = update Message.ClearDocumentScope mDoc
    Assert.Equal(Scope.Project projectB, mCleared.Scope)
    Assert.Equal(None, mCleared.Response)
    match eCleared with
    | Some (Effect.LoadCoverage (Scope.Project pid, _)) -> Assert.Equal(projectB, pid)
    | other -> failwith $"expected LoadCoverage(Project B), got {other}"

    // Clearing active project falls back to Library scope
    let mNoProject, eNoProject = update (Message.SetActiveProject None) mCleared
    Assert.Equal(None, mNoProject.ActiveProjectId)
    Assert.Equal(Scope.Library, mNoProject.Scope)
    match eNoProject with
    | Some (Effect.LoadCoverage (Scope.Library, _)) -> ()
    | other -> failwith $"expected LoadCoverage(Library), got {other}"

[<Fact; Trait("Task", "T006")>]
let ``FailureTexts and Texts map every retrieval problem and explicit Portuguese no-OCR disclosure`` () =
    Assert.Equal(RetrievalProblem.InvalidQuery "empty_query", problemOfCode (Some "invalid_query") (Some "empty_query"))
    Assert.Equal(RetrievalProblem.InvalidQuery "query_too_long", problemOfCode (Some "invalid_query") (Some "query_too_long"))
    Assert.Equal(RetrievalProblem.InvalidQuery "no_searchable_terms", problemOfCode (Some "invalid_query") (Some "no_searchable_terms"))
    Assert.Equal(RetrievalProblem.InvalidQuery "too_many_clauses", problemOfCode (Some "invalid_query") (Some "too_many_clauses"))
    Assert.Equal(RetrievalProblem.InvalidScope, problemOfCode (Some "invalid_scope") None)
    Assert.Equal(RetrievalProblem.InvalidPagination, problemOfCode (Some "invalid_pagination") None)
    Assert.Equal(RetrievalProblem.ProjectNotFound, problemOfCode (Some "project_not_found") None)
    Assert.Equal(RetrievalProblem.DocumentNotFound, problemOfCode (Some "document_not_found") None)
    Assert.Equal(RetrievalProblem.Transport, problemOfCode None None)

    Assert.Contains("termo", FailureTexts.retrievalProblem (RetrievalProblem.InvalidQuery "empty_query"))
    Assert.Contains("500", FailureTexts.retrievalProblem (RetrievalProblem.InvalidQuery "query_too_long"))
    Assert.Contains("pesquisável", FailureTexts.retrievalProblem (RetrievalProblem.InvalidQuery "no_searchable_terms"))
    Assert.Contains("20", FailureTexts.retrievalProblem (RetrievalProblem.InvalidQuery "too_many_clauses"))
    Assert.Contains("escopo", FailureTexts.retrievalProblem RetrievalProblem.InvalidScope)
    Assert.Contains("página", FailureTexts.retrievalProblem RetrievalProblem.InvalidPagination)
    Assert.Equal(Texts.missingProject, FailureTexts.retrievalProblem RetrievalProblem.ProjectNotFound)
    Assert.Equal(Texts.missingDocument, FailureTexts.retrievalProblem RetrievalProblem.DocumentNotFound)
    Assert.Contains("Tente novamente", FailureTexts.retrievalProblem RetrievalProblem.Transport)

    Assert.Contains("ausente", FailureTexts.retrievalIndexError "document_unavailable")
    Assert.Contains("falhou", FailureTexts.retrievalIndexError "extraction_failed")

    let noOcr = Texts.retrievalNoOcrNotice 32 2 1
    Assert.Contains("32 páginas", noOcr)
    Assert.Contains("2 documentos", noOcr)
    Assert.Contains("sem camada de texto", noOcr)
    Assert.Contains("não realiza OCR", noOcr)

    Assert.Equal("p. 142 de 450", Texts.retrievalPageBadge 142 450)

// ---- F008 T009: large-document page selection ----

[<Fact; Trait("Task", "T009")>]
let ``toggling pages adds and removes them and stops at the 100-page cap`` () =
    let docId = Guid.NewGuid()
    let m0 = { initial with Response = Some (sampleResponse Scope.Library "constituicao" 3 0 (sampleCoverage 0 0 0 0 0) [ sampleHit docId 105; sampleHit docId 110; sampleHit docId 118 ]) }
    let m1, _ = update (Message.TogglePage 105) m0
    Assert.Equal<Set<int>>(Set.ofList [ 105 ], m1.SelectedPages)
    Assert.Equal(None, m1.SelectionError)
    let m2, _ = update (Message.TogglePage 118) m1
    Assert.Equal<Set<int>>(Set.ofList [ 105; 118 ], m2.SelectedPages)
    let m3, _ = update (Message.TogglePage 105) m2
    Assert.Equal<Set<int>>(Set.ofList [ 118 ], m3.SelectedPages)
    Assert.Equal<int list>([ 118 ], selectedPagesList m3)

    let full = { initial with SelectedPages = Set.ofList [ 1..100 ] }
    let capped, _ = update (Message.TogglePage 101) full
    Assert.Equal(100, capped.SelectedPages.Count)
    Assert.False(Set.contains 101 capped.SelectedPages)
    Assert.Equal(Some (LexScholar.Domain.PageSelectionError.TooManySelectedPages 100), capped.SelectionError)
    let removed, _ = update (Message.TogglePage 100) capped
    Assert.Equal(99, removed.SelectedPages.Count)
    Assert.Equal(None, removed.SelectionError)

[<Fact; Trait("Task", "T009")>]
let ``selecting hit pages scopes strictly to the target document, deduplicates, and caps at 100`` () =
    let docId = Guid.NewGuid()
    let otherDocId = Guid.NewGuid()
    let cov = sampleCoverage 0 0 0 0 0
    let docScope = Scope.Document docId
    let hits = [ sampleHit docId 105; sampleHit otherDocId 99; sampleHit docId 110; sampleHit docId 105; sampleHit docId 118 ]
    let m0 = { initial with Scope = docScope; Response = Some (sampleResponse docScope "q" hits.Length 0 cov hits) }
    let m1, _ = update Message.SelectHitPages m0
    Assert.Equal<Set<int>>(Set.ofList [ 105; 110; 118 ], m1.SelectedPages)
    Assert.Equal(None, m1.SelectionError)

    // Library-scope hits are never merged into a single-document selection.
    let mLib = { initial with Scope = Scope.Library; Response = Some (sampleResponse Scope.Library "q" hits.Length 0 cov hits) }
    let libSelected, _ = update Message.SelectHitPages mLib
    Assert.Equal<Set<int>>(Set.empty, libSelected.SelectedPages)
    Assert.Equal(Some LexScholar.Domain.PageSelectionError.EmptySelection, libSelected.SelectionError)

    // SubmitDocumentSearch forces Scope.Document docId atomically and clears prior cross-document selection/coverage.
    let mDocSearch, docEffect =
        { initial with
            Scope = Scope.Document otherDocId
            QueryDraft = "constituicao"
            SelectedPages = Set.ofList [ 1; 2 ]
            RangeExpression = "1-2"
            Coverage = Some cov }
        |> update (Message.SubmitDocumentSearch docId)
    Assert.Equal(docScope, mDocSearch.Scope)
    Assert.Equal<Set<int>>(Set.empty, mDocSearch.SelectedPages)
    Assert.Equal("", mDocSearch.RangeExpression)
    Assert.Equal(None, mDocSearch.Coverage)
    Assert.Equal(Some (Effect.Search (1, docScope, "constituicao", defaultLimit, 0)), docEffect)
    // Error path bumps SearchRequest so any late in-flight completion is ignored.
    let mBadDocSearch, badDocEffect =
        { mDocSearch with QueryDraft = "   " }
        |> update (Message.SubmitDocumentSearch docId)
    Assert.Equal(None, badDocEffect)
    Assert.Equal(2, mBadDocSearch.SearchRequest)
    Assert.Equal(None, mBadDocSearch.SubmittedQuery)

    let manyHits = [ for page in 1..120 -> sampleHit docId page ]
    let mMany = { initial with Scope = docScope; Response = Some (sampleResponse docScope "q" manyHits.Length 0 cov manyHits) }
    let capped, _ = update Message.SelectHitPages mMany
    Assert.Equal(100, capped.SelectedPages.Count)
    Assert.Equal<Set<int>>(Set.ofList [ 1..100 ], capped.SelectedPages)
    Assert.Equal(Some (LexScholar.Domain.PageSelectionError.TooManySelectedPages 100), capped.SelectionError)

    let empty, _ = update Message.SelectHitPages initial
    Assert.Equal<Set<int>>(Set.empty, empty.SelectedPages)
    Assert.Equal(Some LexScholar.Domain.PageSelectionError.EmptySelection, empty.SelectionError)

[<Fact; Trait("Task", "T009")>]
let ``range expression parses pages and intervals and reports every selection error`` () =
    let apply (expr: string) (model: Model) =
        model
        |> update (Message.EditRangeExpression expr) |> fst
        |> update (Message.ApplyRangeExpression 120) |> fst

    let applied = apply "1-25, 42, 105-120" initial
    Assert.Equal(None, applied.SelectionError)
    Assert.Equal(42, applied.SelectedPages.Count)
    Assert.Contains(1, applied.SelectedPages)
    Assert.Contains(25, applied.SelectedPages)
    Assert.Contains(42, applied.SelectedPages)
    Assert.Contains(105, applied.SelectedPages)
    Assert.Contains(120, applied.SelectedPages)
    Assert.Equal<int list>([ 1..25 ] @ [ 42 ] @ [ 105..120 ], selectedPagesList applied)

    // A rejected expression keeps the previous selection untouched.
    for expr, expectedError in
        [ "20-10", LexScholar.Domain.PageSelectionError.InvalidSyntax
          "abc", LexScholar.Domain.PageSelectionError.InvalidSyntax
          "121", LexScholar.Domain.PageSelectionError.PageOutOfRange(121, 120)
          "0", LexScholar.Domain.PageSelectionError.PageOutOfRange(0, 120)
          "", LexScholar.Domain.PageSelectionError.EmptySelection
          "1-101", LexScholar.Domain.PageSelectionError.TooManySelectedPages 100 ] do
        let rejected = apply expr applied
        Assert.Equal(Some expectedError, rejected.SelectionError)
        Assert.Equal<Set<int>>(applied.SelectedPages, rejected.SelectedPages)

    // Editing the expression clears the previous error.
    let withError = { applied with SelectionError = Some LexScholar.Domain.PageSelectionError.InvalidSyntax }
    let edited, _ = update (Message.EditRangeExpression "105") withError
    Assert.Equal(None, edited.SelectionError)
    Assert.Equal("105", edited.RangeExpression)

[<Fact; Trait("Task", "T009")>]
let ``clearing selection and document or project changes clear the page selection`` () =
    let docA = Guid.NewGuid()
    let docB = Guid.NewGuid()
    let withSelection =
        { initial with
            SelectedPages = Set.ofList [ 105; 110 ]
            RangeExpression = "105-110"
            SelectionError = Some LexScholar.Domain.PageSelectionError.InvalidSyntax
            DocumentIndexTarget = Some docA }

    let cleared, _ = update Message.ClearSelectedPages withSelection
    Assert.Equal<Set<int>>(Set.empty, cleared.SelectedPages)
    Assert.Equal(None, cleared.SelectionError)

    // Loading another document clears it; reloading the same document keeps it.
    let otherDoc, _ = update (Message.LoadDocumentIndex docB) withSelection
    Assert.Equal<Set<int>>(Set.empty, otherDoc.SelectedPages)
    Assert.Equal("", otherDoc.RangeExpression)
    Assert.Equal(None, otherDoc.SelectionError)
    let sameDoc, _ = update (Message.LoadDocumentIndex docA) withSelection
    Assert.Equal<Set<int>>(Set.ofList [ 105; 110 ], sameDoc.SelectedPages)

    // Scope/document and project changes clear it too.
    let scoped, _ = update (Message.SetScope (Scope.Document docB)) withSelection
    Assert.Equal<Set<int>>(Set.empty, scoped.SelectedPages)
    Assert.Equal("", scoped.RangeExpression)
    let projected, _ = update (Message.SetActiveProject (Some (Guid.NewGuid()))) withSelection
    Assert.Equal<Set<int>>(Set.empty, projected.SelectedPages)
    let inDocScope = { withSelection with Scope = Scope.Document docA }
    let backToFull, _ = update Message.ClearDocumentScope inDocScope
    Assert.Equal<Set<int>>(Set.empty, backToFull.SelectedPages)

[<Fact; Trait("Task", "T009")>]
let ``unreadable-page overlap is detected for selected pages`` () =
    let unreadable = [ 14; 105; 118; 450 ]
    Assert.Equal<int list>([ 105; 118 ], selectedUnreadablePages unreadable (Set.ofList [ 118; 42; 105 ]))
    Assert.True(hasSelectedUnreadablePages unreadable (Set.ofList [ 105 ]))
    Assert.False(hasSelectedUnreadablePages unreadable (Set.ofList [ 42; 43 ]))
    Assert.False(hasSelectedUnreadablePages [] (Set.ofList [ 105 ]))
    Assert.Contains("sem OCR", Texts.selectedUnreadableWarning [ 105; 118 ])
    Assert.Contains("105", Texts.selectedUnreadableWarning [ 105; 118 ])
    Assert.Contains("118", Texts.selectedUnreadableWarning [ 105; 118 ])

[<Fact; Trait("Task", "T009")>]
let ``partial coverage and selection copy and page-selection errors are Brazilian Portuguese`` () =
    Assert.Equal("Resumo parcial: 3 de 120 páginas", Texts.partialCoverageNotice 3 120)
    Assert.Equal("Selecionar páginas encontradas (até 100)", Texts.selectHitPages)
    Assert.Equal("3 / 100 páginas", Texts.selectedPagesCounter 3)
    Assert.Equal("1-25, 42, 105-120", Texts.rangeExpressionPlaceholder)
    Assert.Contains("Limpar seleção", Texts.clearSelectedPages)

    Assert.Contains("Nenhuma página", FailureTexts.pageSelectionError LexScholar.Domain.PageSelectionError.EmptySelection)
    Assert.Contains("100 páginas", FailureTexts.pageSelectionError (LexScholar.Domain.PageSelectionError.TooManySelectedPages 100))
    let outOfRange = FailureTexts.pageSelectionError (LexScholar.Domain.PageSelectionError.PageOutOfRange(121, 120))
    Assert.Contains("121", outOfRange)
    Assert.Contains("120", outOfRange)
    Assert.Contains("Formato inválido", FailureTexts.pageSelectionError LexScholar.Domain.PageSelectionError.InvalidSyntax)
    Assert.Contains("1-25, 42, 105-120", FailureTexts.pageSelectionError LexScholar.Domain.PageSelectionError.InvalidSyntax)
