module LexScholar.Server.Program

open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting.StaticWebAssets
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open LexScholar.Server
open LexScholar.Infrastructure
open LexScholar.Application

type StartupError = ConfigurationFailure of ConfigurationError | LockFailure of LockError | InvalidPort of string

let describeStartupError = function
    | ConfigurationFailure (InvalidLimit (name, value)) -> $"Invalid {name} value '{value}': enter a positive whole number within the supported range."
    | ConfigurationFailure (NonPositiveLimit name) -> $"Invalid {name}: the limit must be greater than zero."
    | ConfigurationFailure (InvalidDataDirectory reason) -> $"Invalid {Configuration.DataDirectoryKey}: {reason}"
    | LockFailure (DirectoryAlreadyInUse directory) -> $"Data directory '{directory}' is already in use by another instance. Connect to that instance or choose a different directory."
    | InvalidPort value -> $"Invalid LexScholar:Port '{value}': use an integer from 0 to 65535."

type private DataDirectoryLease(handle: System.IDisposable) =
    member _.Release() = handle.Dispose()
    interface System.IDisposable with
        member this.Dispose() = this.Release()

let private createHost (builder: WebApplicationBuilder) (serveClient: bool) port =
    match Configuration.load builder.Configuration with
    | Error error -> Error (ConfigurationFailure error)
    | Ok configuration ->
        match DataDirectoryLock.acquire configuration.DataDirectory with
        | Error error -> Error (LockFailure error)
        | Ok handle ->
            let lease = new DataDirectoryLease(handle)
            try
                WorkspaceDb.initialize configuration.DataDirectory
                HostSecurity.configure builder port configuration.DataDirectory
                // The resolved factory singleton is disposed with the host even if
                // it is built but never started. ApplicationStopped also releases it
                // after a normal stop; SafeFileHandle disposal is idempotent.
                builder.Services.AddSingleton<DataDirectoryLease>(fun _ -> lease) |> ignore
                builder.Services.AddSingleton<LibraryCoordination>() |> ignore
                // Clean single-line console logs: silence noisy ASP.NET/EF result-object
                // chatter while keeping LexScholar diagnostic events at Information level.
                // Skip custom console formatting in Testing so ProcessHarness keeps clean JSON stdout.
                if builder.Environment.EnvironmentName <> "Testing" then
                    builder.Logging.AddSimpleConsole(fun options ->
                        options.SingleLine <- true
                        options.TimestampFormat <- "HH:mm:ss ") |> ignore
                builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning) |> ignore
                builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning) |> ignore
                builder.Logging.AddFilter("LexScholar", LogLevel.Information) |> ignore
                let app = builder.Build()
                try
                    app.Services.GetRequiredService<DataDirectoryLease>() |> ignore
                    app.Lifetime.ApplicationStopped.Register(fun () -> lease.Release()) |> ignore
                    // Local log only, so users can find their data (plan.md, "Linux
                    // local storage location"); never part of an API response.
                    app.Logger.LogInformation("Using data directory {DataDirectory}.", configuration.DataDirectory)
                    // Under the lock, after migrations and before serving: discard
                    // interrupted imports. Built first only so a logger exists.
                    // Resume durable, explicitly confirmed intents before orphan
                    // cleanup and before any requests or summary jobs can start.
                    let recovery =
                        if app.Environment.EnvironmentName = "Testing" then
                            app.Services.GetService<LibraryDeletionRecovery.StartupForTests>()
                        else null
                    try
                        if not (isNull recovery) then recovery.Invoke(configuration.DataDirectory)
                        else LibraryDeletionRecovery.run (app.Services.GetRequiredService<LibraryCoordination>()) configuration.DataDirectory
                    with _ ->
                        app.Logger.LogWarning("Could not finish deletion recovery; retained operations require attention.")
                    let cleanup = StorageCleanup.run configuration.DataDirectory
                    if cleanup.DeletionJournalReadFailed then
                        app.Logger.LogWarning("Could not read the deletion journal; original-file cleanup was skipped and will be retried at next startup.")
                    if cleanup.ExportCleanupIncomplete then
                        app.Logger.LogWarning("Could not remove all abandoned export files; private leftovers will be retried at next startup.")
                    if cleanup.LegacyCredentialCleanupIncomplete then
                        app.Logger.LogWarning("Could not remove all legacy sign-in files; cleanup will be retried at next startup.")
                    for storageKey in cleanup.Quarantined do
                        app.Logger.LogWarning("Moved unreferenced original {StorageKey} to quarantine.", storageKey)
                    for storageKey in cleanup.Conflicting do
                        app.Logger.LogWarning("Left unreferenced original {StorageKey} in place: quarantine already holds different content under that key.", storageKey)
                    HostSecurity.useSecurity app configuration.DataDirectory
                    if serveClient then
                        // Built applications use the development asset manifest;
                        // published applications use their physical wwwroot.
                        StaticWebAssetsLoader.UseStaticWebAssets(app.Environment, app.Configuration)
                    if serveClient then
                        app.MapStaticAssets() |> ignore
                        app.MapGet("/", System.Func<HttpContext, IResult>(fun context ->
                            let target =
                                if context.Request.QueryString.HasValue then
                                    "/index.html" + context.Request.QueryString.ToUriComponent()
                                else
                                    "/index.html"
                            Results.Redirect(target))) |> ignore
                    LexScholar.Server.Endpoints.map app configuration
                    Ok app
                with _ ->
                    app.DisposeAsync().AsTask().GetAwaiter().GetResult()
                    reraise()
            with _ ->
                lease.Release()
                reraise()

let create (builder: WebApplicationBuilder) (serveClient: bool) =
    let portValue = builder.Configuration.["LexScholar:Port"]
    let portResult =
        if isNull portValue then Ok 5000
        else
            match System.Int32.TryParse(portValue) with
            | true, port when port >= 0 && port <= 65535 -> Ok port
            | _ -> Error (InvalidPort portValue)
    match portResult with
    | Error error -> Error error
    | Ok port -> createHost builder serveClient port

[<EntryPoint>]
let main args =
    match create (WebApplication.CreateBuilder(args)) true with
    | Ok app ->
        use app = app
        app.Run()
        0
    | Error error ->
        System.Console.Error.WriteLine(describeStartupError error)
        1
