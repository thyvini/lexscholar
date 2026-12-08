/// HTTP contract tests for F013 summary provider setup routes (T004).
module LexScholar.Server.Tests.SummaryProviderContractTests

open System
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Http
open System.Text
open System.Text.Json
open Microsoft.AspNetCore.Hosting.Server
open Microsoft.AspNetCore.Hosting.Server.Features
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open LexScholar.Domain
open LexScholar.Infrastructure
open LexScholar.Server
open Xunit

let private csrfToken (client: HttpClient) =
    use response = client.GetAsync("/api/antiforgery").GetAwaiter().GetResult()
    use json = JsonDocument.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())
    json.RootElement.GetProperty("requestToken").GetString()

let private sendJson (client: HttpClient) (method: HttpMethod) (path: string) (body: string option) (csrf: string option) (origin: string option) =
    use message = new HttpRequestMessage(method, path)
    origin |> Option.iter (fun value -> message.Headers.TryAddWithoutValidation("Origin", value) |> ignore)
    csrf |> Option.iter (fun value -> message.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", value) |> ignore)
    body |> Option.iter (fun content -> message.Content <- new StringContent(content, Encoding.UTF8, "application/json"))
    use response = client.Send(message)
    response.StatusCode, response.Content.ReadAsStringAsync().GetAwaiter().GetResult()

let private sameOrigin (client: HttpClient) = Some (client.BaseAddress.GetLeftPart(UriPartial.Authority))

[<Fact; Trait("Task", "T004")>]
let ``GET /api/summary/provider returns all six curated presets and null active on a fresh workspace`` () =
    use harness = TestHarness.Start()
    let status, body = sendJson harness.Client HttpMethod.Get "/api/summary/provider" None None None
    Assert.Equal(HttpStatusCode.OK, status)
    use doc = JsonDocument.Parse body
    let presets = doc.RootElement.GetProperty("presets")
    let codes = [ for item in presets.EnumerateArray() -> item.GetProperty("provider").GetString() ]
    Assert.Equal<string list>([ "gemini"; "openai"; "claude"; "groq"; "openrouter"; "ollama" ], codes)
    Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("active").ValueKind)

[<Fact; Trait("Task", "T004")>]
let ``PUT and DELETE /api/summary/provider enforce Origin and CSRF protection`` () =
    use harness = TestHarness.Start()
    let payload = """{"provider":"ollama","model":"qwen2.5:7b"}"""
    let statusNoCsrf, _ = sendJson harness.Client HttpMethod.Put "/api/summary/provider" (Some payload) None (sameOrigin harness.Client)
    Assert.Equal(HttpStatusCode.Forbidden, statusNoCsrf)

    let token = csrfToken harness.Client
    let statusBadOrigin, _ = sendJson harness.Client HttpMethod.Put "/api/summary/provider" (Some payload) (Some token) (Some "http://evil.example")
    Assert.Equal(HttpStatusCode.Forbidden, statusBadOrigin)

    let deleteNoCsrf, _ = sendJson harness.Client HttpMethod.Delete "/api/summary/provider" None None (sameOrigin harness.Client)
    Assert.Equal(HttpStatusCode.Forbidden, deleteNoCsrf)

[<Fact; Trait("Task", "T004")>]
let ``PUT saves cloud preset without external calls, never returns apiKey, and persists across restart`` () =
    use workspace = TemporaryWorkspace.Create()
    let fake = new FakeChatService(ChatScript.Status 500)
    let secret = "SECRET-KEY-SENTINEL-T004"

    do
        use harness = TestHarness.Start(workspace = workspace, summaryHandler = fake)
        let token = csrfToken harness.Client
        let body = $"""{{"provider":"gemini","model":"gemini-3.5-flash-lite","apiKey":"{secret}"}}"""
        let status, responseBody = sendJson harness.Client HttpMethod.Put "/api/summary/provider" (Some body) (Some token) (sameOrigin harness.Client)
        Assert.Equal(HttpStatusCode.OK, status)
        Assert.DoesNotContain(secret, responseBody)
        Assert.Empty(fake.Requests)
        use doc = JsonDocument.Parse responseBody
        let active = doc.RootElement.GetProperty("active")
        Assert.Equal("gemini", active.GetProperty("provider").GetString())
        Assert.Equal("Google Gemini", active.GetProperty("label").GetString())
        Assert.Equal("generativelanguage.googleapis.com", active.GetProperty("host").GetString())
        Assert.Equal("gemini-3.5-flash-lite", active.GetProperty("model").GetString())
        Assert.False(active.GetProperty("isLocal").GetBoolean())
        Assert.True(active.GetProperty("hasApiKey").GetBoolean())
        Assert.False(active.GetProperty("confirmed").GetBoolean())

    // Reload on a fresh host sharing the same workspace
    use restarted = TestHarness.Start(workspace = workspace)
    let status, reloadedBody = sendJson restarted.Client HttpMethod.Get "/api/summary/provider" None None None
    Assert.Equal(HttpStatusCode.OK, status)
    Assert.DoesNotContain(secret, reloadedBody)
    use reloaded = JsonDocument.Parse reloadedBody
    let active = reloaded.RootElement.GetProperty("active")
    Assert.Equal("gemini", active.GetProperty("provider").GetString())
    Assert.True(active.GetProperty("hasApiKey").GetBoolean())

[<Fact; Trait("Task", "T004")>]
let ``PUT saves local Ollama without key and DELETE removes config idempotently`` () =
    use harness = TestHarness.Start()
    let token = csrfToken harness.Client
    let status, body =
        sendJson harness.Client HttpMethod.Put "/api/summary/provider"
            (Some """{"provider":"ollama","model":"qwen2.5:7b"}""") (Some token) (sameOrigin harness.Client)
    Assert.Equal(HttpStatusCode.OK, status)
    use doc = JsonDocument.Parse body
    let active = doc.RootElement.GetProperty("active")
    Assert.Equal("ollama", active.GetProperty("provider").GetString())
    Assert.True(active.GetProperty("isLocal").GetBoolean())
    Assert.False(active.GetProperty("hasApiKey").GetBoolean())
    Assert.True(File.Exists(Path.Combine(harness.Root, "summary-provider.json")))

    let del1, _ = sendJson harness.Client HttpMethod.Delete "/api/summary/provider" None (Some token) (sameOrigin harness.Client)
    Assert.Equal(HttpStatusCode.NoContent, del1)
    Assert.False(File.Exists(Path.Combine(harness.Root, "summary-provider.json")))

    let del2, _ = sendJson harness.Client HttpMethod.Delete "/api/summary/provider" None (Some token) (sameOrigin harness.Client)
    Assert.Equal(HttpStatusCode.NoContent, del2)

    let getStatus, getBody = sendJson harness.Client HttpMethod.Get "/api/summary/provider" None None None
    Assert.Equal(HttpStatusCode.OK, getStatus)
    use after = JsonDocument.Parse getBody
    Assert.Equal(JsonValueKind.Null, after.RootElement.GetProperty("active").ValueKind)

[<Fact; Trait("Task", "T004")>]
let ``PUT rejects invalid, insecure, malformed, and oversized configs with typed reason and never echoes apiKey`` () =
    use harness = TestHarness.Start()
    let token = csrfToken harness.Client
    let secret = "SECRET-REJECTED-SENTINEL-T004"

    // Save a valid provider first to confirm failed saves never overwrite it
    let okStatus, _ =
        sendJson harness.Client HttpMethod.Put "/api/summary/provider"
            (Some """{"provider":"ollama","model":"qwen2.5:7b"}""") (Some token) (sameOrigin harness.Client)
    Assert.Equal(HttpStatusCode.OK, okStatus)

    let cases =
        [ "unknown_provider", $"""{{"provider":"bogus","model":"m","apiKey":"{secret}"}}"""
          "missing_model", $"""{{"provider":"gemini","model":"  ","apiKey":"{secret}"}}"""
          "missing_api_key", """{"provider":"gemini","model":"gemini-3.5-flash-lite"}"""
          "invalid_api_key", $"""{{"provider":"gemini","model":"gemini-3.5-flash-lite","apiKey":"bad\n{secret}"}}"""
          "missing_endpoint", $"""{{"provider":"custom","model":"m","apiKey":"{secret}"}}"""
          "invalid_endpoint", $"""{{"provider":"custom","endpoint":"https://user:pass@example.com/v1","model":"m","apiKey":"{secret}"}}"""
          "insecure_remote_endpoint", $"""{{"provider":"custom","endpoint":"http://192.168.1.5:8000/v1","model":"m","apiKey":"{secret}"}}"""
          "invalid_request", "{not json"
          "request_too_large", $"""{{"provider":"ollama","model":"{String('x', 17000)}"}}""" ]
    for expectedReason, payload in cases do
        let status, responseBody =
            sendJson harness.Client HttpMethod.Put "/api/summary/provider" (Some payload) (Some token) (sameOrigin harness.Client)
        Assert.Equal(HttpStatusCode.BadRequest, status)
        Assert.DoesNotContain(secret, responseBody)
        use doc = JsonDocument.Parse responseBody
        Assert.Equal("invalid_provider_config", doc.RootElement.GetProperty("code").GetString())
        Assert.Equal(expectedReason, doc.RootElement.GetProperty("reason").GetString())

    // Original Ollama config remained intact
    let _, getBody = sendJson harness.Client HttpMethod.Get "/api/summary/provider" None None None
    use after = JsonDocument.Parse getBody
    Assert.Equal("ollama", after.RootElement.GetProperty("active").GetProperty("provider").GetString())

[<Fact; Trait("Task", "T004")>]
let ``PUT supports custom clearApiKey true to remove a saved optional key`` () =
    use harness = TestHarness.Start()
    let token = csrfToken harness.Client
    let s1, b1 =
        sendJson harness.Client HttpMethod.Put "/api/summary/provider"
            (Some """{"provider":"custom","endpoint":"https://llm.example.org/v1","model":"m1","apiKey":"opt-key"}""")
            (Some token) (sameOrigin harness.Client)
    Assert.Equal(HttpStatusCode.OK, s1)
    use d1 = JsonDocument.Parse b1
    Assert.True(d1.RootElement.GetProperty("active").GetProperty("hasApiKey").GetBoolean())

    let s2, b2 =
        sendJson harness.Client HttpMethod.Put "/api/summary/provider"
            (Some """{"provider":"custom","endpoint":"https://llm.example.org/v1","model":"m1","clearApiKey":true}""")
            (Some token) (sameOrigin harness.Client)
    Assert.Equal(HttpStatusCode.OK, s2)
    use d2 = JsonDocument.Parse b2
    Assert.False(d2.RootElement.GetProperty("active").GetProperty("hasApiKey").GetBoolean())

[<Fact; Trait("Task", "T007")>]
let ``startup deletes legacy ChatGPT files and warns sanitized without blocking when cleanup is incomplete`` () = task {
    use workspace = TemporaryWorkspace.Create()
    let secret = "LEGACY-OAUTH-REFRESH-SENTINEL-T007"
    let signinPath = Path.Combine(workspace.Root, "chatgpt-signin.json")
    let signinTmpPath = Path.Combine(workspace.Root, "chatgpt-signin.json.deadbeef.tmp")
    let welcomePath = Path.Combine(workspace.Root, "chatgpt-welcome-shown")
    File.WriteAllText(signinPath, $"""{{"refreshToken":"{secret}"}}""")
    File.WriteAllText(signinTmpPath, secret)
    File.WriteAllText(welcomePath, "shown")
    SummaryJobsAccess.seedLocalProvider workspace.Root

    do! task {
        let logs = new ServerTestHelpers.CapturingProvider()
        let builder = HostSetup.builder workspace.Root []
        builder.Logging.AddProvider(logs) |> ignore
        use app =
            match Program.create builder false with
            | Ok host -> host
            | Error err -> failwithf "Unexpected startup failure: %A" err
        do! app.StartAsync()
        try
            Assert.False(File.Exists signinPath)
            Assert.False(File.Exists signinTmpPath)
            Assert.False(File.Exists welcomePath)
            Assert.True(File.Exists(Path.Combine(workspace.Root, "summary-provider.json")))
            Assert.DoesNotContain(logs.Lines, fun line -> line.Contains("legacy sign-in"))
            Assert.DoesNotContain(logs.Lines, fun line -> line.Contains(secret))
            let address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses |> Seq.exactlyOne
            use client = new HttpClient(BaseAddress = Uri(address))
            let status, body = sendJson client HttpMethod.Get "/api/summary/provider" None None None
            Assert.Equal(HttpStatusCode.OK, status)
            use doc = JsonDocument.Parse body
            Assert.Equal("ollama", doc.RootElement.GetProperty("active").GetProperty("provider").GetString())
        finally
            app.StopAsync().GetAwaiter().GetResult()
    }

    // Now arrange an unremovable legacy entry and verify sanitized warning + normal startup
    Directory.CreateDirectory(signinPath) |> ignore
    File.WriteAllText(welcomePath, "shown-again")
    let warningLogs = new ServerTestHelpers.CapturingProvider()
    let builder2 = HostSetup.builder workspace.Root []
    builder2.Logging.AddProvider(warningLogs) |> ignore
    use app2 =
        match Program.create builder2 false with
        | Ok host -> host
        | Error err -> failwithf "Startup should not be blocked by incomplete legacy cleanup: %A" err
    do! app2.StartAsync()
    try
        Assert.False(File.Exists welcomePath)
        let warning =
            warningLogs.Lines
            |> List.filter (fun line -> line.Contains("legacy sign-in"))
            |> Assert.Single
        Assert.Equal("Could not remove all legacy sign-in files; cleanup will be retried at next startup.", warning)
        Assert.DoesNotContain(workspace.Root, warning)
        Assert.DoesNotContain("chatgpt-signin.json", warning)
        let address = app2.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses |> Seq.exactlyOne
        use client = new HttpClient(BaseAddress = Uri(address))
        let status, _ = sendJson client HttpMethod.Get "/api/summary/provider" None None None
        Assert.Equal(HttpStatusCode.OK, status)
    finally
        app2.StopAsync().GetAwaiter().GetResult()
}

[<Fact; Trait("Task", "T007")>]
let ``removed F005 ChatGPT and legacy destination routes return 404`` () =
    use harness = TestHarness.Start()
    let token = csrfToken harness.Client
    let origin = sameOrigin harness.Client

    let routes =
        [ HttpMethod.Get, "/api/summary/destinations", None, None, None
          HttpMethod.Post, "/api/chatgpt/sign-in", None, Some token, origin
          HttpMethod.Get, "/auth/callback?code=abc&state=xyz", None, None, None
          HttpMethod.Post, "/api/chatgpt/sign-out", None, Some token, origin
          HttpMethod.Post, "/api/chatgpt/welcome/dismiss", None, Some token, origin ]

    for method, path, body, csrf, orig in routes do
        let status, _ = sendJson harness.Client method path body csrf orig
        Assert.Equal(HttpStatusCode.NotFound, status)

[<Fact; Trait("Task", "T007")>]
let ``historical ChatGPT plan summaries remain readable and exported in ZIP archives`` () = task {
    use harness = TestHarness.Start()
    let summaryPath = ServerTestHelpers.documentPath harness
    let segments = summaryPath.Split('/', StringSplitOptions.RemoveEmptyEntries)
    let projectId = Guid.Parse segments.[2]
    let documentId = Guid.Parse segments.[4]
    let generatedAt = DateTimeOffset(2026, 4, 1, 12, 0, 0, TimeSpan.Zero)
    let historical : DocumentSummary =
        { DocumentId = documentId
          Points = [ { Text = "Ponto histórico preservado após remoção do ChatGPT."; Pages = [ 1 ] } ]
          PagesCovered = [ 1 ]
          UnreadablePages = []
          OmittedPoints = 0
          GeneratedAt = generatedAt
          ServiceHost = "ChatGPT plan"
          Model = "gpt-5.4-mini" }
    SummaryRepository.save harness.Root { Project = projectId; Document = documentId } historical

    let getStatus, getBody = sendJson harness.Client HttpMethod.Get summaryPath None None None
    Assert.Equal(HttpStatusCode.OK, getStatus)
    use getDoc = JsonDocument.Parse getBody
    Assert.Equal("finished", getDoc.RootElement.GetProperty("status").GetString())
    let summary = getDoc.RootElement.GetProperty("summary")
    Assert.Equal("ChatGPT plan", summary.GetProperty("serviceHost").GetString())
    Assert.Equal("gpt-5.4-mini", summary.GetProperty("model").GetString())
    Assert.Equal(
        "Ponto histórico preservado após remoção do ChatGPT.",
        summary.GetProperty("points").[0].GetProperty("text").GetString())

    let token = csrfToken harness.Client
    use request = new HttpRequestMessage(HttpMethod.Post, "/api/library/export")
    request.Headers.Add("Origin", harness.Client.BaseAddress.GetLeftPart(UriPartial.Authority))
    request.Headers.Add("X-CSRF-TOKEN", token)
    use! exportResp = harness.Client.SendAsync(request)
    Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode)
    use! content = exportResp.Content.ReadAsStreamAsync()
    use zip = new ZipArchive(content, ZipArchiveMode.Read)

    let expectedTextPath = $"summaries/{projectId:D}/{documentId:D}.txt"
    use manifestStream = zip.GetEntry("manifest.json").Open()
    use manifestDoc = JsonDocument.Parse(manifestStream)
    let assoc = manifestDoc.RootElement.GetProperty("associations").[0]
    let exportedSummary = assoc.GetProperty("summary")
    Assert.Equal("ChatGPT plan", exportedSummary.GetProperty("serviceHost").GetString())
    Assert.Equal("gpt-5.4-mini", exportedSummary.GetProperty("model").GetString())
    Assert.Equal(expectedTextPath, exportedSummary.GetProperty("textPath").GetString())

    use txtStream = zip.GetEntry(expectedTextPath).Open()
    use reader = new StreamReader(txtStream)
    let txt = reader.ReadToEnd()
    Assert.Contains("Serviço: ChatGPT plan", txt)
    Assert.Contains("Modelo: gpt-5.4-mini", txt)
    Assert.Contains("Ponto histórico preservado após remoção do ChatGPT.", txt)
}

[<Fact; Trait("Task", "T009")>]
let ``updating only model on a confirmed cloud preset retains saved API key and resets ordinary consent`` () = task {
    use fake = new FakeChatService(ChatScript.Reply """{"points":[{"text":"Resumo preservando chave","pages":[1]}]}""")
    use harness = TestHarness.Start(summaryHandler = fake)
    let token = csrfToken harness.Client
    let origin = sameOrigin harness.Client
    let secret = "sk-gemini-retained-T009"

    let s1, _ =
        sendJson harness.Client HttpMethod.Put "/api/summary/provider"
            (Some $"""{{"provider":"gemini","model":"gemini-3.5-flash-lite","apiKey":"{secret}"}}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, s1)

    let summaryPath = ServerTestHelpers.documentPath harness
    let segments = summaryPath.Split('/', StringSplitOptions.RemoveEmptyEntries)
    let projectId, documentId = Guid.Parse segments.[2], Guid.Parse segments.[4]

    // First confirmed summary sets confirmed = true
    let post1, _ = ServerTestHelpers.sendJson harness summaryPath """{"confirmSend":true}"""
    Assert.Equal(HttpStatusCode.Accepted, post1)
    do! SummaryJobsAccess.settled harness.App projectId documentId
    Assert.Equal(Some $"Bearer {secret}", (Assert.Single fake.Requests).Authorization)

    // Update ONLY the model without re-pasting the API key
    let s2, b2 =
        sendJson harness.Client HttpMethod.Put "/api/summary/provider"
            (Some """{"provider":"gemini","model":"gemini-3.5-pro"}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, s2)
    Assert.DoesNotContain(secret, b2)
    use d2 = JsonDocument.Parse b2
    let active2 = d2.RootElement.GetProperty("active")
    Assert.True(active2.GetProperty("hasApiKey").GetBoolean())
    Assert.False(active2.GetProperty("confirmed").GetBoolean())
    Assert.Equal("gemini-3.5-pro", active2.GetProperty("model").GetString())

    // Deleting previous summary and requesting without confirmSend must now require fresh consent
    let delStatus, _ = sendJson harness.Client HttpMethod.Delete summaryPath None (Some token) origin
    Assert.Equal(HttpStatusCode.NoContent, delStatus)

    let conflictStatus, conflictBody = ServerTestHelpers.sendJson harness summaryPath """{"confirmSend":false}"""
    Assert.Equal(HttpStatusCode.Conflict, conflictStatus)
    use conflictDoc = JsonDocument.Parse conflictBody
    Assert.Equal("confirmation_required", conflictDoc.RootElement.GetProperty("code").GetString())
    Assert.Equal("gemini-3.5-pro", conflictDoc.RootElement.GetProperty("model").GetString())

    // Confirming uses the retained saved API key with the updated model
    let post2, _ = ServerTestHelpers.sendJson harness summaryPath """{"confirmSend":true}"""
    Assert.Equal(HttpStatusCode.Accepted, post2)
    do! SummaryJobsAccess.settled harness.App projectId documentId
    Assert.Equal(2, fake.Requests.Length)
    Assert.Equal(Some $"Bearer {secret}", fake.Requests.[1].Authorization)
    Assert.Contains("gemini-3.5-pro", fake.Requests.[1].Body)
}

[<Fact; Trait("Task", "T009")>]
let ``custom HTTPS and loopback HTTP services drop key on host change and reject insecure remote HTTP without overwriting`` () = task {
    use fake = new FakeChatService(ChatScript.Reply """{"points":[{"text":"Resumo customizado","pages":[1]}]}""")
    use harness = TestHarness.Start(summaryHandler = fake)
    let token = csrfToken harness.Client
    let origin = sameOrigin harness.Client
    let secret = "sk-custom-host-a-T009"

    let s1, b1 =
        sendJson harness.Client HttpMethod.Put "/api/summary/provider"
            (Some $"""{{"provider":"custom","endpoint":"https://custom-a.example.org/v1","model":"custom-m1","apiKey":"{secret}"}}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, s1)
    Assert.DoesNotContain(secret, b1)

    let summaryPath = ServerTestHelpers.documentPath harness
    let segments = summaryPath.Split('/', StringSplitOptions.RemoveEmptyEntries)
    let projectId, documentId = Guid.Parse segments.[2], Guid.Parse segments.[4]

    // Remote custom HTTPS requires consent before sending
    let cStatus, cBody = ServerTestHelpers.sendJson harness summaryPath """{"confirmSend":false}"""
    Assert.Equal(HttpStatusCode.Conflict, cStatus)
    use cDoc = JsonDocument.Parse cBody
    Assert.Equal("confirmation_required", cDoc.RootElement.GetProperty("code").GetString())
    Assert.Equal("custom-a.example.org", cDoc.RootElement.GetProperty("serviceHost").GetString())

    let p1, _ = ServerTestHelpers.sendJson harness summaryPath """{"confirmSend":true}"""
    Assert.Equal(HttpStatusCode.Accepted, p1)
    do! SummaryJobsAccess.settled harness.App projectId documentId
    Assert.Equal(Some $"Bearer {secret}", fake.Requests.[0].Authorization)

    // Insecure remote HTTP is rejected without overwriting saved custom-a config
    let badStatus, badBody =
        sendJson harness.Client HttpMethod.Put "/api/summary/provider"
            (Some """{"provider":"custom","endpoint":"http://custom-b.example.org/v1","model":"m2"}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.BadRequest, badStatus)
    use badDoc = JsonDocument.Parse badBody
    Assert.Equal("insecure_remote_endpoint", badDoc.RootElement.GetProperty("reason").GetString())

    let _, stillBody = sendJson harness.Client HttpMethod.Get "/api/summary/provider" None None None
    use stillDoc = JsonDocument.Parse stillBody
    Assert.Equal("custom-a.example.org", stillDoc.RootElement.GetProperty("active").GetProperty("host").GetString())
    Assert.True(stillDoc.RootElement.GetProperty("active").GetProperty("hasApiKey").GetBoolean())
    Assert.True(stillDoc.RootElement.GetProperty("active").GetProperty("confirmed").GetBoolean())

    // Switching to a different HTTPS host without supplying a key drops the previous host's key and resets consent
    let s2, b2 =
        sendJson harness.Client HttpMethod.Put "/api/summary/provider"
            (Some """{"provider":"custom","endpoint":"https://custom-b.example.org/v1","model":"m2"}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, s2)
    use d2 = JsonDocument.Parse b2
    let active2 = d2.RootElement.GetProperty("active")
    Assert.Equal("custom-b.example.org", active2.GetProperty("host").GetString())
    Assert.False(active2.GetProperty("hasApiKey").GetBoolean())
    Assert.False(active2.GetProperty("confirmed").GetBoolean())

    // Loopback custom HTTP requires no key and summarizes without off-machine consent
    let s3, b3 =
        sendJson harness.Client HttpMethod.Put "/api/summary/provider"
            (Some """{"provider":"custom","endpoint":"http://127.0.0.1:1234/v1","model":"local-m"}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, s3)
    use d3 = JsonDocument.Parse b3
    let active3 = d3.RootElement.GetProperty("active")
    Assert.True(active3.GetProperty("isLocal").GetBoolean())
    Assert.False(active3.GetProperty("hasApiKey").GetBoolean())

    let delStatus, _ = sendJson harness.Client HttpMethod.Delete summaryPath None (Some token) origin
    Assert.Equal(HttpStatusCode.NoContent, delStatus)

    let p2, _ = ServerTestHelpers.sendJson harness summaryPath """{"confirmSend":false}"""
    Assert.Equal(HttpStatusCode.Accepted, p2)
    do! SummaryJobsAccess.settled harness.App projectId documentId
    Assert.Equal(2, fake.Requests.Length)
    Assert.Equal(None, fake.Requests.[1].Authorization)
}

[<Fact; Trait("Task", "T010")>]
let ``PUT switching provider while an ordinary summary is held cancels with provider_changed and leaks no secrets or text`` () = task {
    use fake = new FakeChatService(ChatScript.WaitUntilCancelled)
    let logs = new ServerTestHelpers.CapturingProvider()
    use harness =
        TestHarness.Start(
            summaryHandler = fake,
            configure = fun app -> app.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs))
    let token = csrfToken harness.Client
    let origin = sameOrigin harness.Client
    let secret = "sk-SENTINEL-T010-PUT-SECRET"
    let instruction = "INSTRUCAO-SENTINEL-T010-CONFIDENCIAL"

    let s1, b1 =
        sendJson harness.Client HttpMethod.Put "/api/summary/provider"
            (Some $"""{{"provider":"gemini","model":"gemini-3.5-flash-lite","apiKey":"{secret}"}}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, s1)

    let summaryPath = ServerTestHelpers.documentPath harness
    let segments = summaryPath.Split('/', StringSplitOptions.RemoveEmptyEntries)
    let projectId, documentId = Guid.Parse segments.[2], Guid.Parse segments.[4]

    let postStatus, postBody =
        ServerTestHelpers.sendJson harness summaryPath $"""{{"confirmSend":true,"instruction":"{instruction}"}}"""
    Assert.Equal(HttpStatusCode.Accepted, postStatus)
    do! fake.Waiting

    // Switch provider while the summary call is in flight
    let switchStatus, switchBody =
        sendJson harness.Client HttpMethod.Put "/api/summary/provider"
            (Some """{"provider":"ollama","model":"qwen2.5:7b"}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, switchStatus)

    do! fake.Cancelled
    do! SummaryJobsAccess.settled harness.App projectId documentId

    let stateStatus, stateBody = sendJson harness.Client HttpMethod.Get summaryPath None None None
    Assert.Equal(HttpStatusCode.OK, stateStatus)
    use stateDoc = JsonDocument.Parse stateBody
    Assert.Equal("failed", stateDoc.RootElement.GetProperty("status").GetString())
    Assert.Equal("provider_changed", stateDoc.RootElement.GetProperty("code").GetString())

    // Secret & prompt hygiene across all HTTP responses and host logs
    let sentBody = (Assert.Single fake.Requests).Body
    Assert.Contains(instruction, sentBody)
    let documentSnippet =
        use reqDoc = JsonDocument.Parse sentBody
        let userContent = reqDoc.RootElement.GetProperty("messages").[1].GetProperty("content").GetString()
        userContent.Substring(0, min 40 userContent.Length).Trim()
    for canary in [ secret; instruction; documentSnippet ] do
        if not (String.IsNullOrWhiteSpace canary) then
            for response in [ b1; postBody; switchBody; stateBody ] do
                Assert.DoesNotContain(canary, response)
            Assert.DoesNotContain(logs.Lines, fun line -> line.Contains(canary))
}

[<Fact; Trait("Task", "T010")>]
let ``DELETE removing provider while regeneration is held cancels cleanly, removes file, preserves saved summary, and leaks no secrets`` () = task {
    use fake = new FakeChatService(fun number ->
        match number with
        | 1 -> ChatScript.Reply """{"points":[{"text":"Resumo salvo antes da remoção","pages":[1]}]}"""
        | _ -> ChatScript.WaitUntilCancelled)
    let logs = new ServerTestHelpers.CapturingProvider()
    use harness =
        TestHarness.Start(
            summaryHandler = fake,
            configure = fun app -> app.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs))
    let token = csrfToken harness.Client
    let origin = sameOrigin harness.Client
    let secret = "gsk-SENTINEL-T010-DELETE-SECRET"
    let feedback = "FEEDBACK-SENTINEL-T010-CONFIDENCIAL"

    let s1, b1 =
        sendJson harness.Client HttpMethod.Put "/api/summary/provider"
            (Some $"""{{"provider":"groq","model":"qwen/qwen3.8-27b","apiKey":"{secret}"}}""")
            (Some token) origin
    Assert.Equal(HttpStatusCode.OK, s1)
    let providerFile = Path.Combine(harness.Root, "summary-provider.json")
    Assert.True(File.Exists providerFile)

    let summaryPath = ServerTestHelpers.documentPath harness
    let segments = summaryPath.Split('/', StringSplitOptions.RemoveEmptyEntries)
    let projectId, documentId = Guid.Parse segments.[2], Guid.Parse segments.[4]

    let p1, _ = ServerTestHelpers.sendJson harness summaryPath """{"confirmSend":true}"""
    Assert.Equal(HttpStatusCode.Accepted, p1)
    do! SummaryJobsAccess.settled harness.App projectId documentId

    // Start regeneration and hold it in flight
    let regenStatus, regenBody =
        ServerTestHelpers.sendJson harness (summaryPath + "/regenerate") $"""{{"confirmSend":true,"instruction":"{feedback}"}}"""
    Assert.Equal(HttpStatusCode.Accepted, regenStatus)
    do! fake.Waiting

    // Remove provider configuration while regeneration is running
    let delStatus, delBody = sendJson harness.Client HttpMethod.Delete "/api/summary/provider" None (Some token) origin
    Assert.Equal(HttpStatusCode.NoContent, delStatus)
    Assert.False(File.Exists providerFile)

    do! fake.Cancelled
    do! SummaryJobsAccess.settled harness.App projectId documentId

    let rStateStatus, rStateBody = sendJson harness.Client HttpMethod.Get (summaryPath + "/regenerate") None None None
    Assert.Equal(HttpStatusCode.OK, rStateStatus)
    use rStateDoc = JsonDocument.Parse rStateBody
    Assert.Equal("failed", rStateDoc.RootElement.GetProperty("status").GetString())
    Assert.Equal("provider_changed", rStateDoc.RootElement.GetProperty("code").GetString())

    // Previously saved summary in SQLite remains completely intact
    let savedStatus, savedBody = sendJson harness.Client HttpMethod.Get summaryPath None None None
    Assert.Equal(HttpStatusCode.OK, savedStatus)
    use savedDoc = JsonDocument.Parse savedBody
    Assert.Equal("finished", savedDoc.RootElement.GetProperty("status").GetString())
    Assert.Equal(
        "Resumo salvo antes da remoção",
        savedDoc.RootElement.GetProperty("summary").GetProperty("points").[0].GetProperty("text").GetString())

    // Zero leakage in HTTP responses or host logs
    for canary in [ secret; feedback ] do
        for response in [ b1; regenBody; delBody; rStateBody; savedBody ] do
            Assert.DoesNotContain(canary, response)
        Assert.DoesNotContain(logs.Lines, fun line -> line.Contains(canary))
}
