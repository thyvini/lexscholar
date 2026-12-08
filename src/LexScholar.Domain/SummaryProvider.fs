/// Pure domain types, curated presets, and validation rules for in-app summary
/// provider setup (F013, data-model.md).
namespace LexScholar.Domain

open System

[<RequireQualifiedAccess>]
type ProviderId =
    | Gemini
    | OpenAi
    | Claude
    | Groq
    | OpenRouter
    | Ollama
    | Custom

type ProviderPreset =
    { Id: ProviderId
      Code: string
      Label: string
      Endpoint: Uri
      DefaultModel: string
      RequiresApiKey: bool
      IsLocal: bool }

type SummaryProviderConfig =
    { Provider: ProviderId
      Endpoint: Uri
      Model: string
      ApiKey: string option
      Confirmed: bool }

type SummaryProviderStatus =
    { Provider: string
      Label: string
      Endpoint: string
      Host: string
      Model: string
      IsLocal: bool
      HasApiKey: bool
      Confirmed: bool }

[<RequireQualifiedAccess>]
type ProviderValidationError =
    | UnknownProvider
    | MissingModel
    | InvalidModel
    | MissingApiKey
    | InvalidApiKey
    | MissingEndpoint
    | InvalidEndpoint
    | InsecureRemoteEndpoint

type ProviderSaveInput =
    { ProviderCode: string
      Endpoint: string option
      Model: string
      ApiKey: string option
      ClearApiKey: bool }

module SummaryProvider =
    [<Literal>]
    let maximumModelCharacters = 200

    [<Literal>]
    let maximumApiKeyCharacters = 4096

    let customLabel = "Outro serviço compatível"

    let presets : ProviderPreset list =
        [ { Id = ProviderId.Gemini
            Code = "gemini"
            Label = "Google Gemini"
            Endpoint = Uri("https://generativelanguage.googleapis.com/v1beta/openai")
            DefaultModel = "gemini-3.5-flash-lite"
            RequiresApiKey = true
            IsLocal = false }
          { Id = ProviderId.OpenAi
            Code = "openai"
            Label = "OpenAI (GPT)"
            Endpoint = Uri("https://api.openai.com/v1")
            DefaultModel = "gpt-5-mini"
            RequiresApiKey = true
            IsLocal = false }
          { Id = ProviderId.Claude
            Code = "claude"
            Label = "Anthropic Claude"
            Endpoint = Uri("https://api.anthropic.com/v1")
            DefaultModel = "claude-haiku-4-5"
            RequiresApiKey = true
            IsLocal = false }
          { Id = ProviderId.Groq
            Code = "groq"
            Label = "Groq"
            Endpoint = Uri("https://api.groq.com/openai/v1")
            DefaultModel = "qwen/qwen3.8-27b"
            RequiresApiKey = true
            IsLocal = false }
          { Id = ProviderId.OpenRouter
            Code = "openrouter"
            Label = "OpenRouter"
            Endpoint = Uri("https://openrouter.ai/api/v1")
            DefaultModel = "openrouter/free"
            RequiresApiKey = true
            IsLocal = false }
          { Id = ProviderId.Ollama
            Code = "ollama"
            Label = "Ollama (local)"
            Endpoint = Uri("http://127.0.0.1:11434/v1")
            DefaultModel = "qwen2.5:7b"
            RequiresApiKey = false
            IsLocal = true } ]

    let codeOf (provider: ProviderId) : string =
        match provider with
        | ProviderId.Gemini -> "gemini"
        | ProviderId.OpenAi -> "openai"
        | ProviderId.Claude -> "claude"
        | ProviderId.Groq -> "groq"
        | ProviderId.OpenRouter -> "openrouter"
        | ProviderId.Ollama -> "ollama"
        | ProviderId.Custom -> "custom"

    let tryParseCode (code: string) : ProviderId option =
        if String.IsNullOrWhiteSpace code then
            None
        else
            match code.Trim().ToLowerInvariant() with
            | "gemini" -> Some ProviderId.Gemini
            | "openai" -> Some ProviderId.OpenAi
            | "claude" -> Some ProviderId.Claude
            | "groq" -> Some ProviderId.Groq
            | "openrouter" -> Some ProviderId.OpenRouter
            | "ollama" -> Some ProviderId.Ollama
            | "custom" -> Some ProviderId.Custom
            | _ -> None

    let tryFindPreset (provider: ProviderId) : ProviderPreset option =
        presets |> List.tryFind (fun p -> p.Id = provider)

    let labelOf (provider: ProviderId) : string =
        match tryFindPreset provider with
        | Some preset -> preset.Label
        | None -> customLabel

    let private hasControl (text: string) = text |> String.exists Char.IsControl

    let private validateModel (raw: string) : Result<string, ProviderValidationError> =
        if isNull raw then
            Error ProviderValidationError.MissingModel
        elif hasControl raw then
            Error ProviderValidationError.InvalidModel
        else
            let trimmed = raw.Trim()
            if trimmed.Length = 0 then Error ProviderValidationError.MissingModel
            elif trimmed.Length > maximumModelCharacters then Error ProviderValidationError.InvalidModel
            else Ok trimmed

    let private validateSuppliedApiKey (raw: string option) : Result<string option, ProviderValidationError> =
        match raw with
        | None -> Ok None
        | Some value when isNull value -> Ok None
        | Some value ->
            if hasControl value then
                Error ProviderValidationError.InvalidApiKey
            else
                let trimmed = value.Trim()
                if trimmed.Length = 0 then Ok None
                elif trimmed.Length > maximumApiKeyCharacters then Error ProviderValidationError.InvalidApiKey
                else Ok (Some trimmed)

    let private validateCustomEndpoint (raw: string option) : Result<Uri, ProviderValidationError> =
        match raw with
        | None -> Error ProviderValidationError.MissingEndpoint
        | Some value when String.IsNullOrWhiteSpace value -> Error ProviderValidationError.MissingEndpoint
        | Some value ->
            let trimmed = value.Trim()
            if hasControl trimmed then
                Error ProviderValidationError.InvalidEndpoint
            else
                match Uri.TryCreate(trimmed, UriKind.Absolute) with
                | false, _ -> Error ProviderValidationError.InvalidEndpoint
                | true, uri ->
                    let scheme = uri.Scheme.ToLowerInvariant()
                    if (scheme <> "https" && scheme <> "http")
                       || String.IsNullOrWhiteSpace uri.Host
                       || not (String.IsNullOrEmpty uri.UserInfo)
                       || not (String.IsNullOrEmpty uri.Query)
                       || not (String.IsNullOrEmpty uri.Fragment)
                       || trimmed.Contains('?')
                       || trimmed.Contains('#') then
                        Error ProviderValidationError.InvalidEndpoint
                    elif scheme = "http" && ServiceLocation.classify uri.Host <> Local then
                        Error ProviderValidationError.InsecureRemoteEndpoint
                    else
                        let normalized = uri.GetLeftPart(UriPartial.Path).TrimEnd('/')
                        match Uri.TryCreate(normalized, UriKind.Absolute) with
                        | true, clean -> Ok clean
                        | false, _ -> Error ProviderValidationError.InvalidEndpoint

    let private sameOrigin (a: Uri) (b: Uri) =
        String.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
        && String.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
        && a.Port = b.Port

    let private sameEndpoint (a: Uri) (b: Uri) =
        sameOrigin a b
        && a.AbsolutePath.TrimEnd('/') = b.AbsolutePath.TrimEnd('/')

    let validate (existing: SummaryProviderConfig option) (input: ProviderSaveInput) : Result<SummaryProviderConfig, ProviderValidationError> =
        match tryParseCode input.ProviderCode with
        | None -> Error ProviderValidationError.UnknownProvider
        | Some provider ->
            match validateModel input.Model with
            | Error err -> Error err
            | Ok model ->
                let endpointResult =
                    match tryFindPreset provider with
                    | Some preset -> Ok preset.Endpoint
                    | None -> validateCustomEndpoint input.Endpoint
                match endpointResult with
                | Error err -> Error err
                | Ok endpoint ->
                    let keyResult =
                        match tryFindPreset provider with
                        | Some preset when not preset.RequiresApiKey -> Ok None
                        | Some _ ->
                            match validateSuppliedApiKey input.ApiKey with
                            | Error err -> Error err
                            | Ok (Some key) -> Ok (Some key)
                            | Ok None ->
                                if input.ClearApiKey then
                                    Error ProviderValidationError.MissingApiKey
                                else
                                    match existing with
                                    | Some prev when prev.Provider = provider && prev.ApiKey.IsSome -> Ok prev.ApiKey
                                    | _ -> Error ProviderValidationError.MissingApiKey
                        | None ->
                            if input.ClearApiKey then
                                Ok None
                            else
                                match validateSuppliedApiKey input.ApiKey with
                                | Error err -> Error err
                                | Ok (Some key) -> Ok (Some key)
                                | Ok None ->
                                    match existing with
                                    | Some prev when prev.Provider = ProviderId.Custom && sameOrigin prev.Endpoint endpoint ->
                                        Ok prev.ApiKey
                                    | _ -> Ok None
                    match keyResult with
                    | Error err -> Error err
                    | Ok apiKey ->
                        let confirmed =
                            if ServiceLocation.classify endpoint.Host = Local then
                                false
                            else
                                match existing with
                                | Some prev when
                                    prev.Provider = provider
                                    && sameEndpoint prev.Endpoint endpoint
                                    && prev.Model = model ->
                                    prev.Confirmed
                                | _ -> false
                        Ok
                            { Provider = provider
                              Endpoint = endpoint
                              Model = model
                              ApiKey = apiKey
                              Confirmed = confirmed }

    let statusOf (config: SummaryProviderConfig) : SummaryProviderStatus =
        let isLocal = ServiceLocation.classify config.Endpoint.Host = Local
        { Provider = codeOf config.Provider
          Label = labelOf config.Provider
          Endpoint = config.Endpoint.AbsoluteUri.TrimEnd('/')
          Host = config.Endpoint.Host
          Model = config.Model
          IsLocal = isLocal
          HasApiKey = config.ApiKey.IsSome
          Confirmed = if isLocal then false else config.Confirmed }
