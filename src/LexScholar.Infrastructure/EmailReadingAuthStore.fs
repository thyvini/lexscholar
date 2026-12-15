/// Atomic owner-only (0600) persistence for `<DataDirectory>/email-reading-auth.json`
/// (F009 T003). Fully separate from F007 `google-docs-auth.json` and F013
/// `summary-provider.json`: this module never reads, writes, or deletes those
/// files, and the auth file is never included in library exports. Malformed
/// or invalid files are deleted and treated as unconfigured.
module LexScholar.Infrastructure.EmailReadingAuthStore

open System
open System.Globalization
open System.IO
open System.Text.Json
open LexScholar.Application
open LexScholar.Domain

[<Literal>]
let private schemaVersion = 1

let private recordPath (dataDirectory: string) = Path.Combine(dataDirectory, "email-reading-auth.json")
let private ownerOnly = UnixFileMode.UserRead ||| UnixFileMode.UserWrite

let private serialize (record: EmailReadingAccess.EmailAuthRecord) : byte array =
    use stream = new MemoryStream()

    do
        use writer = new Utf8JsonWriter(stream)
        writer.WriteStartObject()
        writer.WriteNumber("version", schemaVersion)
        writer.WriteString("clientId", record.Client.ClientId)
        writer.WriteString("clientSecret", record.Client.ClientSecret)
        writer.WriteString("recipientEmail", record.Recipient.Value)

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

let private isValidTokenString (value: string) =
    not (String.IsNullOrWhiteSpace value)
    && value.Length <= GoogleOAuth.maximumTokenLength
    && not (value |> Seq.exists Char.IsControl)

let private parse (bytes: byte array) : EmailReadingAccess.EmailAuthRecord =
    use document = JsonDocument.Parse bytes
    let root = document.RootElement

    if root.ValueKind <> JsonValueKind.Object then
        failwith "root must be an object"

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

    let recipientText = requiredText root "recipientEmail"

    let recipient =
        match RecipientEmail.create recipientText with
        | Ok recipient when recipient.Value = recipientText -> recipient
        | _ -> failwith "invalid stored recipient email"

    let tokens =
        match root.TryGetProperty "tokens" with
        | false, _ -> None
        | true, value when value.ValueKind = JsonValueKind.Null -> None
        | true, value when value.ValueKind = JsonValueKind.Object ->
            let expiresText = requiredText value "expiresAtUtc"

            let parsedExpires =
                DateTimeOffset.Parse(expiresText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)

            let t : EmailReadingAccess.EmailTokens =
                { AccessToken = requiredText value "accessToken"
                  RefreshToken = requiredText value "refreshToken"
                  ExpiresAtUtc = parsedExpires.ToUniversalTime()
                  Scope = requiredText value "scope" }

            if
                not (isValidTokenString t.AccessToken)
                || not (isValidTokenString t.RefreshToken)
                || not (GmailSendScope.hasSendScope t.Scope)
            then
                failwith "invalid stored email tokens"

            Some t
        | _ -> failwith "invalid tokens type"

    { Client = client; Recipient = recipient; Tokens = tokens }

let delete (dataDirectory: string) : unit =
    File.Delete(recordPath dataDirectory)

    for leftover in Directory.GetFiles(dataDirectory, "email-reading-auth.json.*.tmp") do
        File.Delete leftover

let read (dataDirectory: string) : EmailReadingAccess.EmailAuthRecord option =
    let path = recordPath dataDirectory

    let unconfigured () =
        try delete dataDirectory with _ -> ()
        None

    let removeLeftovers () =
        try
            for leftover in Directory.GetFiles(dataDirectory, "email-reading-auth.json.*.tmp") do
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

let save (dataDirectory: string) (record: EmailReadingAccess.EmailAuthRecord) : unit =
    let bytes = serialize record
    let temporary = Path.Combine(dataDirectory, $"email-reading-auth.json.{Guid.NewGuid():N}.tmp")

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

let storeFor (dataDirectory: string) : EmailReadingAccess.EmailAuthStore =
    { Read = fun () -> read dataDirectory
      Save = save dataDirectory
      Delete = fun () -> delete dataDirectory }
