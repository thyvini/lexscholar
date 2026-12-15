/// Single-lock coordination for the active summary provider configuration,
/// off-machine consent persistence, and live summary run cancellation (F013 T003).
module LexScholar.Application.SummaryProviderAccess

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open LexScholar.Domain

/// The stored provider configuration. `Save` and `Delete` are the only writers.
type ProviderStore =
    { Read: unit -> SummaryProviderConfig option
      Save: SummaryProviderConfig -> unit
      Delete: unit -> unit }

/// One running summary or regeneration using the active provider. Its token is cancelled
/// when the provider changes or is removed, or when its outer job token cancels.
type SendRun(source: CancellationTokenSource, release: unit -> unit) =
    let mutable disposed = 0
    member _.Token = source.Token
    interface IDisposable with
        member _.Dispose() =
            if Interlocked.Exchange(&disposed, 1) = 0 then
                release ()

/// Single lock around the stored provider configuration and active summary runs.
type Vault(store: ProviderStore) =
    let gate = new SemaphoreSlim(1, 1)
    let runSync = obj ()
    let runs = List<CancellationTokenSource>()

    /// Registers a run that ends with `outer` or when `EndRuns` is called. Call inside `Locked`.
    member _.BeginRun(outer: CancellationToken) : SendRun =
        let source = CancellationTokenSource.CreateLinkedTokenSource outer
        lock runSync (fun () -> runs.Add source)
        new SendRun(
            source,
            fun () ->
                lock runSync (fun () ->
                    runs.Remove source |> ignore
                    source.Dispose()))

    /// Cancels every registered run. Call inside `Locked`.
    /// The list is snapshotted and cleared first: cancelling a source runs
    /// callbacks inline, and a completing run's release callback removes its
    /// source from `runs`, which must not mutate the collection being
    /// enumerated. Cancellation then happens outside `runSync` so those
    /// callbacks can take the lock.
    member _.EndRuns() : unit =
        let snapshot =
            lock runSync (fun () ->
                let sources = runs.ToArray()
                runs.Clear()
                sources)
        for source in snapshot do
            source.Cancel()

    member _.Locked(work: ProviderStore -> Task<'a>) : Task<'a> = task {
        do! gate.WaitAsync()
        try return! work store
        finally gate.Release() |> ignore }

[<RequireQualifiedAccess>]
type SendPreparation =
    | Prepared of SummaryProviderConfig * SendRun
    | AwaitingConfirmation of SummaryProviderStatus
    | NotConfigured

let getStatus (vault: Vault) : Task<SummaryProviderStatus option> =
    vault.Locked(fun store -> Task.FromResult(store.Read() |> Option.map SummaryProvider.statusOf))

let private configChanged (existing: SummaryProviderConfig option) (updated: SummaryProviderConfig) =
    match existing with
    | None -> true
    | Some prev ->
        prev.Provider <> updated.Provider
        || prev.Endpoint.AbsoluteUri <> updated.Endpoint.AbsoluteUri
        || prev.Model <> updated.Model
        || prev.ApiKey <> updated.ApiKey

let save (vault: Vault) (input: ProviderSaveInput) : Task<Result<SummaryProviderStatus, ProviderValidationError>> =
    vault.Locked(fun store -> task {
        let existing = store.Read()
        match SummaryProvider.validate existing input with
        | Error err -> return Error err
        | Ok updated ->
            let changed = configChanged existing updated
            store.Save updated
            if changed then
                vault.EndRuns()
            return Ok (SummaryProvider.statusOf updated) })

let remove (vault: Vault) : Task<unit> =
    vault.Locked(fun store -> task {
        vault.EndRuns()
        store.Delete() })

let prepareSend (vault: Vault) (isRegeneration: bool) (confirmSend: bool) (runOuter: CancellationToken) : Task<SendPreparation> =
    vault.Locked(fun store -> task {
        match store.Read() with
        | None -> return SendPreparation.NotConfigured
        | Some config ->
            if ServiceLocation.classify config.Endpoint.Host = Local then
                return SendPreparation.Prepared (config, vault.BeginRun runOuter)
            elif isRegeneration then
                if not confirmSend then
                    return SendPreparation.AwaitingConfirmation (SummaryProvider.statusOf config)
                else
                    return SendPreparation.Prepared (config, vault.BeginRun runOuter)
            elif config.Confirmed then
                return SendPreparation.Prepared (config, vault.BeginRun runOuter)
            elif not confirmSend then
                return SendPreparation.AwaitingConfirmation (SummaryProvider.statusOf config)
            else
                let confirmed = { config with Confirmed = true }
                store.Save confirmed
                return SendPreparation.Prepared (confirmed, vault.BeginRun runOuter) })
