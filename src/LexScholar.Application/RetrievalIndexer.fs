/// Single-worker local PDF background indexer with startup backfill, deletion fencing, and clean drain (F008).
namespace LexScholar.Application

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open LexScholar.Domain

/// Sanitized reason why local PDF text extraction could not index a document.
[<RequireQualifiedAccess>]
type IndexExtractionError =
    | DocumentUnavailable
    | ExtractionFailed

module IndexErrorCode =
    [<Literal>]
    let documentUnavailable = "document_unavailable"

    [<Literal>]
    let extractionFailed = "extraction_failed"

    let ofError =
        function
        | IndexExtractionError.DocumentUnavailable -> documentUnavailable
        | IndexExtractionError.ExtractionFailed -> extractionFailed

/// Capabilities supplied by Infrastructure to the single-worker background indexer.
type RetrievalIndexerCapabilities =
    { ExtractAllPages: Guid -> CancellationToken -> Task<Result<PageText list, IndexExtractionError>>
      SaveIndexedPages: Guid -> PageText list -> unit
      MarkFailed: Guid -> string -> unit
      ListPendingOrMissing: unit -> Guid list
      IsPendingDeletion: Guid -> bool }

type RetrievalIndexer(capabilities: RetrievalIndexerCapabilities, ?onFailure: Guid -> string -> unit) =
    let onFailure = defaultArg onFailure (fun _ _ -> ())
    let gate = obj ()
    let queue = Queue<Guid>()
    let queued = HashSet<Guid>()
    let fenced = HashSet<Guid>()
    let docWaiters = Dictionary<Guid, ResizeArray<TaskCompletionSource<unit>>>()
    let signal = new SemaphoreSlim(0)

    let makeCompletedTcs () =
        let tcs = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        tcs.TrySetResult() |> ignore
        tcs

    let mutable idleTcs = makeCompletedTcs ()
    let mutable activeDocument : Guid option = None
    let mutable activeSource : CancellationTokenSource option = None
    let mutable backfillPending = false
    let mutable started = false
    let mutable stopped = false
    let mutable signalDisposed = false
    let mutable stopSource : CancellationTokenSource option = None
    let mutable workerTask : Task = Task.CompletedTask

    // Call inside lock gate.
    let ensureIdleReset () =
        if idleTcs.Task.IsCompleted then
            idleTcs <- TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    // Call inside lock gate.
    let maybeCompleteIdle () =
        if not backfillPending && queue.Count = 0 && activeDocument.IsNone then
            idleTcs.TrySetResult() |> ignore

    // Call inside lock gate.
    let completeWaitersFor (docId: Guid) =
        match docWaiters.TryGetValue docId with
        | true, waiters ->
            docWaiters.Remove docId |> ignore
            for waiter in waiters do
                waiter.TrySetResult() |> ignore
        | false, _ -> ()

    // Call inside lock gate.
    let completeAllWaiters () =
        for kvp in docWaiters do
            for waiter in kvp.Value do
                waiter.TrySetResult() |> ignore
        docWaiters.Clear()
        idleTcs.TrySetResult() |> ignore

    // Call inside lock gate.
    let enqueueLocked (docId: Guid) : bool =
        if stopped || docId = Guid.Empty || fenced.Contains docId then
            false
        elif queued.Add docId then
            queue.Enqueue docId
            ensureIdleReset ()
            signal.Release() |> ignore
            true
        else
            false

    let reportFailure (docId: Guid) (errorCode: string) (ct: CancellationToken) =
        let shouldMark =
            not ct.IsCancellationRequested
            && not (
                try capabilities.IsPendingDeletion docId
                with _ -> true)
        if shouldMark then
            try
                capabilities.MarkFailed docId errorCode
            with _ -> ()
            try
                onFailure docId errorCode
            with _ -> ()

    let processDocument (docId: Guid) (ct: CancellationToken) : Task =
        task {
            let isPending =
                try capabilities.IsPendingDeletion docId
                with _ -> true
            if not ct.IsCancellationRequested && not isPending then
                let! extracted =
                    task {
                        try
                            let! result = capabilities.ExtractAllPages docId ct
                            return Choice1Of2 result
                        with
                        | :? OperationCanceledException -> return Choice2Of2 true
                        | _ -> return Choice2Of2 false
                    }
                match extracted with
                | Choice2Of2 true -> ()
                | Choice2Of2 false -> reportFailure docId IndexErrorCode.extractionFailed ct
                | Choice1Of2 (Error err) -> reportFailure docId (IndexErrorCode.ofError err) ct
                | Choice1Of2 (Ok pages) ->
                    let stillPending =
                        ct.IsCancellationRequested
                        || (try capabilities.IsPendingDeletion docId with _ -> true)
                    if not stillPending then
                        try
                            capabilities.SaveIndexedPages docId pages
                        with _ ->
                            reportFailure docId IndexErrorCode.extractionFailed ct
        }

    let workerLoop (stopToken: CancellationToken) : Task =
        task {
            try
                let initialDocuments =
                    if stopToken.IsCancellationRequested then
                        []
                    else
                        try
                            capabilities.ListPendingOrMissing()
                        with _ -> []

                lock gate (fun () ->
                    for docId in initialDocuments do
                        enqueueLocked docId |> ignore
                    backfillPending <- false
                    let resolved = ResizeArray<Guid>()
                    for kvp in docWaiters do
                        if not (queued.Contains kvp.Key) && activeDocument <> Some kvp.Key then
                            resolved.Add kvp.Key
                    for docId in resolved do
                        completeWaitersFor docId
                    maybeCompleteIdle ())

                while not stopToken.IsCancellationRequested do
                    let nextItem =
                        lock gate (fun () ->
                            if stopToken.IsCancellationRequested then
                                Choice1Of2 ()
                            elif queue.Count > 0 then
                                let nextId = queue.Dequeue()
                                queued.Remove nextId |> ignore
                                if fenced.Contains nextId then
                                    completeWaitersFor nextId
                                    maybeCompleteIdle ()
                                    Choice2Of2 None
                                else
                                    let docCts = CancellationTokenSource.CreateLinkedTokenSource(stopToken)
                                    activeDocument <- Some nextId
                                    activeSource <- Some docCts
                                    Choice2Of2 (Some (nextId, docCts))
                            else
                                maybeCompleteIdle ()
                                Choice1Of2 ())

                    match nextItem with
                    | Choice1Of2 () ->
                        if not stopToken.IsCancellationRequested then
                            try
                                do! signal.WaitAsync(stopToken)
                            with :? OperationCanceledException -> ()
                    | Choice2Of2 None -> ()
                    | Choice2Of2 (Some (docId, docCts)) ->
                        try
                            do! processDocument docId docCts.Token
                        finally
                            lock gate (fun () ->
                                activeDocument <- None
                                activeSource <- None
                                if not (queued.Contains docId) then
                                    completeWaitersFor docId
                                maybeCompleteIdle ())
                            docCts.Dispose()
            finally
                lock gate (fun () ->
                    backfillPending <- false
                    completeAllWaiters ())
        }

    member _.Start(stoppingToken: CancellationToken) : unit =
        lock gate (fun () ->
            if not started && not stopped then
                started <- true
                backfillPending <- true
                ensureIdleReset ()
                let cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken)
                stopSource <- Some cts
                workerTask <- Task.Run(Func<Task>(fun () -> workerLoop cts.Token)))

    member _.StopAsync() : Task =
        task {
            let workerToAwait =
                lock gate (fun () ->
                    if stopped then
                        workerTask
                    else
                        stopped <- true
                        match stopSource with
                        | Some cts -> cts.Cancel()
                        | None -> ()
                        workerTask)

            try
                do! workerToAwait
            with :? OperationCanceledException -> ()

            let toDispose, shouldDisposeSignal =
                lock gate (fun () ->
                    completeAllWaiters ()
                    let src = stopSource
                    stopSource <- None
                    let disposeSig = not signalDisposed
                    signalDisposed <- true
                    src, disposeSig)

            match toDispose with
            | Some cts -> cts.Dispose()
            | None -> ()
            if shouldDisposeSignal then
                signal.Dispose()
        }

    member _.Enqueue(documentId: Guid) : unit =
        lock gate (fun () -> enqueueLocked documentId |> ignore)

    member _.EnqueueMany(documentIds: Guid seq) : int =
        lock gate (fun () ->
            let mutable count = 0
            for docId in documentIds do
                if enqueueLocked docId then
                    count <- count + 1
            count)

    member _.FenceDocuments(documentIds: Guid seq) : unit =
        lock gate (fun () ->
            let newlyFenced = HashSet<Guid>()
            for docId in documentIds do
                if docId <> Guid.Empty then
                    fenced.Add docId |> ignore
                    newlyFenced.Add docId |> ignore

            if newlyFenced.Count > 0 then
                match activeDocument, activeSource with
                | Some activeId, Some src when newlyFenced.Contains activeId -> src.Cancel()
                | _ -> ()

                if queue.Count > 0 then
                    let remaining = ResizeArray<Guid>(queue.Count)
                    while queue.Count > 0 do
                        let item = queue.Dequeue()
                        if fenced.Contains item then
                            queued.Remove item |> ignore
                        else
                            remaining.Add item
                    for item in remaining do
                        queue.Enqueue item

                for docId in newlyFenced do
                    if activeDocument <> Some docId then
                        completeWaitersFor docId

                maybeCompleteIdle ())

    member _.WaitForIdle() : Task =
        lock gate (fun () -> idleTcs.Task :> Task)

    member _.WaitForDocument(documentId: Guid) : Task =
        lock gate (fun () ->
            if
                stopped
                || (not backfillPending
                    && not (queued.Contains documentId)
                    && activeDocument <> Some documentId)
            then
                Task.CompletedTask
            else
                let tcs = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
                let waiters =
                    match docWaiters.TryGetValue documentId with
                    | true, existing -> existing
                    | false, _ ->
                        let created = ResizeArray<TaskCompletionSource<unit>>()
                        docWaiters[documentId] <- created
                        created
                waiters.Add tcs
                tcs.Task :> Task)
