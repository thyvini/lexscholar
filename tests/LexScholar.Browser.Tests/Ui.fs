module LexScholar.Browser.Tests.Ui

open System
open System.Collections.Generic
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open Microsoft.Playwright
open Xunit
open LexScholar.Server.Tests
open LexScholar.Client

/// Shares one IPlaywright and reuses one headless Chromium IBrowser across the test
/// assembly, setting Playwright's default expectation timeout once (WebAssembly boot
/// can exceed the 5-second default, especially in Firefox). Per-engine semaphores
/// allow Chromium and Firefox journeys to run in parallel without two contexts
/// competing for focus or events in the same browser process. Firefox launches a
/// fresh browser per journey (still sharing the IPlaywright driver and running
/// concurrently with Chromium) because reusing one Playwright Firefox process across
/// sequential contexts intermittently drops form-submit clicks on Linux and macOS.
type SharedBrowsers() as this =
    static let mutable current: SharedBrowsers option = None
    let gate = new SemaphoreSlim(1, 1)
    let engineGates = Dictionary<string, SemaphoreSlim>(StringComparer.Ordinal)
    let mutable playwright: IPlaywright option = None
    let browsers = Dictionary<string, IBrowser>(StringComparer.Ordinal)
    let mutable disposed = false

    let launchBrowser (name: string) : Task<IBrowser> = task {
        let! pw =
            match playwright with
            | Some existing -> Task.FromResult(existing)
            | None -> task {
                let! created = Playwright.CreateAsync()
                playwright <- Some created
                return created
            }
        try
            return! pw.[name].LaunchAsync(BrowserTypeLaunchOptions(Headless = true))
        with :? PlaywrightException as error ->
            return failwithf "Could not launch %s. Install the Playwright browsers with scripts/install-browsers.sh.\n%s" name error.Message
    }

    let launchCached (name: string) : Task<IBrowser> = task {
        let! browser = launchBrowser name
        browsers.[name] <- browser
        return browser
    }

    let getEngineGate (name: string) : Task<SemaphoreSlim> = task {
        do! gate.WaitAsync()
        try
            if disposed then
                raise (ObjectDisposedException(nameof SharedBrowsers))
            match engineGates.TryGetValue(name) with
            | true, existing -> return existing
            | false, _ ->
                let created = new SemaphoreSlim(1, 1)
                engineGates.[name] <- created
                return created
        finally
            gate.Release() |> ignore
    }

    do
        Assertions.SetDefaultExpectTimeout(30_000.0f)
        Volatile.Write(&current, Some this)

    static member Current =
        match Volatile.Read(&current) with
        | Some active -> active
        | None -> failwith "SharedBrowsers assembly fixture has not been initialized."

    member _.GetBrowser(name: string) : Task<IBrowser> = task {
        do! gate.WaitAsync()
        try
            if disposed then
                raise (ObjectDisposedException(nameof SharedBrowsers))
            match browsers.TryGetValue(name) with
            | true, existing when existing.IsConnected ->
                return existing
            | true, stale ->
                browsers.Remove(name) |> ignore
                try do! stale.DisposeAsync().AsTask() with _ -> ()
                return! launchCached name
            | false, _ ->
                return! launchCached name
        finally
            gate.Release() |> ignore
    }

    member private _.LaunchFreshBrowser(name: string) : Task<IBrowser> = task {
        do! gate.WaitAsync()
        try
            if disposed then
                raise (ObjectDisposedException(nameof SharedBrowsers))
            return! launchBrowser name
        finally
            gate.Release() |> ignore
    }

    member this.RunWithBrowser(name: string, journey: IBrowser -> Task) : Task = task {
        let! engineGate = getEngineGate name
        do! engineGate.WaitAsync()
        try
            let reuse = not (String.Equals(name, "firefox", StringComparison.Ordinal))
            if reuse then
                let! browser = this.GetBrowser(name)
                do! journey browser
            else
                let! browser = this.LaunchFreshBrowser(name)
                let mutable bodyFailure: exn option = None
                try
                    do! journey browser
                with ex ->
                    bodyFailure <- Some ex
                try
                    do! browser.DisposeAsync().AsTask()
                with _ when bodyFailure.IsSome -> ()
                match bodyFailure with
                | Some ex -> ExceptionDispatchInfo.Capture(ex).Throw()
                | None -> ()
        finally
            engineGate.Release() |> ignore
    }

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            ValueTask(task {
                do! gate.WaitAsync()
                try
                    if not disposed then
                        disposed <- true
                        Volatile.Write(&current, None)
                        for browser in browsers.Values do
                            try do! browser.DisposeAsync().AsTask() with _ -> ()
                        browsers.Clear()
                        playwright |> Option.iter (fun pw -> pw.Dispose())
                        playwright <- None
                        for engineGate in engineGates.Values do
                            engineGate.Dispose()
                        engineGates.Clear()
                finally
                    gate.Release() |> ignore
                gate.Dispose()
            })

[<assembly: AssemblyFixture(typeof<SharedBrowsers>)>]
do ()

let withBrowser (name: string) (journey: IBrowser -> Task) : Task =
    SharedBrowsers.Current.RunWithBrowser(name, journey)

let withContextOptions (browser: IBrowser) (options: BrowserNewContextOptions) (action: IBrowserContext -> Task) : Task = task {
    let! context = browser.NewContextAsync(options)
    let mutable bodyFailure: exn option = None
    try
        do! action context
    with ex ->
        bodyFailure <- Some ex
    try
        do! context.CloseAsync()
    with _ when bodyFailure.IsSome -> ()
    match bodyFailure with
    | Some ex -> ExceptionDispatchInfo.Capture(ex).Throw()
    | None -> ()
}

let withContext (browser: IBrowser) (action: IBrowserContext -> Task) : Task =
    withContextOptions browser (BrowserNewContextOptions()) action

let withBaseContext (browser: IBrowser) (baseAddress: Uri) (action: IBrowserContext -> Task) : Task =
    withContextOptions browser (BrowserNewContextOptions(BaseURL = baseAddress.ToString())) action

/// Workspace journeys explicitly skip optional first-run setup.
let enterWorkspace (page: IPage) = task {
    do! Assertions.Expect(page.Locator(".workspace[data-ready='True']")).ToBeVisibleAsync()
    let skip = page.GetByRole(AriaRole.Button, PageGetByRoleOptions(Name = Texts.skipOnboarding, Exact = true))
    let! visible = skip.IsVisibleAsync()
    if visible then do! skip.ClickAsync()
    do! Assertions.Expect(page.GetByRole(AriaRole.Heading, PageGetByRoleOptions(Name = Texts.projects, Exact = true)).First).ToBeVisibleAsync()
}

let withPage (browser: IBrowser) (harness: TestHarness) (action: IPage -> Task) : Task =
    withBaseContext browser harness.Client.BaseAddress (fun context -> task {
        let! page = context.NewPageAsync()
        do! page.BringToFrontAsync()
        let! _ = page.GotoAsync("/")
        do! enterWorkspace page
        do! action page
    })

// Older journeys describe the action; the row's name is now its sole open control.
let button (scope: ILocator) (name: string) =
    if name = Texts.openDocument || name = Texts.select then scope.Locator("button.item-open")
    else scope.GetByRole(AriaRole.Button, LocatorGetByRoleOptions(Name = name, Exact = true))
let link (scope: ILocator) (name: string) = scope.GetByRole(AriaRole.Link, LocatorGetByRoleOptions(Name = name, Exact = true))
let region (page: IPage) (name: string) = page.GetByRole(AriaRole.Region, PageGetByRoleOptions(Name = name, Exact = true))
let listNamed (page: IPage) (name: string) = page.GetByRole(AriaRole.List, PageGetByRoleOptions(Name = name, Exact = true))

let click (control: ILocator) = task {
    do! Assertions.Expect(control).ToBeVisibleAsync()
    do! control.ClickAsync()
}

/// Configures a cloud preset (Google Gemini) via the top-bar "Serviço de resumo" panel.
let configureCloudProvider (page: IPage) = task {
    let toggle = page.Locator(".top-bar button.provider-toggle")
    do! click toggle
    let panel = page.Locator(".provider-panel")
    do! Assertions.Expect(panel).ToBeVisibleAsync()
    let! _ = panel.GetByLabel(Texts.providerLabel).SelectOptionAsync([| "gemini" |])
    do! panel.GetByLabel(Texts.providerApiKeyLabel).FillAsync("test-api-key")
    do! click (button panel Texts.providerSave)
    do! Assertions.Expect(panel).ToHaveCountAsync(0)
    do! Assertions.Expect(page.Locator(".provider-status")).ToContainTextAsync("Google Gemini")
}

/// Configures local Ollama (no API key) via the top-bar "Serviço de resumo" panel.
let configureLocalOllama (page: IPage) = task {
    let toggle = page.Locator(".top-bar button.provider-toggle")
    do! click toggle
    let panel = page.Locator(".provider-panel")
    do! Assertions.Expect(panel).ToBeVisibleAsync()
    let! _ = panel.GetByLabel(Texts.providerLabel).SelectOptionAsync([| "ollama" |])
    do! click (button panel Texts.providerSave)
    do! Assertions.Expect(panel).ToHaveCountAsync(0)
    do! Assertions.Expect(page.Locator(".provider-status")).ToContainTextAsync("Ollama (local)")
}
