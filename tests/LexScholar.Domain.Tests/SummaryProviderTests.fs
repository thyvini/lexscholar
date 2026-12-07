/// Pure domain rules for F013 summary provider presets and validation (T001).
module LexScholar.Domain.Tests.SummaryProviderTests

open System
open LexScholar.Domain
open Xunit

let private saveInput provider endpoint model key clear =
    { ProviderCode = provider
      Endpoint = endpoint
      Model = model
      ApiKey = key
      ClearApiKey = clear }

[<Fact; Trait("Task", "T001")>]
let ``six curated presets cover Gemini, OpenAI, Claude, Groq, OpenRouter and local Ollama`` () =
    let codes = SummaryProvider.presets |> List.map (fun p -> p.Code)
    Assert.Equal<string list>([ "gemini"; "openai"; "claude"; "groq"; "openrouter"; "ollama" ], codes)
    for preset in SummaryProvider.presets do
        Assert.False(String.IsNullOrWhiteSpace preset.Label)
        Assert.False(String.IsNullOrWhiteSpace preset.DefaultModel)
        Assert.Equal(preset.Id = ProviderId.Ollama, preset.IsLocal)
        Assert.Equal(preset.Id <> ProviderId.Ollama, preset.RequiresApiKey)
        if preset.IsLocal then
            Assert.Equal(Local, ServiceLocation.classify preset.Endpoint.Host)
        else
            Assert.Equal("https", preset.Endpoint.Scheme)
            Assert.Equal(Elsewhere, ServiceLocation.classify preset.Endpoint.Host)

[<Theory; Trait("Task", "T001")>]
[<InlineData("gemini", "generativelanguage.googleapis.com")>]
[<InlineData("openai", "api.openai.com")>]
[<InlineData("claude", "api.anthropic.com")>]
[<InlineData("groq", "api.groq.com")>]
[<InlineData("openrouter", "openrouter.ai")>]
let ``cloud presets ignore supplied endpoint, require key on first save, and start unconfirmed`` (code: string, expectedHost: string) =
    let missingKey = SummaryProvider.validate None (saveInput code (Some "https://evil.example") "my-model" None false)
    Assert.Equal(Error ProviderValidationError.MissingApiKey, missingKey)

    match SummaryProvider.validate None (saveInput code (Some "https://evil.example") " my-model " (Some " sk-secret-1 ") false) with
    | Ok config ->
        Assert.Equal(expectedHost, config.Endpoint.Host)
        Assert.Equal("my-model", config.Model)
        Assert.Equal(Some "sk-secret-1", config.ApiKey)
        Assert.False(config.Confirmed)
        let status = SummaryProvider.statusOf config
        Assert.Equal(code, status.Provider)
        Assert.Equal(expectedHost, status.Host)
        Assert.True(status.HasApiKey)
        Assert.False(status.IsLocal)
        Assert.False(status.Confirmed)
    | Error err -> failwith $"expected Ok, got {err}"

[<Fact; Trait("Task", "T001")>]
let ``local Ollama preset requires no key and strips any supplied key`` () =
    match SummaryProvider.validate None (saveInput "ollama" None "qwen2.5:7b" (Some "ignored") false) with
    | Ok config ->
        Assert.Equal(ProviderId.Ollama, config.Provider)
        Assert.Equal("http://127.0.0.1:11434/v1", config.Endpoint.AbsoluteUri)
        Assert.Equal("qwen2.5:7b", config.Model)
        Assert.Equal(None, config.ApiKey)
        Assert.False(config.Confirmed)
        let status = SummaryProvider.statusOf config
        Assert.True(status.IsLocal)
        Assert.False(status.HasApiKey)
    | Error err -> failwith $"expected Ok, got {err}"

[<Fact; Trait("Task", "T001")>]
let ``updating only model on same cloud preset retains saved key and resets Confirmed`` () =
    let existing =
        { Provider = ProviderId.Gemini
          Endpoint = Uri("https://generativelanguage.googleapis.com/v1beta/openai")
          Model = "gemini-3.5-flash-lite"
          ApiKey = Some "saved-secret"
          Confirmed = true }
    match SummaryProvider.validate (Some existing) (saveInput "gemini" None "gemini-3.8-flash" None false) with
    | Ok updated ->
        Assert.Equal(Some "saved-secret", updated.ApiKey)
        Assert.Equal("gemini-3.8-flash", updated.Model)
        Assert.False(updated.Confirmed)
    | Error err -> failwith $"expected Ok, got {err}"

[<Fact; Trait("Task", "T001")>]
let ``rotating key on identical provider, endpoint and model preserves Confirmed`` () =
    let existing =
        { Provider = ProviderId.Groq
          Endpoint = Uri("https://api.groq.com/openai/v1")
          Model = "qwen/qwen3.8-27b"
          ApiKey = Some "old-key"
          Confirmed = true }
    match SummaryProvider.validate (Some existing) (saveInput "groq" None "qwen/qwen3.8-27b" (Some "new-key") false) with
    | Ok updated ->
        Assert.Equal(Some "new-key", updated.ApiKey)
        Assert.True(updated.Confirmed)
    | Error err -> failwith $"expected Ok, got {err}"

[<Fact; Trait("Task", "T001")>]
let ``switching to a different cloud preset requires a new key`` () =
    let existing =
        { Provider = ProviderId.Gemini
          Endpoint = Uri("https://generativelanguage.googleapis.com/v1beta/openai")
          Model = "gemini-3.5-flash-lite"
          ApiKey = Some "gemini-secret"
          Confirmed = true }
    Assert.Equal(
        Error ProviderValidationError.MissingApiKey,
        SummaryProvider.validate (Some existing) (saveInput "groq" None "qwen/qwen3.8-27b" None false))

[<Theory; Trait("Task", "T001")>]
[<InlineData("http://example.com/v1")>]
[<InlineData("http://192.168.1.5:8000/v1")>]
[<InlineData("http://0.0.0.0:11434/v1")>]
let ``custom unencrypted off-machine endpoints are rejected as InsecureRemoteEndpoint`` (url: string) =
    Assert.Equal(
        Error ProviderValidationError.InsecureRemoteEndpoint,
        SummaryProvider.validate None (saveInput "custom" (Some url) "m1" None false))

[<Theory; Trait("Task", "T001")>]
[<InlineData("not-a-url")>]
[<InlineData("ftp://example.com/v1")>]
[<InlineData("https://user:pass@example.com/v1")>]
[<InlineData("https://example.com/v1?a=1")>]
[<InlineData("https://example.com/v1#frag")>]
let ``custom malformed, non-http, userinfo, query or fragment endpoints are rejected`` (url: string) =
    Assert.Equal(
        Error ProviderValidationError.InvalidEndpoint,
        SummaryProvider.validate None (saveInput "custom" (Some url) "m1" None false))

[<Fact; Trait("Task", "T001")>]
let ``custom accepts https remote or loopback http, retains key on same host, and clears key when clearApiKey is true`` () =
    match SummaryProvider.validate None (saveInput "custom" (Some "https://llm.example.org/v1/") "custom-1" (Some "key-1") false) with
    | Ok saved ->
        Assert.Equal("https://llm.example.org/v1", saved.Endpoint.AbsoluteUri)
        Assert.Equal(Some "key-1", saved.ApiKey)
        // Updating model on same host without key keeps key-1
        match SummaryProvider.validate (Some { saved with Confirmed = true }) (saveInput "custom" (Some "https://llm.example.org/v1") "custom-2" None false) with
        | Ok retained ->
            Assert.Equal(Some "key-1", retained.ApiKey)
            Assert.False(retained.Confirmed)
            // Explicit clearApiKey removes saved optional key
            match SummaryProvider.validate (Some retained) (saveInput "custom" (Some "https://llm.example.org/v1") "custom-2" None true) with
            | Ok cleared -> Assert.Equal(None, cleared.ApiKey)
            | Error err -> failwith $"expected Ok, got {err}"
        | Error err -> failwith $"expected Ok, got {err}"
    | Error err -> failwith $"expected Ok, got {err}"

    // Loopback http with no key is accepted and classified Local
    match SummaryProvider.validate None (saveInput "custom" (Some "http://localhost:8080/v1") "local-1" None false) with
    | Ok local -> Assert.True((SummaryProvider.statusOf local).IsLocal)
    | Error err -> failwith $"expected Ok, got {err}"

[<Fact; Trait("Task", "T001")>]
let ``model and apiKey length and control-character limits are enforced`` () =
    Assert.Equal(Error ProviderValidationError.UnknownProvider, SummaryProvider.validate None (saveInput "unknown" None "m" (Some "k") false))
    Assert.Equal(Error ProviderValidationError.MissingModel, SummaryProvider.validate None (saveInput "ollama" None "   " None false))
    Assert.Equal(Error ProviderValidationError.InvalidModel, SummaryProvider.validate None (saveInput "ollama" None (String('m', 201)) None false))
    Assert.Equal(Error ProviderValidationError.InvalidModel, SummaryProvider.validate None (saveInput "ollama" None "bad\nmodel" None false))
    Assert.Equal(Error ProviderValidationError.InvalidApiKey, SummaryProvider.validate None (saveInput "gemini" None "m" (Some (String('k', 4097))) false))
    Assert.Equal(Error ProviderValidationError.InvalidApiKey, SummaryProvider.validate None (saveInput "gemini" None "m" (Some "bad\r\nkey") false))
    Assert.Equal(Error ProviderValidationError.MissingEndpoint, SummaryProvider.validate None (saveInput "custom" None "m" None false))
