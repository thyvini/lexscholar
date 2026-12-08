/// Vault coordination for summary provider setup, consent persistence, and
/// live cancellation of running summaries (F013 T003).
module LexScholar.Application.Tests.SummaryProviderAccessTests

open System.Threading
open LexScholar.Application
open LexScholar.Domain
open Xunit

let private memoryStore () =
    let mutable stored : SummaryProviderConfig option = None
    let store : SummaryProviderAccess.ProviderStore =
        { Read = fun () -> stored
          Save = fun config -> stored <- Some config
          Delete = fun () -> stored <- None }
    store, (fun () -> stored)

let private input provider endpoint model key clear : ProviderSaveInput =
    { ProviderCode = provider
      Endpoint = endpoint
      Model = model
      ApiKey = key
      ClearApiKey = clear }

[<Fact; Trait("Task", "T003")>]
let ``unconfigured vault returns None status and NotConfigured on prepareSend`` () =
    let store, _ = memoryStore ()
    let vault = SummaryProviderAccess.Vault store
    Assert.Equal(None, (SummaryProviderAccess.getStatus vault).GetAwaiter().GetResult())
    let prep = (SummaryProviderAccess.prepareSend vault false false CancellationToken.None).GetAwaiter().GetResult()
    Assert.Equal(SummaryProviderAccess.SendPreparation.NotConfigured, prep)

[<Fact; Trait("Task", "T003")>]
let ``cloud ordinary summary confirms once per endpoint and model while regeneration always requires fresh confirm`` () =
    let store, readRaw = memoryStore ()
    let vault = SummaryProviderAccess.Vault store

    let saved =
        (SummaryProviderAccess.save vault (input "gemini" None "gemini-3.5-flash-lite" (Some "secret-1") false))
            .GetAwaiter().GetResult()
    match saved with
    | Ok status ->
        Assert.Equal("gemini", status.Provider)
        Assert.Equal("Google Gemini", status.Label)
        Assert.True(status.HasApiKey)
        Assert.False(status.Confirmed)
    | Error err -> failwith $"expected Ok, got {err}"

    // First ordinary send without confirmSend -> AwaitingConfirmation
    match (SummaryProviderAccess.prepareSend vault false false CancellationToken.None).GetAwaiter().GetResult() with
    | SummaryProviderAccess.SendPreparation.AwaitingConfirmation status ->
        Assert.Equal("generativelanguage.googleapis.com", status.Host)
        Assert.Equal("gemini-3.5-flash-lite", status.Model)
    | other -> failwith $"expected AwaitingConfirmation, got {other}"

    // Ordinary send with confirmSend = true -> Prepared and persists Confirmed = true
    match (SummaryProviderAccess.prepareSend vault false true CancellationToken.None).GetAwaiter().GetResult() with
    | SummaryProviderAccess.SendPreparation.Prepared (config, run) ->
        use _ = run
        Assert.True(config.Confirmed)
        Assert.Equal(Some "secret-1", config.ApiKey)
        Assert.True((readRaw ()).Value.Confirmed)
    | other -> failwith $"expected Prepared, got {other}"

    // Subsequent ordinary send with confirmSend = false -> Prepared without prompting again
    match (SummaryProviderAccess.prepareSend vault false false CancellationToken.None).GetAwaiter().GetResult() with
    | SummaryProviderAccess.SendPreparation.Prepared (_, run) ->
        use _ = run
        ()
    | other -> failwith $"expected remembered Prepared, got {other}"

    // Regeneration with confirmSend = false -> STILL requires confirmation!
    match (SummaryProviderAccess.prepareSend vault true false CancellationToken.None).GetAwaiter().GetResult() with
    | SummaryProviderAccess.SendPreparation.AwaitingConfirmation _ -> ()
    | other -> failwith $"expected regeneration AwaitingConfirmation, got {other}"

    // Regeneration with confirmSend = true -> Prepared
    match (SummaryProviderAccess.prepareSend vault true true CancellationToken.None).GetAwaiter().GetResult() with
    | SummaryProviderAccess.SendPreparation.Prepared (_, run) ->
        use _ = run
        ()
    | other -> failwith $"expected regeneration Prepared, got {other}"

    // Changing only model retains saved key and resets Confirmed so ordinary send prompts fresh
    match (SummaryProviderAccess.save vault (input "gemini" None "gemini-3.8-flash" None false)).GetAwaiter().GetResult() with
    | Ok status ->
        Assert.True(status.HasApiKey)
        Assert.False(status.Confirmed)
    | Error err -> failwith $"expected Ok, got {err}"

    match (SummaryProviderAccess.prepareSend vault false false CancellationToken.None).GetAwaiter().GetResult() with
    | SummaryProviderAccess.SendPreparation.AwaitingConfirmation status ->
        Assert.Equal("gemini-3.8-flash", status.Model)
    | other -> failwith $"expected AwaitingConfirmation after model change, got {other}"

[<Fact; Trait("Task", "T003")>]
let ``local Ollama skips off-machine confirmation for both ordinary and regeneration sends`` () =
    let store, _ = memoryStore ()
    let vault = SummaryProviderAccess.Vault store
    let saved = (SummaryProviderAccess.save vault (input "ollama" None "qwen2.5:7b" None false)).GetAwaiter().GetResult()
    Assert.True(Result.isOk saved)

    for isRegen in [ false; true ] do
        match (SummaryProviderAccess.prepareSend vault isRegen false CancellationToken.None).GetAwaiter().GetResult() with
        | SummaryProviderAccess.SendPreparation.Prepared (config, run) ->
            use _ = run
            Assert.Equal(ProviderId.Ollama, config.Provider)
            Assert.False(config.Confirmed)
        | other -> failwith $"expected local Prepared (regen={isRegen}), got {other}"

[<Fact; Trait("Task", "T003")>]
let ``changing or removing provider cancels active SendRuns while invalid or no-op saves do not`` () =
    let store, _ = memoryStore ()
    let vault = SummaryProviderAccess.Vault store
    Assert.True(Result.isOk ((SummaryProviderAccess.save vault (input "gemini" None "gemini-3.5-flash-lite" (Some "key-1") false)).GetAwaiter().GetResult()))

    // Start an active run
    let run1 =
        match (SummaryProviderAccess.prepareSend vault false true CancellationToken.None).GetAwaiter().GetResult() with
        | SummaryProviderAccess.SendPreparation.Prepared (_, run) -> run
        | other -> failwith $"expected Prepared, got {other}"
    use _ = run1

    // Invalid save leaves existing config and active run untouched
    Assert.Equal(
        Error ProviderValidationError.MissingModel,
        (SummaryProviderAccess.save vault (input "gemini" None "" None false)).GetAwaiter().GetResult())
    Assert.False(run1.Token.IsCancellationRequested)

    // Identical re-save leaves active run untouched
    Assert.True(Result.isOk ((SummaryProviderAccess.save vault (input "gemini" None "gemini-3.5-flash-lite" None false)).GetAwaiter().GetResult()))
    Assert.False(run1.Token.IsCancellationRequested)

    // Changing model cancels active run
    Assert.True(Result.isOk ((SummaryProviderAccess.save vault (input "gemini" None "gemini-3.8-flash" None false)).GetAwaiter().GetResult()))
    Assert.True(run1.Token.IsCancellationRequested)

    // Start another run and remove provider -> cancels run and clears store
    let run2 =
        match (SummaryProviderAccess.prepareSend vault false true CancellationToken.None).GetAwaiter().GetResult() with
        | SummaryProviderAccess.SendPreparation.Prepared (_, run) -> run
        | other -> failwith $"expected Prepared, got {other}"
    use _ = run2
    (SummaryProviderAccess.remove vault).GetAwaiter().GetResult()
    Assert.True(run2.Token.IsCancellationRequested)
    Assert.Equal(None, (SummaryProviderAccess.getStatus vault).GetAwaiter().GetResult())

[<Fact; Trait("Task", "T003")>]
let ``outer cancellation token also cancels a registered SendRun`` () =
    let store, _ = memoryStore ()
    let vault = SummaryProviderAccess.Vault store
    Assert.True(Result.isOk ((SummaryProviderAccess.save vault (input "ollama" None "qwen2.5:7b" None false)).GetAwaiter().GetResult()))
    use outer = new CancellationTokenSource()
    let run =
        match (SummaryProviderAccess.prepareSend vault false false outer.Token).GetAwaiter().GetResult() with
        | SummaryProviderAccess.SendPreparation.Prepared (_, run) -> run
        | other -> failwith $"expected Prepared, got {other}"
    use _ = run
    Assert.False(run.Token.IsCancellationRequested)
    outer.Cancel()
    Assert.True(run.Token.IsCancellationRequested)
