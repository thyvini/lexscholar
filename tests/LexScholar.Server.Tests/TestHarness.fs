namespace LexScholar.Server.Tests

open System
open System.Collections.Generic
open System.IO
open System.Net.Http
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Hosting.Server
open Microsoft.AspNetCore.Hosting.Server.Features
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open LexScholar.Server
open LexScholar.Application

/// Owns test data independently of a host so multiple processes can target it.
type TemporaryWorkspace private (root: string) =
    member _.Root = root
    member _.DatabasePath = Path.Combine(root, "workspace.sqlite")

    static member Create() =
        let root = Path.Combine(Path.GetTempPath(), "lexscholar-tests", Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore
        new TemporaryWorkspace(root)

    interface IDisposable with
        member _.Dispose() = Directory.Delete(root, true)

module HostSetup =
    let builder root overrides =
        let options = WebApplicationOptions(ContentRootPath = root, EnvironmentName = "Testing", ApplicationName = typeof<WorkspaceConfiguration>.Assembly.GetName().Name)
        let builder = WebApplication.CreateBuilder(options)
        // Do not inherit developer configuration or environment-supplied paths.
        builder.Configuration.Sources.Clear()
        let settings = Dictionary<string, string>()
        settings.Add("LexScholar:DataDirectory", root)
        settings.Add("LexScholar:Port", "0")
        for key, value in overrides do
            settings.[key] <- value
        builder.Configuration.AddInMemoryCollection(settings) |> ignore
        builder.WebHost.UseUrls("http://127.0.0.1:0") |> ignore
        builder

/// Each instance owns a server and HTTP client, and a private directory and
/// database unless the caller supplies a workspace to reuse across restarts.
type TestHarness private (workspace: TemporaryWorkspace, ownsWorkspace: bool, app: WebApplication, client: HttpClient) =
    member _.Root = workspace.Root
    member _.DatabasePath = workspace.DatabasePath
    member _.App = app
    member _.Client = client

    static member Start(?settings: (string * string) list, ?serveClient: bool, ?configure: WebApplication -> unit, ?configureBuilder: WebApplicationBuilder -> unit, ?environment: string, ?workspace: TemporaryWorkspace, ?summaryHandler: HttpMessageHandler, ?googleHandler: HttpMessageHandler, ?emailHandler: HttpMessageHandler, ?summaryExtraction: SummaryEndpoints.PageExtraction, ?indexExtraction: RetrievalEndpoints.IndexExtraction, ?deletionRecovery: LexScholar.Infrastructure.LibraryDeletionRecovery.StartupForTests, ?emailClock: EmailReadingScheduler.EmailClock, ?emailSchedulerOptions: EmailReadingScheduler.EmailReadingSchedulerOptions) =
        let ownsWorkspace = Option.isNone workspace
        let workspace = match workspace with Some shared -> shared | None -> TemporaryWorkspace.Create()
        let mutable app: WebApplication option = None
        try
            let builder = HostSetup.builder workspace.Root (defaultArg settings [])
            deletionRecovery |> Option.iter (fun recovery -> builder.Services.AddSingleton<LexScholar.Infrastructure.LibraryDeletionRecovery.StartupForTests>(recovery) |> ignore)
            // The host takes the outgoing summary handler from DI when one is registered (research §7).
            summaryHandler |> Option.iter (fun handler -> builder.Services.AddSingleton<HttpMessageHandler>(handler) |> ignore)
            googleHandler |> Option.iter (fun handler -> builder.Services.AddSingleton<GoogleDocsEndpoints.GoogleHttpHandler>(GoogleDocsEndpoints.GoogleHttpHandler(handler)) |> ignore)
            emailHandler |> Option.iter (fun handler -> builder.Services.AddSingleton<EmailReadingEndpoints.EmailHttpHandler>(EmailReadingEndpoints.EmailHttpHandler(handler)) |> ignore)
            emailClock |> Option.iter (fun clock -> builder.Services.AddSingleton<EmailReadingScheduler.EmailClock>(clock) |> ignore)
            emailSchedulerOptions |> Option.iter (fun options -> builder.Services.AddSingleton<EmailReadingScheduler.EmailReadingSchedulerOptions>(options) |> ignore)
            summaryExtraction |> Option.iter (fun extraction -> builder.Services.AddSingleton<SummaryEndpoints.PageExtraction>(extraction) |> ignore)
            indexExtraction |> Option.iter (fun extraction -> builder.Services.AddSingleton<RetrievalEndpoints.IndexExtraction>(extraction) |> ignore)
            environment |> Option.iter (fun name -> builder.Environment.EnvironmentName <- name)
            if defaultArg serveClient false then
                builder.WebHost.UseStaticWebAssets() |> ignore
            // Runs before Program.create so builder.Logging providers are active when
            // Program.resolve/create captures loggers (e.g. LexScholar.RetrievalIndexer).
            configureBuilder |> Option.iter (fun setup -> setup builder)
            let host =
                match Program.create builder (defaultArg serveClient false) with
                | Ok host -> host
                | Error error -> failwithf "Test host unexpectedly rejected: %A" error
            app <- Some host
            configure |> Option.iter (fun setup -> setup host)
            // Program.create owns database initialization under the directory lock.
            host.StartAsync().GetAwaiter().GetResult()
            let server = host.Services.GetRequiredService<IServer>()
            let addresses = server.Features.Get<IServerAddressesFeature>().Addresses
            let address = addresses |> Seq.exactlyOne
            let client = new HttpClient(BaseAddress = Uri(address))
            new TestHarness(workspace, ownsWorkspace, host, client)
        with _ ->
            match app with
            | Some host -> host.DisposeAsync().AsTask().GetAwaiter().GetResult()
            | None -> ()
            if ownsWorkspace then (workspace :> IDisposable).Dispose()
            reraise()

    interface IDisposable with
        member _.Dispose() =
            client.Dispose()
            try
                app.StopAsync().GetAwaiter().GetResult()
            finally
                try app.DisposeAsync().AsTask().GetAwaiter().GetResult()
                finally if ownsWorkspace then (workspace :> IDisposable).Dispose()

/// Reaches the host's job registry from a test (the host publishes it in the application's properties).
module SummaryJobsAccess =
    /// Completes when the job of the pair has ended; the handshake tests use instead of polling.
    let settled (app: WebApplication) (project: Guid) (document: Guid) : System.Threading.Tasks.Task =
        let jobs = (app :> IApplicationBuilder).Properties["LexScholar.SummaryJobs"] :?> SummaryJobs
        jobs.Settled({ Project = project; Document = document } : LexScholar.Domain.SummaryKey)

    /// Seeds a confirmed cloud summary provider (Google Gemini) for tests that exercise summary behavior.
    let seedProvider (root: string) =
        let config : LexScholar.Domain.SummaryProviderConfig =
            { Provider = LexScholar.Domain.ProviderId.Gemini
              Endpoint = Uri("https://generativelanguage.googleapis.com/v1beta/openai")
              Model = "gemini-3.5-flash-lite"
              ApiKey = Some "test-api-key"
              Confirmed = true }
        LexScholar.Infrastructure.SummaryProviderStore.save root config

    /// Seeds an unconfirmed cloud summary provider (Google Gemini) for consent tests.
    let seedUnconfirmedProvider (root: string) =
        let config : LexScholar.Domain.SummaryProviderConfig =
            { Provider = LexScholar.Domain.ProviderId.Gemini
              Endpoint = Uri("https://generativelanguage.googleapis.com/v1beta/openai")
              Model = "gemini-3.5-flash-lite"
              ApiKey = Some "test-api-key"
              Confirmed = false }
        LexScholar.Infrastructure.SummaryProviderStore.save root config

    /// Seeds a local Ollama provider (loopback, no API key) for local-summary tests.
    let seedLocalProvider (root: string) =
        let config : LexScholar.Domain.SummaryProviderConfig =
            { Provider = LexScholar.Domain.ProviderId.Ollama
              Endpoint = Uri("http://127.0.0.1:11434/v1")
              Model = "qwen2.5:7b"
              ApiKey = None
              Confirmed = false }
        LexScholar.Infrastructure.SummaryProviderStore.save root config

/// Reaches the host's daily email-reading scheduler from tests without polling:
/// trigger one tick at the injected clock, then await idle deterministically.
module EmailSchedulerAccess =
    let scheduler (app: WebApplication) : EmailReadingScheduler.EmailReadingScheduler =
        (app :> IApplicationBuilder).Properties["LexScholar.EmailReadingScheduler"] :?> EmailReadingScheduler.EmailReadingScheduler

    let triggerTickAsync (app: WebApplication) : System.Threading.Tasks.Task<unit> =
        (scheduler app).TriggerTickAsync()

    let waitForIdleAsync (app: WebApplication) : System.Threading.Tasks.Task<unit> =
        (scheduler app).WaitForIdleAsync()

/// Reaches the host's local retrieval background indexer from tests without polling.
module RetrievalIndexerAccess =
    let waitForIdle (app: WebApplication) : System.Threading.Tasks.Task =
        let indexer = (app :> IApplicationBuilder).Properties["LexScholar.RetrievalIndexer"] :?> RetrievalIndexer
        indexer.WaitForIdle()

    let waitForDocument (app: WebApplication) (documentId: Guid) : System.Threading.Tasks.Task =
        let indexer = (app :> IApplicationBuilder).Properties["LexScholar.RetrievalIndexer"] :?> RetrievalIndexer
        indexer.WaitForDocument(documentId)

/// Shared HTTP/log helpers for server contract and race tests.
module ServerTestHelpers =
    open System.Net
    open System.Net.Http.Headers
    open System.Text
    open System.Text.Json
    open Microsoft.Extensions.Logging
    open LexScholar.Infrastructure

    type CapturingProvider() =
        let lines = System.Collections.Concurrent.ConcurrentQueue<string>()
        member _.Lines = lines |> Seq.toList
        interface ILoggerProvider with
            member _.CreateLogger(_category) =
                { new ILogger with
                    member _.BeginScope(_state) = null
                    member _.IsEnabled(_level) = true
                    member _.Log(_level, _eventId, state, error, formatter) = lines.Enqueue(formatter.Invoke(state, error)) }
            member _.Dispose() = ()

    let token (client: HttpClient) =
        use response = client.GetAsync("/api/antiforgery").GetAwaiter().GetResult()
        use json = JsonDocument.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        json.RootElement.GetProperty("requestToken").GetString()

    let sendJson (harness: TestHarness) (path: string) (body: string) =
        use message = new HttpRequestMessage(HttpMethod.Post, path)
        message.Headers.TryAddWithoutValidation("Origin", harness.Client.BaseAddress.GetLeftPart(UriPartial.Authority)) |> ignore
        message.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", token harness.Client) |> ignore
        message.Content <- new StringContent(body, Encoding.UTF8, "application/json")
        use response = harness.Client.Send(message)
        response.StatusCode, response.Content.ReadAsStringAsync().GetAwaiter().GetResult()

    let problemCode (body: string) =
        use json = JsonDocument.Parse body
        json.RootElement.GetProperty("code").GetString()

    let documentPathFor (harness: TestHarness) (fixtureName: string) =
        use db = WorkspaceDb.create harness.Root
        let now = DateTimeOffset.UtcNow
        let workspace = Guid.NewGuid()
        let project = Guid.NewGuid()
        if db.Set<WorkspaceRow>() |> Seq.isEmpty then
            db.Add(WorkspaceRow(Id = workspace, CreatedUtc = now)) |> ignore
            db.SaveChanges() |> ignore
        let workspaceId = (db.Set<WorkspaceRow>() |> Seq.head).Id
        let name = $"P-{project:N}"
        db.Add(ResearchProjectRow(Id = project, WorkspaceId = workspaceId, Name = name, NormalizedName = name.ToUpperInvariant(), CreatedUtc = now)) |> ignore
        db.SaveChanges() |> ignore
        let bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "summary", fixtureName))
        let part = new ByteArrayContent(bytes)
        part.Headers.ContentType <- MediaTypeHeaderValue("application/pdf")
        use form = new MultipartFormDataContent()
        form.Add(part, "file", fixtureName)
        use uploadMsg = new HttpRequestMessage(HttpMethod.Post, "/api/documents")
        uploadMsg.Headers.TryAddWithoutValidation("Origin", harness.Client.BaseAddress.GetLeftPart(UriPartial.Authority)) |> ignore
        uploadMsg.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", token harness.Client) |> ignore
        uploadMsg.Content <- form
        use uploadResp = harness.Client.Send(uploadMsg)
        let uploadBody = uploadResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        if uploadResp.StatusCode <> HttpStatusCode.Created && uploadResp.StatusCode <> HttpStatusCode.OK then
            failwith $"upload failed: {uploadResp.StatusCode} {uploadBody}"
        let document = (use json = JsonDocument.Parse uploadBody in json.RootElement.GetProperty("id").GetGuid())
        let assocBody = JsonSerializer.Serialize({| documentId = string document; role = "FocusedSource" |})
        let assocStatus, assocText = sendJson harness $"/api/projects/{project}/documents" assocBody
        if assocStatus <> HttpStatusCode.Created then
            failwith $"associate failed: {assocStatus} {assocText}"
        $"/api/projects/{project}/documents/{document}/summary"

    let documentPath (harness: TestHarness) = documentPathFor harness "article-en.pdf"
