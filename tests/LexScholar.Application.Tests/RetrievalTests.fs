module LexScholar.Application.Tests.RetrievalTests

open System
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open LexScholar.Application
open LexScholar.Domain
open Xunit

let private emptyCoverage : ScopeIndexCoverage =
    { TotalDocuments = 0
      IndexedDocuments = 0
      PendingDocuments = 0
      FailedDocuments = 0
      UnreadablePages = 0
      DocumentsWithUnreadablePages = 0
      FullyUnreadableDocuments = 0 }

let private makeStore
    (projects: Set<Guid>)
    (documents: Set<Guid>)
    (onSearch: RetrievalScope -> ParsedQuery -> int -> int -> RetrievalPage)
    (onGetIndex: Guid -> DocumentIndexInfo option)
    (onGetPages: (Guid * int) list -> IndexedPageContent list)
    : Retrieval.Store =
    { ProjectExists = projects.Contains
      DocumentExists = documents.Contains
      Search = onSearch
      GetDocumentIndex = onGetIndex
      GetScopeCoverage = fun _ -> emptyCoverage
      GetPageTexts = onGetPages }

[<Fact; Trait("Task", "T002")>]
let ``Retrieval.search validates query, bounds pagination, checks scope existence, and forwards parsed query`` () =
    let projectId = Guid.NewGuid()
    let docId = Guid.NewGuid()
    let mutable captured : (RetrievalScope * ParsedQuery * int * int) option = None

    let expectedPage : RetrievalPage =
        { Hits = []
          TotalHits = 0
          Limit = 20
          Offset = 0
          Coverage = emptyCoverage }

    let store =
        makeStore
            (Set.singleton projectId)
            (Set.singleton docId)
            (fun scope parsed limit offset ->
                captured <- Some (scope, parsed, limit, offset)
                { expectedPage with Limit = limit; Offset = offset })
            (fun _ -> None)
            (fun _ -> [])

    // Default pagination + valid query on existing project
    match Retrieval.search store (RetrievalScope.Project projectId) "constituicao" None None with
    | Error err -> Assert.Fail $"Expected Ok, got Error {err}"
    | Ok page ->
        Assert.Equal(20, page.Limit)
        Assert.Equal(0, page.Offset)
        match captured with
        | None -> Assert.Fail "Expected store.Search to be invoked"
        | Some (scope, parsed, limit, offset) ->
            Assert.Equal(RetrievalScope.Project projectId, scope)
            Assert.Equal("\"constituicao\"", parsed.FtsExpression)
            Assert.Equal(20, limit)
            Assert.Equal(0, offset)

    // Invalid query
    Assert.Equal(
        Error (RetrievalError.InvalidQuery QueryError.EmptyQuery),
        Retrieval.search store RetrievalScope.Library "   " None None)

    // Invalid pagination bounds
    Assert.Equal(
        Error RetrievalError.InvalidPagination,
        Retrieval.search store RetrievalScope.Library "direito" (Some 0) None)
    Assert.Equal(
        Error RetrievalError.InvalidPagination,
        Retrieval.search store RetrievalScope.Library "direito" (Some 101) None)
    Assert.Equal(
        Error RetrievalError.InvalidPagination,
        Retrieval.search store RetrievalScope.Library "direito" None (Some -1))
    Assert.Equal(
        Error RetrievalError.InvalidPagination,
        Retrieval.search store RetrievalScope.Library "direito" None (Some 10_001))

    // Unknown project / document
    Assert.Equal(
        Error RetrievalError.ProjectNotFound,
        Retrieval.search store (RetrievalScope.Project (Guid.NewGuid())) "direito" None None)
    Assert.Equal(
        Error RetrievalError.DocumentNotFound,
        Retrieval.search store (RetrievalScope.Document (Guid.NewGuid())) "direito" None None)

[<Fact; Trait("Task", "T002")>]
let ``Retrieval.documentIndex, scopeCoverage, and loadPassages enforce existence and deduplicate page references`` () =
    let projectId = Guid.NewGuid()
    let docId = Guid.NewGuid()
    let docInfo : DocumentIndexInfo =
        { DocumentId = docId
          Status = IndexStatus.Indexed
          TotalPages = 10
          IndexedPages = 10
          ReadablePages = 9
          UnreadablePages = 1
          UnreadablePageNumbers = [ 4 ]
          UpdatedUtc = Some DateTimeOffset.UtcNow }

    let mutable capturedRefs : (Guid * int) list option = None
    let store =
        makeStore
            (Set.singleton projectId)
            (Set.singleton docId)
            (fun _ _ _ _ -> failwith "unused")
            (fun id -> if id = docId then Some docInfo else None)
            (fun refs ->
                capturedRefs <- Some refs
                refs
                |> List.map (fun (id, page) ->
                    { DocumentId = id
                      OriginalFileName = "artigo.pdf"
                      PageNumber = page
                      Text = $"texto pagina {page}" }))

    Assert.Equal(Ok docInfo, Retrieval.documentIndex store docId)
    Assert.Equal(Error RetrievalError.DocumentNotFound, Retrieval.documentIndex store (Guid.NewGuid()))

    Assert.Equal(Ok emptyCoverage, Retrieval.scopeCoverage store (RetrievalScope.Project projectId))
    Assert.Equal(Error RetrievalError.ProjectNotFound, Retrieval.scopeCoverage store (RetrievalScope.Project (Guid.NewGuid())))
    Assert.Equal(Error RetrievalError.DocumentNotFound, Retrieval.scopeCoverage store (RetrievalScope.Document (Guid.NewGuid())))

    // Empty list does not invoke store
    Assert.Empty(Retrieval.loadPassages store [])
    Assert.True(capturedRefs.IsNone)

    // Deduplicates while preserving first-seen order and filtering invalid page numbers
    let passages =
        Retrieval.loadPassages
            store
            [ (docId, 5); (docId, 2); (docId, 5); (Guid.Empty, 1); (docId, 0); (docId, 8) ]
    Assert.Equal<(Guid * int) list>([ (docId, 5); (docId, 2); (docId, 8) ], capturedRefs.Value)
    Assert.Equal(3, passages.Length)
    Assert.Equal<int list>([ 5; 2; 8 ], passages |> List.map (fun p -> p.PageNumber))

[<Fact; Trait("Task", "T002")>]
let ``RetrievalIndexer runs startup backfill, coalesces enqueues, records failures safely, and drains cleanly on StopAsync`` () =
    task {
        let doc1 = Guid.NewGuid()
        let doc2 = Guid.NewGuid()
        let docFail = Guid.NewGuid()
        let saved = ConcurrentDictionary<Guid, PageText list>()
        let failed = ConcurrentDictionary<Guid, string>()
        let extractCalls = ConcurrentDictionary<Guid, int>()

        let capabilities : RetrievalIndexerCapabilities =
            { ExtractAllPages =
                fun id _ct ->
                    task {
                        extractCalls.AddOrUpdate(id, 1, fun _ c -> c + 1) |> ignore
                        if id = docFail then
                            return Error IndexExtractionError.DocumentUnavailable
                        else
                            return Ok [ { Number = 1; Text = "Conteúdo jurídico" } ]
                    }
              SaveIndexedPages = fun id pages -> saved[id] <- pages
              MarkFailed = fun id code -> failed[id] <- code
              ListPendingOrMissing = fun () -> [ doc1; docFail ]
              IsPendingDeletion = fun _ -> false }

        let indexer = RetrievalIndexer(capabilities)
        indexer.Start(CancellationToken.None)
        do! indexer.WaitForIdle()

        Assert.True(saved.ContainsKey doc1)
        Assert.Equal(IndexErrorCode.documentUnavailable, failed[docFail])

        // Enqueue new document + duplicate enqueue coalesces cleanly
        indexer.Enqueue doc2
        indexer.Enqueue doc2
        do! indexer.WaitForDocument doc2
        do! indexer.WaitForIdle()

        Assert.True(saved.ContainsKey doc2)
        Assert.Equal(1, extractCalls[doc2])

        do! indexer.StopAsync()
        // Idempotent second stop
        do! indexer.StopAsync()
    }

[<Fact; Trait("Task", "T002")>]
let ``RetrievalIndexer FenceDocuments cancels active extraction, skips queued work, and writes zero pages for fenced documents`` () =
    task {
        let activeDoc = Guid.NewGuid()
        let queuedDoc = Guid.NewGuid()
        let healthyDoc = Guid.NewGuid()

        let started = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable cancelledObserved = false
        let saved = ConcurrentBag<Guid>()
        let failed = ConcurrentBag<Guid>()

        let capabilities : RetrievalIndexerCapabilities =
            { ExtractAllPages =
                fun id ct ->
                    task {
                        if id = activeDoc then
                            started.TrySetResult() |> ignore
                            use _reg = ct.Register(fun () -> cancelledObserved <- true)
                            let! _ = Task.WhenAny(release.Task, Task.Delay(Timeout.Infinite, ct))
                            ct.ThrowIfCancellationRequested()
                            return Ok [ { Number = 1; Text = "should never save" } ]
                        else
                            return Ok [ { Number = 1; Text = "healthy" } ]
                    }
              SaveIndexedPages = fun id _ -> saved.Add id
              MarkFailed = fun id _ -> failed.Add id
              ListPendingOrMissing = fun () -> []
              IsPendingDeletion = fun _ -> false }

        let indexer = RetrievalIndexer(capabilities)
        indexer.Start(CancellationToken.None)
        do! indexer.WaitForIdle()

        indexer.Enqueue activeDoc
        indexer.Enqueue queuedDoc
        indexer.Enqueue healthyDoc

        // Wait deterministically until activeDoc enters extraction
        do! started.Task.WaitAsync(TimeSpan.FromSeconds(5.0))

        // Fence both activeDoc and queuedDoc while activeDoc is mid-extraction
        indexer.FenceDocuments [ activeDoc; queuedDoc ]

        do! indexer.WaitForDocument healthyDoc
        do! indexer.WaitForIdle()
        do! indexer.StopAsync()

        Assert.True(cancelledObserved, "Expected active extraction CancellationToken to be cancelled")
        Assert.DoesNotContain(activeDoc, saved)
        Assert.DoesNotContain(queuedDoc, saved)
        Assert.Contains(healthyDoc, saved)
        Assert.Empty(failed)
    }
