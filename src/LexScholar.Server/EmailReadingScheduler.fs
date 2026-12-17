/// Hosted daily email-reading scheduler (F009 T009): a `BackgroundService`
/// timer loop over the application tick (`EmailReadings.evaluateDueSchedules`,
/// composed at the Server edge in `Endpoints.fs` with exactly the same store,
/// vaults, and Gmail/AI clients as the HTTP endpoints).
///
/// Production ticks every 30 seconds. Tests inject an `EmailClock` and a long
/// `EmailReadingSchedulerOptions` interval, then drive ticks deterministically
/// via `TriggerTickAsync` / `TickAsync(now)` and await `WaitForIdleAsync` —
/// zero sleeps, zero polling. Graceful shutdown cancels the loop and any
/// in-flight tick through the stopping token; tick failures are reported only
/// through the sanitized `onFailure` callback (never recipient, token, or
/// reading content).
module LexScholar.Server.EmailReadingScheduler

open System
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Hosting

/// Injectable clock for the scheduler and the composed email vault/send
/// context. Production uses `DateTimeOffset.UtcNow`; tests set/advance it.
type EmailClock(initialNow: DateTimeOffset) =
    let gate = obj ()
    let mutable now = initialNow

    member _.Now() : DateTimeOffset = lock gate (fun () -> now)

    member _.Set(value: DateTimeOffset) : unit =
        lock gate (fun () -> now <- value)

    member _.Advance(delta: TimeSpan) : unit =
        lock gate (fun () -> now <- now.Add(delta))

/// How often the background loop ticks. Tests pass a very long interval so
/// only manual `TriggerTickAsync` calls fire.
type EmailReadingSchedulerOptions(interval: TimeSpan) =
    member _.Interval = interval

type EmailReadingScheduler
    (
        tick: DateTimeOffset -> CancellationToken -> Task<unit>,
        clock: unit -> DateTimeOffset,
        options: EmailReadingSchedulerOptions,
        ?onFailure: unit -> unit
    ) =
    inherit BackgroundService()

    let onFailure = defaultArg onFailure (fun () -> ())
    let gate = obj ()
    let tickGate = new SemaphoreSlim(1, 1)
    let stopSource = new CancellationTokenSource()

    let makeIdleTcs () =
        let tcs = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        tcs.TrySetResult() |> ignore
        tcs

    let mutable idleTcs = makeIdleTcs ()
    let mutable activeTicks = 0
    let mutable stopTask: Task option = None

    let runTick (now: DateTimeOffset) (ct: CancellationToken) : Task<unit> =
        task {
            lock gate (fun () ->
                if idleTcs.Task.IsCompleted then
                    idleTcs <- TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
                activeTicks <- activeTicks + 1)

            let mutable acquired = false

            try
                try
                    do! tickGate.WaitAsync(ct)
                    acquired <- true
                    do! tick now ct
                with
                | :? OperationCanceledException -> ()
                | _ ->
                    try onFailure ()
                    with _ -> ()
            finally
                lock gate (fun () ->
                    activeTicks <- activeTicks - 1
                    if activeTicks <= 0 then
                        activeTicks <- 0
                        idleTcs.TrySetResult() |> ignore)
                if acquired then
                    tickGate.Release() |> ignore
        }

    let tickWithStop (now: DateTimeOffset) (ct: CancellationToken) : Task<unit> =
        // Manual ticks are linked to the internal stop source so graceful
        // shutdown cancels them even when the caller passed `None`.
        let linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stopSource.Token)

        task {
            try
                do! runTick now linked.Token
            finally
                linked.Dispose()
        }

    /// Runs one tick at the injected clock's current instant, serialized
    /// against any other tick, and completes when that tick has finished.
    member _.TriggerTickAsync() : Task<unit> =
        tickWithStop (clock ()) CancellationToken.None

    /// Runs one tick at an explicit instant (the T005 `TickAsync(now)` seam),
    /// serialized against any other tick.
    member _.TickAsync(now: DateTimeOffset, cancellationToken: CancellationToken) : Task<unit> =
        tickWithStop now cancellationToken

    /// Completes once no tick is running (ticks queued behind the gate count
    /// as active), or immediately when idle. The deterministic test handshake.
    member _.WaitForIdleAsync() : Task<unit> =
        lock gate (fun () -> idleTcs.Task)

    /// Starts the background loop, RetrievalIndexer-style: the loop ends when
    /// `stoppingToken` (host `ApplicationStopping`) is cancelled.
    member this.Start(stoppingToken: CancellationToken) : unit =
        this.StartAsync(stoppingToken).GetAwaiter().GetResult()

    override _.ExecuteAsync(stoppingToken: CancellationToken) : Task =
        task {
            try
                while not stoppingToken.IsCancellationRequested do
                    try
                        do! Task.Delay(options.Interval, stoppingToken)
                    with :? OperationCanceledException -> ()

                    if not stoppingToken.IsCancellationRequested then
                        // `runTick` itself swallows cancellation/failures, so the
                        // loop alone decides when to stop.
                        do! runTick (clock ()) stoppingToken
            with :? OperationCanceledException -> ()
        }

    member private _.StopBaseAsync(cancellationToken: CancellationToken) : Task =
        base.StopAsync(cancellationToken)

    override this.StopAsync(cancellationToken: CancellationToken) : Task =
        lock gate (fun () ->
            match stopTask with
            | Some existing -> existing
            | None ->
                let stopping =
                    task {
                        try stopSource.Cancel()
                        with _ -> ()

                        try
                            do! this.StopBaseAsync(cancellationToken)
                        with :? OperationCanceledException -> ()

                        try
                            do! this.WaitForIdleAsync()
                        with :? OperationCanceledException -> ()
                    } :> Task

                stopTask <- Some stopping
                stopping)
