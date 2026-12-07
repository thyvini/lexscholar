/// HTTP routes for in-app summary provider setup (F013, contracts/provider-api.md):
/// GET /api/summary/provider, PUT /api/summary/provider, DELETE /api/summary/provider.
/// Never returns or echoes apiKey in any response.
module LexScholar.Server.SummaryProviderEndpoints

open System
open System.IO
open System.Text.Json
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open LexScholar.Application
open LexScholar.Domain
open LexScholar.Infrastructure

[<Literal>]
let private maximumBodyBytes = 16384

let private json (value: obj) : IResult =
    Results.Json(value, JsonSerializerOptions.Web)

let private invalidConfig (reason: string) (detail: string) : IResult =
    Results.Json(
        {| title = "Invalid summary provider configuration"
           status = 400
           code = "invalid_provider_config"
           reason = reason
           detail = detail |},
        JsonSerializerOptions.Web,
        "application/problem+json",
        400)

let private presetDto (preset: ProviderPreset) =
    {| provider = preset.Code
       label = preset.Label
       endpoint = preset.Endpoint.AbsoluteUri.TrimEnd('/')
       defaultModel = preset.DefaultModel
       requiresApiKey = preset.RequiresApiKey
       isLocal = preset.IsLocal |}

let private statusDto (status: SummaryProviderStatus) =
    {| provider = status.Provider
       label = status.Label
       endpoint = status.Endpoint
       host = status.Host
       model = status.Model
       isLocal = status.IsLocal
       hasApiKey = status.HasApiKey
       confirmed = status.Confirmed |}

let private payloadDto (active: SummaryProviderStatus option) =
    let activeObj : obj =
        match active with
        | None -> null
        | Some status -> box (statusDto status)
    {| presets = SummaryProvider.presets |> List.map presetDto
       active = activeObj |}

let private readBoundedBody (context: HttpContext) (limit: int) : Task<byte array option> = task {
    use buffer = new MemoryStream()
    let chunk = Array.zeroCreate<byte> 4096
    let mutable over = false
    let mutable finished = false
    while not over && not finished do
        let! read = context.Request.Body.ReadAsync(chunk.AsMemory(), context.RequestAborted)
        if read = 0 then finished <- true
        else
            buffer.Write(chunk, 0, read)
            if buffer.Length > int64 limit then over <- true
    return if over then None else Some (buffer.ToArray()) }

let private parseInput (bytes: byte array) : Result<ProviderSaveInput, string * string> =
    try
        use document = JsonDocument.Parse bytes
        let root = document.RootElement
        if root.ValueKind <> JsonValueKind.Object then
            Error ("invalid_request", "The provider configuration request must be a JSON object.")
        else
            let readOptionalString (name: string) : Result<string option, string * string> =
                match root.TryGetProperty name with
                | false, _ -> Ok None
                | true, value when value.ValueKind = JsonValueKind.Null -> Ok None
                | true, value when value.ValueKind = JsonValueKind.String -> Ok (Some (value.GetString()))
                | _ -> Error ("invalid_request", $"Field '{name}' must be a string or null.")
            let readOptionalBool (name: string) : Result<bool, string * string> =
                match root.TryGetProperty name with
                | false, _ -> Ok false
                | true, value when value.ValueKind = JsonValueKind.Null -> Ok false
                | true, value when value.ValueKind = JsonValueKind.True -> Ok true
                | true, value when value.ValueKind = JsonValueKind.False -> Ok false
                | _ -> Error ("invalid_request", $"Field '{name}' must be a boolean.")
            match readOptionalString "provider", readOptionalString "endpoint", readOptionalString "model", readOptionalString "apiKey", readOptionalBool "clearApiKey" with
            | Ok provider, Ok endpoint, Ok model, Ok apiKey, Ok clearApiKey ->
                Ok
                    { ProviderCode = defaultArg provider ""
                      Endpoint = endpoint
                      Model = defaultArg model ""
                      ApiKey = apiKey
                      ClearApiKey = clearApiKey }
            | Error err, _, _, _, _
            | _, Error err, _, _, _
            | _, _, Error err, _, _
            | _, _, _, Error err, _
            | _, _, _, _, Error err -> Error err
    with :? JsonException ->
        Error ("invalid_request", "The provider configuration request is not valid JSON.")

let private validationReasonAndDetail = function
    | ProviderValidationError.UnknownProvider ->
        "unknown_provider", "Choose one of the supported summary providers or the custom compatible option."
    | ProviderValidationError.MissingModel ->
        "missing_model", "Enter a model name."
    | ProviderValidationError.InvalidModel ->
        "invalid_model", "The model name is too long or contains unsupported characters."
    | ProviderValidationError.MissingApiKey ->
        "missing_api_key", "Enter an API key for this provider."
    | ProviderValidationError.InvalidApiKey ->
        "invalid_api_key", "The API key is too long or contains unsupported characters."
    | ProviderValidationError.MissingEndpoint ->
        "missing_endpoint", "Enter a base URL for the custom compatible service."
    | ProviderValidationError.InvalidEndpoint ->
        "invalid_endpoint", "Enter a valid base URL without embedded credentials, query strings, or fragments."
    | ProviderValidationError.InsecureRemoteEndpoint ->
        "insecure_remote_endpoint", "Remote custom services must use https://. Plain http:// is allowed only for local loopback addresses."

/// Registers the provider setup routes and returns the shared vault so SummaryEndpoints uses the same lock.
let map (app: WebApplication) (configuration: WorkspaceConfiguration) : SummaryProviderAccess.Vault =
    let vault = SummaryProviderAccess.Vault(SummaryProviderStore.storeFor configuration.DataDirectory)

    app.MapGet("/api/summary/provider", Func<Task<IResult>>(fun () -> task {
        let! active = SummaryProviderAccess.getStatus vault
        return json (payloadDto active) })) |> ignore

    app.MapPut("/api/summary/provider", Func<HttpContext, Task<IResult>>(fun context -> task {
        match! readBoundedBody context maximumBodyBytes with
        | None ->
            return invalidConfig "request_too_large" "The provider configuration request exceeds the maximum allowed size."
        | Some bytes ->
            match parseInput bytes with
            | Error (reason, detail) -> return invalidConfig reason detail
            | Ok input ->
                match! SummaryProviderAccess.save vault input with
                | Ok status -> return json (payloadDto (Some status))
                | Error err ->
                    let reason, detail = validationReasonAndDetail err
                    return invalidConfig reason detail })) |> ignore

    app.MapDelete("/api/summary/provider", Func<Task<IResult>>(fun () -> task {
        do! SummaryProviderAccess.remove vault
        return Results.NoContent() })) |> ignore

    vault
