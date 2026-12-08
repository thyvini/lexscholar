/// Fast Elmish state tests for F013 in-app summary provider setup and Portuguese texts (T005).
module LexScholar.Browser.Tests.SummaryProviderStateTests

open Xunit
open LexScholar.Client
open LexScholar.Client.SummaryProvider

let private presets : Preset list =
    [ { Provider = "gemini"; Label = "Google Gemini"; Endpoint = "https://generativelanguage.googleapis.com/v1beta/openai"; DefaultModel = "gemini-3.5-flash-lite"; RequiresApiKey = true; IsLocal = false }
      { Provider = "openai"; Label = "OpenAI (GPT)"; Endpoint = "https://api.openai.com/v1"; DefaultModel = "gpt-5-mini"; RequiresApiKey = true; IsLocal = false }
      { Provider = "claude"; Label = "Anthropic Claude"; Endpoint = "https://api.anthropic.com/v1"; DefaultModel = "claude-haiku-4-5"; RequiresApiKey = true; IsLocal = false }
      { Provider = "groq"; Label = "Groq"; Endpoint = "https://api.groq.com/openai/v1"; DefaultModel = "qwen/qwen3.8-27b"; RequiresApiKey = true; IsLocal = false }
      { Provider = "openrouter"; Label = "OpenRouter"; Endpoint = "https://openrouter.ai/api/v1"; DefaultModel = "openrouter/free"; RequiresApiKey = true; IsLocal = false }
      { Provider = "ollama"; Label = "Ollama (local)"; Endpoint = "http://127.0.0.1:11434/v1"; DefaultModel = "qwen2.5:7b"; RequiresApiKey = false; IsLocal = true } ]

let private activeGemini : Active =
    { Provider = "gemini"
      Label = "Google Gemini"
      Endpoint = "https://generativelanguage.googleapis.com/v1beta/openai"
      Host = "generativelanguage.googleapis.com"
      Model = "gemini-3.5-flash-lite"
      IsLocal = false
      HasApiKey = true
      Confirmed = true }

let private loadWith active =
    let m, eff = update Load initial
    let req = match eff with Some (FetchProvider r) -> r | other -> failwith $"expected FetchProvider, got {other}"
    fst (update (Loaded (req, Ok { Presets = presets; Active = active })) m)

[<Fact; Trait("Task", "T005")>]
let ``loading populates presets, drops stale responses, and pre-fills default model when unconfigured`` () =
    let m1, e1 = update Load initial
    let r1 = match e1 with Some (FetchProvider r) -> r | _ -> failwith "expected FetchProvider"
    let m2, e2 = update Load m1
    let r2 = match e2 with Some (FetchProvider r) -> r | _ -> failwith "expected FetchProvider"

    let stale, _ = update (Loaded (r1, Ok { Presets = presets; Active = Some activeGemini })) m2
    Assert.Equal(Unknown, stale.Status)

    let fresh, _ = update (Loaded (r2, Ok { Presets = presets; Active = None })) stale
    Assert.Equal(Ready None, fresh.Status)
    Assert.Equal(6, fresh.Presets.Length)
    Assert.Equal("gemini", fresh.Draft.Provider)
    Assert.Equal("gemini-3.5-flash-lite", fresh.Draft.Model)
    Assert.Equal("", fresh.Draft.ApiKey)

[<Fact; Trait("Task", "T005")>]
let ``selecting Ollama hides API key and submits without key while cloud presets require key on first save`` () =
    let m = loadWith None
    // Cloud preset without key fails locally without emitting SaveProvider
    let invalid, eff = update Submit m
    Assert.Equal(None, eff)
    Assert.Equal(Some (ValidationFailed MissingApiKey), invalid.Notice)

    // Switch to Ollama -> pre-fills qwen2.5:7b, hides key, submits cleanly
    let ollama, _ = update (SelectProvider "ollama") invalid
    Assert.Equal("qwen2.5:7b", ollama.Draft.Model)
    Assert.False(showsApiKeyField ollama)
    Assert.False(requiresApiKey ollama)
    let submitting, eff = update Submit ollama
    Assert.True(submitting.Busy)
    match eff with
    | Some (SaveProvider req) ->
        Assert.Equal("ollama", req.Provider)
        Assert.Equal("qwen2.5:7b", req.Model)
        Assert.Equal(None, req.ApiKey)
        Assert.Equal(None, req.Endpoint)
    | other -> failwith $"expected SaveProvider, got {other}"

    // Busy guards ignore duplicate Submit / Remove / edits
    Assert.Equal(None, snd (update Submit submitting))
    Assert.Equal(None, snd (update Remove submitting))

[<Fact; Trait("Task", "T005")>]
let ``updating only model on same configured cloud preset does not require re-pasting key`` () =
    let m = loadWith (Some activeGemini) |> fun m -> fst (update OpenPanel m)
    Assert.Equal("gemini", m.Draft.Provider)
    Assert.Equal("gemini-3.5-flash-lite", m.Draft.Model)
    Assert.Equal("", m.Draft.ApiKey)
    Assert.True(retainsExistingKey m)
    Assert.False(requiresApiKey m)

    let edited, _ = update (EditModel "gemini-3.8-flash") m
    let submitting, eff = update Submit edited
    Assert.True(submitting.Busy)
    match eff with
    | Some (SaveProvider req) ->
        Assert.Equal("gemini", req.Provider)
        Assert.Equal("gemini-3.8-flash", req.Model)
        Assert.Equal(None, req.ApiKey)
    | other -> failwith $"expected SaveProvider, got {other}"

    let saved, _ = update (SavedResult (Ok { Presets = presets; Active = Some { activeGemini with Model = "gemini-3.8-flash"; Confirmed = false } })) submitting
    Assert.False(saved.Busy)
    Assert.False(saved.Open)
    Assert.Equal("", saved.Draft.ApiKey)
    Assert.Equal(Some (Saved "Google Gemini"), saved.Notice)

[<Fact; Trait("Task", "T005")>]
let ``closing panel wipes unsaved API key draft and Remove clears active status`` () =
    let m = loadWith (Some activeGemini) |> fun m -> fst (update OpenPanel m)
    let typed, _ = update (EditApiKey "sk-temporary-secret") m
    let closed, _ = update ClosePanel typed
    Assert.False(closed.Open)
    Assert.Equal("", closed.Draft.ApiKey)

    let removing, eff = update Remove closed
    Assert.True(removing.Busy)
    Assert.Equal(Some DeleteProvider, eff)
    let removed, _ = update (RemovedResult (Ok ())) removing
    Assert.False(removed.Busy)
    Assert.Equal(Ready None, removed.Status)
    Assert.Equal(Some Removed, removed.Notice)

[<Fact; Trait("Task", "T005")>]
let ``Portuguese failure and error code texts cover rate_limited, provider_changed, summary_not_configured and validation errors`` () =
    Assert.Contains("limite", FailureTexts.summaryCode "rate_limited")
    Assert.Contains("alterada", FailureTexts.summaryCode "provider_changed")
    Assert.Contains("Configure", FailureTexts.summaryCode "summary_not_configured")
    for reason in [ "unknown_provider"; "missing_model"; "invalid_model"; "missing_api_key"; "invalid_api_key"; "missing_endpoint"; "invalid_endpoint"; "insecure_remote_endpoint"; "request_too_large" ] do
        let text = FailureTexts.providerProblem (problemOfReason (Some reason))
        Assert.False(System.String.IsNullOrWhiteSpace text, $"missing text for {reason}")
        Assert.NotEqual<string>(Texts.genericFailure, text)

[<Fact; Trait("Task", "T009")>]
let ``custom compatible service validates endpoint locally and submits loopback HTTP without API key`` () =
    let m = loadWith None |> fun s -> fst (update (SelectProvider "custom") s)
    Assert.True(showsEndpointField m)
    Assert.True(showsApiKeyField m)
    Assert.False(requiresApiKey m)

    // Missing model is checked first, then missing endpoint once model is provided
    let missingModel, e0 = update Submit m
    Assert.Equal(None, e0)
    Assert.Equal(Some (ValidationFailed MissingModel), missingModel.Notice)

    let withModel = fst (update (EditModel "local-m") m)
    let missingEp, e1 = update Submit withModel
    Assert.Equal(None, e1)
    Assert.Equal(Some (ValidationFailed MissingEndpoint), missingEp.Notice)

    // Invalid endpoint
    let badEp = fst (update (EditEndpoint "not-a-url") withModel)
    let badRes, e2 = update Submit badEp
    Assert.Equal(None, e2)
    Assert.Equal(Some (ValidationFailed InvalidEndpoint), badRes.Notice)

    // Unencrypted remote endpoint
    let insecure = fst (update (EditEndpoint "http://192.168.1.50:8000/v1") badEp)
    let insecureRes, e3 = update Submit insecure
    Assert.Equal(None, e3)
    Assert.Equal(Some (ValidationFailed InsecureRemoteEndpoint), insecureRes.Notice)

    // Loopback HTTP with no API key succeeds locally
    let localCustom = fst (update (EditEndpoint "http://127.0.0.1:8080/v1/") badEp)
    let submitting, e4 = update Submit localCustom
    Assert.True(submitting.Busy)
    match e4 with
    | Some (SaveProvider req) ->
        Assert.Equal("custom", req.Provider)
        Assert.Equal(Some "http://127.0.0.1:8080/v1", req.Endpoint)
        Assert.Equal("local-m", req.Model)
        Assert.Equal(None, req.ApiKey)
        Assert.False(req.ClearApiKey)
    | other -> failwith $"expected SaveProvider, got {other}"

[<Fact; Trait("Task", "T009")>]
let ``custom service toggles clearApiKey on same host and resets clearApiKey when switching custom host`` () =
    let activeCustom : Active =
        { Provider = "custom"
          Label = "Outro serviço compatível"
          Endpoint = "https://llm-a.example.org/v1"
          Host = "llm-a.example.org"
          Model = "m1"
          IsLocal = false
          HasApiKey = true
          Confirmed = true }
    let m = loadWith (Some activeCustom) |> fun s -> fst (update OpenPanel s)
    Assert.True(retainsExistingKey m)
    Assert.True(canClearApiKey m)

    // Typing a new key clears ClearApiKey; toggling ClearApiKey wipes Draft.ApiKey
    let cleared = fst (update (ToggleClearApiKey true) m)
    Assert.True(cleared.Draft.ClearApiKey)
    let retyped = fst (update (EditApiKey "sk-replacement") cleared)
    Assert.False(retyped.Draft.ClearApiKey)
    Assert.Equal("sk-replacement", retyped.Draft.ApiKey)

    let clearedAgain = fst (update (ToggleClearApiKey true) retyped)
    Assert.True(clearedAgain.Draft.ClearApiKey)
    Assert.Equal("", clearedAgain.Draft.ApiKey)

    // Changing endpoint to a different host resets ClearApiKey so the key input does not stay disabled
    let otherHost = fst (update (EditEndpoint "https://llm-b.example.org/v1") clearedAgain)
    Assert.False(retainsExistingKey otherHost)
    Assert.False(canClearApiKey otherHost)
    Assert.False(otherHost.Draft.ClearApiKey)
