/// Atomic owner-only (0600) persistence for summary-provider.json and legacy
/// ChatGPT file cleanup (F013 T003).
module LexScholar.Infrastructure.Tests.SummaryProviderStoreTests

open System
open System.IO
open LexScholar.Domain
open LexScholar.Infrastructure
open LexScholar.Infrastructure.Tests.SchemaTestSupport
open Xunit

let private configPath (directory: string) = Path.Combine(directory, "summary-provider.json")
let private ownerOnly = UnixFileMode.UserRead ||| UnixFileMode.UserWrite

let private geminiConfig : SummaryProviderConfig =
    { Provider = ProviderId.Gemini
      Endpoint = Uri("https://generativelanguage.googleapis.com/v1beta/openai")
      Model = "gemini-3.5-flash-lite"
      ApiKey = Some "AIza-secret-test-key"
      Confirmed = false }

let private ollamaConfig : SummaryProviderConfig =
    { Provider = ProviderId.Ollama
      Endpoint = Uri("http://127.0.0.1:11434/v1")
      Model = "qwen2.5:7b"
      ApiKey = None
      Confirmed = false }

let private customConfig : SummaryProviderConfig =
    { Provider = ProviderId.Custom
      Endpoint = Uri("https://llm.example.org/v1")
      Model = "custom-model"
      ApiKey = Some "custom-key-1"
      Confirmed = true }

[<Fact; Trait("Task", "T003")>]
let ``saved cloud, local Ollama and custom configs round-trip with version 1 JSON`` () =
    use directory = new TemporaryDirectory()
    SummaryProviderStore.save directory.Path geminiConfig
    Assert.Equal(Some geminiConfig, SummaryProviderStore.read directory.Path)
    let raw = File.ReadAllText(configPath directory.Path)
    for field in [ "\"version\":1"; "\"provider\":\"gemini\""; "\"endpoint\""; "\"model\":\"gemini-3.5-flash-lite\""; "\"apiKey\":\"AIza-secret-test-key\""; "\"confirmed\":false" ] do
        Assert.Contains(field, raw)

    let confirmed = { geminiConfig with Confirmed = true }
    SummaryProviderStore.save directory.Path confirmed
    Assert.Equal(Some confirmed, SummaryProviderStore.read directory.Path)

    SummaryProviderStore.save directory.Path ollamaConfig
    Assert.Equal(Some ollamaConfig, SummaryProviderStore.read directory.Path)
    let ollamaRaw = File.ReadAllText(configPath directory.Path)
    Assert.DoesNotContain("\"apiKey\"", ollamaRaw)

    SummaryProviderStore.save directory.Path customConfig
    Assert.Equal(Some customConfig, SummaryProviderStore.read directory.Path)

[<Fact; Trait("Task", "T003")>]
let ``the file is owner-only 0600 and atomic overwrites leave no temporary files`` () =
    use directory = new TemporaryDirectory()
    SummaryProviderStore.save directory.Path geminiConfig
    SummaryProviderStore.save directory.Path { geminiConfig with Model = "gemini-3.8-flash" }
    Assert.Equal(ownerOnly, File.GetUnixFileMode(configPath directory.Path))
    Assert.Equal<string list>(
        [ "summary-provider.json" ],
        Directory.GetFileSystemEntries directory.Path |> Array.map Path.GetFileName |> List.ofArray)

[<Fact; Trait("Task", "T003")>]
let ``a failed write leaves the previous summary-provider.json intact`` () =
    use directory = new TemporaryDirectory()
    SummaryProviderStore.save directory.Path geminiConfig
    File.SetUnixFileMode(directory.Path, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)
    try
        Assert.ThrowsAny<exn>(fun () -> SummaryProviderStore.save directory.Path { geminiConfig with Model = "new-model" }) |> ignore
    finally
        File.SetUnixFileMode(directory.Path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
    Assert.Equal(Some geminiConfig, SummaryProviderStore.read directory.Path)

[<Fact; Trait("Task", "T003")>]
let ``malformed, wrong-version, or domain-invalid files count as unconfigured and are deleted`` () =
    use directory = new TemporaryDirectory()
    let badPayloads =
        [ "not json"
          ""
          "{}"
          """{"version":2,"provider":"ollama","endpoint":"http://127.0.0.1:11434/v1","model":"qwen2.5:7b","confirmed":false}"""
          """{"version":1,"provider":"gemini","endpoint":"https://generativelanguage.googleapis.com/v1beta/openai","model":"gemini-3.5-flash-lite","confirmed":false}"""
          """{"version":1,"provider":"gemini","endpoint":"https://evil.example/v1","model":"gemini-3.5-flash-lite","apiKey":"k","confirmed":false}"""
          """{"version":1,"provider":"custom","endpoint":"http://192.168.1.5/v1","model":"m","confirmed":false}""" ]
    for payload in badPayloads do
        File.WriteAllText(configPath directory.Path, payload)
        File.WriteAllText(Path.Combine(directory.Path, "summary-provider.json.0123abcd.tmp"), "leftover")
        Assert.Equal(None, SummaryProviderStore.read directory.Path)
        Assert.Empty(Directory.GetFileSystemEntries directory.Path)

[<Fact; Trait("Task", "T003")>]
let ``absent file cleans stale temp files and delete is idempotent`` () =
    use directory = new TemporaryDirectory()
    File.WriteAllText(Path.Combine(directory.Path, "summary-provider.json.deadbeef.tmp"), "secret")
    Assert.Equal(None, SummaryProviderStore.read directory.Path)
    Assert.Empty(Directory.GetFileSystemEntries directory.Path)

    SummaryProviderStore.delete directory.Path
    SummaryProviderStore.save directory.Path geminiConfig
    File.WriteAllText(Path.Combine(directory.Path, "summary-provider.json.cafebabe.tmp"), "secret")
    SummaryProviderStore.delete directory.Path
    Assert.Empty(Directory.GetFileSystemEntries directory.Path)

[<Fact; Trait("Task", "T003")>]
let ``cleanupLegacyChatGpt deletes legacy ChatGPT files while preserving summary-provider.json`` () =
    use directory = new TemporaryDirectory()
    SummaryProviderStore.save directory.Path geminiConfig
    File.WriteAllText(Path.Combine(directory.Path, "chatgpt-signin.json"), """{"accessToken":"old"}""")
    File.WriteAllText(Path.Combine(directory.Path, "chatgpt-signin.json.1234abcd.tmp"), "old")
    File.WriteAllText(Path.Combine(directory.Path, "chatgpt-welcome-shown"), "")

    Assert.True(SummaryProviderStore.cleanupLegacyChatGpt directory.Path)
    Assert.Equal<string list>(
        [ "summary-provider.json" ],
        Directory.GetFileSystemEntries directory.Path |> Array.map Path.GetFileName |> List.ofArray)
    Assert.Equal(Some geminiConfig, SummaryProviderStore.read directory.Path)

[<Fact; Trait("Task", "T003")>]
let ``cleanupLegacyChatGpt reports false without throwing when a legacy file cannot be removed`` () =
    use directory = new TemporaryDirectory()
    File.WriteAllText(Path.Combine(directory.Path, "chatgpt-signin.json"), """{"accessToken":"old"}""")
    File.SetUnixFileMode(directory.Path, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)
    try
        Assert.False(SummaryProviderStore.cleanupLegacyChatGpt directory.Path)
    finally
        File.SetUnixFileMode(directory.Path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
