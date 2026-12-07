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
