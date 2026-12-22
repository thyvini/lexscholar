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

/// Per-engine browser-journey concurrency: `LEXSCHOLAR_BROWSER_CONCURRENCY` when it
/// parses as a positive int (clamped to 1..3), otherwise half the processor count
/// clamped to 1..3 — 2 on 4-core Linux runners, 1 on 3-core macOS runners (avoiding
/// CPU starvation alongside Server.Tests), and 3 on 6+ core locals.
let private maxBrowserConcurrency =
    let fallback = Math.Clamp(Environment.ProcessorCount / 2, 1, 3)
    match Environment.GetEnvironmentVariable("LEXSCHOLAR_BROWSER_CONCURRENCY") with
    | null -> fallback
    | raw ->
        match Int32.TryParse(raw) with
        | true, parsed when parsed > 0 -> Math.Clamp(parsed, 1, 3)
        | _ -> fallback

/// Shares one IPlaywright across the test assembly, setting Playwright's default
/// expectation timeout once (WebAssembly boot can exceed the 5-second default,
/// especially in Firefox). Per-engine semaphores bounded by
/// `maxBrowserConcurrency` let a small pool of journeys per engine run in parallel
/// (2 Chromium + 2 Firefox on CI), gated further by xUnit's
/// `maxParallelThreads`, without two contexts ever competing for focus or events
/// in the same browser process: each concurrent slot owns a dedicated IBrowser.
/// Chromium slots check out an idle pooled IBrowser (launching one when the pool is
/// empty, returning the slot's browser when it is still connected) so concurrent
/// Chromium journeys never share a process. Firefox launches a fresh browser per
/// journey (still sharing the IPlaywright driver) because reusing one Playwright
/// Firefox process across sequential contexts intermittently drops form-submit
/// clicks on Linux and macOS; fresh processes are isolated by construction.
type SharedBrowsers() as this =
    static let mutable current: SharedBrowsers option = None
    let gate = new SemaphoreSlim(1, 1)
    let engineGates = Dictionary<string, SemaphoreSlim>(StringComparer.Ordinal)
    let mutable playwright: IPlaywright option = None
    let browserPools = Dictionary<string, Stack<IBrowser>>(StringComparer.Ordinal)
    let mutable disposed = false

    let ensurePlaywright () : Task<IPlaywright> = task {
        do! gate.WaitAsync()
        try
            if disposed then
                raise (ObjectDisposedException(nameof SharedBrowsers))
            match playwright with
            | Some existing -> return existing
            | None ->
                let! created = Playwright.CreateAsync()
                playwright <- Some created
                return created
        finally
            gate.Release() |> ignore
    }

    let launchBrowser (name: string) : Task<IBrowser> = task {
        let! pw = ensurePlaywright ()
        try
            return! pw.[name].LaunchAsync(BrowserTypeLaunchOptions(Headless = true))
        with :? PlaywrightException as error ->
            return failwithf "Could not launch %s. Install the Playwright browsers with scripts/install-browsers.sh.\n%s" name error.Message
    }

    /// Caller must hold `gate`: guards `browserPools` and the shared `playwright`.
    let getPoolLocked (name: string) : Stack<IBrowser> =
        match browserPools.TryGetValue(name) with
        | true, existing -> existing
        | false, _ ->
            let created = Stack<IBrowser>()
            browserPools.[name] <- created
            created

    /// Checks out a dedicated pooled browser for one concurrent slot: pops an idle
    /// connected browser when available (disposing stale ones), otherwise launches
    /// a new one outside `gate`. A checked-out browser is never handed to another
    /// slot, so the zero-shared-focus invariant holds at any concurrency.
    let checkoutBrowser (name: string) : Task<IBrowser> = task {
        let mutable selected: IBrowser option = None
        let stale = ResizeArray<IBrowser>()
        do! gate.WaitAsync()
        try
            if disposed then
                raise (ObjectDisposedException(nameof SharedBrowsers))
            let pool = getPoolLocked name
            while selected.IsNone && pool.Count > 0 do
                let candidate = pool.Pop()
                if candidate.IsConnected then
                    selected <- Some candidate
                else
                    stale.Add(candidate)
        finally
            gate.Release() |> ignore
        for dead in stale do
            try do! dead.DisposeAsync().AsTask() with _ -> ()
        match selected with
        | Some browser -> return browser
        | None -> return! launchBrowser name
    }

    /// Returns a checked-out browser to its engine pool for the next slot, or
    /// disposes it when disconnected or the fixture is being torn down.
    let checkinBrowser (name: string) (browser: IBrowser) : Task = task {
        let mutable shouldDispose = false
        do! gate.WaitAsync()
        try
            if not disposed && browser.IsConnected then
                (getPoolLocked name).Push(browser)
            else
                shouldDispose <- true
        finally
            gate.Release() |> ignore
        if shouldDispose then
            try do! browser.DisposeAsync().AsTask() with _ -> ()
    }

    let getEngineGate (name: string) : Task<SemaphoreSlim> = task {
        do! gate.WaitAsync()
        try
            if disposed then
                raise (ObjectDisposedException(nameof SharedBrowsers))
            match engineGates.TryGetValue(name) with
            | true, existing -> return existing
            | false, _ ->
                let created = new SemaphoreSlim(maxBrowserConcurrency, maxBrowserConcurrency)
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

    member private _.LaunchFreshBrowser(name: string) : Task<IBrowser> =
        launchBrowser name

    member this.RunWithBrowser(name: string, journey: IBrowser -> Task) : Task = task {
        let! engineGate = getEngineGate name
        do! engineGate.WaitAsync()
        try
            let reuse = not (String.Equals(name, "firefox", StringComparison.Ordinal))
            if reuse then
                let! browser = checkoutBrowser name
                let mutable bodyFailure: exn option = None
                try
                    do! journey browser
                with ex ->
                    bodyFailure <- Some ex
                try
                    do! checkinBrowser name browser
                with _ when bodyFailure.IsSome -> ()
                match bodyFailure with
                | Some ex -> ExceptionDispatchInfo.Capture(ex).Throw()
                | None -> ()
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
                        for pool in browserPools.Values do
                            for browser in pool do
                                try do! browser.DisposeAsync().AsTask() with _ -> ()
                            pool.Clear()
                        browserPools.Clear()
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
    do! Assertions.Expect(page.GetByTestId("project-switcher-toggle")).ToBeVisibleAsync()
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
    elif name = Texts.addFocused then scope.GetByRole(AriaRole.Button, LocatorGetByRoleOptions(Name = "+ Principal", Exact = true))
    elif name = Texts.addReference then scope.GetByRole(AriaRole.Button, LocatorGetByRoleOptions(Name = "+ Referência", Exact = true))
    else scope.GetByRole(AriaRole.Button, LocatorGetByRoleOptions(Name = name, Exact = true))
let link (scope: ILocator) (name: string) = scope.GetByRole(AriaRole.Link, LocatorGetByRoleOptions(Name = name, Exact = true))
let region (page: IPage) (name: string) = page.GetByRole(AriaRole.Region, PageGetByRoleOptions(Name = name, Exact = true))
let listNamed (page: IPage) (name: string) = page.GetByRole(AriaRole.List, PageGetByRoleOptions(Name = name, Exact = true))

let click (control: ILocator) = task {
    do! Assertions.Expect(control).ToBeVisibleAsync()
    do! control.ClickAsync()
}

let openProjectMenu (page: IPage) = task {
    let menu = page.GetByTestId("project-switcher-menu")
    let! visible = menu.IsVisibleAsync()
    if not visible then
        do! click (page.GetByTestId("project-switcher-toggle"))
        do! Assertions.Expect(menu).ToBeVisibleAsync()
}

/// Configures a cloud preset (Google Gemini) via the dedicated "Serviço de resumo" page,
/// then returns to the previously opened document if one was open.
let configureCloudProvider (page: IPage) = task {
    let selectedDoc = page.Locator("ul.project-documents li button.item-open[aria-current='true']")
    let! hadDoc = selectedDoc.CountAsync()
    let! docName = if hadDoc > 0 then selectedDoc.First.InnerTextAsync() else Task.FromResult("")
    do! click (page.GetByTestId("provider-settings-open"))
    let panel = page.GetByTestId("provider-settings-view")
    do! Assertions.Expect(panel).ToBeVisibleAsync()
    let! _ = panel.GetByLabel(Texts.providerLabel).SelectOptionAsync([| "gemini" |])
    do! panel.GetByLabel(Texts.providerApiKeyLabel).FillAsync("test-api-key")
    do! click (button panel Texts.providerSave)
    do! Assertions.Expect(page.GetByText(Texts.providerSaved "Google Gemini")).ToBeVisibleAsync()
    if hadDoc > 0 then
        do! click (page.Locator("ul.project-documents li").Filter(LocatorFilterOptions(HasText = docName.Trim())).Locator("button.item-open"))
}

/// Configures local Ollama (no API key) via the dedicated "Serviço de resumo" page,
/// then returns to the previously opened document if one was open.
let configureLocalOllama (page: IPage) = task {
    let selectedDoc = page.Locator("ul.project-documents li button.item-open[aria-current='true']")
    let! hadDoc = selectedDoc.CountAsync()
    let! docName = if hadDoc > 0 then selectedDoc.First.InnerTextAsync() else Task.FromResult("")
    do! click (page.GetByTestId("provider-settings-open"))
    let panel = page.GetByTestId("provider-settings-view")
    do! Assertions.Expect(panel).ToBeVisibleAsync()
    let! _ = panel.GetByLabel(Texts.providerLabel).SelectOptionAsync([| "ollama" |])
    do! click (button panel Texts.providerSave)
    do! Assertions.Expect(page.GetByText(Texts.providerSaved "Ollama (local)")).ToBeVisibleAsync()
    if hadDoc > 0 then
        do! click (page.Locator("ul.project-documents li").Filter(LocatorFilterOptions(HasText = docName.Trim())).Locator("button.item-open"))
}
