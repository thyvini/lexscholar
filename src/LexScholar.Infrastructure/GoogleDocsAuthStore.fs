/// Atomic owner-only (0600) persistence for `<DataDirectory>/google-docs-auth.json` (F007 T003).
module LexScholar.Infrastructure.GoogleDocsAuthStore

open System
open System.Globalization
open System.IO
open System.Text.Json
open LexScholar.Application
open LexScholar.Domain

[<Literal>]
let private schemaVersion = 1

let private recordPath (dataDirectory: string) = Path.Combine(dataDirectory, "google-docs-auth.json")
let private ownerOnly = UnixFileMode.UserRead ||| UnixFileMode.UserWrite

let private serialize (record: GoogleDocsAuthRecord) : byte array =
    use stream = new MemoryStream()
    do
        use writer = new Utf8JsonWriter(stream)
        writer.WriteStartObject()
        writer.WriteNumber("version", schemaVersion)
        writer.WriteString("clientId", record.Client.ClientId)
        writer.WriteString("clientSecret", record.Client.ClientSecret)
        match record.Tokens with
        | None -> ()
        | Some tokens ->
            writer.WritePropertyName("tokens")
            writer.WriteStartObject()
            writer.WriteString("accessToken", tokens.AccessToken)
            writer.WriteString("refreshToken", tokens.RefreshToken)
            writer.WriteString("expiresAtUtc", tokens.ExpiresAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))
            writer.WriteString("scope", tokens.Scope)
            writer.WriteEndObject()
        writer.WriteEndObject()
    stream.ToArray()

let private parse (bytes: byte array) : GoogleDocsAuthRecord =
    use document = JsonDocument.Parse bytes
    let root = document.RootElement
    if root.ValueKind <> JsonValueKind.Object then failwith "root must be an object"
    match root.TryGetProperty "version" with
    | true, v when v.ValueKind = JsonValueKind.Number ->
        match v.TryGetInt32() with
        | true, n when n = schemaVersion -> ()
        | _ -> failwith "unsupported version"
    | _ -> failwith "missing version"
    let requiredText (element: JsonElement) (name: string) =
        match element.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.String ->
            match value.GetString() with
            | null | "" -> failwith $"empty {name}"
            | text -> text
        | _ -> failwith $"missing {name}"
    let clientId = requiredText root "clientId"
    let clientSecret = requiredText root "clientSecret"
    let client =
        match GoogleOAuthClientRules.validate None { ClientId = clientId; ClientSecret = Some clientSecret } with
        | Ok (cfg, _) -> cfg
        | Error err -> failwith $"invalid stored client config: {err}"
    let tokens =
        match root.TryGetProperty "tokens" with
        | false, _ -> None
        | true, value when value.ValueKind = JsonValueKind.Null -> None
        | true, value when value.ValueKind = JsonValueKind.Object ->
            let expiresText = requiredText value "expiresAtUtc"
            let parsedExpires = DateTimeOffset.Parse(expiresText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            let t : GoogleTokens =
                { AccessToken = requiredText value "accessToken"
                  RefreshToken = requiredText value "refreshToken"
                  ExpiresAtUtc = parsedExpires.ToUniversalTime()
                  Scope = requiredText value "scope" }
            if not (GoogleOAuth.validateTokens t) then
                failwith "invalid stored Google tokens"
            Some t
        | _ -> failwith "invalid tokens type"
    { Client = client; Tokens = tokens }

let delete (dataDirectory: string) : unit =
    File.Delete(recordPath dataDirectory)
    for leftover in Directory.GetFiles(dataDirectory, "google-docs-auth.json.*.tmp") do
        File.Delete leftover

let read (dataDirectory: string) : GoogleDocsAuthRecord option =
    let path = recordPath dataDirectory
    let unconfigured () =
        try delete dataDirectory with _ -> ()
        None
    let removeLeftovers () =
        try
            for leftover in Directory.GetFiles(dataDirectory, "google-docs-auth.json.*.tmp") do
                File.Delete leftover
        with _ -> ()
    if not (File.Exists path) then
        unconfigured ()
    else
        try
            let record = parse (File.ReadAllBytes path)
            removeLeftovers ()
            Some record
        with _ -> unconfigured ()

let save (dataDirectory: string) (record: GoogleDocsAuthRecord) : unit =
    let bytes = serialize record
    let temporary = Path.Combine(dataDirectory, $"google-docs-auth.json.{Guid.NewGuid():N}.tmp")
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

let storeFor (dataDirectory: string) : GoogleDocsAccess.GoogleAuthStore =
    { Read = fun () -> read dataDirectory
      Save = save dataDirectory
      Delete = fun () -> delete dataDirectory }
