/// Owner-only (0600) atomic persistence for `<DataDirectory>/summary-provider.json`
/// and best-effort startup cleanup of legacy ChatGPT files (F013 T003).
module LexScholar.Infrastructure.SummaryProviderStore

open System
open System.IO
open System.Text.Json
open LexScholar.Application
open LexScholar.Domain

[<Literal>]
let private schemaVersion = 1

let private recordPath (dataDirectory: string) = Path.Combine(dataDirectory, "summary-provider.json")
let private ownerOnly = UnixFileMode.UserRead ||| UnixFileMode.UserWrite

let private serialize (config: SummaryProviderConfig) : byte array =
    use stream = new MemoryStream()
    do
        use writer = new Utf8JsonWriter(stream)
        writer.WriteStartObject()
        writer.WriteNumber("version", schemaVersion)
        writer.WriteString("provider", SummaryProvider.codeOf config.Provider)
        writer.WriteString("endpoint", config.Endpoint.AbsoluteUri.TrimEnd('/'))
        writer.WriteString("model", config.Model)
        config.ApiKey |> Option.iter (fun key -> writer.WriteString("apiKey", key))
        writer.WriteBoolean("confirmed", if ServiceLocation.classify config.Endpoint.Host = Local then false else config.Confirmed)
        writer.WriteEndObject()
    stream.ToArray()

let private parse (bytes: byte array) : SummaryProviderConfig =
    use document = JsonDocument.Parse bytes
    let root = document.RootElement
    if root.ValueKind <> JsonValueKind.Object then failwith "root must be an object"
    match root.TryGetProperty "version" with
    | true, v when v.ValueKind = JsonValueKind.Number ->
        match v.TryGetInt32() with
        | true, n when n = schemaVersion -> ()
        | _ -> failwith "unsupported version"
    | _ -> failwith "missing version"
    let requiredText (name: string) =
        match root.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.String ->
            match value.GetString() with
            | null | "" -> failwith $"empty {name}"
            | text -> text
        | _ -> failwith $"missing {name}"
    let providerCode = requiredText "provider"
    let endpointText = requiredText "endpoint"
    let modelText = requiredText "model"
    let confirmed =
        match root.TryGetProperty "confirmed" with
        | true, value when value.ValueKind = JsonValueKind.True -> true
        | true, value when value.ValueKind = JsonValueKind.False -> false
        | _ -> failwith "missing confirmed"
    let apiKey =
        match root.TryGetProperty "apiKey" with
        | false, _ -> None
        | true, value when value.ValueKind = JsonValueKind.Null -> None
        | true, value when value.ValueKind = JsonValueKind.String -> Some (value.GetString())
        | _ -> failwith "invalid apiKey type"
    let input : ProviderSaveInput =
        { ProviderCode = providerCode
          Endpoint = Some endpointText
          Model = modelText
          ApiKey = apiKey
          ClearApiKey = false }
    match SummaryProvider.validate None input with
    | Error err -> failwith $"invalid stored provider config: {err}"
    | Ok config ->
        if endpointText.Trim().TrimEnd('/') <> config.Endpoint.AbsoluteUri.TrimEnd('/') then
            failwith "stored endpoint does not match normalized endpoint"
        if config.Provider = ProviderId.Ollama && apiKey.IsSome then
            failwith "ollama config cannot store an apiKey"
        let effectiveConfirmed =
            if ServiceLocation.classify config.Endpoint.Host = Local then false else confirmed
        { config with Confirmed = effectiveConfirmed }

/// Deletes the provider file and any temporary files left behind by an interrupted save.
let delete (dataDirectory: string) : unit =
    File.Delete(recordPath dataDirectory)
    for leftover in Directory.GetFiles(dataDirectory, "summary-provider.json.*.tmp") do
        File.Delete leftover

/// Reads the stored provider configuration, or `None` when absent. Malformed or invalid
/// files are deleted and treated as unconfigured; stale `.tmp` files are always removed.
let read (dataDirectory: string) : SummaryProviderConfig option =
    let path = recordPath dataDirectory
    let unconfigured () =
        try delete dataDirectory with _ -> ()
        None
    let removeLeftovers () =
        try
            for leftover in Directory.GetFiles(dataDirectory, "summary-provider.json.*.tmp") do
                File.Delete leftover
        with _ -> ()
    if not (File.Exists path) then
        unconfigured ()
    else
        try
            let config = parse (File.ReadAllBytes path)
            removeLeftovers ()
            Some config
        with _ -> unconfigured ()

/// Writes to a temporary file created with mode 0600, flushes it to disk, then renames
/// it atomically over `summary-provider.json`. Any failure leaves the previous file intact.
let save (dataDirectory: string) (config: SummaryProviderConfig) : unit =
    let bytes = serialize config
    let temporary = Path.Combine(dataDirectory, $"summary-provider.json.{Guid.NewGuid():N}.tmp")
    try
        let options = FileStreamOptions(Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = Nullable ownerOnly)
        do
            use stream = new FileStream(temporary, options)
            stream.Write(bytes, 0, bytes.Length)
            stream.Flush true
        File.Move(temporary, recordPath dataDirectory, true)
    with _ ->
        try File.Delete temporary with _ -> ()
        reraise ()

/// Best-effort deletion of legacy F005 ChatGPT OAuth files during startup. Returns `true`
/// if all legacy files were absent or removed; returns `false` without throwing on error.
let cleanupLegacyChatGpt (dataDirectory: string) : bool =
    let mutable complete = true
    let tryDeleteFile (path: string) =
        try
            if Directory.Exists path then complete <- false
            elif File.Exists path then File.Delete path
        with _ -> complete <- false
    tryDeleteFile (Path.Combine(dataDirectory, "chatgpt-signin.json"))
    tryDeleteFile (Path.Combine(dataDirectory, "chatgpt-welcome-shown"))
    try
        for leftover in Directory.GetFiles(dataDirectory, "chatgpt-signin.json.*.tmp") do
            tryDeleteFile leftover
    with _ -> complete <- false
    complete

let storeFor (dataDirectory: string) : SummaryProviderAccess.ProviderStore =
    { Read = fun () -> read dataDirectory
      Save = save dataDirectory
      Delete = fun () -> delete dataDirectory }
