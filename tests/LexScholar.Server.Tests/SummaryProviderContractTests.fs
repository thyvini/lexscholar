/// HTTP contract tests for F013 summary provider setup routes (T004).
module LexScholar.Server.Tests.SummaryProviderContractTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Text
open System.Text.Json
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
