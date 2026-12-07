module LexScholar.Server.Tests.RegenerationReviewTests

open System
open System.Net
open System.Threading.Tasks
open System.Text.Json
open Xunit
open LexScholar.Domain
open LexScholar.Infrastructure
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open ServerTestHelpers

let private seedSaved (harness: TestHarness) path =
    let parts = (path: string).Split('/')
    let key = { Project = Guid.Parse parts[3]; Document = Guid.Parse parts[5] }
    let summary : StoredSummary =
        { DocumentId = key.Document; Points = [{ Text = "Original"; Pages = [1] }]
          PagesCovered = [1]; UnreadablePages = []; OmittedPoints = 0
          GeneratedAt = DateTimeOffset.UtcNow; ServiceHost = "old"; Model = "old" }
    SummaryRepository.save harness.Root key summary
    key, SummaryRepository.find harness.Root key

let private wait (work: Task) = work.WaitAsync(TimeSpan.FromSeconds 30.).GetAwaiter().GetResult()
let private status text =
    use json = JsonDocument.Parse(text: string)
    json.RootElement.GetProperty("status").GetString()

[<Fact; Trait("Task", "T024")>]
let ``unconfirmed replacement waiting in extraction adopts a concurrently admitted running job`` () =
    let entered = TaskCompletionSource()
    let release = TaskCompletionSource()
    let mutable extractions = 0
    let extraction : LexScholar.Server.SummaryEndpoints.PageExtraction =
        { Extract = fun _ _ -> task {
            if Threading.Interlocked.Increment(&extractions) = 1 then
                entered.SetResult()
                do! release.Task
            return Ok [{ Number = 1; Text = String.replicate 100 "Readable source text. " }] } }
    use service = new FakeChatService(ChatScript.WaitUntilCancelled)
    use harness = TestHarness.Start(summaryHandler = service, summaryExtraction = extraction)
    SummaryJobsAccess.seedProvider harness.Root
    let path = documentPath harness
    let key, saved = seedSaved harness path
    let pending = Task.Run(fun () -> sendJson harness (path + "/regenerate") "{}")
    try
        wait entered.Task
        let admitted, _ = sendJson harness (path + "/regenerate") """{"confirmSend":true}"""
        Assert.Equal(HttpStatusCode.Accepted, admitted)
        wait service.Waiting
    finally release.TrySetResult() |> ignore
    let response, content = pending.WaitAsync(TimeSpan.FromSeconds 30.).GetAwaiter().GetResult()
    Assert.Equal(HttpStatusCode.OK, response)
    Assert.Equal("running", status content)
    Assert.Single(service.Requests) |> ignore
    Assert.Equal(saved, SummaryRepository.find harness.Root key)
    let ordinary, durable = sendJson harness path "{}"
    Assert.Equal(HttpStatusCode.OK, ordinary)
    Assert.Equal("finished", status durable)
    Assert.Contains("Original", durable)
    sendJson harness (path + "/cancel") "{}" |> ignore
    Assert.Equal(saved, SummaryRepository.find harness.Root key)

[<Fact; Trait("Task", "T024")>]
let ``an already confirmed cloud provider still requires fresh consent for each replacement`` () =
    use fake = new FakeChatService(ChatScript.Reply """{"points":[{"text":"Generated","pages":[1]}]}""")
    use harness = TestHarness.Start(summaryHandler = fake)
    SummaryJobsAccess.seedUnconfirmedProvider harness.Root
    let path = documentPath harness
    let parts = path.Split('/')
    let project, document = Guid.Parse parts[3], Guid.Parse parts[5]
    let initial, _ = sendJson harness path """{"confirmSend":true}"""
    Assert.Equal(HttpStatusCode.Accepted, initial)
    wait (SummaryJobsAccess.settled harness.App project document)
    let key, saved = seedSaved harness path
    let before = fake.Requests.Length
    for payload in [ "{}"; """{"confirmSend":false}"""; """{"confirmSend":"true"}"""; """{"confirmSend":1}""" ] do
        let response, content = sendJson harness (path + "/regenerate") payload
        Assert.Equal(HttpStatusCode.Conflict, response)
        Assert.Contains("confirmation_required", content)
        Assert.Contains("generativelanguage.googleapis.com", content)
        Assert.Contains("gemini-3.5-flash-lite", content)
        Assert.Equal(before, fake.Requests.Length)
        Assert.Equal(saved, SummaryRepository.find harness.Root key)
    let accepted, _ = sendJson harness (path + "/regenerate") """{"confirmSend":true}"""
    Assert.Equal(HttpStatusCode.Accepted, accepted)
    wait (SummaryJobsAccess.settled harness.App project document)
    Assert.Equal("Generated", (SummaryRepository.find harness.Root key).Value.Points.Head.Text)
    let next, _ = sendJson harness (path + "/regenerate") "{}"
    Assert.Equal(HttpStatusCode.Conflict, next)

[<Theory; Trait("Task", "T024")>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``legacy GET list and ordinary POST never expose replacement stop or close states`` fail =
    use fake = new FakeChatService(if fail then ChatScript.Status 500 else ChatScript.WaitUntilCancelled)
    use harness = TestHarness.Start(summaryHandler = fake)
    SummaryJobsAccess.seedProvider harness.Root
    let path = documentPath harness
    let key, saved = seedSaved harness path
    let started, _ = sendJson harness (path + "/regenerate") """{"confirmSend":true}"""
    Assert.Equal(HttpStatusCode.Accepted, started)
    if fail then wait (SummaryJobsAccess.settled harness.App key.Project key.Document) else wait fake.Waiting
    let get = harness.Client.GetStringAsync(path).GetAwaiter().GetResult()
    Assert.Equal("finished", status get)
    let replacement = harness.Client.GetStringAsync(path + "/regenerate").GetAwaiter().GetResult()
    Assert.Equal((if fail then "failed" else "running"), status replacement)
    let ordinaryStatus, ordinary = sendJson harness path "{}"
    Assert.Equal(HttpStatusCode.OK, ordinaryStatus)
    Assert.Equal("finished", status ordinary)
    let list = harness.Client.GetStringAsync("/api/summaries").GetAwaiter().GetResult()
    use json = JsonDocument.Parse list
    Assert.Equal("finished", json.RootElement.[0].GetProperty("status").GetString())
    Assert.Equal(saved, SummaryRepository.find harness.Root key)

[<Fact; Trait("Task", "T024")>]
let ``ordinary POST after failed replacement bypasses unconfigured provider checks`` () =
    use fake = new FakeChatService(ChatScript.Status 500)
    use harness = TestHarness.Start(summaryHandler = fake)
    SummaryJobsAccess.seedProvider harness.Root
    let path = documentPath harness
    let key, saved = seedSaved harness path
    let started, _ = sendJson harness (path + "/regenerate") """{"confirmSend":true}"""
    Assert.Equal(HttpStatusCode.Accepted, started)
    wait (SummaryJobsAccess.settled harness.App key.Project key.Document)
    SummaryProviderStore.delete harness.Root
    let response, content = sendJson harness path "{}"
    Assert.Equal(HttpStatusCode.OK, response)
    Assert.Equal("finished", status content)
    Assert.Contains("Original", content)
    Assert.Single(fake.Requests) |> ignore
    Assert.Equal(saved, SummaryRepository.find harness.Root key)

[<Fact; Trait("Task", "T024")>]
let ``cancel while extracting invalidates admission even when extraction ignores cancellation`` () =
    let entered = TaskCompletionSource()
    let release = TaskCompletionSource()
    let extraction : LexScholar.Server.SummaryEndpoints.PageExtraction =
        { Extract = fun _ _ -> task {
            entered.SetResult()
            do! release.Task
            return Ok [{ Number = 1; Text = String.replicate 100 "Readable text for summary. " }] } }
    use fake = new FakeChatService(ChatScript.Reply """{"points":[{"text":"Replacement","pages":[1]}]}""")
    use harness = TestHarness.Start(summaryHandler = fake, summaryExtraction = extraction)
    SummaryJobsAccess.seedProvider harness.Root
    let path = documentPath harness
    let key, saved = seedSaved harness path
    let pending = Task.Run(fun () -> sendJson harness (path + "/regenerate") """{"confirmSend":true}""")
    wait entered.Task
    let cancelled, _ = sendJson harness (path + "/cancel") "{}"
    Assert.Equal(HttpStatusCode.NoContent, cancelled)
    release.SetResult()
    let response, _ = pending.WaitAsync(TimeSpan.FromSeconds 30.).GetAwaiter().GetResult()
    Assert.Equal(HttpStatusCode.Conflict, response)
    wait (SummaryJobsAccess.settled harness.App key.Project key.Document)
    Assert.Empty(fake.Requests)
    Assert.Equal(saved, SummaryRepository.find harness.Root key)

[<Theory; Trait("Task", "T024")>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``replacement forwards the instruction without retaining its raw input or service error echoes`` fail =
    let secret = "PRIVATE-REPLACEMENT-INSTRUCTION-T024"
    let reply = """{"points":[{"text":"Replacement","pages":[1]}]}"""
    let errBody = JsonSerializer.Serialize({| error = {| message = secret |} |})
    use service = new FakeChatService(if fail then ChatScript.StatusWithBody(400, errBody) else ChatScript.Reply reply)
    let lines = new CapturingProvider()
    use harness = TestHarness.Start(
        summaryHandler = service,
        configure = fun host -> host.Services.GetRequiredService<ILoggerFactory>().AddProvider lines)
    SummaryJobsAccess.seedProvider harness.Root
    let path = documentPath harness
    let key, original = seedSaved harness path
    let started, response = sendJson harness (path + "/regenerate") (JsonSerializer.Serialize({| confirmSend = true; instruction = secret |}))
    Assert.Equal(HttpStatusCode.Accepted, started)
    Assert.DoesNotContain(secret, response)
    wait (SummaryJobsAccess.settled harness.App key.Project key.Document)
    let outgoing = Assert.Single(service.Requests).Body
    Assert.Contains(secret, outgoing)
    let replacement = harness.Client.GetStringAsync(path + "/regenerate").GetAwaiter().GetResult()
    Assert.Equal((if fail then "failed" else "finished"), status replacement)
    Assert.DoesNotContain(secret, replacement)
    let ordinary = harness.Client.GetStringAsync(path).GetAwaiter().GetResult()
    Assert.Equal("finished", status ordinary)
    Assert.DoesNotContain(secret, ordinary)
    if fail then Assert.Equal(original, SummaryRepository.find harness.Root key)
    else Assert.Equal("Replacement", (SummaryRepository.find harness.Root key).Value.Points.Head.Text)
    Assert.DoesNotContain(secret, String.Join('\n', lines.Lines))
    for file in IO.Directory.EnumerateFiles(harness.Root, "*", IO.SearchOption.AllDirectories) do
        if IO.Path.GetFileName(file) <> ".lexscholar.lock" then
            use stream = new IO.FileStream(file, IO.FileMode.Open, IO.FileAccess.Read, IO.FileShare.ReadWrite ||| IO.FileShare.Delete)
            use memory = new IO.MemoryStream()
            stream.CopyTo memory
            Assert.DoesNotContain(secret, Text.Encoding.Latin1.GetString(memory.ToArray()))
